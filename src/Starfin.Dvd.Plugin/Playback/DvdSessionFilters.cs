using System.Text.Json;
using Starfin.Dvd;

namespace Starfin.Dvd.Plugin.Playback;

public sealed partial class DvdSessionManager
{
    private sealed record FilterChangeResult(Guid RequestId, string State, string? ErrorCode,
        string? Message, string Fingerprint, int StatusCode = 409);

    private static void SetFilterChange(Session s, DvdSessionCommand command, string state,
        string? code = null, string? message = null, int statusCode = 409)
    {
        s.LastFilterChange = new(command.RequestId, state, code, message, JsonSerializer.Serialize(command), statusCode);
        s.Revision++;
    }

    private const string FilterRejectedMessage = "Filter change rejected; the existing stream was retained when possible.";

    private void RequireFilterAvailable(string id)
    {
        if (id == "none") return;
        var capability = filterCapabilities.GetStatus();
        if (capability.State == "checking") throw Error(503, "filters-checking", capability.Message);
        if (capability.State != "available") throw Error(409, "filters-unavailable", capability.Message);
    }

    private async Task<object> SetFilterAsync(Session s, DvdSessionCommand command)
    {
        TaskCompletionSource<JsonElement> completion;
        lock (s.Sync)
        {
            Touch(s);
            if (s.ResourcesReleased) throw Error(410, "session-ended", "Open a new DVD session.");
            if (command.FilterId is not string id || !DvdFilterCatalog.Contains(id)) throw Error(400, "invalid-filter", "Select a filter from the DVD filter catalog.");
            if (s.FilterRequest is { } outstanding)
            {
                if (outstanding.Command.RequestId == command.RequestId && JsonSerializer.Serialize(outstanding.Command) != JsonSerializer.Serialize(command))
                    throw Error(409, "request-id-conflict", "Command identity was reused.");
                throw Error(409, "filter-change-pending", "Wait for the previous filter selection acknowledgment.");
            }
            if (command.MenuInstance is Guid menu)
            {
                if (s.State != "menu" || menu != s.MenuInstance || command.PlaybackId.HasValue)
                    throw Error(409, "stale-menu", "Menu identity is no longer current.");
            }
            else if (command.Revision != s.Revision) throw Error(409, "stale-revision", "Refresh session state before changing filters.");
            if (command.PlaybackId.HasValue && command.PlaybackId != s.Playback) throw Error(409, "stale-playback", "Playback identity is no longer current.");
            bool restart = s.Playback.HasValue && s.CheckpointEligible && id != s.SelectedFilter;
            if (restart)
            {
                if (command.PlaybackId != s.Playback) throw Error(409, "stale-playback", "The current playbackId is required.");
                if (command.PositionSeconds is not double position || !double.IsFinite(position) || position < 0)
                    throw Error(400, "invalid-position", "The current player position is required to replace playback for a filter change.");
            }
            if (s.SelectedFilter == id)
            { SetFilterChange(s, command, "accepted"); RememberFilterCommand(s, command); return Snapshot(s); }
            RequireFilterAvailable(id);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            s.FilterRequest = (command, completion);
            SetFilterChange(s, command, "pending");
            try { Send(s, new { action = "setFilter", requestId = command.RequestId, filterId = id, playbackId = command.PlaybackId, positionSeconds = command.PositionSeconds, generation = s.NativeGeneration }); }
            catch (PlaybackException e)
            { s.FilterRequest = null; SetFilterChange(s, command, "rejected", e.Code, e.Message, e.StatusCode); throw; }
        }
        JsonElement result;
        try { result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (TimeoutException) { throw Error(503, "filter-change-pending", "Filter acknowledgment timed out; refresh session status before retrying."); }
        lock (s.Sync)
        {
            if (!result.GetProperty("accepted").GetBoolean())
                throw Error(409, result.GetProperty("reason").GetString()!,
                    s.LastFilterChange?.Message ?? FilterRejectedMessage);
            return Snapshot(s);
        }
    }

    private static void RememberFilterCommand(Session s, DvdSessionCommand command)
    {
        s.Commands[command.RequestId] = JsonSerializer.Serialize(command);
        if (s.Commands.Count > 256) s.Commands.Remove(s.Commands.Keys.First());
    }

    // Called under the session lock, before normal state-event processing.
    private bool ApplyFilterEvent(Session s, JsonElement value)
    {
        if (!value.TryGetProperty("signal", out var signal) || signal.GetString() is not ("filterResult" or "filterApplied")) return false;
        if (!value.TryGetProperty("generation", out var generation) || generation.GetInt64() != s.NativeGeneration) return true;
        if (signal.GetString() == "filterApplied")
        {
            if (value.GetProperty("playbackId").GetGuid() != s.Playback) return true;
            s.AppliedFilter = value.GetProperty("filterId").GetString();
            s.FilterPosition = value.GetProperty("positionSeconds").GetDouble();
            s.Revision++;
            log.Write("INFO", $"DVD filter applied: {s.AppliedFilter}; playbackId={s.Playback}; positionSeconds={s.FilterPosition}", disc: Guid.Parse(s.DiscId), name: s.Disc.Name);
        }
        else if (s.FilterRequest is { } pending && value.GetProperty("requestId").GetGuid() == pending.Command.RequestId)
        {
            if (value.GetProperty("accepted").GetBoolean())
            {
                s.SelectedFilter = pending.Command.FilterId!;
                if (value.GetProperty("restart").GetBoolean())
                {
                    BeginFilterReplacement(s, value.GetProperty("nextGeneration").GetInt64());
                }
                SetFilterChange(s, pending.Command, "accepted");
                RememberFilterCommand(s, pending.Command);
                log.Write("INFO", $"DVD filter selected: {s.SelectedFilter}; restart={value.GetProperty("restart")}", disc: Guid.Parse(s.DiscId), name: s.Disc.Name);
            }
            else
            {
                SetFilterChange(s, pending.Command, "rejected", value.GetProperty("reason").GetString(), FilterRejectedMessage);
            }
            s.FilterRequest = null;
            pending.Completion.TrySetResult(value.Clone());
        }
        return true;
    }
}
