using System.Security.Cryptography;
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
            Directory.CreateDirectory(paths.Root);
            Directory.CreateDirectory(paths.Scratch);
            foreach (string directory in Directory.EnumerateDirectories(paths.Scratch))
                ImportPaths.DeleteOwnedDirectory(directory, paths.Scratch);
            string staging = Path.Combine(paths.Root, "staging");
            if (Directory.Exists(staging)) ImportPaths.DeleteOwnedDirectory(staging, paths.Root);
            var catalog = store.Read();
            foreach (var disc in catalog.Libraries.SelectMany(x => x.Discs)) CleanupGenerations(disc);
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
            var (files, complete) = FindIsos(library.Path, library.Id, library.Name, cancellationToken);
            Set(s => s with { Total = files.Count });
            var attemptedTitles = new HashSet<Guid>();
            foreach (string file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ProcessDiscAsync(library, file, reader.Path, cancellationToken).ConfigureAwait(false);
                if (metadata is not null)
                {
                    var relative = Path.GetRelativePath(library.Path, file);
                    var disc = store.Read().Libraries.Single(l => l.Id == library.Id).Discs
                        .FirstOrDefault(d => string.Equals(d.RelativePath, relative, ImportPaths.PathComparison));
                    if (disc is { State: "ready" })
                    {
                        Set(s => s with { Stage = "Matching metadata and artwork" });
                        try { await metadata.EnsureAsync(library.Id, disc.Id, cancellationToken, attemptedTitles).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (Exception e) { log.Write("WARN", "Metadata lookup failed; DVD remains usable: " + e.Message, library.Id, disc.Id, disc.Name, library.Name); }
                    }
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var found = files.Select(f => Path.GetRelativePath(library.Path, f)).ToHashSet(ImportPaths.PathComparer);
            var newlyMissing = new List<DiscRecord>();
            store.Update(c =>
            {
                var saved = c.Libraries.Single(x => x.Id == library.Id);
                saved.LastScanUtc = DateTimeOffset.UtcNow;
                // A failed enumeration is not evidence that anything was removed.
                if (complete)
                    foreach (var disc in saved.Discs.Where(x => !found.Contains(x.RelativePath)))
                    {
                        if (disc.State != "missing") newlyMissing.Add(disc);
                        disc.State = "missing"; disc.Error = "ISO not found in this scan; generated assets retained.";
                    }
            });
            foreach (var disc in newlyMissing)
                log.Write("INFO", "ISO missing; removed from client library; generated assets retained: " + disc.RelativePath,
                    library.Id, disc.Id, disc.Name, library.Name);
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

    private (List<string> Files, bool Complete) FindIsos(string root, Guid libraryId, string libraryName, CancellationToken token)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Library folder is unavailable: " + root);
        var folders = new Stack<string>();
        folders.Push(root);
        var files = new List<string>();
        bool complete = true;
        while (folders.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                { complete = false; log.Write("WARN", "Skipped linked folder: " + folder, libraryId, libraryName: libraryName); continue; }
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    { complete = false; log.Write("WARN", "Skipped linked path: " + entry.FullName, libraryId, libraryName: libraryName); continue; }
                    if (entry is DirectoryInfo) folders.Push(entry.FullName);
                    else if (entry.Extension.Equals(".iso", StringComparison.OrdinalIgnoreCase)) files.Add(entry.FullName);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { complete = false; log.Write("ERROR", $"Cannot enumerate {folder}: {e.Message}", libraryId, libraryName: libraryName); }
        }
        files.Sort(ImportPaths.PathComparer);
        return (files, complete);
    }

    private async Task ProcessDiscAsync(LibraryRecord library, string file, string ffmpeg, CancellationToken token)
    {
        string relative = Path.GetRelativePath(library.Path, file);
        var disc = store.Read().Libraries.Single(x => x.Id == library.Id).Discs
            .FirstOrDefault(x => string.Equals(x.RelativePath, relative, ImportPaths.PathComparison))
            ?? new DiscRecord { Id = Guid.NewGuid(), RelativePath = relative, Name = Path.GetFileNameWithoutExtension(file) };
        Set(s => s with { DiscId = disc.Id, DiscName = disc.Name, Stage = "Scanning disc" });
        log.Write("INFO", "Scanning disc " + relative, library.Id, disc.Id, disc.Name, library.Name);
        string generation = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(paths.Root, "staging", generation);
        string scratch = Path.Combine(paths.Scratch, generation);
        string published = Path.Combine(paths.Root, "discs", disc.Id.ToString("N"), generation);
        bool committed = false;
        void Persist() => store.Update(c =>
        {
            var discs = c.Libraries.Single(x => x.Id == library.Id).Discs;
            int index = discs.FindIndex(x => x.Id == disc.Id);
            if (index >= 0 && discs[index].MetadataId is not null)
            { disc.MetadataId = discs[index].MetadataId; disc.DiscNumber = discs[index].DiscNumber; disc.SideNumber = discs[index].SideNumber; }
            if (index < 0) discs.Add(disc); else discs[index] = disc;
        });
        try
        {
            var info = new FileInfo(file);
            long size = info.Length;
            DateTime modified = info.LastWriteTimeUtc;
            bool reuseMedia = disc.State is "ready" or "missing" && disc.SourceBytes == size && disc.SourceModifiedUtc == modified
                && disc.ProcessingProfile == MenuAssetProcessor.Profile && HasPublishedAssets(disc);
            if (reuseMedia && disc.NavigationProfile == NativeNavigationProfile.Profile)
            {
                disc.State = "ready"; disc.Error = null; Persist();
                Set(s => s with { Processed = s.Processed + 1, Skipped = s.Skipped + 1 });
                log.Write("INFO", "Disc unchanged; skipping", library.Id, disc.Id, disc.Name, library.Name);
                CleanupGenerations(disc);
                return;
            }
            disc.State = "scanning"; disc.Error = null; Persist();
            void Progress(string message)
            {
                if (!DvdEncodingLog.IsDiagnostic(message)) Set(s => s with { Stage = message });
                log.Write(message.StartsWith("Asset failed", StringComparison.Ordinal) ? "ERROR" : "INFO", message, library.Id, disc.Id, disc.Name, library.Name);
            }
            Directory.CreateDirectory(staging);
            DiscManifest manifest;
            if (reuseMedia)
            {
                Progress("Updating menu navigation; reusing unchanged images and videos");
                string oldManifest = store.ResolveDataFile(disc.ManifestPath!);
                using var previous = System.Text.Json.JsonDocument.Parse(File.ReadAllText(oldManifest));
                manifest = System.Text.Json.JsonSerializer.Deserialize<DiscManifest>(previous.RootElement.GetProperty("disc"), LibraryStore.Json)
                    ?? throw new InvalidDataException("Previous DVD structure is missing.");
                string oldRoot = Path.GetDirectoryName(oldManifest)!;
                foreach (var asset in previous.RootElement.GetProperty("assets").EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    string relativeAsset = asset.GetProperty("path").GetString()!;
                    string input = Path.GetFullPath(Path.Combine(oldRoot, relativeAsset));
                    string output = Path.GetFullPath(Path.Combine(staging, relativeAsset));
                    if (!ImportPaths.Within(input, oldRoot) || !ImportPaths.Within(output, staging)) throw new InvalidDataException("Asset leaves its generation directory.");
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    File.Copy(input, output);
                }
            }
            else
            {
                using var inspector = new DiscInspector(file);
                manifest = inspector.Inspect(cancellationToken: token, progress: Progress);
                Progress("Reading menu video through native DVD reader");
                string helper = Path.Combine(Path.GetDirectoryName(typeof(LibraryScanner).Assembly.Location)!, "dvdnav",
                    OperatingSystem.IsWindows() ? "Starfin.Dvd.NativeHost.exe" : "Starfin.Dvd.NativeHost");
                await using var extraction = new NativeMenuExtraction(helper, file, scratch);
                var encoding = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, encodingSettings?.Snapshot() ?? new(), false, token, log: Progress).ConfigureAwait(false);
                int failures = await MenuAssetProcessor.ExportAsync(inspector, manifest, staging, scratch, ffmpeg, Progress, token,
                    extraction.ExtractAsync, encoding: encoding).ConfigureAwait(false);
                if (failures != 0) throw new IOException($"{failures} menu assets failed conversion. Previous results retained; see log.");
            }
            Progress("Preparing native DVD session assets");
            token.ThrowIfCancellationRequested();
            info.Refresh();
            if (info.Length != size || info.LastWriteTimeUtc != modified) throw new IOException("ISO changed during processing; scan again once copying is complete.");
            var assets = new List<object>();
            foreach (string asset in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                using var input = File.OpenRead(asset);
                assets.Add(new { path = Path.GetRelativePath(staging, asset).Replace('\\', '/'), bytes = input.Length,
                    sha256 = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant() });
            }
            LibraryStore.AtomicJson(Path.Combine(staging, "manifest.json"), new
            {
                schemaVersion = "starfin-dvd-import/1", id = disc.Id, libraryId = library.Id, name = disc.Name,
                processingProfile = MenuAssetProcessor.Profile, generatedUtc = DateTimeOffset.UtcNow,
                navigationProfile = NativeNavigationProfile.Profile, navigationStatus = "session-required", playbackAvailable = false,
                disc = manifest, assets
            });
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(published)!);
            Directory.Move(staging, published);
            disc.ManifestPath = Path.GetRelativePath(paths.Root, Path.Combine(published, "manifest.json")).Replace('\\', '/');
            disc.SourceBytes = size; disc.SourceModifiedUtc = modified; disc.IfoSha256 = manifest.IfoSha256;
            disc.ProcessingProfile = MenuAssetProcessor.Profile;
            disc.NavigationProfile = NativeNavigationProfile.Profile; disc.NavigationStatus = "session-required";
            disc.State = "ready"; disc.Error = null; disc.CompletedUtc = DateTimeOffset.UtcNow;
            Persist(); // Atomic catalog switch is the publication point.
            committed = true;
            Set(s => s with { Processed = s.Processed + 1, Imported = s.Imported + 1 });
            log.Write("INFO", $"Disc scan complete; {assets.Count} assets", library.Id, disc.Id, disc.Name, library.Name);
            CleanupGenerations(disc);
        }
        catch (OperationCanceledException)
        {
            MarkFailure("cancelled", "Scan cancelled; previous results retained.");
            throw;
        }
        catch (Exception e)
        {
            MarkFailure("failed", e.Message);
            Set(s => s with { Processed = s.Processed + 1, Failed = s.Failed + 1 });
            log.Write("ERROR", "Disc scan failed: " + e.Message, library.Id, disc.Id, disc.Name, library.Name);
        }
        finally
        {
            Clean(staging, paths.Root);
            Clean(scratch, paths.Scratch);
            if (!committed) Clean(published, paths.Root);
        }

        void MarkFailure(string state, string message)
        {
            // Reload to preserve the last committed generation if publishing the new one failed.
            disc = store.Read().Libraries.Single(x => x.Id == library.Id).Discs.FirstOrDefault(x => x.Id == disc.Id) ?? disc;
            disc.State = state; disc.Error = message;
            Persist();
            if (state == "cancelled") log.Write("WARN", message, library.Id, disc.Id, disc.Name, library.Name);
        }
    }

    private bool HasPublishedAssets(DiscRecord disc)
    {
        if (disc.ManifestPath is null) return false;
        string file = store.ResolveDataFile(disc.ManifestPath);
        if (!File.Exists(file)) return false;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            string root = Path.GetDirectoryName(file)!;
            return json.RootElement.GetProperty("assets").EnumerateArray().All(a =>
            {
                string path = Path.GetFullPath(Path.Combine(root, a.GetProperty("path").GetString()!));
                return ImportPaths.Within(path, root) && File.Exists(path) && new FileInfo(path).Length == a.GetProperty("bytes").GetInt64();
            });
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException or KeyNotFoundException) { return false; }
    }

    private void CleanupGenerations(DiscRecord disc)
    {
        try
        {
            string root = Path.Combine(paths.Root, "discs", disc.Id.ToString("N"));
            string? retained = disc.ManifestPath is null ? null : Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath));
            if (!Directory.Exists(root)) return;
            foreach (string directory in Directory.EnumerateDirectories(root))
                lock (DvdGenerationPins.Gate)
                    if (!string.Equals(directory, retained, ImportPaths.PathComparison) && DvdGenerationPins.Find(disc.Id.ToString("D"), Path.GetFileName(directory)) == null) Clean(directory, paths.Root);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { log.Write("WARN", "Old generation cleanup deferred: " + e.Message, disc: disc.Id, name: disc.Name); }
    }
    private void Clean(string directory, string root)
    {
        try { ImportPaths.DeleteOwnedDirectory(directory, root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { log.Write("WARN", $"Cleanup deferred for {directory}: {e.Message}"); }
    }
}
