using Starfin.Dvd;
using System.Diagnostics;
using System.Text.Json;

static class EncodingPolicyChecks
{
    public static async Task Ffmpeg(string ffmpeg, string root)
    {
        ffmpeg = Path.GetFullPath(ffmpeg); root = Path.GetFullPath(root); Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.mpg");
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
            "testsrc2=size=720x480:rate=30000/1001:duration=10", "-c:v", "mpeg2video", "-b:v", "4000k", "-f", "vob", source }) start.ArgumentList.Add(arg);
        using var p = Process.Start(start)!; var error = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync(); if (p.ExitCode != 0) throw new Exception(await error);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var logs = new List<string>();
        var failed = new DvdEncodingPlan("invalid_hardware_encoder", [], "", "Injected failure");
        string retryPath = Path.Combine(root, "fallback.mp4");
        var fallback = await MenuAssetProcessor.EncodeVideoAsync(ffmpeg, source, retryPath, failed, logs.Add, timeout.Token);
        if (fallback.Hardware || !logs.Any(l => l.Contains("retrying")) || new FileInfo(retryPath).Length == 0)
            throw new Exception("Scan hardware fallback failed");
        if (!logs.Any(l => l.Contains("DVD FFmpeg command:") && l.Contains("invalid_hardware_encoder"))
            || !logs.Any(l => l.Contains("DVD FFmpeg command:") && l.Contains("libx264")))
            throw new Exception("Missing attempted and retry FFmpeg commands");
        Console.WriteLine("PASS actual scan encoding retries failed hardware with software");
        // The first asset loses its input after frame extraction. Both video attempts
        // fail, but the next asset must still start directly with software encoding.
        MenuAsset Asset(string id, uint sector) => new()
        {
            Id = id, SourceFile = "menu.vob", FirstSector = sector, LastSector = sector + 9, Seconds = 10,
            Navigation = [new(sector, 1, 0, 0, 1, "", 0, 0, 0, [], [])]
        };
        var broken = Asset("broken", 0);
        var healthy = Asset("healthy", 10);
        var manifest = new DiscManifest
        {
            SourceFileName = "synthetic.iso", VolumeLabel = "", IfoSha256 = "",
            VideoManagerMenuVideo = new("NTSC", "4:3", 720, 480), MenuAssets = [broken, healthy]
        };
        string discOutput = Path.Combine(root, "failed-retry");
        string scratch = Path.Combine(discOutput, "scratch");
        logs.Clear();
        int failures = await MenuAssetProcessor.ExportAsync(null!, manifest, discOutput, scratch, ffmpeg, message =>
        {
            logs.Add(message);
            if (message.StartsWith("Encoding full menu video broken", StringComparison.Ordinal))
                File.Delete(Path.Combine(scratch, "broken.vob"));
        }, timeout.Token, extract: (_, path, _) =>
        {
            File.Copy(source, path, overwrite: true);
            return Task.CompletedTask;
        }, encoding: failed);
        var commands = logs.Where(l => l.StartsWith("DVD FFmpeg command:", StringComparison.Ordinal)).ToArray();
        if (failures != 1 || broken.PreviewVideo is not null || healthy.PreviewVideo is null
            || commands.Count(l => l.Contains("invalid_hardware_encoder")) != 1
            || commands.Count(l => l.Contains("libx264")) != 2
            || new FileInfo(Path.Combine(discOutput, healthy.PreviewVideo)).Length == 0)
            throw new Exception("Scan forgot software fallback after failed retry");
        Console.WriteLine("PASS failed software retry preserves fallback for the next menu asset");
        var settings = new DvdEncodingPreferences("nvenc", true);
        logs.Clear();
        var hardware = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, settings, false, timeout.Token, log: logs.Add);
        if (!logs.Any(l => l.Contains("DVD FFmpeg command:") && l.Contains("capability probe")))
            throw new Exception("Missing capability probe command");
        foreach (var plan in new[] { DvdEncodingPlan.Software(), hardware })
        {
            string output = Path.Combine(root, plan.Hardware ? "hardware.mp4" : "software.mp4");
            var watch = Stopwatch.StartNew();
            var result = await MenuAssetProcessor.EncodeVideoAsync(ffmpeg, source, output, plan, Console.WriteLine, timeout.Token);
            Console.WriteLine($"SCAN BENCHMARK encoder={result.Encoder} elapsedMs={watch.ElapsedMilliseconds} bytes={new FileInfo(output).Length}");
            if (plan.Hardware && !result.Hardware) throw new Exception("Hardware passed probe but failed actual scan encoding");
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try
        {
            await MenuAssetProcessor.EncodeVideoAsync(ffmpeg, source, Path.Combine(root, "cancelled.mp4"), failed, logs.Add, cancelled.Token);
            throw new Exception("Scan cancellation ignored");
        }
        catch (OperationCanceledException) { Console.WriteLine("PASS scan cancellation propagates without hardware retry"); }
    }

    public static async Task Run(Action<bool, string> check)
    {
        var commandLines = new List<string>();
        var command = new ProcessStartInfo(@"C:\Program Files\DVD\ffmpeg.exe") { WorkingDirectory = @"C:\DVD sessions\one" };
        string[] arguments = ["-i", "a path with \"quotes\"\nand newline", new string('x', 6000), "-vf", "scale=w='trunc(576*dar/2)*2':h=576", ""];
        foreach (string arg in arguments) command.ArgumentList.Add(arg);
        DvdEncodingLog.Command(commandLines.Add, "test", command);
        string json = string.Concat(commandLines.Select(l => l[(l.IndexOf(" ", l.IndexOf("part=", StringComparison.Ordinal), StringComparison.Ordinal) + 1)..]));
        using (var parsed = JsonDocument.Parse(json))
            check(parsed.RootElement.GetProperty("executable").GetString() == command.FileName
                && parsed.RootElement.GetProperty("workingDirectory").GetString() == command.WorkingDirectory
                && parsed.RootElement.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()).SequenceEqual(arguments)
                && commandLines.Count > 1 && commandLines.All(l => l.Length < 2000 && !l.Contains('\n')),
                "FFmpeg command logging preserves exact argument boundaries and splits long commands safely");
        check(!DvdEncodingPolicy.Candidate(new("qsv", false), true, false).Hardware, "Jellyfin disabled encoding always selects software");
        check(!DvdEncodingPolicy.Candidate(new("none", true), true, false).Hardware, "Jellyfin backend none selects software");
        check(!DvdEncodingPolicy.Candidate(new("videotoolbox", true), true, false).Hardware, "Unsupported backend falls back explicitly");
        check(!DvdEncodingPolicy.Candidate(new("vaapi", true), true, false).Hardware, "VAAPI never selected on Windows");
        var qsv = DvdEncodingPolicy.Candidate(new("qsv", true, "2"), true, false);
        check(qsv.Encoder == "h264_qsv" && qsv.DeviceArguments.Contains("d3d11va=dvd_device:2"), "QSV follows Jellyfin adapter index");
        var vaapi = DvdEncodingPolicy.Candidate(new("vaapi", true, VaapiDevice: "/dev/dri/renderD129"), false, true);
        check(vaapi.DeviceArguments.Contains("vaapi=dvd_vaapi:/dev/dri/renderD129") && vaapi.FilterSuffix.EndsWith("hwupload"), "VAAPI uploads CPU-filtered frames to configured device");
        check(DvdEncodingPlan.Software().VideoArguments(false).Contains("22")
            && DvdEncodingPlan.Software().VideoArguments(true).Contains("16"), "Software CRF profiles preserved");
        check(!qsv.VideoArguments(false).Contains("-crf") && qsv.VideoArguments(false).Contains("6000k")
            && qsv.VideoArguments(true).Contains("8000k"), "Hardware profiles use explicit bitrates rather than x264 CRF");
        var policy = new DvdEncodingPolicy();
        string file = Path.Combine(Path.GetTempPath(), "dvd-probe-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(file, "fixture");
        try
        {
            int calls = 0;
            Task<string?> Success(DvdEncodingPlan _, CancellationToken token) { token.ThrowIfCancellationRequested(); calls++; return Task.FromResult<string?>(null); }
            var settings = new DvdEncodingPreferences("qsv", true);
            var diagnostics = new List<string>();
            var first = await policy.SelectAsync(file, settings, false, default, Success, diagnostics.Add);
            await policy.SelectAsync(file, settings, false, default, Success, diagnostics.Add);
            check(first.Hardware && calls == 1, "Successful probe cached for matching binary/settings/profile");
            check(diagnostics.Count(l => l.Contains("cache miss/expired")) == 1
                && diagnostics.Any(l => l.Contains("cache hit")) && diagnostics.Any(l => l.Contains("requested"))
                && diagnostics.Any(l => l.Contains("probe passed") && l.Contains("applied=h264_qsv")),
                "Encoding diagnostics distinguish requested settings, fresh probe, result and cache reuse");
            await policy.SelectAsync(file, settings with { QsvDevice = "3" }, false, default, Success);
            await policy.SelectAsync(file, settings, true, default, Success);
            await File.AppendAllTextAsync(file, "changed");
            await policy.SelectAsync(file, settings, false, default, Success);
            check(calls == 4, "Device, profile and FFmpeg identity changes invalidate probe cache");
            var failure = await policy.SelectAsync(file, settings with { QsvDevice = "4" }, false, default,
                (_, _) => Task.FromResult<string?>("driver unavailable"), diagnostics.Add);
            check(!failure.Hardware && failure.Reason.Contains("driver unavailable"), "Probe failure records reason and selects software");
            check(diagnostics.Any(l => l.Contains("probe failed") && l.Contains("applied=libx264") && l.Contains("driver unavailable")),
                "Probe failure diagnostic identifies software selection and cause");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { await policy.SelectAsync(file, settings, false, cancelled.Token, Success); throw new Exception("Cancellation swallowed"); }
            catch (OperationCanceledException) { check(true, "Policy cancellation propagates even with cached result"); }
        }
        finally { File.Delete(file); }
    }
}
