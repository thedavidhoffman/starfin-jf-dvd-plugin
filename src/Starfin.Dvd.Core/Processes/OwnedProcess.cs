using System.Diagnostics;
using System.Globalization;

namespace Starfin.Dvd;

/// <summary>Starts a worker behind the private owner-death supervisor, preserving its standard streams.</summary>
public static class OwnedProcess
{
    public sealed record Identity(int Pid, long StartedUtcTicks, string Executable);

    public static Identity Identify(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks, Path.GetFullPath(GuardPath));

    public static async Task<bool> StopAsync(Process process, Action<string> report, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (InvalidOperationException) { return true; } // Never started or already reaped.
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or TimeoutException)
        { report("DVD worker termination deferred: " + e.Message); return false; }
    }

    public static async Task<bool> StopRecordedAsync(Identity identity, Action<string> report, CancellationToken cancellationToken = default)
    {
        try
        {
            using var process = Process.GetProcessById(identity.Pid);
            if (process.StartTime.ToUniversalTime().Ticks != identity.StartedUtcTicks) return true;
            string? executable = process.MainModule?.FileName;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (executable is null || !Path.GetFullPath(executable).Equals(identity.Executable, comparison) ||
                !Path.GetFileName(executable).Equals(OperatingSystem.IsWindows() ? "dvd-process-guard.exe" : "dvd-process-guard", comparison))
            { report($"Workspace process identity mismatch; retained PID {identity.Pid}."); return false; }
            return await StopAsync(process, report, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception e) { report("Workspace process recovery deferred: " + e.Message); return false; }
    }

    public static string GuardPath
    {
        get
        {
            string name = OperatingSystem.IsWindows() ? "dvd-process-guard.exe" : "dvd-process-guard";
            string root = Path.GetDirectoryName(typeof(OwnedProcess).Assembly.Location)!;
            string local = Path.Combine(root, name);
            return File.Exists(local) ? local : Path.Combine(root, "dvdnav", name);
        }
    }

    public static Process Start(ProcessStartInfo start)
    {
        var process = new Process { StartInfo = start };
        try { Start(process); return process; }
        catch { process.Dispose(); throw; }
    }

    public static void Start(Process process)
    {
        var start = process.StartInfo;
        if (start.UseShellExecute || start.Arguments.Length != 0)
            throw new ArgumentException("Owned workers require ArgumentList and UseShellExecute=false.");
        string guard = GuardPath;
        if (!File.Exists(guard)) throw new FileNotFoundException("DVD process supervisor is missing; install the complete plugin package.", guard);
        string executable = OperatingSystem.IsWindows() ? ResolveWindowsExecutable(start.FileName) : ResolveUnixExecutable(start.FileName);
        string[] arguments = start.ArgumentList.ToArray();
        using var owner = Process.GetCurrentProcess();
        start.FileName = guard; start.ArgumentList.Clear();
        start.ArgumentList.Add(owner.Id.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(owner.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(executable);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        if (!process.Start()) throw new IOException("DVD process supervisor did not start.");
    }

    private static string ResolveUnixExecutable(string executable)
    {
        if (Path.IsPathFullyQualified(executable)) return executable;
        // Resolve explicit relative paths before the supervisor inherits the
        // worker directory. Match Process.Start's application-directory then
        // caller-directory lookup; bare names retain execvp PATH lookup.
        string? application = Path.GetDirectoryName(Environment.ProcessPath);
        if (application is not null)
        {
            string candidate = Path.GetFullPath(Path.Combine(application, executable));
            if (File.Exists(candidate)) return candidate;
        }
        string local = Path.GetFullPath(executable);
        if (File.Exists(local) || executable.Contains(Path.DirectorySeparatorChar)) return local;
        return executable;
    }

    private static string ResolveWindowsExecutable(string executable)
    {
        // CreateProcess searches the launching application's directory first. The
        // supervisor lives elsewhere and also inherits the worker's working
        // directory, so it must receive a path resolved in the original caller.
        if (Path.IsPathFullyQualified(executable)) return executable;
        if (executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar))
            return Path.GetFullPath(executable);
        string file = !Path.HasExtension(executable) && !executable.EndsWith('.') ? executable + ".exe" : executable;
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        IEnumerable<string> directories = new[]
        {
            Path.GetDirectoryName(Environment.ProcessPath!)!, Environment.CurrentDirectory,
            Environment.SystemDirectory, Path.Combine(windows, "System"), windows
        }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        foreach (string directory in directories)
        {
            string candidate = Path.GetFullPath(Path.Combine(directory.Trim().Trim('"'), file));
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("DVD worker executable could not be found in the caller's executable search path.", executable);
    }
}
