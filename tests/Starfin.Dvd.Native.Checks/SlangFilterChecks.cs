using System.Diagnostics;
using System.Text.Json;
using Starfin.Dvd;

static class SlangFilterChecks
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
        using (var pipeline = new DvdPlaybackPipeline(ffmpeg, root, 0, 0, null, plan, 960, timeout.Token, paceInput: false, filterId: "grain", applied: (id, position) => applications.Add((id, position))))
        {
            processes = pipeline.ProcessIds;
            var produce = Task.Run(async () => {
                await using var input = File.OpenRead(source);
                await input.CopyToAsync(pipeline.Input.StandardInput.BaseStream, timeout.Token);
                await pipeline.CompleteAsync(timeout.Token);
            });
            while (pipeline.RenderedFrames < 500 && !produce.IsCompleted) await Task.Delay(20, timeout.Token);
            NativeChecks.Expect(pipeline.RenderedFrames >= 500 && applications.Count == 1 && applications[0].Id == "grain", "Selected preset remains unchanged beyond 15 seconds");
            await produce;
            NativeChecks.Expect(pipeline.ProcessIds.Take(2).SequenceEqual(processes.Take(2)), "Fixed preset retains decoder and HLS encoder");
        }
        NativeChecks.Expect(processes.All(Exited), "Selected pipeline releases processes");
        NativeChecks.Expect(applications.Count == 1 && applications[0] == ("grain", 0d), "Fixed filter reports one application at stream origin");
        var records = File.ReadLines(Path.Combine(root, "slang-renderer.jsonl")).Select(x => JsonDocument.Parse(x).RootElement.Clone()).Where(x => x.GetProperty("state").GetString() == "completed").ToArray();
        NativeChecks.Expect(records.Length == 1 && records.All(x => x.GetProperty("sent").GetInt32() == x.GetProperty("received").GetInt32()), "Every selected renderer drains every input frame");
        NativeChecks.Expect(records.Sum(x => x.GetProperty("received").GetInt32()) is >= 838 and <= 840, "Fixed rendering preserves the complete 28-second frame count");
        await Ffmpeg(ffmpeg, ["-i", Path.Combine(root, "index.m3u8"), "-f", "null", "-"]);
        string retry = Path.Combine(root, "encoder-retry"); Directory.CreateDirectory(retry);
        using (var output = new DvdTranscoder(ffmpeg, retry, 0, 0, timeout.Token,
            encoding: new DvdEncodingPlan("invalid_hardware_encoder", [], "", "Injected encoder failure"), filterId: "grain", outputWidth: 960, bufferedPlayback: true))
        {
            await using var input = File.OpenRead(source);
            byte[] buffer = new byte[32768]; int count;
            while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0) await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
            await output.CompleteAsync(timeout.Token);
            NativeChecks.Expect(output.UsedSoftwareFallback && output.UsesRenderer, "Hardware encoder retry preserves the explicitly selected shader");
            var last = File.ReadLines(Path.Combine(retry, "slang-renderer.jsonl")).Last();
            NativeChecks.Expect(last.Contains("\"preset\":\"grain\"") && last.Contains("\"received\":839"), "Encoder retry retains the selected shader and all frames");
        }
        Console.WriteLine("PASS selectable filters: fixed preset, continuous HLS and audio, complete frame count");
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
        string text = await errors; NativeChecks.Expect(p.ExitCode == 0, "FFmpeg filter validation: " + text); return text;
    }
}
