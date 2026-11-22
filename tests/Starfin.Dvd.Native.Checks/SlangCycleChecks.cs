using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Starfin.Dvd;

static class SlangCycleChecks
{
    public static async Task Selectable(string ffmpeg, string root)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.vob");
        await Ffmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", "testsrc2=size=720x480:rate=30000/1001", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "28", "-c:v", "mpeg2video", "-c:a", "ac3", "-f", "vob", source]);
        var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var applications = new List<(string Id, double Position)>();
        int[] processes;
        using (var pipeline = new SlangPlaybackPipeline(ffmpeg, root, 0, 0, null, plan, 1440, timeout.Token, filterId: "grain", applied: (id, position) => applications.Add((id, position))))
        {
            processes = pipeline.ProcessIds;
            var produce = Task.Run(async () => {
                await using var input = File.OpenRead(source);
                await input.CopyToAsync(pipeline.Input.StandardInput.BaseStream, timeout.Token);
                await pipeline.CompleteAsync(timeout.Token);
            });
            while (pipeline.RenderedFrames < 500 && !produce.IsCompleted) await Task.Delay(20, timeout.Token);
            NativeChecks.Expect(pipeline.RenderedFrames >= 500 && applications.Count == 1 && applications[0].Id == "grain", "Selected preset remains unchanged beyond 15 seconds");
            pipeline.SelectFilter("mono");
            while (pipeline.RenderedFrames < 670 && !produce.IsCompleted) await Task.Delay(20, timeout.Token);
            pipeline.SelectFilter("saturation");
            await produce;
            NativeChecks.Expect(pipeline.ProcessIds.Take(2).SequenceEqual(processes.Take(2)), "Decoder and HLS/audio encoder remain alive across switches");
        }
        NativeChecks.Expect(processes.All(Exited), "Selected pipeline releases processes");
        NativeChecks.Expect(applications.Select(x => x.Id).SequenceEqual(new[] { "grain", "mono", "saturation" }) && applications[1].Position > 15 && applications[2].Position > applications[1].Position, "Actual filter applications have ordered output timestamps");
        var records = File.ReadLines(Path.Combine(root, "slang-cycle.jsonl")).Select(x => JsonDocument.Parse(x).RootElement.Clone()).Where(x => x.GetProperty("state").GetString() == "completed").ToArray();
        NativeChecks.Expect(records.Length == 3 && records.All(x => x.GetProperty("sent").GetInt32() == x.GetProperty("received").GetInt32()), "Every selected renderer drains every input frame");
        NativeChecks.Expect(records.Sum(x => x.GetProperty("received").GetInt32()) is >= 838 and <= 840, "Switching preserves the complete 28-second frame count");
        await Ffmpeg(ffmpeg, ["-i", Path.Combine(root, "index.m3u8"), "-f", "null", "-"]);
        string retry = Path.Combine(root, "encoder-retry"); Directory.CreateDirectory(retry);
        using (var output = new DvdTranscoder(ffmpeg, retry, 0, 0, timeout.Token,
            encoding: new DvdEncodingPlan("invalid_hardware_encoder", [], "", "Injected encoder failure"), filterId: "grain", outputWidth: 960, bufferedPlayback: true))
        {
            output.SelectFilter("mono");
            await using var input = File.OpenRead(source);
            byte[] buffer = new byte[32768]; int count;
            while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0) await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
            await output.CompleteAsync(timeout.Token);
            NativeChecks.Expect(output.UsedSoftwareFallback && output.UsingSlang, "Hardware encoder retry preserves the explicitly selected shader");
            var last = File.ReadLines(Path.Combine(retry, "slang-cycle.jsonl")).Last();
            NativeChecks.Expect(last.Contains("\"preset\":\"mono\"") && last.Contains("\"received\":839"), "Encoder retry retains an updated shader selection and all frames");
        }
        Console.WriteLine("PASS selectable filters: fixed preset, two live switches, continuous HLS and audio, complete frame count");
    }

    public static async Task Lifecycle(string ffmpeg, string root, string source)
    {
        Directory.CreateDirectory(root);
        var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        foreach (string scenario in new[] { "startup-failure", "cancel-switch", "published-failure" })
        {
            string directory = Path.Combine(root, scenario); Directory.CreateDirectory(directory);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ids = new HashSet<int>();
            using (var output = new DvdTranscoder(ffmpeg, directory, 0, 0, cancellation.Token, encoding: plan))
            {
                foreach (int id in output.PipelineProcessIds) ids.Add(id);
                if (scenario == "startup-failure")
                {
                    using var shader = Process.GetProcessById(output.PipelineProcessIds[^1]); shader.Kill(); shader.WaitForExit();
                    await output.WriteAsync(await File.ReadAllBytesAsync(source), cancellation.Token);
                    await output.CompleteAsync(cancellation.Token);
                    NativeChecks.Expect(output.UsedSoftwareFallback && !output.UsingSlang, "Cycle startup failure retries libplacebo");
                    await Ffmpeg(ffmpeg, ["-i", Path.Combine(directory, "index.m3u8"), "-f", "null", "-"]);
                }
                else
                {
                    await output.WriteAsync(await File.ReadAllBytesAsync(source), cancellation.Token);
                    while (!output.Ready()) await Task.Delay(50, cancellation.Token);
                    var finish = output.CompleteAsync(cancellation.Token);
                    var watch = Stopwatch.StartNew();
                    while (!File.ReadAllText(Path.Combine(directory, "slang-cycle.jsonl")).Contains("\"slot\":1") && watch.Elapsed < TimeSpan.FromSeconds(30))
                        await Task.Delay(10, cancellation.Token);
                    NativeChecks.Expect(watch.Elapsed < TimeSpan.FromSeconds(30), "Reached renderer replacement");
                    foreach (int id in output.PipelineProcessIds) ids.Add(id);
                    if (scenario == "cancel-switch") cancellation.Cancel();
                    else { using var shader = Process.GetProcessById(output.PipelineProcessIds[^1]); shader.Kill(); }
                    bool rejected = false;
                    try { await finish; }
                    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { rejected = true; }
                    NativeChecks.Expect(rejected && !output.UsedSoftwareFallback, "Published cycle cancellation/failure does not replay playback");
                }
            }
            NativeChecks.Expect(ids.All(Exited), scenario + " leaves no processes");
            Console.WriteLine("CYCLE LIFECYCLE PASS " + scenario);
        }
        string wide = Path.Combine(root, "wide-silent"); Directory.CreateDirectory(wide);
        string palSource = Path.Combine(root, "pal.vob");
        await Ffmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", "testsrc2=size=720x576:rate=25", "-t", "16", "-c:v", "mpeg2video", "-f", "vob", palSource]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using (var pipeline = new SlangPlaybackPipeline(ffmpeg, wide, -1, 65535, null, plan, 1920, timeout.Token, cyclePresets: true, paceInput: false))
        {
            await pipeline.Input.StandardInput.BaseStream.WriteAsync(await File.ReadAllBytesAsync(palSource), timeout.Token);
            await pipeline.CompleteAsync(timeout.Token);
        }
        NativeChecks.Expect(File.ReadAllText(Path.Combine(wide, "slang-cycle.jsonl")).Contains("\"slot\":1"), "Silent widescreen PAL crosses a preset boundary");
        await Ffmpeg(ffmpeg, ["-i", Path.Combine(wide, "index.m3u8"), "-f", "null", "-"]);
    }
    public static async Task Run(string ffmpeg, string root, int seconds)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.vob");
        string enabled = "between(t,2,3)+between(t,182,183)+between(t,362,363)";
        await Ffmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", "color=c=black:size=720x480:rate=30000/1001,drawbox=color=white:t=fill:enable='" + enabled + "'",
            "-f", "lavfi", "-i", "aevalsrc=exprs='if(" + enabled + ",0.2*sin(2*PI*440*t),0)':s=48000", "-t", seconds.ToString(CultureInfo.InvariantCulture),
            "-c:v", "mpeg2video", "-b:v", "2000k", "-c:a", "ac3", "-f", "vob", source]);
        var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var ids = new HashSet<int>(); bool published = false;
        var watch = Stopwatch.StartNew();
        string archive = Path.Combine(root, "archive"); Directory.CreateDirectory(archive);
        var segments = new SortedDictionary<int, (string Name, string Duration)>();
        using var captureStop = new CancellationTokenSource();
        var capture = Task.Run(async () =>
        {
            try
            {
                while (true) { Capture(); await Task.Delay(100, captureStop.Token); }
            }
            catch (OperationCanceledException) when (captureStop.IsCancellationRequested) { }
        });
        try
        {
            using var pipeline = new SlangPlaybackPipeline(ffmpeg, root, 0, 0, null, plan, 1440, timeout.Token, cyclePresets: true, paceInput: false);
            await using var file = File.OpenRead(source);
            byte[] buffer = new byte[32768]; int count;
            while ((count = await file.ReadAsync(buffer, timeout.Token)) > 0)
            {
                pipeline.ThrowIfFailed();
                foreach (int id in pipeline.ProcessIds) ids.Add(id);
                NativeChecks.Expect(pipeline.ProcessIds.Length <= 3, "Cycle never accumulates live renderer processes");
                await pipeline.Input.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                published |= File.Exists(Path.Combine(root, "index.m3u8"));
            }
            await pipeline.CompleteAsync(timeout.Token);
        }
        finally { captureStop.Cancel(); await capture; Capture(); }
        NativeChecks.Expect(published, "Cycle publishes HLS before source EOF");
        NativeChecks.Expect(ids.All(Exited), "Cycle releases all observed processes");
        var events = File.ReadLines(Path.Combine(root, "slang-cycle.jsonl")).Select(l => JsonDocument.Parse(l)).ToArray();
        var starts = events.Where(e => e.RootElement.GetProperty("state").GetString() == "started").ToArray();
        var ends = events.Where(e => e.RootElement.GetProperty("state").GetString() == "completed").ToArray();
        NativeChecks.Expect(starts.Length == ends.Length && starts.Length >= (seconds + 14) / 15, "All expected preset slots completed");
        long frames = 0;
        for (int i = 0; i < starts.Length; i++)
        {
            var start = starts[i].RootElement; var end = ends[i].RootElement;
            NativeChecks.Expect(start.GetProperty("preset").GetString() == SlangPresetCycle.Presets[i % 12].Name, "Preset order including wrap");
            NativeChecks.Expect(start.GetProperty("frame").GetInt64() == frames, "Contiguous input frame boundaries");
            int sent = end.GetProperty("sent").GetInt32(), received = end.GetProperty("received").GetInt32();
            NativeChecks.Expect(sent == received, "No lost/duplicated shader frames");
            if (i < starts.Length - 1) NativeChecks.Expect(frames + sent == SlangPresetCycle.Boundary(i + 1), "15-second frame boundary");
            frames += sent;
            ids.Add(start.GetProperty("pid").GetInt32());
        }
        NativeChecks.Expect(ids.All(Exited), "Every retired renderer exits");
        // Preserve the whole test while production HLS continues using its bounded window.
        NativeChecks.Expect(segments.Keys.SequenceEqual(Enumerable.Range(0, segments.Count)), "Archived every HLS segment without gaps");
        string playlist = Path.Combine(archive, "index.m3u8");
        File.WriteAllText(playlist, "#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:3\n#EXT-X-MEDIA-SEQUENCE:0\n"
            + string.Join("\n", segments.Values.Select(s => s.Duration + "\n" + s.Name)) + "\n#EXT-X-ENDLIST\n");
        string decoded = await Ffmpeg(ffmpeg, ["-loglevel", "info", "-i", playlist, "-vf", "setpts=PTS-STARTPTS,crop=iw/2:ih/2,blackdetect=d=0.1:pix_th=0.2:pic_th=0.98",
            "-af", "asetpts=PTS-STARTPTS,silencedetect=n=-35dB:d=0.1", "-f", "null", "-"]);
        File.WriteAllText(Path.Combine(root, "decode-timing.log"), decoded);
        double[] Times(string pattern) => Regex.Matches(decoded, pattern).Select(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        var videoTimes = Times(@"black_end:([0-9.]+)"); var audioTimes = Times(@"silence_end: ([0-9.]+)");
        foreach (double target in new[] { 2d, 182d, 362d }.Where(t => t < seconds))
        {
            double video = videoTimes.MinBy(t => Math.Abs(t - target)), audio = audioTimes.MinBy(t => Math.Abs(t - target));
            NativeChecks.Expect(Math.Abs(video - target) < 0.1 && Math.Abs(audio - video) < 0.08, "Flash/tone synchronization across complete cycles at " + target);
        }
        string timestamps = Path.Combine(root, "frames.txt");
        await Ffmpeg(ffmpeg, ["-y", "-i", playlist, "-map", "0:v:0", "-c:v", "rawvideo", "-f", "framecrc", timestamps]);
        var frameLines = File.ReadLines(timestamps).Where(l => !l.StartsWith('#')).Select(l => l.Split(',')).ToArray();
        NativeChecks.Expect(frameLines.LongLength == frames, "HLS preserves every rendered frame");
        for (int i = 1; i < frameLines.Length; i++)
            NativeChecks.Expect(long.Parse(frameLines[i][2]) == long.Parse(frameLines[i - 1][2]) + 1, "HLS video timestamps remain continuous");
        File.WriteAllText(Path.Combine(root, "result.json"), JsonSerializer.Serialize(new { seconds, frames, slots = starts.Length, renderSeconds = watch.Elapsed.TotalSeconds, processesCleaned = ids.Count }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var e in events) e.Dispose();
        Console.WriteLine($"SLANG CYCLE PASS seconds={seconds} frames={frames} slots={starts.Length} elapsed={watch.Elapsed.TotalSeconds:0.0}s");
        void Capture()
        {
            try
            {
                string[] lines = File.ReadAllLines(Path.Combine(root, "index.m3u8"));
                for (int i = 0; i + 1 < lines.Length; i++)
                    if (lines[i].StartsWith("#EXTINF:") && Regex.Match(lines[i + 1], @"^segment-(\d+)\.ts$") is { Success: true } match)
                    {
                        int index = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                        if (segments.ContainsKey(index)) continue;
                        File.Copy(Path.Combine(root, lines[i + 1]), Path.Combine(archive, lines[i + 1]), true);
                        segments.Add(index, (lines[i + 1], lines[i]));
                    }
            }
            catch (IOException) { /* Playlist publication uses atomic replacement; retry next poll. */ }
        }
    }
    internal static bool Exited(int id)
    {
        try { using var p = Process.GetProcessById(id); return p.HasExited; } catch (ArgumentException) { return true; }
    }
    internal static async Task<string> Ffmpeg(string ffmpeg, string[] args)
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.ArgumentList.Add("-hide_banner"); start.ArgumentList.Add("-loglevel"); start.ArgumentList.Add("error");
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var p = Process.Start(start)!; var errors = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try { await p.WaitForExitAsync(timeout.Token); } finally { if (!p.HasExited) p.Kill(true); }
        string text = await errors; NativeChecks.Expect(p.ExitCode == 0, "FFmpeg cycle validation: " + text); return text;
    }
}
