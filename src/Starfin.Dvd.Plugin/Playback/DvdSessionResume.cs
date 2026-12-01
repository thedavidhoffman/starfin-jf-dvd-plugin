using System.Text.Json;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Playback;

public sealed partial class DvdSessionManager
{
    private readonly DvdBookmarkStore bookmarks;

    /// <summary>Persist final progress before a command can interrupt or release its VM.</summary>
    public async Task<object> CommandAsync(string owner, string discId, Guid id, DvdSessionCommand command)
    {
        var s = Lookup(owner, discId, id);
        // Serialize the entire save-and-command transaction, not just its locks.
        // A retried stop must wait for the first stop's checkpoint before teardown;
        // reusing its ID with different fields must not perform another save.
        await s.CommandGate.WaitAsync();
        try
        {
            Diagnostic(s, command, "position-report", "received");
            return await ExecuteCommandAsync(s, owner, discId, id, command);
        }
        catch (PlaybackException e) { Diagnostic(s, command, "position-report", e.Code); throw; }
        finally { s.CommandGate.Release(); }
    }

    private async Task<object> ExecuteCommandAsync(Session s, string owner, string discId, Guid id, DvdSessionCommand command)
    {
        bool save;
        lock (s.Sync)
        {
            if (command.RequestId == Guid.Empty) throw Error(400, "request-id-required", "A command requestId is required.");
            if (s.LastFilterChange is { State: "rejected" } rejected && rejected.RequestId == command.RequestId)
            {
                if (rejected.Fingerprint != JsonSerializer.Serialize(command)) throw Error(409, "request-id-conflict", "Command identity was reused.");
                throw Error(rejected.StatusCode, rejected.ErrorCode!, rejected.Message!);
            }
            if (s.Commands.TryGetValue(command.RequestId, out var prior))
            {
                if (prior != JsonSerializer.Serialize(command)) throw Error(409, "request-id-conflict", "Command identity was reused.");
                Diagnostic(s, command, "position-report", "duplicate");
                return Snapshot(s);
            }
            if (command.Action != "setFilter") ValidateCoreCommand(s, command);
            save = command.Action is "started" or "progress" || command.PositionSeconds.HasValue && command.Action is ("pause" or "menu" or "returnToLastMenu" or "stop");
            if (save)
            {
                if (command.Action == "progress" && !command.PositionSeconds.HasValue) throw Error(400, "invalid-position", "Progress requires positionSeconds.");
                if (s.State is not ("playing" or "awaitingCompletion")) throw Error(409, "playback-not-ready", "Wait for playable media before reporting progress.");
                if (command.PlaybackId is null || command.PlaybackId != s.Playback) throw Error(409, "stale-playback", "Playback identity is no longer current.");
                double position = command.PositionSeconds ?? 0;
                if (!double.IsFinite(position) || position < 0) throw Error(400, "invalid-position", "Position must be finite and nonnegative.");
                // Production pacing must receive every valid report, independently
                // of bookmark eligibility, save intervals, and persistence delays.
                if (command.Action is "started" or "progress")
                    Send(s, new { action = "bufferPosition", playbackId = command.PlaybackId, positionSeconds = position, generation = s.NativeGeneration, started = command.Action == "started" });
                if (command.Action == "started" && s.ClientStartedPlayback != s.Playback)
                {
                    s.ClientStartedPlayback = s.Playback;
                    log.Write("INFO", $"DVD startup playlist released: playbackId={s.Playback}", disc: Guid.Parse(s.DiscId), name: s.Disc.Name);
                }
                if (command.Action == "started" && !s.BookmarkStarted)
                {
                    s.BookmarkStarted = true;
                    // PGC/audio/subpicture boundaries create new transport units
                    // without starting new content. Keep the last good checkpoint
                    // until the automatic continuation supplies a valid replacement.
                    TryBookmark(s, () => bookmarks.Claim(s.UserId, Guid.Parse(s.DiscId), s.Id, s.Playback.Value, s.ResumeInitial || s.NaturalCompletion));
                    s.ResumeInitial = false;
                }
            }
        }
        if (command.Action == "setFilter") return await SetFilterAsync(s, command);
        if (save) return await SaveBookmarkAndExecute(s, owner, discId, id, command);
        if (command.Action == "button") return await ActivateButtonAsync(s, owner, discId, id, command);
        return Command(owner, discId, id, command);
    }

    private async Task<object> SaveBookmarkAndExecute(Session s, string owner, string discId, Guid id, DvdSessionCommand command)
    {
        TaskCompletionSource<JsonElement?> completion;
        double position = command.PositionSeconds ?? 0;
        lock (s.Sync)
        {
            ValidateCheckpointCommand(s, command);
            if (s.UserId == Guid.Empty || !s.BookmarkStarted || !s.CheckpointEligible)
            { Diagnostic(s, command, "checkpoint", "skipped-not-eligible"); return Command(owner, discId, id, command); }
            if (position < s.LastReportedPosition) { Diagnostic(s, command, "checkpoint", "skipped-out-of-order"); return Command(owner, discId, id, command); }
            if (command.Action == "progress" && position - s.LastSavedPosition < 15)
            { Diagnostic(s, command, "checkpoint", "skipped-save-interval"); return Command(owner, discId, id, command); }
            if (s.CheckpointRequests.Count >= 2) { s.BookmarkStatus = "unavailable"; Diagnostic(s, command, "checkpoint", "skipped-request-limit"); return Command(owner, discId, id, command); }
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!s.CheckpointRequests.TryAdd(command.RequestId, completion)) { Diagnostic(s, command, "checkpoint", "skipped-duplicate-request"); return Command(owner, discId, id, command); }
            Diagnostic(s, command, "checkpoint", "requested");
            Send(s, new { action = "checkpoint", requestId = command.RequestId, playbackId = command.PlaybackId, positionSeconds = position });
        }
        try
        {
            JsonElement? checkpoint = null;
            bool timedOut = false;
            try { checkpoint = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { timedOut = true; }

            lock (s.Sync)
            {
                // Validate and dispatch under the same lock as the bookmark write.
                // Native events may have advanced the revision while we waited.
                ValidateCheckpointCommand(s, command);
                if (!provider.IsAvailable(s.DiscId) || position < s.LastReportedPosition)
                {
                    Diagnostic(s, command, "checkpoint", "skipped-obsolete-result");
                    return Command(owner, discId, id, command);
                }
                bool saved = false;
                if (checkpoint is JsonElement value)
                    TryBookmark(s, () => saved = bookmarks.Save(s.UserId, s.Disc, s.Id, command.PlaybackId!.Value, value, s.DurationSeconds.HasValue));
                s.BookmarkStatus = saved ? "saved" : "unavailable";
                Diagnostic(s, command, "checkpoint", saved ? "saved" : timedOut ? "timed-out" : "unavailable", saved ? checkpoint : null);
                if (saved) s.LastReportedPosition = s.LastSavedPosition = position;
                return Command(owner, discId, id, command);
            }
        }
        finally { lock (s.Sync) s.CheckpointRequests.Remove(command.RequestId); }
    }

    private static void ValidateCheckpointCommand(Session s, DvdSessionCommand command)
    {
        ValidateCoreCommand(s, command);
        if (command.PlaybackId is null || command.PlaybackId != s.Playback)
            throw Error(409, "stale-playback", "Playback identity is no longer current.");
    }

    private void TryBookmark(Session s, Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { s.BookmarkStatus = "unavailable"; bookmarks.Warn(e); }
    }
}
