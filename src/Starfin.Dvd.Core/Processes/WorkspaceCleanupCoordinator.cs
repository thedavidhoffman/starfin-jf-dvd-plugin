using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Starfin.Dvd;

/// <summary>Two bounded workers perform retirement; one scheduler discovers and retries abandoned output.</summary>
public sealed class WorkspaceCleanupCoordinator : IDisposable
{
    private sealed class Pending(OwnedWorkspace workspace, Action<string> report, Task? observers)
    {
        public OwnedWorkspace Workspace { get; } = workspace;
        public Action<string> Report { get; } = report;
        public Task? Observers { get; } = observers;
        public bool Queued;
        public TaskCompletionSource Attempt = NewCompletion();
    }
    private readonly ConcurrentDictionary<string, Action<string>> roots = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly ConcurrentDictionary<OwnedWorkspace, Pending> pending = new();
    private readonly Channel<Pending> jobs = Channel.CreateUnbounded<Pending>();
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private TaskCompletionSource nextSweep = NewCompletion();
    private readonly Task scheduler;
    private readonly Task[] workers;
    private bool disposed;

    public WorkspaceCleanupCoordinator()
    {
        workers = [Task.Run(ConsumeAsync), Task.Run(ConsumeAsync)];
        scheduler = Task.Run(ScheduleAsync);
    }

    public void RegisterRoot(string root, Action<string> report)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); roots[root] = report; Signal(); }
    }

    public void Retire(OwnedWorkspace workspace, Action<string> report, Task? observers = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!workspace.Retire()) return;
            var item = new Pending(workspace, report, observers);
            pending.TryAdd(workspace, item);
            Queue(item); // New retirement need not wait for a slow recovery scan.
        }
    }

    // An observable maintenance boundary, including work already queued.
    public Task SweepAsync()
    {
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); var task = nextSweep.Task; Signal(); return task; }
    }

    private static TaskCompletionSource NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Signal() { if (wake.CurrentCount == 0) { try { wake.Release(); } catch (SemaphoreFullException) { } } }
    private void Queue(Pending item)
    {
        // All queue state transitions run under gate, never filesystem/process work.
        if (item.Queued) return;
        item.Queued = true; item.Attempt = NewCompletion();
        jobs.Writer.TryWrite(item);
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var item in jobs.Reader.ReadAllAsync(stopping.Token).ConfigureAwait(false))
            {
                bool complete = false;
                try { complete = await item.Workspace.CleanupAsync(item.Report, item.Observers, stopping.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                catch (Exception e) { Report(item.Report, "DVD cleanup deferred: " + e.Message); }
                finally
                {
                    lock (gate)
                    {
                        if (complete) { pending.TryRemove(item.Workspace, out _); item.Workspace.Dispose(); }
                        item.Queued = false;
                        item.Attempt.TrySetResult();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    private async Task ScheduleAsync()
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await wake.WaitAsync(TimeSpan.FromSeconds(10), stopping.Token).ConfigureAwait(false);
                TaskCompletionSource completion;
                lock (gate) { completion = nextSweep; nextSweep = NewCompletion(); }
                try
                {
                    Discover();
                    Task[] attempts;
                    lock (gate)
                    {
                        foreach (var item in pending.Values) Queue(item);
                        attempts = pending.Values.Select(p => p.Attempt.Task).ToArray();
                    }
                    await Task.WhenAll(attempts).WaitAsync(stopping.Token).ConfigureAwait(false);
                    completion.TrySetResult();
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                { completion.TrySetCanceled(); throw; }
                catch (Exception e)
                {
                    foreach (var report in roots.Values) Report(report, "DVD cleanup scan deferred: " + e.Message);
                    completion.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { lock (gate) nextSweep.TrySetCanceled(); }
    }

    private void Discover()
    {
        var held = pending.Keys.Select(w => w.DirectoryPath).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (root, report) in roots)
        {
            try
            {
                foreach (string directory in Directory.GetDirectories(root))
                {
                    if (held.Contains(directory)) continue;
                    var workspace = OwnedWorkspace.TryRecover(root, directory, report);
                    if (workspace is not null)
                    {
                        lock (gate) { var item = new Pending(workspace, report, null); pending.TryAdd(workspace, item); Queue(item); }
                    }
                }
                foreach (string lease in Directory.GetFiles(root, ".lease-*")) OwnedWorkspace.PruneUnusedLease(root, lease);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Report(report, "DVD workspace scan deferred: " + e.Message); }
        }
    }

    private static void Report(Action<string> report, string message)
    { try { report(message); } catch { /* Logging must not prevent resource retirement. */ } }

    public void Dispose()
    {
        Task drain;
        lock (gate) { if (disposed) return; disposed = true; drain = nextSweep.Task; Signal(); }
        try { drain.Wait(TimeSpan.FromSeconds(15)); }
        catch (AggregateException) { }
        finally { stopping.Cancel(); jobs.Writer.TryComplete(); }
        var finish = FinishShutdownAsync();
        finish.Wait(TimeSpan.FromSeconds(5));
    }

    private async Task FinishShutdownAsync()
    {
        await Task.WhenAll([scheduler, .. workers]).ConfigureAwait(false);
        foreach (var item in pending.Values) item.Workspace.Dispose();
        pending.Clear();
        wake.Dispose(); stopping.Dispose();
    }
}
