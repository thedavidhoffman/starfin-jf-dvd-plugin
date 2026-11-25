using System.Diagnostics;
using Starfin.Dvd;

static class SlangTransportChecks
{
    public static async Task Run(string ffmpeg, string root)
    {
        Directory.CreateDirectory(root);
        await CheckShortAudioTransitions(ffmpeg, root);
        var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        foreach (bool pal in new[] { false, true })
        {
            string name = pal ? "pal-silent-wide" : "ntsc-audio";
            string source = Path.Combine(root, name + ".vob");
            await RunFfmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", $"color=c=black:size=720x{(pal ? 576 : 480)}:rate={(pal ? "25" : "30000/1001")},drawbox=color=white:t=fill:enable='between(t,2,3)+between(t,28,29)'",
                "-f", "lavfi", "-i", "aevalsrc=exprs='if(between(t,2,3)+between(t,28,29),0.2*sin(2*PI*440*t),0)':s=48000", "-t", pal ? "12" : "32", "-c:v", "mpeg2video", "-b:v", "2000k", "-c:a", "ac3", "-f", "vob", source]);
            string dir = Path.Combine(root, name); Directory.CreateDirectory(dir);
            int[] ids;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using (var output = new DvdTranscoder(ffmpeg, dir, pal ? -1 : 0, pal ? 65535 : 0, timeout.Token,
                encoding: plan, outputWidth: pal ? 1280 : 960, filterId: "newpixie", bufferedPlayback: true))
            {
                await using var input = File.OpenRead(source);
                byte[] buffer = new byte[32768]; int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                ids = output.PipelineProcessIds;
                NativeChecks.Expect(output.UsesRenderer && ids.Length == 3, name + " starts all Slang stages after audio discovery");
                var watch = Stopwatch.StartNew();
                bool ready;
                while (!(ready = output.Ready()) && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(100, timeout.Token);
                NativeChecks.Expect(ready, name + " publishes streaming HLS before EOF");
                NativeChecks.Expect(output.UsesRenderer && !output.UsedSoftwareFallback, name + " did not silently fall back");
                await output.CompleteAsync(timeout.Token);
            }
            NativeChecks.Expect(ids.All(Exited), name + " cleans all processes");
            string playlist = Path.Combine(dir, "index.m3u8");
            NativeChecks.Expect(File.ReadAllText(playlist).Contains("#EXT-X-ENDLIST"), name + " finishes playlist");
            await RunFfmpeg(ffmpeg, ["-i", playlist, "-f", "null", "-"]);
            if (!pal)
            {
                string timing = await RunFfmpeg(ffmpeg, ["-loglevel", "info", "-i", playlist,
                    "-vf", "setpts=PTS-STARTPTS,crop=iw/2:ih/2,blackdetect=d=0.1:pix_th=0.2:pic_th=0.98",
                    "-af", "asetpts=PTS-STARTPTS,silencedetect=n=-35dB:d=0.1", "-f", "null", "-"]);
                File.WriteAllText(Path.Combine(dir, "timing.log"), timing);
                double[] Events(string pattern) => System.Text.RegularExpressions.Regex.Matches(timing, pattern)
                    .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                    .Where(t => t < 30).ToArray(); // Detectors also close their final silence/black interval at EOF.
                var video = Events(@"black_end:([0-9.]+)"); var audio = Events(@"silence_end: ([0-9.]+)");
                NativeChecks.Expect(video.Length == 2 && audio.Length == 2, "Both timed flash/tone pairs survive NewPixie");
                NativeChecks.Expect(video.Zip(audio).All(p => Math.Abs(p.First - p.Second) < 0.08), "Audio/video onset stays within 80ms at 2s and 28s");
            }
            Console.WriteLine("NEWPIXIE PASS " + name);
        }
        foreach (bool killShader in new[] { false, true })
        {
            string dir = Path.Combine(root, killShader ? "shader-failure" : "cancelled"); Directory.CreateDirectory(dir);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            int[] ids;
            using (var output = new DvdTranscoder(ffmpeg, dir, 0, 0, timeout.Token, encoding: plan, filterId: "newpixie", bufferedPlayback: true))
            {
                await output.WriteAsync(await File.ReadAllBytesAsync(Path.Combine(root, "ntsc-audio.vob")), timeout.Token);
                ids = output.PipelineProcessIds;
                while (!output.Ready()) await Task.Delay(50, timeout.Token);
                if (killShader) { using var shader = Process.GetProcessById(ids[^1]); shader.Kill(); shader.WaitForExit(); }
                else timeout.Cancel();
                bool failed = false;
                try { await output.CompleteAsync(timeout.Token); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { failed = true; }
                NativeChecks.Expect(failed && !output.UsedSoftwareFallback, "Published failure/cancellation does not replay or remove selected filter");
            }
            NativeChecks.Expect(ids.All(Exited), "Cancellation/failure leaves no Slang processes");
        }
    }
    private static async Task CheckShortAudioTransitions(string ffmpeg, string root)
    {
        string silent = Path.Combine(root, "half-second-silent.vob");
        string audible = Path.Combine(root, "half-second-audio.vob");
        await RunFfmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", "color=c=blue:size=720x480:rate=30000/1001",
            "-t", "0.5005", "-an", "-c:v", "mpeg2video", "-f", "vob", silent]);
        await RunFfmpeg(ffmpeg, ["-y", "-f", "lavfi", "-i", "color=c=blue:size=720x480:rate=30000/1001",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "0.5005",
            "-c:v", "mpeg2video", "-c:a", "ac3", "-f", "vob", audible]);
        foreach (string filter in new[] { "none", "newpixie" })
        foreach (string source in new[] { silent, audible })
        {
            string name = filter + "-" + Path.GetFileNameWithoutExtension(source);
            string directory = Path.Combine(root, name); Directory.CreateDirectory(directory);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            int[] ids;
            var id = Guid.NewGuid();
            var measurements = new PlaybackMeasurements<string>(id, directory);
            using (var output = new DvdTranscoder(ffmpeg, directory, 0, 0, timeout.Token,
                encoding: DvdEncodingPlan.Software(), filterId: filter, bufferedPlayback: true,
                beginTelemetry: measurements.BeginAttempt, completeTelemetry: measurements.CompleteAttempt))
            {
                measurements.Add(0, "first");
                byte[] bytes = await File.ReadAllBytesAsync(source);
                // Fragment writes to exercise PES header boundaries in startup discovery.
                for (int offset = 0; offset < bytes.Length; offset += 137)
                    await output.WriteAsync(bytes.AsMemory(offset, Math.Min(137, bytes.Length - offset)), timeout.Token);
                await output.CompleteAsync(timeout.Token);
                ids = output.PipelineProcessIds;
                NativeChecks.Expect(!output.UsedSoftwareFallback, name + " succeeds without error recovery");
                NativeChecks.Expect(measurements.Select(id, 0.1) == "first", name + " preserves checkpoint offsets across deferred startup");
            }
            string playlist = Path.Combine(directory, "index.m3u8");
            string text = File.ReadAllText(playlist);
            double duration = text.Split('\n').Where(l => l.StartsWith("#EXTINF:"))
                .Sum(l => double.Parse(l[8..].TrimEnd(',', '\r'), System.Globalization.CultureInfo.InvariantCulture));
            NativeChecks.Expect(text.Contains("#EXT-X-ENDLIST") && !text.Contains("#EXT-X-TARGETDURATION:0"), name + " publishes finite short playlist");
            NativeChecks.Expect(Math.Abs(duration - 0.5005) < 0.08, name + " preserves short title duration");
            string decoded = await RunFfmpeg(ffmpeg, ["-loglevel", "info", "-i", playlist, "-f", "null", "-"]);
            NativeChecks.Expect(decoded.Contains("Audio:") == (source == audible), name + " actual audio presence is preserved");
            NativeChecks.Expect(ids.All(Exited), name + " releases workers");
        }
        string invalid = Path.Combine(root, "invalid-source"); Directory.CreateDirectory(invalid);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var broken = new DvdTranscoder(ffmpeg, invalid, 0, 0, deadline.Token, filterId: "newpixie", bufferedPlayback: true);
        await broken.WriteAsync(new byte[2048], deadline.Token);
        bool rejected = false;
        try { await broken.CompleteAsync(deadline.Token); }
        catch (IOException) { rejected = true; }
        NativeChecks.Expect(rejected, "Missing-audio handling never turns invalid video into successful completion");
        string cancelled = Path.Combine(root, "cancelled-audio-probe"); Directory.CreateDirectory(cancelled);
        using var cancellation = new CancellationTokenSource();
        using var waiting = new DvdTranscoder(ffmpeg, cancelled, 0, 0, cancellation.Token, filterId: "newpixie", bufferedPlayback: true);
        await waiting.WriteAsync(await File.ReadAllBytesAsync(silent), cancellation.Token);
        cancellation.Cancel();
        bool stopped = false;
        try { await waiting.CompleteAsync(cancellation.Token); }
        catch (OperationCanceledException) { stopped = true; }
        NativeChecks.Expect(stopped && waiting.PipelineProcessIds.Length == 0, "Cancellation during audio discovery launches no workers");
    }
    private static bool Exited(int id)
    {
        try { using var process = Process.GetProcessById(id); return process.HasExited; } catch (ArgumentException) { return true; }
    }
    private static async Task<string> RunFfmpeg(string ffmpeg, string[] args)
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.ArgumentList.Add("-hide_banner"); start.ArgumentList.Add("-loglevel"); start.ArgumentList.Add("error");
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var p = Process.Start(start)!; var errors = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await p.WaitForExitAsync(timeout.Token); }
        finally { if (!p.HasExited) p.Kill(true); }
        string diagnostic = await errors;
        NativeChecks.Expect(p.ExitCode == 0, "FFmpeg succeeds: " + diagnostic);
        return diagnostic;
    }
}
