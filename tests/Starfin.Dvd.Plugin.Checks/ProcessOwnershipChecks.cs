using System.Diagnostics;
using System.Text.Json;
using Starfin.Dvd;

static class ProcessOwnershipChecks
{
    private static ProcessStartInfo StartInfo(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8 };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(ProcessOwnershipChecks).Assembly.Location);
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return start;
    }
    internal static async Task Child(string[] args)
    {
        if (args[0] == "--owned-exit") { Environment.Exit(17); return; }
        if (args[0] == "--owned-echo") { Console.OutputEncoding = System.Text.Encoding.UTF8; Console.WriteLine(args[1]); Console.WriteLine(await Console.In.ReadLineAsync()); return; }
        string directory = args[1];
        if (args[0] == "--owned-startup-parent")
        {
            using var owner = Process.GetCurrentProcess();
            var start = new ProcessStartInfo(args[2]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            start.ArgumentList.Add(owner.Id.ToString());
            start.ArgumentList.Add(owner.StartTime.ToUniversalTime().ToFileTimeUtc().ToString());
            var payload = StartInfo("--owned-echo", "must never execute");
            start.ArgumentList.Add(payload.FileName);
            foreach (string argument in payload.ArgumentList) start.ArgumentList.Add(argument);
            using var guard = Process.Start(start)!;
            WritePid(directory, "startup-guard.pid", guard.Id);
            string line = await guard.StandardError.ReadLineAsync() ?? throw new Exception("Startup guard exited before containment");
            Require(line.StartsWith("protected-child:"), "Instrumented guard reports protected suspended child");
            WritePid(directory, "suspended-child.pid", int.Parse(line.Split(':')[1]));
            await Task.Delay(Timeout.Infinite);
            return;
        }
        if (args[0] == "--owned-parent")
        {
            using var workspace = OwnedWorkspace.Create(Path.GetDirectoryName(directory)!, Guid.ParseExact(Path.GetFileName(directory), "N"));
            var child = workspace.Start(StartInfo("--owned-worker", directory));
            WritePid(directory, "guard.pid", child.Id);
            await Console.In.ReadLineAsync();
            if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); return;
        }
        WritePid(directory, args[0] == "--owned-worker" ? "worker.pid" : "grandchild.pid", Environment.ProcessId);
        if (args[0] == "--owned-worker")
        {
            using var child = OwnedProcess.Start(StartInfo("--owned-grandchild", directory));
            WritePid(directory, "nested-guard.pid", child.Id);
            await Task.Delay(Timeout.Infinite);
        }
        await Task.Delay(Timeout.Infinite);
    }

    internal static async Task Run()
    {
        await PipesAndQuotedArguments();
        if (OperatingSystem.IsWindows()) await WindowsExecutableLookup();
        if (OperatingSystem.IsLinux()) await UnixProcessLaunchChecks.Run();
        if (OperatingSystem.IsWindows()) await InterruptedStartupIsContained();
        await AbruptOwnerExitAndActiveIsolation();
        await AbruptSupervisorExit();
        await RecoveryStopsRecordedSupervisor();
        await RecoveryRejectsUnknownIdentity();
        await WorkspaceCleanupChecks.Run();
        Console.WriteLine("PASS owned processes: pipes, arguments, abrupt death, nested workers, live-owner isolation, identity and recovery");
    }

    private static async Task WindowsExecutableLookup()
    {
        string directory = Path.Combine(Path.GetTempPath(), "dvd lookup checks " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (string executable in new[] { Path.GetFileName(Environment.ProcessPath!), Path.GetRelativePath(Environment.CurrentDirectory, Environment.ProcessPath!) })
            {
                var start = StartInfo("--owned-echo", "resolved-worker");
                start.FileName = executable;
                start.WorkingDirectory = directory;
                start.Environment["PATH"] = "";
                using var child = OwnedProcess.Start(start);
                try
                {
                    child.StandardInput.Close();
                    string output = await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    Require(child.ExitCode == 0 && output.Contains("resolved-worker"), $"Executable {executable} resolves in the caller context despite a different worker directory and empty child PATH");
                    Require(Path.GetFullPath(start.ArgumentList[2]) == Environment.ProcessPath && Path.IsPathFullyQualified(start.ArgumentList[2]), "Supervisor receives the absolute worker path, not a name to resolve in its own directory");
                }
                finally { Stop(child); }
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task InterruptedStartupIsContained()
    {
        string guardPath = Path.Combine(AppContext.BaseDirectory, "dvd-process-guard-startup-test.exe");
        Require(File.Exists(guardPath), "Build the startup test guard with Prepare-ProcessGuard.ps1 -IncludeTests");
        foreach (bool killOwner in new[] { false, true })
        {
            string directory = Path.Combine(Path.GetTempPath(), "dvd-startup-check-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            using var owner = Process.Start(StartInfo("--owned-startup-parent", directory, guardPath))!;
            int guardId = 0, childId = 0;
            try
            {
                await Wait(() => File.Exists(Path.Combine(directory, "suspended-child.pid")));
                guardId = int.Parse(File.ReadAllText(Path.Combine(directory, "startup-guard.pid")));
                childId = int.Parse(File.ReadAllText(Path.Combine(directory, "suspended-child.pid")));
                if (killOwner) { owner.Kill(); await owner.WaitForExitAsync(); }
                else { using var guard = Process.GetProcessById(guardId); guard.Kill(); await guard.WaitForExitAsync(); }
                await Wait(() => Exited(childId) && Exited(guardId));
                Require(killOwner || !owner.HasExited, "Supervisor death during startup leaves the owner intact");
            }
            finally
            {
                Stop(owner);
                foreach (int pid in new[] { guardId, childId }.Where(p => p != 0))
                { try { using var process = Process.GetProcessById(pid); Stop(process); } catch (ArgumentException) { } }
                Directory.Delete(directory, true);
            }
        }
        Console.WriteLine("PASS Windows creation-time containment: owner and supervisor death before worker resume");
    }

    private static async Task PipesAndQuotedArguments()
    {
        const string argument = "a path with spaces \\\"quoted\\\" unicode-\u03bb trailing\\";
        using var child = OwnedProcess.Start(StartInfo("--owned-echo", argument));
        try
        {
            await child.StandardInput.WriteLineAsync("media-input"); child.StandardInput.Close();
            string output = await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Require(child.ExitCode == 0 && output.Replace("\r", "") == argument + "\nmedia-input\n", $"Supervisor preserves arguments, pipes and exit code: code={child.ExitCode}, output={JsonSerializer.Serialize(output)}, error={await child.StandardError.ReadToEndAsync()}");
        }
        finally { Stop(child); }
        using var failed = OwnedProcess.Start(StartInfo("--owned-exit"));
        try
        {
            await failed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Require(failed.ExitCode == 17, "Supervisor preserves nonzero worker exit status");
        }
        finally { Stop(failed); }
    }

    private static async Task AbruptOwnerExitAndActiveIsolation()
    {
        string root = Path.Combine(Path.GetTempPath(), "dvd owned checks " + Guid.NewGuid().ToString("N"));
        string abandoned = Path.Combine(root, Guid.NewGuid().ToString("N")), active = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var crashed = Process.Start(StartInfo("--owned-parent", abandoned))!;
        using var live = Process.Start(StartInfo("--owned-parent", active))!;
        int[] workers = [];
        try
        {
            await Wait(() => WorkersReady(abandoned) && WorkersReady(active));
            workers = new[] { "guard.pid", "worker.pid", "nested-guard.pid", "grandchild.pid" }
                .Select(name => int.Parse(File.ReadAllText(Path.Combine(abandoned, name)))).ToArray();
            crashed.Kill(); await crashed.WaitForExitAsync(); // Deliberately NOT entireProcessTree.
            await Wait(() => workers.All(Exited));
            await Recover(root, Console.WriteLine);
            Require(!Directory.Exists(abandoned), "Crash recovery removes the abandoned workspace");
            Require(Directory.Exists(active) && !live.HasExited, "Concurrent live owner's lease and workers are untouched");
            await live.StandardInput.WriteLineAsync("stop"); await live.StandardInput.FlushAsync();
            await live.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Recover(root, Console.WriteLine);
            Require(!Directory.Exists(active), "Normal owner exit leaves a recoverable workspace");
        }
        finally
        {
            Stop(crashed); Stop(live);
            foreach (int pid in workers) { try { using var p = Process.GetProcessById(pid); Stop(p); } catch (ArgumentException) { } }
            await Recover(root, _ => { });
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task AbruptSupervisorExit()
    {
        string root = Path.Combine(Path.GetTempPath(), "dvd-guard-check-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        using var owner = Process.Start(StartInfo("--owned-parent", directory))!;
        int[] workers = [];
        try
        {
            await Wait(() => WorkersReady(directory));
            workers = new[] { "worker.pid", "nested-guard.pid", "grandchild.pid" }
                .Select(name => int.Parse(File.ReadAllText(Path.Combine(directory, name)))).ToArray();
            using var guard = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(directory, "guard.pid"))));
            guard.Kill(); await guard.WaitForExitAsync();
            await Wait(() => workers.All(Exited));
            Require(!owner.HasExited, "Killing only the supervisor stops its workers without stopping the owner");
        }
        finally
        {
            Stop(owner);
            foreach (int pid in workers) { try { using var p = Process.GetProcessById(pid); Stop(p); } catch (ArgumentException) { } }
            await Recover(root, _ => { });
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task RecoveryStopsRecordedSupervisor()
    {
        string root = Path.Combine(Path.GetTempPath(), "dvd-recovery-check-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        using var workspace = OwnedWorkspace.Create(root, Guid.ParseExact(Path.GetFileName(directory), "N"));
        using var guard = OwnedProcess.Start(StartInfo("--owned-worker", directory));
        int[] workers = [];
        try
        {
            File.WriteAllText(Path.Combine(directory, ".process.json"), JsonSerializer.Serialize(new { Version = 2, Supervisor = OwnedProcess.Identify(guard) }));
            workspace.Dispose();
            WritePid(directory, "guard.pid", guard.Id);
            await Wait(() => WorkersReady(directory));
            workers = new[] { "worker.pid", "nested-guard.pid", "grandchild.pid" }
                .Select(name => int.Parse(File.ReadAllText(Path.Combine(directory, name)))).ToArray();
            // Simulates retirement releasing a lease after normal termination failed.
            await Recover(root, Console.WriteLine);
            await Wait(() => workers.All(Exited));
            Require(guard.HasExited && !Directory.Exists(directory), "Recovery terminates the verified supervisor and removes its abandoned workspace");
        }
        finally
        {
            Stop(guard);
            foreach (int pid in workers) { try { using var p = Process.GetProcessById(pid); Stop(p); } catch (ArgumentException) { } }
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task RecoveryRejectsUnknownIdentity()
    {
        string root = Path.Combine(Path.GetTempPath(), "dvd-ownership-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var self = Process.GetCurrentProcess();
        try
        {
            string Folder() { string d = Path.Combine(root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
            string reused = Folder(), wrong = Folder(), legacy = Folder(), malformed = Folder();
            void Marker(string d, long ticks) => File.WriteAllText(Path.Combine(d, ".process.json"), JsonSerializer.Serialize(new
            { Version = 2, Supervisor = new { Pid = self.Id, StartedUtcTicks = ticks, Executable = OwnedProcess.GuardPath } }));
            Marker(reused, self.StartTime.ToUniversalTime().Ticks - 1);
            Marker(wrong, self.StartTime.ToUniversalTime().Ticks);
            File.WriteAllText(Path.Combine(malformed, ".process.json"), "broken");
            await Recover(root, _ => { });
            Require(!Directory.Exists(reused), "PID reuse cannot target the replacement process");
            Require(Directory.Exists(wrong) && !self.HasExited, "Matching PID/time with wrong executable is retained, never killed");
            Require(Directory.Exists(legacy) && Directory.Exists(malformed), "Missing or malformed ownership is not guessed");
            string retried;
            using (var workspace = OwnedWorkspace.Create(root, Guid.NewGuid()))
            {
                retried = workspace.DirectoryPath;
                await Recover(root, _ => { }); Require(Directory.Exists(retried), "Locked workspace is deferred");
            }
            await Recover(root, _ => { }); Require(!Directory.Exists(retried), "Deferred workspace is retried on the next sweep");
        }
        finally { Directory.Delete(root, true); }
    }
    private static async Task Recover(string root, Action<string> report)
    {
        foreach (string directory in Directory.GetDirectories(root))
        {
            using var workspace = OwnedWorkspace.TryRecover(root, directory, report);
            if (workspace is not null) await workspace.CleanupAsync(report);
        }
    }

    private static void WritePid(string directory, string name, int pid)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path + ".tmp", pid.ToString());
        File.Move(path + ".tmp", path);
    }
    private static bool WorkersReady(string directory) =>
        new[] { "guard.pid", "worker.pid", "nested-guard.pid", "grandchild.pid" }.All(name => File.Exists(Path.Combine(directory, name)));

    private static bool Exited(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return true;
            // Container PID 1 may defer reaping adopted zombies; they hold no streams/resources.
            if (OperatingSystem.IsLinux()) return File.ReadAllText($"/proc/{pid}/stat").Split(')')[1].TrimStart().StartsWith("Z ");
            return false;
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidOperationException) { return true; }
    }
    private static void Stop(Process p) { try { if (!p.HasExited) { p.Kill(true); p.WaitForExit(5000); } } catch (InvalidOperationException) { } }
    private static async Task Wait(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready()) await Task.Delay(50, timeout.Token);
    }
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
