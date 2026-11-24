using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;
using System.Security.Cryptography;

namespace Starfin.Dvd.Plugin.Import;

/// <summary>Holds the source read lease through hashing and catalog publication.</summary>
internal sealed class ScanSource : IDisposable
{
    private readonly string path;
    private readonly FileStream lease;
    public long Bytes { get; }
    public DateTime ModifiedUtc { get; }
    public ScanSource(string path)
    {
        this.path = path;
        lease = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { Bytes = lease.Length; ModifiedUtc = File.GetLastWriteTimeUtc(path); }
        catch { lease.Dispose(); throw; }
    }
    public void Verify()
    {
        var current = new FileInfo(path);
        // Windows denies replacement/writers while leased. Unix/filesystem writers
        // may not honor sharing, so also recheck the named source at publication.
        if (!current.Exists || current.Length != Bytes || current.LastWriteTimeUtc != ModifiedUtc || lease.Length != Bytes)
            throw new IOException("ISO changed during processing; scan again once copying is complete.");
    }
    public void Dispose() => lease.Dispose();
}

/// <summary>Owns uncommitted directories; only a successful catalog switch transfers ownership.</summary>
internal sealed class ScanGeneration : IDisposable
{
    private readonly ImportPaths paths;
    private readonly Action<string, string> clean;
    private bool committed;
    public string Staging { get; }
    public string Scratch { get; }
    public string Published { get; }
    public ScanGeneration(ImportPaths paths, Guid disc, Action<string, string> clean)
    {
        this.paths = paths; this.clean = clean;
        string id = Guid.NewGuid().ToString("N");
        Staging = Path.Combine(paths.Root, "staging", id);
        Scratch = Path.Combine(paths.Scratch, id);
        Published = Path.Combine(paths.Root, "discs", disc.ToString("N"), id);
        Directory.CreateDirectory(Staging);
    }
    public async Task CopyAssetsAsync(ImportedDiscManifest previous, string root, CancellationToken token)
    {
        foreach (var asset in previous.Assets)
        {
            token.ThrowIfCancellationRequested();
            string source = ImportedDiscManifest.AssetPath(root, asset.Path), target = ImportedDiscManifest.AssetPath(Staging, asset.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = File.OpenRead(source);
            await using var output = File.Create(target);
            await input.CopyToAsync(output, token).ConfigureAwait(false);
        }
    }
    public async Task<List<ImportedAsset>> InventoryAsync(CancellationToken token)
    {
        var assets = new List<ImportedAsset>();
        foreach (string path in Directory.EnumerateFiles(Staging, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            await using var input = File.OpenRead(path);
            assets.Add(new(Path.GetRelativePath(Staging, path).Replace('\\', '/'), input.Length,
                Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)).ToLowerInvariant()));
        }
        return assets;
    }
    public void Publish(ImportedDiscManifest manifest, ScanSource source, Action<string> updateCatalog, CancellationToken token)
    {
        manifest.Validate(Staging, verifyFiles: true);
        LibraryStore.AtomicJson(Path.Combine(Staging, "manifest.json"), manifest);
        token.ThrowIfCancellationRequested();
        source.Verify(); // Deliberately after all asset hashing and manifest serialization.
        Directory.CreateDirectory(Path.GetDirectoryName(Published)!);
        Directory.Move(Staging, Published);
        token.ThrowIfCancellationRequested();
        source.Verify();
        updateCatalog(Path.GetRelativePath(paths.Root, Path.Combine(Published, "manifest.json")).Replace('\\', '/'));
        committed = true; // The atomic catalog write is the commit point, not Directory.Move.
    }
    public void Dispose()
    {
        clean(Staging, paths.Root); clean(Scratch, paths.Scratch);
        if (!committed) clean(Published, paths.Root);
    }
}

internal sealed class ScanGenerations(LibraryStore store, ImportPaths paths, OperationLog log)
{
    public void Recover()
    {
        Directory.CreateDirectory(paths.Root); Directory.CreateDirectory(paths.Scratch);
        foreach (string directory in Directory.EnumerateDirectories(paths.Scratch)) Clean(directory, paths.Scratch);
        Clean(Path.Combine(paths.Root, "staging"), paths.Root);
        foreach (var disc in store.Read().Libraries.SelectMany(l => l.Discs)) Cleanup(disc);
    }
    public void Cleanup(DiscRecord disc)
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
    public void Clean(string directory, string root)
    {
        try { ImportPaths.DeleteOwnedDirectory(directory, root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { log.Write("WARN", $"Cleanup deferred for {directory}: {e.Message}"); }
    }
}
