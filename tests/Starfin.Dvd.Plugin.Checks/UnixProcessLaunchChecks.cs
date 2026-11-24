using System.Diagnostics;
using Starfin.Dvd;

static class UnixProcessLaunchChecks
{
    internal static async Task Run()
    {
        if (!OperatingSystem.IsLinux()) return;
        string originalDirectory = Environment.CurrentDirectory;
        string root = Path.Combine(Path.GetTempPath(), "dvd launch checks " + Guid.NewGuid().ToString("N"));
        string caller = Path.Combine(root, "caller"), worker = Path.Combine(root, "worker");
        Directory.CreateDirectory(caller);
        Directory.CreateDirectory(worker);
        string executable = Path.Combine(caller, "launch-fixture");
        try
        {
            File.WriteAllText(executable, "#!/bin/sh\nprintf 'resolved-worker:%s' \"$PWD\"\nexit 17\n");
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.CurrentDirectory = caller;
            foreach (string name in new[] { "./launch-fixture", "launch-fixture", executable })
            {
                foreach (bool supervised in new[] { false, true })
                {
                    var start = new ProcessStartInfo(name) { UseShellExecute = false, WorkingDirectory = worker,
                        RedirectStandardOutput = true, RedirectStandardError = true };
                    start.Environment["PATH"] = "";
                    using var process = supervised ? OwnedProcess.Start(start) : Process.Start(start)!;
                    try
                    {
                        string output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                        if (process.ExitCode != 17 || output != "resolved-worker:" + worker)
                            throw new Exception($"Linux launch failed: name={name}, supervised={supervised}, owner={Environment.ProcessId}, exit={process.ExitCode}, output={output}");
                    }
                    finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
                }
            }
            Console.WriteLine($"PASS Linux executable lookup and working directory; owner PID {Environment.ProcessId}");
        }
        finally { Environment.CurrentDirectory = originalDirectory; Directory.Delete(root, true); }
    }
}
