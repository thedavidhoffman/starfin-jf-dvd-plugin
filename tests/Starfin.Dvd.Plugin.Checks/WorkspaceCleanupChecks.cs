using System.Diagnostics;
using Starfin.Dvd;

static class WorkspaceCleanupChecks
{
    public static async Task Run()
    {
        await FailedAcquisitionCannotDeleteLiveOutput();
        await CompletedCleanupCannotAffectReusedId();
        await PartialDeletionSurvivesRecovery();
        await FailedRenamePreservesOwnership();
        await MissingMetadataInDeletionStateStillRecovers();
        await UnusedLeaseRecoveryHonorsActiveCreators();
        await SlowRetirementDoesNotBlockOtherWork();
        await ShutdownDrainsRetirement();
        Console.WriteLine("PASS workspace ownership: failed acquisition, rename/deletion failures, interrupted deletion, lease recovery, concurrent cleanup and shutdown");
    }

    private static async Task FailedAcquisitionCannotDeleteLiveOutput()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        using var active = OwnedWorkspace.Create(fixture.Root, id);
        string media = Path.Combine(active.DirectoryPath, "segment.ts");
        File.WriteAllText(media, "active output");
        bool rejected = false;
        try { using var intruder = OwnedWorkspace.Create(fixture.Root, id); }
        catch (IOException) { rejected = true; }
        Require(rejected, "A second creator cannot acquire the live workspace");
        using var recovered = OwnedWorkspace.TryRecover(fixture.Root, active.DirectoryPath, _ => { });
        Require(recovered is null, "Recovery cannot obtain a live owner's cleanup authority");
        using var coordinator = new WorkspaceCleanupCoordinator();
        coordinator.RegisterRoot(fixture.Root, Console.WriteLine);
        await coordinator.SweepAsync();
        Require(File.ReadAllText(media) == "active output" && File.Exists(Path.Combine(active.DirectoryPath, ".process.json")),
            "Failed acquisition and background recovery preserve active media and ownership metadata");
    }

    private static async Task PartialDeletionSurvivesRecovery()
    {
        // Windows denies deletion of an open file; Unix permits it. On Linux,
        // a nonempty protected directory is tested separately through tombstones.
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var workspace = OwnedWorkspace.Create(fixture.Root, Guid.NewGuid());
        string tombstone;
        try
        {
            string media = Path.Combine(workspace.DirectoryPath, "segment.ts");
            File.WriteAllText(media, "locked media");
            // Simulate a file reader opening after cleanup committed its rename.
            tombstone = Path.Combine(fixture.Root, ".deleting-" + Path.GetFileName(workspace.DirectoryPath));
            Directory.Move(workspace.DirectoryPath, tombstone);
        }
        finally { workspace.Dispose(); }
        using (var held = new FileStream(Path.Combine(tombstone, "segment.ts"), FileMode.Open, FileAccess.Read, FileShare.None))
        using (var cleanup = OwnedWorkspace.TryRecover(fixture.Root, tombstone, Console.WriteLine)!)
        {
            Require(!await cleanup.CleanupAsync(Console.WriteLine), "Locked media defers recursive deletion");
            Require(Directory.Exists(tombstone), "Failed cleanup retains its durable deletion state");
            Require(!File.Exists(Path.Combine(tombstone, ".process.json")), "Partial deletion actually removed the JSON before the locked media failed");
        }
        using var retry = OwnedWorkspace.TryRecover(fixture.Root, tombstone, Console.WriteLine);
        Require(retry is not null && await retry.CleanupAsync(Console.WriteLine), "A fresh owner retries partially deleted output after unlocking");
        Require(!Directory.Exists(tombstone), "Recovery removes all remaining partial output");
    }

    private static async Task MissingMetadataInDeletionStateStillRecovers()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        string directory;
        using (var workspace = OwnedWorkspace.Create(fixture.Root, id))
        {
            directory = Path.Combine(fixture.Root, ".deleting-" + Path.GetFileName(workspace.DirectoryPath));
            Directory.Move(workspace.DirectoryPath, directory);
        }
        File.Delete(Path.Combine(directory, ".process.json"));
        File.Delete(Path.Combine(fixture.Root, ".lease-" + id.ToString("N")));
        File.WriteAllText(Path.Combine(directory, "remaining.ts"), "partial cleanup after crash");
        using var recovered = OwnedWorkspace.TryRecover(fixture.Root, directory, Console.WriteLine);
        Require(recovered is not null && await recovered.CleanupAsync(Console.WriteLine), "Tombstones recover after both metadata and lease files were deleted");
        Require(!Directory.Exists(directory), "Interrupted cleanup leaves no orphan directory");
    }

    private static async Task CompletedCleanupCannotAffectReusedId()
    {
        using var fixture = new Fixture();
        var id = Guid.NewGuid();
        using var old = OwnedWorkspace.Create(fixture.Root, id);
        Require(await old.CleanupAsync(Console.WriteLine), "Original workspace cleanup succeeds");
        using var replacement = OwnedWorkspace.Create(fixture.Root, id);
        string media = Path.Combine(replacement.DirectoryPath, "segment.ts");
        File.WriteAllText(media, "replacement output");
        Require(await old.CleanupAsync(Console.WriteLine), "Repeated cleanup is idempotent after ID reuse");
        using var recovered = OwnedWorkspace.TryRecover(fixture.Root, replacement.DirectoryPath, Console.WriteLine);
        Require(recovered is null && File.ReadAllText(media) == "replacement output", "Repeated old cleanup cannot unlink the replacement owner's lease or output");
    }

    private static async Task FailedRenamePreservesOwnership()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        string directory;
        using (var workspace = OwnedWorkspace.Create(fixture.Root, Guid.NewGuid()))
        {
            directory = workspace.DirectoryPath;
            string media = Path.Combine(directory, "segment.ts");
            File.WriteAllText(media, "held before rename");
            using var held = new FileStream(media, FileMode.Open, FileAccess.Read, FileShare.None);
            Require(!await workspace.CleanupAsync(Console.WriteLine), "An open media reader defers the deletion-state transition");
            Require(File.Exists(Path.Combine(directory, ".process.json")), "Failed rename preserves recoverable process identity");
        }
        using var recovered = OwnedWorkspace.TryRecover(fixture.Root, directory, Console.WriteLine);
        Require(recovered is not null && await recovered.CleanupAsync(Console.WriteLine), "Recovery retries a previously blocked rename");
    }

    private static async Task UnusedLeaseRecoveryHonorsActiveCreators()
    {
        using var fixture = new Fixture();
        using var coordinator = new WorkspaceCleanupCoordinator();
        string orphan = Path.Combine(fixture.Root, ".lease-" + Guid.NewGuid().ToString("N"));
        string active = Path.Combine(fixture.Root, ".lease-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(orphan, "");
        using (var lease = new FileStream(active, FileMode.CreateNew, FileAccess.ReadWrite,
            OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None))
        {
            coordinator.RegisterRoot(fixture.Root, Console.WriteLine);
            await coordinator.SweepAsync();
            Require(!File.Exists(orphan) && File.Exists(active), "Recovery removes unused lease files but preserves a creator before directory publication");
        }
        await coordinator.SweepAsync();
        Require(!File.Exists(active), "An abandoned pre-creation lease is recovered on the next sweep");
    }

    private static async Task SlowRetirementDoesNotBlockOtherWork()
    {
        using var fixture = new Fixture();
        using var coordinator = new WorkspaceCleanupCoordinator();
        coordinator.RegisterRoot(fixture.Root, Console.WriteLine);
        var slow = OwnedWorkspace.Create(fixture.Root, Guid.NewGuid());
        var fast = OwnedWorkspace.Create(fixture.Root, Guid.NewGuid());
        string fastPath = fast.DirectoryPath;
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = Stopwatch.StartNew();
        coordinator.Retire(slow, Console.WriteLine, drain.Task);
        coordinator.Retire(fast, Console.WriteLine);
        coordinator.Retire(fast, Console.WriteLine); // Duplicate retirement is harmless.
        Require(clock.Elapsed < TimeSpan.FromSeconds(1), "Retirement returns without waiting for observers or filesystem cleanup");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            while (Directory.Exists(fastPath)) await Task.Delay(10, timeout.Token);
            Require(!drain.Task.IsCompleted, "A slow cleanup does not block a second workspace");
        }
        finally { drain.TrySetResult(); }
        await coordinator.SweepAsync();
        Require(Directory.GetFileSystemEntries(fixture.Root).Length == 0, "Coordinator drains both workspaces and lease files without duplicate cleanup");
    }

    private static async Task ShutdownDrainsRetirement()
    {
        using var fixture = new Fixture();
        using var coordinator = new WorkspaceCleanupCoordinator();
        coordinator.RegisterRoot(fixture.Root, Console.WriteLine);
        var workspace = OwnedWorkspace.Create(fixture.Root, Guid.NewGuid());
        coordinator.Retire(workspace, Console.WriteLine);
        await Task.Run(coordinator.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Require(Directory.GetFileSystemEntries(fixture.Root).Length == 0, "Shutdown drains accepted retirement before disposing its leases");
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dvd-cleanup-check-" + Guid.NewGuid().ToString("N"));
        public Fixture() => Directory.CreateDirectory(Root);
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
