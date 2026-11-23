using System.Diagnostics;
using Starfin.Dvd;

static class ScanProcessChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        ProcessStartInfo Start(string mode)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(ScanProcessChecks).Assembly.Location);
            start.ArgumentList.Add(mode); return start;
        }
        await using (var child = new ScanProcess(Start("--scan-exit")))
        {
            await child.ExecuteAsync((p, t) => p.WaitForExitAsync(t), TimeSpan.FromSeconds(10), "timeout", default);
            string tail = await child.Errors;
            check(child.Process.ExitCode == 23 && tail.Length == 4096 && tail.EndsWith("final diagnostic"), "Scan process drains bounded stderr tail and preserves final failure");
        }
        await using (var child = new ScanProcess(Start("--scan-sleep")))
        {
            try { await child.ExecuteAsync((p, t) => p.WaitForExitAsync(t), TimeSpan.FromMilliseconds(100), "expected timeout", default); throw new Exception("Timeout ignored"); }
            catch (IOException e) { check(e.Message == "expected timeout" && child.Process.HasExited, "Scan timeout terminates and reaps child"); }
        }
        await using (var child = new ScanProcess(Start("--scan-sleep")))
        {
            using var cancel = new CancellationTokenSource(100);
            try { await child.ExecuteAsync((p, t) => p.WaitForExitAsync(t), TimeSpan.FromSeconds(10), "not cancellation", cancel.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { check(child.Process.HasExited, "User cancellation remains cancellation and reaps child"); }
        }
    }
}
