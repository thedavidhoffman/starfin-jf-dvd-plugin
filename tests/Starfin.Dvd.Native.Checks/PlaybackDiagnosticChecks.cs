using System.Diagnostics;
using Starfin.Dvd;

static class PlaybackDiagnosticChecks
{
    internal static async Task Run()
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(PlaybackDiagnosticChecks).Assembly.Location);
        start.ArgumentList.Add("--diagnostic-child");
        using var child = Process.Start(start)!;
        var original = Console.Error;
        using var output = new StringWriter();
        string tail;
        try
        {
            Console.SetError(output);
            tail = await PlaybackProcessDiagnostics.Capture(child, "Slang preset grain").WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { Console.SetError(original); }
        bool failedWhileHeld = false;
        try { DvdTranscoder.CheckProcess(child, completing: false); }
        catch (IOException e) { failedWhileHeld = e.Message.Contains("exitCode=23"); }
        NativeChecks.Expect(failedWhileHeld, "Held unfiltered pipeline detects process death without a pipe write");
        bool failedAtEof = false;
        try { DvdTranscoder.CheckProcess(child, completing: true); } catch (IOException) { failedAtEof = true; }
        NativeChecks.Expect(failedAtEof, "Nonzero exit still fails during completion");
        string folder = Path.Combine(Path.GetTempPath(), "starfin-held-exit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "index.m3u8"), "#EXTM3U\n#EXTINF:30,\nsegment-0.ts\n");
            Guid playback = Guid.NewGuid();
            var buffer = new DvdPlaybackBuffer(playback, folder, _ => { });
            buffer.Started(playback);
            NativeChecks.Expect(!buffer.CanFeed(), "Exit regression starts with producer held");
            bool detected = false;
            try { await buffer.WaitAsync(() => DvdTranscoder.CheckProcess(child, false), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (IOException) { detected = true; }
            NativeChecks.Expect(detected, "Held buffer observes encoder exit before any further write");
        }
        finally { Directory.Delete(folder, true); }
        start.ArgumentList[^1] = "--clean-child";
        using var clean = Process.Start(start)!;
        await clean.WaitForExitAsync();
        DvdTranscoder.CheckProcess(clean, completing: true);
        bool earlyCleanExit = false;
        try { DvdTranscoder.CheckProcess(clean, completing: false); } catch (IOException) { earlyCleanExit = true; }
        NativeChecks.Expect(earlyCleanExit, "Zero exit is expected only after input completion");
        string log = output.ToString();
        NativeChecks.Expect(child.ExitCode == 23 && log.Contains("exitCode=23"), "Failed child exit code reaches main log");
        NativeChecks.Expect(tail.Length == 16384 && log.Contains("stderrTailTruncated=True"), "Process diagnostics retain a bounded tail");
        NativeChecks.Expect(log.Contains("Vulkan initialization failed") && log.Contains("missing driver sentinel"), "Multiline and unterminated final stderr reach main log");
        NativeChecks.Expect(log.Contains("stage=Slang preset grain") && log.Contains("pid=" + child.Id), "Diagnostics identify failed stage and process");
        NativeChecks.Expect(log.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(line => DvdEncodingLog.IsDiagnostic(line) && line.Length < 1400), "Every diagnostic chunk passes plugin log routing with bounded line length");
    }
}
