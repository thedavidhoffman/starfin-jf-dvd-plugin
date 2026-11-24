using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Playback;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class LibraryDeletionChecks
{
    public static void Run(IServiceProvider services)
    {
        int count = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); count++; }
        void Conflict(Action action, string message) { try { action(); } catch (InvalidOperationException) { count++; return; } throw new Exception(message); }
        string root = Path.GetFullPath("artifacts/deletion-checks/" + Guid.NewGuid().ToString("N"));
        var paths = new ImportPaths(Path.Combine(root, "data"), Path.Combine(root, "scratch"));
        var store = new LibraryStore(paths); var log = new OperationLog(paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<OperationLog>.Instance);
        string input = Path.Combine(root, "movies"), other = Path.Combine(root, "other");
        Directory.CreateDirectory(input); Directory.CreateDirectory(other);
        string iso = Path.Combine(input, "source.iso"); File.WriteAllText(iso, "source untouched");
        var definitions = store.SaveDefinitions([new(Guid.Empty, input), new(Guid.Empty, other)]);
        var removed = definitions[0]; var kept = definitions[1];
        Guid disc = Guid.NewGuid(), retainedDisc = Guid.NewGuid(), metadata = Guid.NewGuid(), shared = Guid.NewGuid();
        string Asset(string relative) { string file = Path.Combine(paths.Root, relative); Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, "fixture"); return file; }
        string generated = Asset($"discs/{disc:N}/generation/menu.mp4");
        string retained = Asset($"discs/{retainedDisc:N}/generation/menu.jpg");
        string poster = Asset($"metadata/{metadata:N}/poster.jpg");
        string backdrop = Asset($"metadata/{metadata:N}/artwork-backdrop.jpg");
        string sharedPoster = Asset($"metadata/{shared:N}/poster.jpg");
        store.Update(c =>
        {
            c.Libraries[0].Discs = [new() { Id = disc, MetadataId = metadata }, new() { Id = Guid.NewGuid(), MetadataId = shared }];
            c.Libraries[1].Discs = [new() { Id = retainedDisc, MetadataId = shared }];
        });
        var artwork = new ArtworkStore(paths, store, services.GetRequiredService<IApplicationPaths>(), log);
        artwork.Replace(removed.Id, iso); string custom = artwork.Source(removed.Id).Path;
        artwork.Replace(null, iso); string home = artwork.Source(null).Path;
        store.BeginScan(removed.Id);
        Conflict(() => store.SaveDefinitions([kept]), "Removal during scan must fail"); store.EndScan();
        using (store.BeginMetadata(removed.Id)) Conflict(() => store.SaveDefinitions([kept]), "Removal during metadata write must fail");
        using var manifest = JsonDocument.Parse("{}");
        var playing = new DvdDisc(disc.ToString("D"), "Fixture", iso, DateTime.UtcNow, true, "generation", manifest.RootElement.Clone(), _ => null);
        DvdGenerationPins.Add(playing);
        try { Conflict(() => store.SaveDefinitions([kept]), "Removal during playback must fail"); }
        finally { DvdGenerationPins.Release(playing); }
        Check(store.Read().Libraries.Count == 2 && store.Read().PendingDeletions.Count == 0 && File.Exists(generated), "Rejected removal leaves catalog and files intact");
        store.SaveDefinitions([kept]);
        Check(store.FindDisc(disc) is null && store.Read().Libraries.Count == 1, "Removal withdraws disc and library records");
        Check(store.Read().PendingDeletions.Single().MetadataIds.Length == 2, "Cleanup tracks distinct title metadata IDs");
        // Simulate a locked file and a restart: the persisted job must survive partial cleanup.
        using (var locked = new FileStream(generated, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            new LibraryCleanup(store, artwork, log, new MetadataStore(paths)).Reconcile();
            Check(store.Read().PendingDeletions.Count == 1 && File.Exists(generated), "Locked asset leaves cleanup queued");
            Check(log.Read(null).Lines.Any(l => l.Contains("cleanup will retry")), "Cleanup failure logged");
        }
        var reloaded = new LibraryStore(paths);
        var reloadedArtwork = new ArtworkStore(paths, reloaded, services.GetRequiredService<IApplicationPaths>(), log);
        var cleanup = new LibraryCleanup(reloaded, reloadedArtwork, log, new MetadataStore(paths));
        cleanup.Reconcile(); cleanup.Reconcile();
        Check(reloaded.Read().PendingDeletions.Count == 0, "Restart retry finishes cleanup idempotently");
        Check(!File.Exists(generated) && !File.Exists(poster) && !File.Exists(backdrop) && !File.Exists(custom), "Generated disc, metadata and library artwork deleted");
        Check(File.Exists(sharedPoster) && File.Exists(retained) && File.Exists(home), "Shared metadata, other library and Home artwork preserved");
        Check(File.ReadAllText(iso) == "source untouched" && Directory.Exists(input), "Source folder and ISO untouched");
        Check(reloaded.SaveDefinitions([kept, new(Guid.Empty, input)]).Last().Id != removed.Id, "Re-added source gets a new library ID");
        Guid orphan = Guid.NewGuid();
        string orphanFile = Asset($"metadata/{orphan:N}/metadata.json");
        var now = DateTimeOffset.UtcNow;
        using (reloaded.BeginMetadata(kept.Id)) reloaded.ReconcileRetiredMetadata(now);
        Check(!reloaded.Read().RetiredMetadata.ContainsKey(orphan), "Active metadata writer prevents orphan discovery");
        reloaded.ReconcileRetiredMetadata(now);
        Check(File.Exists(orphanFile) && reloaded.Read().RetiredMetadata.ContainsKey(orphan), "Existing orphan is retired with a grace period");
        reloaded.ReconcileRetiredMetadata(now.AddMinutes(61));
        Check(!File.Exists(orphanFile), "Unreferenced metadata collected after grace");
        Check(File.Exists(sharedPoster), "Referenced metadata survives orphan reconciliation");
        Guid detached = Guid.NewGuid();
        string detachedFile = Asset($"metadata/{detached:N}/metadata.json");
        GeneratedTrash.Detach(paths.Root, Path.GetDirectoryName(detachedFile)!, "metadata", detached);
        Check(!File.Exists(detachedFile) && Directory.Exists(GeneratedTrash.PathFor(paths.Root, "metadata", detached)), "Detachment leaves durable recoverable trash");
        new LibraryStore(paths).PurgeDetached();
        Check(!Directory.Exists(GeneratedTrash.PathFor(paths.Root, "metadata", detached)), "Restart purges detached trash");
        var readded = reloaded.Read().Libraries.Single(l => l.Id != kept.Id);
        Guid anotherDisc = Guid.NewGuid();
        string anotherAsset = Asset($"discs/{anotherDisc:N}/generation/menu.mp4");
        reloaded.Update(c => c.Libraries.Single(l => l.Id == readded.Id).Discs.Add(new() { Id = anotherDisc }));
        reloaded.SaveDefinitions([kept]);
        string settings = Path.Combine(paths.Root, "artwork", "artwork.json");
        string validSettings = File.ReadAllText(settings); File.WriteAllText(settings, "invalid JSON");
        cleanup.Reconcile();
        Check(!File.Exists(anotherAsset), "Broken artwork maintenance cannot block generated DVD cleanup");
        Check(reloaded.Read().PendingDeletions.Any(j => j.LibraryId == readded.Id), "Artwork failure retains partially completed deletion job");
        File.WriteAllText(settings, validSettings);
        new LibraryCleanup(new LibraryStore(paths), reloadedArtwork, log, new MetadataStore(paths)).Reconcile();
        Check(reloaded.Read().PendingDeletions.Count == 0, "Restart completes remaining artwork cleanup");

        var titleStore = new MetadataStore(paths);
        Guid blockedTitle = Guid.NewGuid(), healthyTitle = Guid.NewGuid();
        foreach (var id in new[] { blockedTitle, healthyTitle })
        {
            Asset($"metadata/{id:N}/poster-retired.jpg");
            LibraryStore.AtomicJson(Path.Combine(titleStore.DirectoryFor(id), "metadata.json"), new DvdMetadata
            { Id = id, RetiredArtwork = new() { ["poster-retired.jpg"] = DateTimeOffset.UtcNow.AddHours(-2) } });
        }
        reloaded.Update(c => c.Libraries.Single(l => l.Id == kept.Id).Discs.AddRange(new[] {
            new DiscRecord { Id = Guid.NewGuid(), MetadataId = blockedTitle }, new DiscRecord { Id = Guid.NewGuid(), MetadataId = healthyTitle } }));
        using (var lockedMetadata = new FileStream(Path.Combine(titleStore.DirectoryFor(blockedTitle), "metadata.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            cleanup.Reconcile();
        Check(!File.Exists(Path.Combine(titleStore.DirectoryFor(healthyTitle), "poster-retired.jpg")), "One title maintenance failure cannot block later titles");
        Check(log.Read(null).Lines.Any(l => l.Contains(blockedTitle.ToString()) && l.Contains("cleanup will retry")), "Failed title maintenance identifies retry target");
        Console.WriteLine($"Passed {count} library deletion checks.");
    }
}
