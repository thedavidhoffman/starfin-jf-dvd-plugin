using System.Text.Json;
using System.Text.Json.Nodes;

namespace Starfin.Dvd.Plugin.Playback;

public sealed partial class DvdSessionManager
{
    // Only fields that a native state event or its terminal cleanup can change.
    // Transitions replace menu and timeline values rather than mutating them.
    private readonly record struct NativeRevisionState(
        string State, string? Error, string? ErrorCode, bool Paused, bool HasMenuCheckpoint,
        string? AppliedFilter, double? FilterPosition, FilterChangeResult? FilterChange,
        string BookmarkStatus, Guid? Playback, double? Duration, TitleIdentity? Identity,
        TitleTimeline? Timeline, Guid? MenuInstance, JsonObject? Menu,
        AutomaticContinuationView? AutomaticContinuation, MenuContinuationView? MenuContinuation,
        int? StillSeconds, DateTimeOffset? StillUntil)
    {
        internal bool Equivalent(NativeRevisionState other) =>
            (this with { Menu = other.Menu }) == other && JsonNode.DeepEquals(Menu, other.Menu);
    }

    private static NativeRevisionState CaptureNativeRevisionState(Session s)
    {
        bool menu = s.State == "menu", still = s.State == "still", playback = s.Playback.HasValue;
        return new(s.State, s.Error, s.ErrorCode, s.Paused, s.HasMenuCheckpoint,
            s.AppliedFilter, s.FilterPosition, s.LastFilterChange, s.BookmarkStatus, s.Playback,
            playback ? s.DurationSeconds : null, playback ? s.TitleIdentity : null, playback ? s.TitleTimeline : null,
            s.MenuInstance, menu ? s.Menu : null, menu ? s.AutomaticContinuation : null, menu ? s.MenuContinuation : null,
            still ? s.StillSeconds : null, still ? s.StillUntil : null);
    }

    // All transitions run under Session.Sync. The caller owns command dispatch,
    // stale-event checks, acknowledgments and resource cleanup; these helpers
    // only update presentation state, without taking locks or sending events.
    private static void ClearTitleTiming(Session s)
    {
        s.DurationSeconds = null;
        s.TitleIdentity = null;
        s.TitleTimeline = Unavailable("origin-pending");
    }

    private static void ClearAppliedFilter(Session s)
    {
        s.AppliedFilter = null;
        s.FilterPosition = null;
    }

    private static void ClearMenuPresentation(Session s)
    {
        s.Menu = null;
        s.AutomaticContinuation = null;
        s.MenuContinuation = null;
    }

    private static void BeginNavigation(Session s)
    {
        s.State = "starting";
        ClearMenuPresentation(s);
        s.Playback = null;
        ClearTitleTiming(s);
        s.Paused = false;
        s.Revision++;
        s.Changed = DateTimeOffset.UtcNow;
    }

    private static void BeginFilterReplacement(Session s, long nextGeneration)
    {
        // A restored checkpoint preserves pause and menu-return state. The filter
        // acknowledgment publishes the revision after this transition completes.
        s.NativeGeneration = nextGeneration;
        s.State = "starting";
        s.Playback = null;
        ClearTitleTiming(s);
        s.Changed = DateTimeOffset.UtcNow;
        ClearAppliedFilter(s);
        s.NaturalCompletion = false;
        s.ResumeInitial = true;
    }

    private static void ClearReleasedPresentation(Session s)
    {
        s.Playback = null;
        ClearTitleTiming(s);
        ClearMenuPresentation(s);
        s.Paused = false;
    }

    private void ApplyNativeState(Session s, string state, JsonElement value)
    {
        s.State = state;
        ApplyNativePlayback(s, value);
        s.HasMenuCheckpoint = value.TryGetProperty("hasMenuCheckpoint", out var checkpoint) && checkpoint.GetBoolean();
        if (value.TryGetProperty("paused", out var paused)) s.Paused = paused.GetBoolean();
        if (s.State == "playing" && s.SelectedFilter == "none")
        {
            s.AppliedFilter = "none";
            s.FilterPosition = 0;
        }
        if (s.State is not ("starting" or "playing" or "awaitingCompletion" or "preparingPlayback")) s.Paused = false;
        if (value.TryGetProperty("error", out var error)) s.Error = error.GetString();
        if (value.TryGetProperty("errorCode", out var errorCode)) s.ErrorCode = errorCode.GetString();
        ApplyNativeMenu(s, value);
        if (s.State == "still")
        {
            s.StillSeconds = value.GetProperty("seconds").GetInt32();
            s.StillUntil = value.GetProperty("expiresUtc").ValueKind == JsonValueKind.Null
                ? null : value.GetProperty("expiresUtc").GetDateTimeOffset();
        }
    }

    private void ApplyNativePlayback(Session s, JsonElement value)
    {
        Guid? nextPlayback = value.TryGetProperty("playbackId", out var playback) ? playback.GetGuid() : null;
        SetPlaybackIdentity(s, nextPlayback);
        if (s.State == "preparingPlayback" && s.Playback is not null)
        {
            s.DurationSeconds = ReadTitleDuration(s.Disc.Manifest, value, out var authored);
            InitializeTitleTimeline(s, value, authored);
            s.CheckpointEligible = value.TryGetProperty("domain", out var domain) && domain.GetInt32() == 2;
            if (s.BookmarkPlayback != s.Playback)
            {
                s.BookmarkPlayback = s.Playback;
                s.BookmarkStarted = false;
                s.LastSavedPosition = -15;
                s.LastReportedPosition = -1;
                s.BookmarkStatus = s.CheckpointEligible ? "pending" : "unavailable";
            }
        }
    }

    private static void SetPlaybackIdentity(Session s, Guid? nextPlayback)
    {
        // Preparing, playing and completion events for the same unit retain its
        // verified origin. A new unit must establish its own timing and filter.
        if (nextPlayback != s.Playback || nextPlayback is null)
        {
            ClearTitleTiming(s);
            ClearAppliedFilter(s);
        }
        s.Playback = nextPlayback;
    }

    private static void ApplyNativeMenu(Session s, JsonElement value)
    {
        if (value.TryGetProperty("menu", out var menu)) s.Menu = SessionResponses.BuildMenu(s.Disc.Manifest, menu);
        s.MenuInstance = value.TryGetProperty("menuInstance", out var menuInstance) ? menuInstance.GetGuid() : null;
        s.AutomaticContinuation = s.State == "menu" &&
            value.TryGetProperty("automaticContinuation", out var continuation) && continuation.ValueKind == JsonValueKind.Object
            ? new(continuation.GetProperty("timerId").GetGuid(), continuation.GetProperty("expiresUtc").GetDateTimeOffset())
            : null;
        // Only publish an evaluation for this menu instance, consistent with its
        // timer. Evaluated menus can await client presentation or user input.
        s.MenuContinuation = s.State == "menu" && s.MenuInstance is Guid currentMenu &&
            value.TryGetProperty("menuContinuation", out var evaluation) && evaluation.ValueKind == JsonValueKind.Object &&
            evaluation.GetProperty("menuInstance").GetGuid() == currentMenu &&
            evaluation.GetProperty("state").GetString() is string evaluationState &&
            (evaluationState is "pending" or "awaitingPresentation" or "waitingForInput" && s.AutomaticContinuation == null ||
             evaluationState == "scheduled" && s.AutomaticContinuation != null)
            ? new(currentMenu, evaluationState, evaluation.TryGetProperty("selectionSequence", out var sequence) ? sequence.GetInt64() : 0) : null;
    }
}
