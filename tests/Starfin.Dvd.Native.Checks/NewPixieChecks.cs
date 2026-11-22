using System.Diagnostics;
using Starfin.Dvd;

static class NewPixieChecks
{
    public static async Task Run(string ffmpeg, string root)
    {
        Directory.CreateDirectory(root);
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
                encoding: plan, outputWidth: pal ? 1920 : 1440, cyclePresets: false))
            {
                ids = output.PipelineProcessIds;
                NativeChecks.Expect(output.UsingSlang && ids.Length == 3, name + " starts all Slang stages");
                await using var input = File.OpenRead(source);
                byte[] buffer = new byte[32768]; int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                var watch = Stopwatch.StartNew();
                bool ready;
                while (!(ready = output.Ready()) && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(100, timeout.Token);
                NativeChecks.Expect(ready, name + " publishes streaming HLS before EOF");
                NativeChecks.Expect(output.UsingSlang && !output.UsedSoftwareFallback, name + " did not silently fall back");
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
            using (var output = new DvdTranscoder(ffmpeg, dir, 0, 0, timeout.Token, encoding: plan, cyclePresets: false))
            {
                ids = output.PipelineProcessIds;
                if (killShader)
                {
                    using var shader = Process.GetProcessById(ids[1]); shader.Kill(); shader.WaitForExit();
                    await output.WriteAsync(await File.ReadAllBytesAsync(Path.Combine(root, "ntsc-audio.vob")), timeout.Token);
                    await output.CompleteAsync(timeout.Token);
                    NativeChecks.Expect(!output.UsingSlang && output.UsedSoftwareFallback, "Shader failure replays through libplacebo");
                    await RunFfmpeg(ffmpeg, ["-i", Path.Combine(dir, "index.m3u8"), "-f", "null", "-"]);
                }
                else
                {
                    timeout.Cancel();
                    try { await output.WriteAsync(new byte[2048], timeout.Token); throw new Exception("Cancellation ignored"); }
                    catch (OperationCanceledException) { }
                    NativeChecks.Expect(!output.UsedSoftwareFallback, "Cancellation never starts fallback");
                }
            }
            NativeChecks.Expect(ids.All(Exited), "Cancellation/failure leaves no Slang processes");
        }
    }
    public static async Task Fixture(string ffmpeg, string root, string source, string captureLog, bool cyclePresets = false)
    {
        Directory.CreateDirectory(root);
        string line = File.ReadLines(captureLog).First(l => l.Contains("\"purpose\":\"playback\""));
        using var json = System.Text.Json.JsonDocument.Parse(line[line.IndexOf('{')..]);
        var args = json.RootElement.GetProperty("arguments").EnumerateArray().Select(v => v.GetString()!).ToList();
        var subpicture = new DvdSubpicture(0, true, args[args.IndexOf("-palette") + 1]);
        var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using (var output = new DvdTranscoder(ffmpeg, root, 0, 0, timeout.Token, subpicture, plan, cyclePresets: cyclePresets))
        {
            await using var input = File.OpenRead(source);
            byte[] buffer = new byte[32768]; int count; bool ready = false;
            while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                ready |= output.Ready();
            }
            await output.CompleteAsync(timeout.Token);
            NativeChecks.Expect(ready && output.UsingSlang && !output.UsedSoftwareFallback, "Real DVD streams NewPixie with selected audio and forced subtitles");
        }
        await RunFfmpeg(ffmpeg, ["-i", Path.Combine(root, "index.m3u8"), "-f", "null", "-"]);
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
