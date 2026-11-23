static class TitleTimelineChecks
{
    internal static async Task Encode(string ffmpeg, string root)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "fixture.vob");
        await EncodingChecks.RunFfmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", "testsrc2=size=720x480:rate=30000/1001", "-f", "lavfi", "-i", "sine=sample_rate=48000", "-t", "8", "-c:v", "mpeg2video", "-c:a", "ac3", "-f", "vob", source]);
        byte[] media = File.ReadAllBytes(source);
        uint pts = EncodingChecks.VideoTimestamp(media);
        var hardware = await Starfin.Dvd.DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        var plans = new List<Starfin.Dvd.DvdEncodingPlan> { Starfin.Dvd.DvdEncodingPlan.Software("Timeline fixture"), new("invalid_hardware_encoder", [], "", "Injected failure") };
        if (hardware.Hardware) plans.Add(hardware);
        foreach (string filter in new[] { "none", "grain" })
        foreach (var plan in plans)
        {
            string directory = Path.Combine(root, filter + "-" + plan.Encoder); Directory.CreateDirectory(directory);
            var timeline = new DvdTitleTimeline(100, pts, filter != "none");
            timeline.ObserveNav(pts, 100); timeline.ObserveNav(pts + 45000, 100.5);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using (var output = new DvdTranscoder(ffmpeg, directory, 0, 0, timeout.Token, encoding: plan,
                filterId: filter, outputWidth: 960, bufferedPlayback: filter != "none", titleTimeline: timeline))
            {
                for (int offset = 0; offset < media.Length; offset += 32768)
                    await output.WriteAsync(media.AsMemory(offset, Math.Min(32768, media.Length - offset)), timeout.Token);
                await output.CompleteAsync(timeout.Token);
                if (plan.Encoder == "invalid_hardware_encoder") NativeChecks.Expect(output.UsedSoftwareFallback, "Timeline integration exercises startup replay");
            }
            var result = timeline.Snapshot();
            Console.WriteLine($"TIMELINE {filter} {plan.Encoder}: {result}");
            NativeChecks.Expect(result.Offset is double value && Math.Abs(value - 100) <= .034,
                "Actual FFmpeg timestamps establish expected fixture origin: " + filter + " " + plan.Encoder);
            await EncodingChecks.RunFfmpeg(ffmpeg, ["-i", Path.Combine(directory, "index.m3u8"), "-f", "null", "-"]);
        }
    }

    internal static void Run()
    {
        MeasuredOriginsAccountForFrameAndAudioTiming();
        NavDiscontinuitiesRevokeFrozenMapping();
        EncoderReplacementIgnoresObsoleteDiagnostics();
        VideoPacketsMustAgreeWithAuthoredNavInterval();
        RejectionsReportFirstActionableFailureOnce();
    }

    private static void MeasuredOriginsAccountForFrameAndAudioTiming()
    {
        NativeChecks.Expect(Ready(false).Snapshot() == (120d, null), "Linear unfiltered title origin");
        NativeChecks.Expect(Ready(true).Snapshot() == (120d, null), "Linear filtered title origin");
        NativeChecks.Expect(Ready(false, 0).Snapshot() == (0d, null), "Beginning of title");
        NativeChecks.Expect(Ready(false, 1028.4).Snapshot() == (1028.4, null), "Restored origin need not equal requested resume position");
        NativeChecks.Expect(Math.Abs(Ready(false, frame: .02, start: 9.98).Snapshot().Offset!.Value - 120) < .000001,
            "Unfiltered first presentation corrects measured audio lead");
        NativeChecks.Expect(Math.Abs(Ready(true, frame: .02, start: 9.98).Snapshot().Offset!.Value - 119.98) < .000001,
            "Filtered frame grid uses measured input origin");
        NativeChecks.Expect(Ready(true, frame: .4, start: 9.6).Snapshot().Reason == "origin-unverified", "Large initial padding is not linear");
        NativeChecks.Expect(Math.Abs(Ready(false, .433333, .2445, 9.822233).Snapshot().Offset!.Value - .500066) < .000001,
            "Restored open GOP uses actual first decoded frame after discarded frames");
        NativeChecks.Expect(Ready(false, 0, 0, 9.9999997).Snapshot().Offset == 0,
            "Printed start precision cannot reject exact title beginning");
    }

    private static void NavDiscontinuitiesRevokeFrozenMapping()
    {
        var timeline = Ready(false);
        timeline.ObserveNav(990000, 121);
        NativeChecks.Expect(timeline.Snapshot().Offset == 120, "Read-ahead never changes the frozen offset");
        timeline.ObserveNav(1035000, 180);
        NativeChecks.Expect(timeline.Snapshot().Reason == "timestamp-discontinuity", "Authored time jump revokes mapping");
        timeline = Ready(false); timeline.ObserveNav(800000, 121);
        NativeChecks.Expect(timeline.Snapshot().Reason == "timestamp-discontinuity", "Source time reversal revokes mapping");
    }

    private static void EncoderReplacementIgnoresObsoleteDiagnostics()
    {
        var timeline = Ready(false); timeline.ResetEncoder();
        NativeChecks.Expect(timeline.Snapshot().Reason == "origin-pending", "Software retry must establish its own encoder origin");
        var oldEncoder = timeline.BeginEncoder();
        var newEncoder = timeline.BeginEncoder();
        newEncoder("Duration: N/A, start: 10.000000, bitrate: N/A");
        newEncoder("[showinfo@dvdTimeline] n: 0 pts: 0 pts_time:0");
        oldEncoder("Duration: N/A, start: 999.000000, bitrate: N/A");
        oldEncoder("Non-monotonous DTS");
        NativeChecks.Expect(timeline.Snapshot().Offset == 120, "Late startup diagnostics cannot change replacement encoder origin");
        timeline = Ready(false); timeline.ObserveDiagnostic("Non-monotonous DTS in output stream");
        NativeChecks.Expect(timeline.Snapshot().Reason == "timestamp-discontinuity", "Timestamp repair cannot retain a linear mapping");
        NativeChecks.Expect(new DvdTitleTimeline(0, 0, false).Snapshot().Reason == "origin-pending", "No guessed origin before measurements");
    }

    private static void VideoPacketsMustAgreeWithAuthoredNavInterval()
    {
        var timeline = Ready(false); timeline.ObserveNav(990000, 121, 1035000); timeline.ObservePacket(Packet(1000000));
        NativeChecks.Expect(timeline.Snapshot().Offset == 120, "Video packets inside authored NAV interval retain mapping");
        timeline.ObservePacket(Packet(1800000));
        NativeChecks.Expect(timeline.Snapshot().Reason == "timestamp-discontinuity", "Video timestamp jumps revoke mapping even with continuous NAVs");
        timeline = Ready(false); timeline.ObserveNav(990000, 121, 1035000); timeline.ObservePacket(new byte[3]);
        NativeChecks.Expect(timeline.Snapshot().Reason == "timestamp-discontinuity", "Malformed input cannot retain verified timeline");
    }

    private static void RejectionsReportFirstActionableFailureOnce()
    {
        var rejections = new List<string>();
        var intro = new DvdTitleTimeline(0, 31263, false, rejections.Add);
        for (int i = 0; i <= 47; i++) intro.ObserveNav(31263 + (uint)i * 45045, i * .5);
        intro.ObserveNav(36915, 24); // Creature title 5: source reset inside same authored PGC.
        intro.ObserveNav(81960, 24.5); intro.ObserveDiagnostic("timestamp discontinuity");
        NativeChecks.Expect(intro.Snapshot().Reason == "timestamp-discontinuity" && rejections.Count == 1 && rejections[0].Contains("detail=nav-clock") && rejections[0].Contains("nav=36915"),
            "Real introductory timestamp reset stays unavailable and records the first precise failure once");
        var missing = new DvdTitleTimeline(0, 0, false, rejections.Add);
        missing.Complete(); missing.Complete();
        NativeChecks.Expect(rejections.Count == 2 && rejections[1].Contains("end-before-origin-established"), "Incomplete origin records one actionable rejection");
    }
    private static DvdTitleTimeline Ready(bool filtered, double origin = 120, double frame = 0, double start = 10)
    {
        var timeline = new DvdTitleTimeline(origin, 900000, filtered);
        timeline.ObserveNav(900000, origin);
        timeline.ObserveNav(945000, origin + .5);
        timeline.ObserveDiagnostic(FormattableString.Invariant($"Duration: N/A, start: {start:0.000000}, bitrate: N/A"));
        timeline.ObserveDiagnostic(FormattableString.Invariant($"[showinfo@dvdTimeline] n: 0 pts: 0 pts_time:{frame:0.000000}"));
        return timeline;
    }
    private static byte[] Packet(uint pts)
    {
        byte[] bytes = new byte[28]; bytes[2] = 1; bytes[3] = 0xba; bytes[4] = 0x44;
        bytes[16] = 1; bytes[17] = 0xe0; bytes[19] = 8; bytes[20] = 0x80; bytes[21] = 0x80; bytes[22] = 5;
        bytes[23] = (byte)(0x21 | ((pts >> 29) & 14)); bytes[24] = (byte)(pts >> 22);
        bytes[25] = (byte)(((pts >> 14) & 254) | 1); bytes[26] = (byte)(pts >> 7); bytes[27] = (byte)((pts << 1) | 1);
        return bytes;
    }

}

