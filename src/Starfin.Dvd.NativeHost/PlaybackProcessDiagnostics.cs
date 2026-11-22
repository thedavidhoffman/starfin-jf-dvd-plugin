using System.Diagnostics;
using System.Text;

/// <summary>Retains a bounded stderr tail and forwards it through the helper's main log.</summary>
static class PlaybackProcessDiagnostics
{
    internal static async Task<string> Capture(Process process, string stage)
    {
        int pid = process.Id;
        string unit = Path.GetFileName(process.StartInfo.WorkingDirectory);
        var tail = new StringBuilder();
        var buffer = new char[4096];
        bool truncated = false;
        try
        {
            int count;
            while ((count = await process.StandardError.ReadAsync(buffer)) > 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > 16384) { tail.Remove(0, tail.Length - 16384); truncated = true; }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        { tail.Append("\nDiagnostic stream closed: " + e.Message); }
        string exit;
        try { await process.WaitForExitAsync(); exit = process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
        { exit = "unavailable"; }
        string prefix = $"DVD encoding: stage={stage}; pid={pid}; unit={unit}; ";
        Console.Error.WriteLine(prefix + $"exitCode={exit}; exit may follow pipeline cleanup; stderrTailTruncated={truncated}.");
        string diagnostic = tail.ToString();
        using var lines = new StringReader(diagnostic);
        while (lines.ReadLine() is string line)
            for (int offset = 0; offset < line.Length; offset += 1024)
                Console.Error.WriteLine(prefix + "stderr: " + line.Substring(offset, Math.Min(1024, line.Length - offset)));
        return diagnostic;
    }
}
