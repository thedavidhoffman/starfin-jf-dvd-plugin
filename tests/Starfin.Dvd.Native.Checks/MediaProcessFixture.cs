using System.Diagnostics;

static class MediaProcessFixture
{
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
        try { await p.WaitForExitAsync(timeout.Token); }
        finally
        {
            if (!p.HasExited) { p.Kill(true); await p.WaitForExitAsync(); }
            await errors;
        }
        string text = await errors; NativeChecks.Expect(p.ExitCode == 0, "FFmpeg media validation: " + text); return text;
    }
}
