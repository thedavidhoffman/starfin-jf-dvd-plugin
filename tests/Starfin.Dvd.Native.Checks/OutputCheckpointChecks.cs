using System.Text.Json;
using System.Diagnostics;

static class OutputCheckpointChecks
{
    internal static async Task Transport(string ffmpeg, string source, string root)
    {
        foreach (string filter in new[] { "none", "mono", "newpixie-mini", "gameboy" })
        {
            string directory = Path.Combine(root, filter); Directory.CreateDirectory(directory);
            Guid id = Guid.NewGuid(); var map = new PlaybackMeasurements<string>(id, directory); map.Add(0, "start");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var output = new DvdTranscoder(ffmpeg, directory, 0, 0, timeout.Token,
                encoding: new Starfin.Dvd.DvdEncodingPlan("invalid_hardware_encoder", [], "", "Exercise measured-map retry"),
                filterId: filter, bufferedPlayback: true, beginTelemetry: map.BeginAttempt, completeTelemetry: map.CompleteAttempt);
            using var input = File.OpenRead(source); byte[] bytes = new byte[32768]; int count;
            while ((count = await input.ReadAsync(bytes, timeout.Token)) > 0)
                await output.WriteAsync(bytes.AsMemory(0, count), timeout.Token);
            await output.CompleteAsync(timeout.Token);
            NativeChecks.Expect(output.UsedSoftwareFallback, filter + " retries failed encoder with measured mapping");
            NativeChecks.Expect(map.Select(id, 1) == "start", filter + " retains correct mapping after exact-input replay; reason=" + map.Reason);
        }
        Console.WriteLine("PASS measured transport, telemetry EOF, and software retry for unfiltered and filtered playback");
    }
    internal static void Run()
    {
        InterleavedTelemetryAndRetry();
        MissingOrCorruptTelemetry();
        PublishedWindow();
        QuickSyncTimestampAssociation();
        TimestampFailures();
        QuickSyncCaptureChecks.Run();
    }
    private static string Playlist(int first, int count) => "#EXTM3U\n" + string.Concat(Enumerable.Range(first, count).Select(i => $"#EXTINF:2,\nsegment-{i}.ts\n"));
    private static void InterleavedTelemetryAndRetry()
    {
        var id = Guid.NewGuid(); var map = new PlaybackMeasurements<string>(id, "unused");
        map.Add(0, "first"); map.Add(2048, "after-reset");
        int first = map.ResetAttempt();
        map.Output(first, "0 0 1/90000 126000");
        map.Source(first, "0 20 0 1/90000"); map.Source(first, "1 2060 0 1/90000");
        map.Encoding(first, "0 0 1/90000 126000"); map.Encoding(first, "1 1 1/90000 306000");
        map.Output(first, "1 1 1/90000 306000");
        map.ObservePlaylist(Playlist(0, 3));
        NativeChecks.Expect(map.Select(id, 3) == "after-reset", "Join uses observed output origin and source offsets, independent of NAV reset");
        int retry = map.ResetAttempt();
        map.Source(first, "2 5000 0 1/90000"); map.Output(first, "2 2 1/1 999");
        map.Encoding(first, "2 2 1/1 999");
        NativeChecks.Expect(map.Select(id, 3) is null, "Retry discards previous published timeline and associations");
        map.Source(retry, "0 20 0 1/90000"); map.Output(retry, "0 0 1/1 0");
        map.Encoding(retry, "0 0 1/1 0");
        map.ObservePlaylist(Playlist(0, 3)); map.CompleteAttempt();
        NativeChecks.Expect(map.Select(id, 1) == "first", "Exact-input retry retains checkpoints and ignores old telemetry callbacks");
        NativeChecks.Expect(map.Select(Guid.NewGuid(), 1) is null, "Different playback cannot use current measured map");
    }
    private static void MissingOrCorruptTelemetry()
    {
        var id = Guid.NewGuid(); var map = new PlaybackMeasurements<string>(id, "unused");
        map.Add(0, "unknown"); int attempt = map.ResetAttempt();
        map.Source(attempt, "0 -1 0 1/90000"); map.Output(attempt, "0 0 1/1 0");
        map.Encoding(attempt, "0 0 1/1 0");
        map.ObservePlaylist(Playlist(0, 3));
        NativeChecks.Expect(map.Select(id, 1) is null, "Missing packet identity never inherits a neighbor");
        map.Source(attempt, "2 10 0 1/90000");
        NativeChecks.Expect(map.Reason == "invalid-source-sequence", "Skipped source frame rejects generation");
        attempt = map.ResetAttempt(); map.Source(attempt, "0 10 0 1/90000"); map.Output(attempt, "0 1 1/1 0");
        NativeChecks.Expect(map.Reason == "invalid-output-sequence", "Encoder duplicate/drop cannot silently shift source association");
        var diagnostic = map.Diagnostics();
        NativeChecks.Expect(diagnostic.Failure == "invalid-output-sequence" && diagnostic.RejectedRecord == "0 1 1/1 0" &&
            diagnostic.SourceFrames == 1 && diagnostic.OutputFrames == 0 && diagnostic.JoinedFrames == 0,
            "Rejected encoder telemetry retains the offending record and accepted frame counts for diagnosis");
        attempt = map.ResetAttempt(); map.Source(attempt, "0 10 0 1/90000"); map.CompleteAttempt();
        NativeChecks.Expect(map.Reason == "incomplete-frame-association", "Incomplete pipeline cannot retain usable bookmarks after EOF");
        diagnostic = map.Diagnostics();
        NativeChecks.Expect(diagnostic.Attempt == attempt && diagnostic.RejectedRecord is null && diagnostic.Failure == "incomplete-frame-association",
            "Retry diagnostics clear the previous rejected record and identify the new attempt failure");
    }
    private static void PublishedWindow()
    {
        var id = Guid.NewGuid(); var map = new PlaybackMeasurements<string>(id, "unused");
        map.Add(0, "first"); map.Add(2048, "next"); int attempt = map.ResetAttempt();
        map.Source(attempt, "0 20 0 1/90000"); map.Output(attempt, "0 0 1/1 0");
        map.Encoding(attempt, "0 0 1/1 0");
        map.Source(attempt, "1 2060 0 1/90000"); map.Output(attempt, "1 1 1/1 2");
        map.Encoding(attempt, "1 1 1/1 2");
        NativeChecks.Expect(map.Select(id, 1) is null, "Mux telemetry alone cannot publish checkpoint");
        map.ObservePlaylist(Playlist(0, 3));
        NativeChecks.Expect(map.Select(id, 1) == "first", "Completed HLS unlocks measured checkpoint");
        map.ObservePlaylist(Playlist(1, 3));
        NativeChecks.Expect(map.Select(id, 1) is null && map.Select(id, 3) == "next", "Evicted HLS time rejected while retained range remains selectable");
        map.ObservePlaylist(Playlist(5, 3));
        NativeChecks.Expect(map.Reason == "published-segment-gap", "Unobserved playlist gap fails closed");
    }

