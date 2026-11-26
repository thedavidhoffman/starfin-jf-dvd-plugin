static class HlsPublicationWindowChecks
{
    private sealed class Clock : TimeProvider
    {
        public override long GetTimestamp() => 0;
        public override long TimestampFrequency => 1000;
    }

    internal static void Run()
    {
        CompletionBypassesProbeThrottle();
        ConsumersSharePublicationAndRetryReset();
    }
    private static string Playlist(int count) => "#EXTM3U\n" + string.Concat(Enumerable.Range(0, count).Select(i => $"#EXTINF:2,\nsegment-{i}.ts\n"));

    private static void CompletionBypassesProbeThrottle()
    {
        string directory = Path.Combine(Path.GetTempPath(), "dvd-publication-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var window = new HlsPublicationWindow(directory, new Clock());
            string playlist = Path.Combine(directory, "index.m3u8");
            File.WriteAllText(playlist, Playlist(3)); window.Refresh();
            File.WriteAllText(playlist, Playlist(4) + "#EXT-X-ENDLIST\n");
            window.Refresh();
            NativeChecks.Expect(window.Snapshot.Completed == 6, "Ordinary publication probes remain throttled");
            window.Refresh(force: true);
            NativeChecks.Expect(window.Snapshot.Completed == 8 && window.Snapshot.SegmentCount == 4,
                "Completion includes the final segment even when the monotonic clock has not advanced");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void ConsumersSharePublicationAndRetryReset()
    {
        Guid playback = Guid.NewGuid();
        var window = new HlsPublicationWindow("unused", new Clock());
        var measurements = new PlaybackMeasurements<string>(playback, "unused", window);
        var buffer = new DvdPlaybackBuffer(playback, "unused", _ => { }, new Clock(), window);
        measurements.Add(0, "first");
        int attempt = measurements.ResetAttempt();
        measurements.Source(attempt, "0 20 0 1/90000");
        measurements.Output(attempt, "0 0 1/90000 0");
        measurements.Encoding(attempt, "0 0 1/90000 0");
        NativeChecks.Expect(buffer.CanFeed() && measurements.Select(playback, 1) is null,
            "Pacing and bookmarks start with the same empty publication window");
        window.Observe(Playlist(3));
        NativeChecks.Expect(!buffer.CanFeed() && measurements.Select(playback, 1) == "first",
            "One publication update releases bookmarks and holds the startup producer");
        measurements.ResetAttempt();
        NativeChecks.Expect(window.Snapshot.Completed == 0 && measurements.Select(playback, 1) is null,
            "Retry cannot inherit a prior encoder's completed output");
    }
}
