using System.Text.Json;

static class SessionTransitionChecks
{
    public static void Run()
    {
        NavigationClearsPresentation();
        ReplacementPreservesPausedCheckpoint();
        PlaybackIdentityControlsTimingLifetime();
        ReleaseClearsPresentation();
        Console.WriteLine("PASS 4 session transition unit scenarios");
    }

    private static void NavigationClearsPresentation()
    {
        using var f = new SessionPresentationFixture();
        f.SeedPlayback();
        long revision = (long)f.Get("Revision")!;
        f.Transition("BeginNavigation");
        Require((string)f.Get("State")! == "starting" && (long)f.Get("Revision")! == revision + 1, "Navigation publishes starting revision");
        Require(f.Get("Playback") is null && !(bool)f.Get("Paused")!, "Navigation clears playback and pause");
        AssertTimingCleared(f, "Navigation");
        AssertMenuCleared(f, "Navigation");
    }

    private static void ReplacementPreservesPausedCheckpoint()
    {
        using var f = new SessionPresentationFixture();
        f.SeedPlayback();
        f.Set("NaturalCompletion", true);
        var menu = f.Get("Menu");
        var menuInstance = f.Get("MenuInstance");
        long revision = (long)f.Get("Revision")!;
        f.Transition("BeginFilterReplacement", 7L);
        Require((string)f.Get("State")! == "starting" && f.Get("Playback") is null, "Replacement starts a fresh stream");
        Require((long)f.Get("NativeGeneration")! == 7 && (long)f.Get("Revision")! == revision, "Replacement advances generation; acknowledgment owns revision");
        Require((bool)f.Get("Paused")! && (bool)f.Get("HasMenuCheckpoint")! && Equals(menuInstance, f.Get("MenuInstance")) && ReferenceEquals(menu, f.Get("Menu")), "Replacement preserves pause and menu-return state");
        Require(f.Get("AppliedFilter") is null && f.Get("FilterPosition") is null && (string)f.Get("SelectedFilter")! == "mono", "Replacement awaits fresh rendering without losing selection");
        Require(!(bool)f.Get("NaturalCompletion")! && (bool)f.Get("ResumeInitial")!, "Replacement is restored playback, not natural completion");
        AssertTimingCleared(f, "Replacement");
    }

    private static void PlaybackIdentityControlsTimingLifetime()
    {
        foreach (bool samePlayback in new[] { true, false })
        {
            using var f = new SessionPresentationFixture();
            f.SeedPlayback();
            var timeline = f.Get("TitleTimeline");
            var identity = f.Get("TitleIdentity");
            var playback = samePlayback ? (Guid)f.Get("Playback")! : Guid.NewGuid();
            f.Transition("SetPlaybackIdentity", playback);
            Require(Equals(f.Get("Playback"), playback), "Playback identity is published");
            if (samePlayback)
            {
                Require(ReferenceEquals(timeline, f.Get("TitleTimeline")) && ReferenceEquals(identity, f.Get("TitleIdentity")) && Equals(f.Get("DurationSeconds"), 120d), "Same unit retains verified timing");
                Require(Equals(f.Get("AppliedFilter"), "mono") && Equals(f.Get("FilterPosition"), 0d), "Same unit retains applied filter");
            }
            else
            {
                AssertTimingCleared(f, "New playback");
                Require(f.Get("AppliedFilter") is null && f.Get("FilterPosition") is null, "New unit cannot inherit old applied filter");
            }
        }
    }

    private static void ReleaseClearsPresentation()
    {
        using var f = new SessionPresentationFixture();
        f.SeedPlayback();
        f.Set("State", "stopped");
        f.Transition("ClearReleasedPresentation");
        Require(f.Get("Playback") is null && !(bool)f.Get("Paused")!, "Release clears playback and pause");
        Require(Equals(f.Get("State"), "stopped"), "Release retains terminal outcome");
        AssertTimingCleared(f, "Release");
        AssertMenuCleared(f, "Release");
    }

    private static void AssertTimingCleared(SessionPresentationFixture f, string scenario)
    {
        var timing = JsonSerializer.SerializeToElement(f.Get("TitleTimeline"));
        Require(f.Get("DurationSeconds") is null && f.Get("TitleIdentity") is null && timing.GetProperty("status").GetString() == "unavailable" && timing.GetProperty("mapping").ValueKind == JsonValueKind.Null, scenario + " clears title timing");
    }

    private static void AssertMenuCleared(SessionPresentationFixture f, string scenario) =>
        Require(f.Get("Menu") is null && f.Get("MenuContinuation") is null && f.Get("AutomaticContinuation") is null, scenario + " clears menu and continuation");

    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