    private static void QuickSyncTimestampAssociation()
    {
        var id = Guid.NewGuid(); var map = new PlaybackMeasurements<string>(id, "unused");
        map.Add(0, "origin"); int attempt = map.ResetAttempt();
        map.AddNavigation(0, 90000, 180000, 10);
        // Actual QSV sentinel from the Synology log. Independent TCP readers
        // can deliver mux output before either of the input telemetry channels.
        map.Output(attempt, "0 18446744073709551615 1/90000 0");
        map.Output(attempt, "1 18446744073709551615 1/90000 3003");
        map.Encoding(attempt, "0 0 1001/30000 0");
        map.Encoding(attempt, "1 1 1001/30000 1");
        map.ObservePlaylist(Playlist(0, 3));
        NativeChecks.Expect(map.Select(id, 1) is null, "QSV packets cannot publish before source identity arrives");
        map.Source(attempt, "0 20 90000 1/90000");
        map.Source(attempt, "1 20 93003 1/90000");
        map.CompleteAttempt();
        NativeChecks.Expect(map.Select(id, 1) == "origin" && map.Diagnostics().JoinedFrames == 2,
            "QSV unknown mux identity joins through verified pre-encode timestamps");
        NativeChecks.Expect(map.Timeline() is [{ titleStartSeconds: 10 }], "QSV publishes measured authored title ranges");
        attempt = map.ResetAttempt();
        map.Source(attempt, "0 20 90000 1/90000"); map.Output(attempt, "0 18446744073709551615 1/90000 0");
        map.CompleteAttempt();
        NativeChecks.Expect(map.Reason == "incomplete-frame-association", "Missing pre-encode channel rejects completion instead of guessing");
    }

