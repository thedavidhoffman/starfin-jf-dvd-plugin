using System.Diagnostics;
using System.Text.Json;

namespace Starfin.Dvd;

/// <summary>A lease is the authority to launch workers and retire their output.</summary>
public sealed class OwnedWorkspace : IDisposable
{
    private const string DeletingPrefix = ".deleting-";
    private sealed record Ownership(int Version, OwnedProcess.Identity? Supervisor);
    private readonly FileStream lease;
    private readonly string root;
    private readonly string id;
    private OwnedProcess.Identity? recorded;
    private Process? process;
    private bool deleting;
    private bool disposed;
    private bool completed;
    private int retired;
    private int transferred;
    private readonly SemaphoreSlim cleanupGate = new(1, 1);
    public string DirectoryPath { get; private set; }

    private OwnedWorkspace(string root, string directory, string id, FileStream lease, bool deleting)
    { this.root = root; DirectoryPath = directory; this.id = id; this.lease = lease; this.deleting = deleting; }

    public static OwnedWorkspace Create(string root, Guid id)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        string key = id.ToString("N");
        string directory = Path.Combine(root, key);
        // Keep the lease outside the payload: Windows cannot reliably rename a
        // directory containing open files, even when those files share deletion.
        var lease = OpenLease(root, key);
        if (Directory.Exists(directory) || Directory.Exists(Path.Combine(root, DeletingPrefix + key)))
        { lease.Dispose(); throw new IOException("DVD workspace already exists: " + directory); }
        var workspace = new OwnedWorkspace(root, directory, key, lease, false);
        try { Directory.CreateDirectory(directory); workspace.WriteOwnership(); return workspace; }
        catch
        {
            try { if (Directory.Exists(directory)) workspace.BeginDeletion(); }
            finally { workspace.Dispose(); }
            throw;
        }
    }

    private static FileStream OpenLease(string root, string id) =>
        new(Path.Combine(root, ".lease-" + id), FileMode.OpenOrCreate, FileAccess.ReadWrite,
            OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);

    internal static void PruneUnusedLease(string root, string path)
    {
        // A crash before directory creation or after deletion can leave only this
        // zero-byte lock file. Its exclusive lease also serializes new creators.
        string name = Path.GetFileName(path);
        if (!name.StartsWith(".lease-", StringComparison.Ordinal) || !Guid.TryParseExact(name[7..], "N", out _)) return;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            string id = name[7..];
            using var lease = OpenLease(root, id);
            if (!Directory.Exists(Path.Combine(root, id)) && !Directory.Exists(Path.Combine(root, DeletingPrefix + id)))
                File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Active creator or another sweep.
    }

    public Process Start(ProcessStartInfo start)
    {
        var child = new Process { StartInfo = start };
        try { Start(child); return child; }
        catch { if (!ReferenceEquals(process, child)) child.Dispose(); throw; }
    }

    public void Start(Process child)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (process is not null || deleting || Volatile.Read(ref retired) != 0)
            throw new InvalidOperationException("Workspace cannot launch another supervisor.");
        process = child; // Retain ownership even when launch or metadata publication fails.
        OwnedProcess.Start(child);
        recorded = OwnedProcess.Identify(child);
        WriteOwnership();
    }

    private void WriteOwnership()
    {
        string marker = Path.Combine(DirectoryPath, ".process.json");
        File.WriteAllText(marker + ".tmp", JsonSerializer.Serialize(new Ownership(2, recorded)));
        File.Move(marker + ".tmp", marker, true);
    }

    internal bool Retire()
    {
        Interlocked.Exchange(ref retired, 1);
        return Interlocked.Exchange(ref transferred, 1) == 0;
    }

    public static OwnedWorkspace? TryRecover(string root, string directory, Action<string> report)
    {
        FileStream? lease = null;
        try
        {
            root = Path.GetFullPath(root);
            directory = Path.GetFullPath(directory);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetDirectoryName(directory), Path.TrimEndingDirectorySeparator(root), comparison) ||
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return null;
            string name = Path.GetFileName(directory);
            bool deleting = name.StartsWith(DeletingPrefix, StringComparison.Ordinal);
            string id = deleting ? name[DeletingPrefix.Length..] : name;
            if (!Guid.TryParseExact(id, "N", out _)) return null;
            if (!deleting && !File.Exists(Path.Combine(directory, ".process.json"))) return null;
            lease = OpenLease(root, id);
            if (!Directory.Exists(directory)) return null;
            Ownership? ownership = null;
            if (!deleting)
            {
                string marker = Path.Combine(directory, ".process.json");
                if (!File.Exists(marker)) return null; // Unknown legacy output is never adopted.
                ownership = JsonSerializer.Deserialize<Ownership>(File.ReadAllText(marker));
                if (ownership is not { Version: 2 }) { report("Unknown workspace ownership: " + directory); return null; }
                if (ownership.Supervisor is { } identity &&
                    (identity.Pid <= 0 || identity.StartedUtcTicks <= 0 || string.IsNullOrWhiteSpace(identity.Executable)))
                    throw new JsonException("Incomplete supervisor identity.");
            }
            var workspace = new OwnedWorkspace(root, directory, id, lease, deleting) { recorded = ownership?.Supervisor, retired = 1 };
            lease = null; // Transfer exclusive ownership to the returned object.
            return workspace;
        }
        catch (IOException) { return null; } // Live owner or concurrent rename/deletion.
        catch (Exception e) when (e is UnauthorizedAccessException or JsonException)
        { report($"Workspace recovery deferred: {directory}: {e.Message}"); return null; }
        finally { lease?.Dispose(); }
    }

    public async Task<bool> CleanupAsync(Action<string> report, Task? observers = null, CancellationToken cancellationToken = default)
    {
        await cleanupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (completed) return true;
            Interlocked.Exchange(ref retired, 1);
            if (!deleting)
            {
                bool stopped = process is not null
                    ? await OwnedProcess.StopAsync(process, report, cancellationToken).ConfigureAwait(false)
                    : recorded is null || await OwnedProcess.StopRecordedAsync(recorded, report, cancellationToken).ConfigureAwait(false);
                if (!stopped) return false;
                if (observers is not null)
                {
                    try { await observers.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception e) { report("DVD output drain deferred: " + e.Message); }
                }
                BeginDeletion();
                process?.Dispose(); process = null;
            }
            // A tombstone directory itself is the durable cleanup record. Even if
            // recursive deletion removes the JSON and then fails, recovery resumes.
            if (Directory.Exists(DirectoryPath) && HasLinks(DirectoryPath)) { report("Workspace contains a link; retained: " + DirectoryPath); return false; }
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true);
            // Unlink while holding the lease and after all payload operations. A
            // later creator may reuse the ID only after this deletion is complete.
            File.Delete(Path.Combine(root, ".lease-" + id));
            completed = true;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { report($"Workspace cleanup deferred: {DirectoryPath}: {e.Message}"); return false; }
        finally { cleanupGate.Release(); }
    }

    private void BeginDeletion()
    {
        string target = Path.Combine(root, DeletingPrefix + id);
        Directory.Move(DirectoryPath, target);
        DirectoryPath = target;
        deleting = true;
    }

    private static bool HasLinks(string directory)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
            if ((attributes & FileAttributes.Directory) != 0 && HasLinks(entry)) return true;
        }
        return false;
    }

    // Coordinator owns disposal after retirement; disposal alone never deletes files.
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        process?.Dispose(); lease.Dispose();
    }
}