sealed partial class DvdEngine
{
    [System.Runtime.InteropServices.DllImport("libdvdnav-4.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl, EntryPoint = "dvdnav_title_play")]
    private static extern int ProbeTitle(nint reader, int title);
    internal async Task CheckDiscTimeline(int title)
    {
        while (Read().Event != 7) { }
        Check(ProbeTitle(handle, title));
        Point first;
        do { first = Read(); } while (first.Event != 7);
        NativeChecks.Expect(first.Domain == 2 && first.Title == title, "Probe enters requested authored title");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        for (int unit = 0; unit < 8; unit++)
        {
            Guid previousPlayback = playback;
            await Stream(first, timeout.Token);
            NativeChecks.Expect(playback != previousPlayback, "Each continued unit has a fresh playback ID");
            NativeChecks.Expect(pending is not null && EndsPlaybackUnit(first, pending), "Destination boundary remains pending outside encoded unit");
            Console.WriteLine($"DISC TIMELINE PROBE PASS title={title} unit={unit} boundaryEvent={pending!.Event} boundaryDomain={pending.Domain}");
            if (pending.Event != 7 || pending.Domain != 2 || pending.Title != title) return;
            first = pending; pending = null;
        }
        throw new Exception("Probe exceeded bounded playback-unit count");
    }

    internal async Task CheckTitleOrigin()
    {
        Point first;
        do { first = Read(); } while (first.Event != 7);
        NativeChecks.Expect(first.Domain == 2, "Origin fixture restores title domain");
        pending = first;
        var original = Console.Out;
        var writer = new TimelineWriter(original);
        Console.SetOut(writer);
        try
        {
            await Command(System.Text.Json.JsonSerializer.SerializeToElement(new { action = "start" }));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (writer.Events.IsEmpty) await Task.Delay(20, timeout.Token);
            writer.Events.TryPeek(out var result);
            NativeChecks.Expect(result.GetProperty("playbackId").GetGuid() == playback, "Native origin belongs to current playback");
            NativeChecks.Expect(result.GetProperty("reasonCode").ValueKind == System.Text.Json.JsonValueKind.Null, "Restored unfiltered origin is verifiable");
            double offset = result.GetProperty("titleOffsetSeconds").GetDouble();
            NativeChecks.Expect(offset >= first.PgcTime - .045 && offset < first.PgcTime + 2, "Origin follows actual restored NAV and decoded frame, not bookmark metadata");
            Console.WriteLine(FormattableString.Invariant($"RESTORED ORIGIN PASS actualNav={first.PgcTime} measuredOffset={offset}"));
            await Command(System.Text.Json.JsonSerializer.SerializeToElement(new { action = "stop" }));
        }
        finally { Console.SetOut(original); }
    }
    private sealed class TimelineWriter(TextWriter original) : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        internal readonly System.Collections.Concurrent.ConcurrentQueue<System.Text.Json.JsonElement> Events = new();
        public override void WriteLine(string? value)
        {
            original.WriteLine(value);
            if (value?.StartsWith("{\"signal\":\"titleTimeline\"", StringComparison.Ordinal) == true)
                Events.Enqueue(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(value));
        }
    }
}