    private static void TimestampFailures()
    {
        var map = new PlaybackMeasurements<string>(Guid.NewGuid(), "unused");
        int attempt = map.ResetAttempt();
        map.Source(attempt, "0 20 0 1/90000"); map.Encoding(attempt, "0 0 1/25 0");
        map.Output(attempt, "0 18446744073709551615 1/90000 1");
        NativeChecks.Expect(map.Reason == "encoder-timestamp-mismatch", "Even one unmatched output tick rejects QSV association");
        attempt = map.ResetAttempt();
        map.Encoding(attempt, "0 0 1/25 0"); map.Encoding(attempt, "1 1 1/25 0");
        NativeChecks.Expect(map.Reason == "invalid-encoding-sequence", "Duplicate pre-encode timestamp is ambiguous");
        attempt = map.ResetAttempt();
        map.Encoding(attempt, "0 18446744073709551615 1/25 0");
        NativeChecks.Expect(map.Reason == "invalid-encoding-sequence", "Pre-encode source identity remains mandatory");
        attempt = map.ResetAttempt();
        for (int i = 0; i <= 4096; i++) map.Encoding(attempt, $"{i} {i} 1/25 {i}");
        NativeChecks.Expect(map.Reason == "telemetry-backlog", "Pre-encode queue remains bounded when other channels stall");
        NativeChecks.Expect(new FrameTimestamp(1, 1, 2).Matches(new(1, 1, 1)) &&
            new FrameTimestamp(-1, 1, 2).Matches(new(-1, 1, 1)), "FFmpeg half-tick rounding is away from zero");
        NativeChecks.Expect(new FrameTimestamp(long.MaxValue, int.MaxValue, int.MaxValue).Matches(new(long.MaxValue, 1, 1)),
            "Timestamp rescaling does not overflow int64 intermediates");
    }
}

