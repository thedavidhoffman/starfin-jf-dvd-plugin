static class PlaybackBufferChecks
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        private long timestamp;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        internal void Advance(double seconds) => timestamp += TimeSpan.FromSeconds(seconds).Ticks;
        internal void AdjustWallClock(double seconds) => Now = Now.AddSeconds(seconds);
    }

    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "starfin-buffer-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CheckClockAdjustments(root);
            await CheckStartupGate(root);
            var clock = new Clock(); var messages = new List<string>(); Guid id = Guid.NewGuid();
            var buffer = new DvdPlaybackBuffer(id, root, messages.Add, clock);
            buffer.Started(id);
            void Playlist(int first, int count) => File.WriteAllText(Path.Combine(root, "index.m3u8"),
                "#EXTM3U\n" + string.Concat(Enumerable.Range(first, count).Select(i => $"#EXTINF:2.000,\nsegment-{i}.ts\n")));
            NativeChecks.Expect(buffer.CanFeed(), "Buffer permits initial production");
            Playlist(0, 15); clock.Advance(.2);
            NativeChecks.Expect(!buffer.CanFeed(), "Buffer holds at thirty seconds");
            File.Move(Path.Combine(root, "index.m3u8"), Path.Combine(root, "replacing.m3u8")); clock.Advance(.2);
            NativeChecks.Expect(!buffer.CanFeed(), "Temporarily missing playlist retains completed range and production hold");
            File.Move(Path.Combine(root, "replacing.m3u8"), Path.Combine(root, "index.m3u8")); clock.Advance(.2);
            buffer.Report(Guid.NewGuid(), 20); buffer.Report(id, double.NaN); buffer.Report(id, 500);
            NativeChecks.Expect(!buffer.CanFeed(), "Stale identity and impossible positions cannot release production");
            buffer.Report(id, 5);
            NativeChecks.Expect(!buffer.CanFeed(), "Hysteresis retains hold above low threshold");
            buffer.Report(id, 10);
            NativeChecks.Expect(buffer.CanFeed(), "Report resumes at twenty seconds");
            buffer.Report(id, 2);
            Playlist(10, 15); clock.Advance(.2);
            NativeChecks.Expect(!buffer.CanFeed(), "Rolling playlist counts new segments once and ignores backward reports");
            clock.Advance(31); buffer.CanFeed(); buffer.CanFeed();
            NativeChecks.Expect(messages.Count(m => m.StartsWith("reports-stale")) == 1, "Stale reports log once and do not advance target");
            buffer.Report(id, 30);
            NativeChecks.Expect(buffer.CanFeed() && messages.Any(m => m.StartsWith("reports-recovered")), "Fresh reports recover production");
            buffer.SetPaused(true); buffer.Report(id, 45);
            Playlist(20, 15); clock.Advance(.2);
            NativeChecks.Expect(!buffer.CanFeed(), "Pause freezes target but permits bounded fill");
            buffer.SetPaused(false); buffer.Report(id, 50);
            NativeChecks.Expect(buffer.CanFeed(), "Resume accepts current position");
            Playlist(30, 15); clock.Advance(.2); NativeChecks.Expect(!buffer.CanFeed(), "Buffer holds again");
            using var cancel = new CancellationTokenSource();
            var waiting = buffer.WaitAsync(() => { }, cancel.Token); cancel.Cancel();
            try { await waiting; throw new Exception("Buffer ignored cancellation"); }
            catch (OperationCanceledException) { NativeChecks.Count++; }
            Guid replacement = Guid.NewGuid();
            string fresh = Path.Combine(root, "new"); Directory.CreateDirectory(fresh);
            var reset = new DvdPlaybackBuffer(replacement, fresh, messages.Add, clock);
            reset.Report(id, 80);
            NativeChecks.Expect(reset.CanFeed(), "Replacement starts a fresh timeline");
            File.WriteAllText(Path.Combine(fresh, "index.m3u8"), "#EXTM3U\n#EXTINF:2,\nsegment-5.ts\n"); clock.Advance(.2);
            try { reset.CanFeed(); throw new Exception("Missing timeline accepted"); }
            catch (IOException) { NativeChecks.Count++; }
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task CheckStartupGate(string root)
    {
        string directory = Path.Combine(root, "startup"); Directory.CreateDirectory(directory);
        var clock = new Clock(); var messages = new List<string>(); Guid id = Guid.NewGuid();
        var buffer = new DvdPlaybackBuffer(id, directory, messages.Add, clock);
        void Playlist(int count)
        {
            File.WriteAllText(Path.Combine(directory, "index.m3u8"), "#EXTM3U\n" +
                string.Concat(Enumerable.Range(0, count).Select(i => $"#EXTINF:2,\nsegment-{i}.ts\n")));
            clock.Advance(.1);
        }
        Playlist(2); NativeChecks.Expect(buffer.CanFeed(), "Startup permits production until three complete segments");
        Playlist(3); NativeChecks.Expect(!buffer.CanFeed(), "Startup holds at three segments, before normal high watermark");
        buffer.Report(id, 1); buffer.Started(Guid.NewGuid()); clock.Advance(60);
        NativeChecks.Expect(!buffer.CanFeed(), "Progress, stale acknowledgment and elapsed time cannot release startup");
        Playlist(5); NativeChecks.Expect(!buffer.CanFeed(), "Queued encoder overshoot retains startup hold");
        using (var cancel = new CancellationTokenSource())
        {
            int callbacks = 0;
            var waiting = buffer.WaitAsync(() => callbacks++, cancel.Token);
            cancel.Cancel();
            try { await waiting; throw new Exception("Startup ignored cancellation"); }
            catch (OperationCanceledException) { NativeChecks.Count++; }
            NativeChecks.Expect(callbacks > 0, "Startup hold still observes pipeline health");
        }
        buffer.SetPaused(true); buffer.Started(id); buffer.Started(id);
        NativeChecks.Expect(buffer.CanFeed(), "Paused startup acknowledgment permits bounded buffer fill");
        NativeChecks.Expect(messages.Count(x => x.StartsWith("startup-released")) == 1, "Startup release is idempotent");
        Playlist(16); NativeChecks.Expect(!buffer.CanFeed(), "Released startup uses normal thirty-second buffer bound");
        buffer.Report(id, 20); NativeChecks.Expect(!buffer.CanFeed(), "Paused player cannot advance buffer target");
        buffer.SetPaused(false); buffer.Report(id, 20);
        NativeChecks.Expect(buffer.CanFeed(), "Normal progress resumes production after startup");
        var replacement = new DvdPlaybackBuffer(Guid.NewGuid(), directory, _ => { }, clock);
        replacement.Started(id);
        NativeChecks.Expect(!replacement.CanFeed(), "New unit requires its own startup acknowledgment");
    }

    private static void CheckClockAdjustments(string root)
    {
        foreach (int correction in new[] { -3600, 3600 })
        {
            string directory = Path.Combine(root, "clock-" + correction); Directory.CreateDirectory(directory);
            var clock = new Clock(); var messages = new List<string>(); Guid id = Guid.NewGuid();
            var buffer = new DvdPlaybackBuffer(id, directory, messages.Add, clock);
            buffer.Started(id);
            NativeChecks.Expect(buffer.CanFeed(), "Initial sampling works at monotonic timestamp zero");
            File.WriteAllText(Path.Combine(directory, "index.m3u8"), "#EXTM3U\n" +
                string.Concat(Enumerable.Range(0, 15).Select(i => $"#EXTINF:2,\nsegment-{i}.ts\n")));
            clock.AdjustWallClock(correction);
            NativeChecks.Expect(buffer.CanFeed(), "Wall-clock adjustment alone does not advance sampling");
            NativeChecks.Expect(!messages.Any(m => m.StartsWith("summary") || m.StartsWith("reports-stale")),
                "Clock adjustment does not trigger early summaries or stale reports");
            clock.Advance(.099);
            NativeChecks.Expect(buffer.CanFeed(), "Sampling waits for one hundred elapsed milliseconds");
            clock.Advance(.001);
            NativeChecks.Expect(!buffer.CanFeed(), "Thirty-second buffer holds after clock correction at the normal sampling deadline");
            clock.Advance(14.9); buffer.CanFeed();
            NativeChecks.Expect(messages.Count(m => m.StartsWith("summary")) == 1, "Summary follows fifteen elapsed seconds");
            clock.AdjustWallClock(-correction * 2); buffer.CanFeed();
            NativeChecks.Expect(messages.Count(m => m.StartsWith("summary")) == 1 && !messages.Any(m => m.StartsWith("reports-stale")),
                "Opposite clock adjustment leaves summary and freshness schedules unchanged");
            clock.Advance(14.999); buffer.CanFeed();
            NativeChecks.Expect(!messages.Any(m => m.StartsWith("reports-stale")), "Reports remain fresh until thirty elapsed seconds");
            clock.Advance(.001); buffer.CanFeed();
            NativeChecks.Expect(messages.Count(m => m.StartsWith("reports-stale")) == 1 && messages.Count(m => m.StartsWith("summary")) == 2,
                "Stale detection and second summary occur at thirty elapsed seconds");
            buffer.Report(id, 10);
            NativeChecks.Expect(buffer.CanFeed() && messages.Count(m => m.StartsWith("reports-recovered")) == 1,
                "A fresh position report releases the hold and recovers freshness");
            clock.AdjustWallClock(correction); clock.Advance(29.999); buffer.CanFeed();
            NativeChecks.Expect(messages.Count(m => m.StartsWith("reports-stale")) == 1, "Report refresh resets the monotonic freshness interval");
            clock.Advance(.001); buffer.CanFeed();
            NativeChecks.Expect(messages.Count(m => m.StartsWith("reports-stale")) == 2, "Refreshed reports become stale after thirty elapsed seconds");
        }
    }
}
