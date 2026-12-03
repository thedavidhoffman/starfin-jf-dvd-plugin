using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Microsoft.Extensions.Hosting;
using Starfin.Dvd.Plugin.Configuration;

namespace Starfin.Dvd.Plugin.Import;

public sealed class LibraryScanner(LibraryStore store, ImportPaths paths, OperationLog log,
    DvdFfmpegDiscovery discovery, MetadataService? metadata = null, DvdEncodingSettings? encodingSettings = null) : IHostedService
{
    private readonly object _gate = new();
    private CancellationTokenSource? _cancel;
    private Task? _worker;
    private bool _stopping;
    private ScanStatus _status = ScanStatus.Idle;
    public ScanStatus Status { get { lock (_gate) return _status; } }
    private void Set(Func<ScanStatus, ScanStatus> change) { lock (_gate) _status = change(_status); }

    public ScanStatus Start(Guid libraryId)
    {
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("Jellyfin is stopping.");
            if (_worker is { IsCompleted: false }) throw new InvalidOperationException("Another scan is already running.");
            var library = store.BeginScan(libraryId);
            _cancel?.Dispose();
            _cancel = new CancellationTokenSource();
            _status = new(Guid.NewGuid(), libraryId, "running", "Starting scan", 0, 0, 0, 0, 0, null, null, DateTimeOffset.UtcNow, null);
            _worker = Task.Run(() => RunAsync(library, _cancel.Token));
            return _status;
        }
    }

    public void Cancel(Guid jobId)
    {
        lock (_gate)
        {
            if (!_status.Running || _status.JobId != jobId) throw new InvalidOperationException("That scan is no longer running.");
            _status = _status with { State = "cancelling", Stage = "Cancelling scan" };
            _cancel?.Cancel();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Interrupted generations are never catalog-visible; cleanup is limited to plugin-owned directories.
        try
        {
            new ScanGenerations(store, paths, log).Recover();
            var catalog = store.Read();
            if (catalog.Libraries.SelectMany(x => x.Discs).Any(x => x.State == "scanning"))
            {
                store.Update(c =>
                {
                    foreach (var disc in c.Libraries.SelectMany(x => x.Discs).Where(x => x.State == "scanning"))
                    { disc.State = "interrupted"; disc.Error = "The server stopped during processing. Scan again to retry."; }
                });
                log.Write("WARN", "Recovered interrupted scan; retained previous published results. Scan again to retry.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { log.Write("ERROR", "Import startup recovery: " + e.Message); }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task? worker;
        lock (_gate) { _stopping = true; _cancel?.Cancel(); worker = _worker; }
        if (worker is not null) await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync(LibraryRecord library, CancellationToken cancellationToken)
    {
        log.Write("INFO", "Library scan started", library.Id, libraryName: library.Name);
        try
        {
            var reader = await discovery.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (reader.State != "ready" || reader.Path is null) throw new IOException(reader.Message);
            Set(s => s with { Stage = "Finding ISO files" });
            var inventory = FindIsos(library.Path, library.Id, library.Name, cancellationToken);
            Set(s => s with { Total = inventory.Sources.Count });
            await CommitDiscoveryAsync(library, inventory, cancellationToken).ConfigureAwait(false);
            var discScanner = new DiscScanner(store, paths, log, encodingSettings, Set);
            var attemptedTitles = new HashSet<Guid>();
            foreach (var source in inventory.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var disc = await discScanner.ProcessAsync(library, source, reader.Path, cancellationToken).ConfigureAwait(false);
                if (metadata is not null && disc.State == "ready")
                {
                    Set(s => s with { Stage = "Matching metadata and artwork" });
                    try { await metadata.EnsureAsync(library.Id, disc.Id, cancellationToken, attemptedTitles).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception e) { log.Write("WARN", "Metadata lookup failed; DVD remains usable: " + e.Message, library.Id, disc.Id, disc.Name, library.Name); }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            store.Update(c => c.Libraries.Single(x => x.Id == library.Id).LastScanUtc = DateTimeOffset.UtcNow);
            bool complete = inventory.Complete;
            Set(s => s with { State = s.Failed > 0 || !complete ? "completed-with-errors" : "completed",
                Stage = complete ? "Scan complete" : "Scan complete; some folders could not be read", FinishedUtc = DateTimeOffset.UtcNow });
            var result = Status;
            log.Write("INFO", $"Library scan complete: {result.Imported} imported, {result.Skipped} skipped, {result.Failed} failed; enumeration complete={complete}", library.Id, libraryName: library.Name);
        }
        catch (OperationCanceledException)
        {
            Set(s => s with { State = "cancelled", Stage = "Scan cancelled", FinishedUtc = DateTimeOffset.UtcNow });
            log.Write("WARN", "Library scan cancelled", library.Id, libraryName: library.Name);
        }
        catch (Exception e)
        {
            Set(s => s with { State = "failed", Stage = e.Message, FinishedUtc = DateTimeOffset.UtcNow });
            log.Write("ERROR", "Library scan failed: " + e.Message, library.Id, libraryName: library.Name);
        }
        finally { store.EndScan(); }
    }

    internal async Task CommitDiscoveryAsync(LibraryRecord library, IsoScanInventory inventory, CancellationToken token)
    {
        var detected = DvdTitleGrouping.FindCollectionFolders(inventory.RelativePaths).Where(inventory.IsFullyVerified).ToArray();
        var newlyMissing = new List<DiscRecord>();
        using (var lease = metadata is null ? null : await metadata.LockLibraryAsync(library.Id, token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            store.Update(c =>
            {
                var saved = c.Libraries.Single(x => x.Id == library.Id);
                var collections = DvdTitleGrouping.ReadCollectionFolders(saved);
                collections.UnionWith(detected);
                saved.CollectionFolders = collections.Order(ImportPaths.PathComparer).ToList();

                // Only paths covered by discovery can be confirmed missing.
                foreach (var disc in saved.Discs.Where(disc => disc.State != "missing" && inventory.IsConfirmedMissing(disc.RelativePath)))
                {
                    disc.State = "missing";
                    disc.Error = "ISO not found in this scan; generated assets retained.";
                    newlyMissing.Add(disc);
                }
            });
        }
        foreach (var disc in newlyMissing)
            log.Write("INFO", "ISO missing; removed from client library; generated assets retained: " + disc.RelativePath,
                library.Id, disc.Id, disc.Name, library.Name);
    }

    private IsoScanInventory FindIsos(string root, Guid libraryId, string libraryName, CancellationToken token)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Library folder is unavailable: " + root);
        var folders = new Stack<string>();
        folders.Push(root);
        var files = new List<string>();
        var unverified = new HashSet<string>(ImportPaths.PathComparer);
        while (folders.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Library scan cannot enumerate a linked folder: " + folder);
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        unverified.Add(Path.GetRelativePath(root, entry.FullName));
                        log.Write("WARN", "Skipped linked path: " + entry.FullName, libraryId, libraryName: libraryName);
                        continue;
                    }
                    if (entry is DirectoryInfo) folders.Push(entry.FullName);
                    else if (entry.Extension.Equals(".iso", StringComparison.OrdinalIgnoreCase)) files.Add(entry.FullName);
                }
            }
            catch (Exception e) when (!string.Equals(folder, root, ImportPaths.PathComparison) && (e is IOException or UnauthorizedAccessException))
            {
                unverified.Add(Path.GetRelativePath(root, folder));
                log.Write("ERROR", $"Cannot enumerate {folder}: {e.Message}", libraryId, libraryName: libraryName);
            }
        }
        files.Sort(ImportPaths.PathComparer);
        return new(files.Select(file => IsoScanSource.FromPath(root, file)).ToArray(), unverified);
    }
}