sealed partial class DvdEngine
{
    [System.Runtime.InteropServices.DllImport("libdvdnav-4.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern int dvdnav_title_play(nint handle, int title);
    internal async Task CheckOutputMappingNative(int title)
    {
        Check(dvdnav_title_play(handle, title)); opening = false;
        async Task Send(string action, double seconds = 0, string? filter = null, bool started = false) =>
            await Command(JsonSerializer.SerializeToElement(new { action, generation, requestId = Guid.NewGuid(), playbackId = playback,
                positionSeconds = seconds, filterId = filter, started }));
        async Task Wait(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (state == "failed" || watch.Elapsed.TotalSeconds > 90) throw new IOException("Measured playback check failed: " + lastEvent);
                await Task.Delay(50);
            }
        }
        await Send("start");
        await Wait(() => state is "playing" or "awaitingCompletion");
        await Send("bufferPosition", started: true);
        // Drive publication beyond both troublesome Time Warrior cell boundaries.
        foreach (double position in new[] { 5d, 20d, 29d, 40d })
        {
            await Wait(() => SelectBookmark(playback, position) is not null);
            var bundle = SelectBookmark(playback, position)!;
            NativeChecks.Expect(bundle.PgcPositionSeconds <= position && position - bundle.PgcPositionSeconds <= 2.5,
                $"Measured bookmark at {position}s stays near authored content across resets");
            await Wait(() => outputCheckpoints!.Timeline().Any(r => r.outputStartSeconds <= position && r.outputEndSeconds >= position));
            var ranges = outputCheckpoints!.Timeline();
            var range = ranges.LastOrDefault(r => r.outputStartSeconds <= position && r.outputEndSeconds >= position);
            NativeChecks.Expect(range is not null, $"Measured title coverage includes viewer at {position}s");
            double authored = range!.titleStartSeconds + (position - range.outputStartSeconds) *
                (range.titleEndSeconds - range.titleStartSeconds) / (range.outputEndSeconds - range.outputStartSeconds);
            NativeChecks.Expect(Math.Abs(authored - position) < .15, $"Measured authored title position {authored:F3} stays aligned at {position}s");
            await Send("bufferPosition", position);
        }
        foreach (string filter in new[] { "mono", "newpixie-mini", "gameboy", "none" })
        {
            double position = filter == "mono" ? 40 : 5;
            await Wait(() => SelectBookmark(playback, position) is not null);
            double restoredOrigin = SelectBookmark(playback, position)!.PgcPositionSeconds;
            Guid old = playback;
            await Send("pause", position);
            await Send("setFilter", position, filter);
            await Wait(() => playback != old && state is "playing" or "awaitingCompletion");
            NativeChecks.Expect(paused && selectedFilter == filter, "Measured filter replacement preserves pause");
            await Send("resume"); await Send("bufferPosition", started: true);
            await Wait(() => outputCheckpoints!.Timeline().Any(r => r.outputStartSeconds <= 2 && r.outputEndSeconds >= 2));
            var range = outputCheckpoints!.Timeline().Last(r => r.outputStartSeconds <= 2 && r.outputEndSeconds >= 2);
            double authored = range.titleStartSeconds + (2 - range.outputStartSeconds) *
                (range.titleEndSeconds - range.titleStartSeconds) / (range.outputEndSeconds - range.outputStartSeconds);
            var firstRange = outputCheckpoints.Timeline()[0];
            double initialHold = firstRange.titleStartSeconds == firstRange.titleEndSeconds
                ? firstRange.outputEndSeconds - firstRange.outputStartSeconds : 0;
            NativeChecks.Expect(firstRange.titleStartSeconds >= restoredOrigin && firstRange.titleStartSeconds - restoredOrigin < .15,
                $"{filter} replacement starts at the restored NAV's actual video frame");
            // CFR normalization can pad the first frame while audio establishes
            // the stream origin. Measured progress must retain that hold.
            NativeChecks.Expect(Math.Abs(authored - (firstRange.titleStartSeconds + 2 - initialHold)) < .08,
                $"{filter} replacement preserves measured initial hold and authored cadence: {authored:F3}");
        }
        await Wait(() => SelectBookmark(playback, 2) is not null);
        var saved = SelectBookmark(playback, 2)!;
        await Send("stop");
        await CheckMeasuredResume(saved);
        Console.WriteLine("PASS measured checkpoint playback, boundary selection, paused filter on/off replacement and fresh-session resume");
    }

    private async Task CheckMeasuredResume(ResumeBundle saved)
    {
        using var resumed = new DvdEngine(JsonSerializer.SerializeToElement(new
        {
            iso, ffmpeg, output = Path.Combine(root, "resumed"), checkpointEnabled = true,
            resume = saved, encoding = encodingPreferences
        }));
        await resumed.Command(JsonSerializer.SerializeToElement(new { action = "start" }));
        var watch = Stopwatch.StartNew();
        while (resumed.SelectBookmark(resumed.playback, 2) is not { } bookmark)
        {
            if (resumed.state == "failed" || watch.Elapsed.TotalSeconds > 90)
                throw new IOException("Fresh-session measured resume failed: " + resumed.lastEvent);
            await Task.Delay(50);
        }
        var restored = resumed.SelectBookmark(resumed.playback, 2)!;
        NativeChecks.Expect(restored.TitleNumber == saved.TitleNumber && restored.PgcPositionSeconds >= saved.PgcPositionSeconds &&
            restored.PgcPositionSeconds - saved.PgcPositionSeconds <= 2.5, "New helper restores saved measured-map bookmark to the same title/content range");
        await resumed.Command(JsonSerializer.SerializeToElement(new { action = "stop" }));
    }
}
