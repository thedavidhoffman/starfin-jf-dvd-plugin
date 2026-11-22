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
        string log = output.ToString();
        NativeChecks.Expect(child.ExitCode == 23 && log.Contains("exitCode=23"), "Failed child exit code reaches main log");
        NativeChecks.Expect(tail.Length == 16384 && log.Contains("stderrTailTruncated=True"), "Process diagnostics retain a bounded tail");
        NativeChecks.Expect(log.Contains("Vulkan initialization failed") && log.Contains("missing driver sentinel"), "Multiline and unterminated final stderr reach main log");
        NativeChecks.Expect(log.Contains("stage=Slang preset grain") && log.Contains("pid=" + child.Id), "Diagnostics identify failed stage and process");
        NativeChecks.Expect(log.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(line => DvdEncodingLog.IsDiagnostic(line) && line.Length < 1400), "Every diagnostic chunk passes plugin log routing with bounded line length");
    }
}
