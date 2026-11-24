using Starfin.Dvd.Plugin.Library;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Starfin.Dvd;
using Starfin.Dvd.Plugin.Import;

static class ScannerGenerationChecks
{
    internal static async Task Run(string root)
    {
        Directory.CreateDirectory(root);
        int checks = 0;
        void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
        var paths = new ImportPaths(Path.Combine(root, "data"), Path.Combine(root, "scratch"));
        var store = new LibraryStore(paths);
        var log = new OperationLog(paths, NullLogger<OperationLog>.Instance);
        var generations = new ScanGenerations(store, paths, log);
        string sourcePath = Path.Combine(root, "disc.iso"); File.WriteAllText(sourcePath, "not a DVD");
        CachedManifestRequiresCompleteSafeStructure(root, Check);
        FailedPublicationRemainsOwnedUntilCommit(paths, generations, sourcePath, Check);
        await ChangedSourceAndCancellationCannotPublish(paths, generations, store, sourcePath, Check);
        await CorruptCachedGenerationAttemptsRebuild(root, paths, store, log, sourcePath, Check);
        Console.WriteLine($"Passed {checks} scanner generation checks.");
    }

    private static ImportedDiscManifest Manifest() => new()
    {
        SchemaVersion = "starfin-dvd-import/1", Assets = [],
        Disc = new() { SourceFileName = "disc.iso", VolumeLabel = "", IfoSha256 = new string('0', 64), SourceBytes = 9 }
    };

    private static void CachedManifestRequiresCompleteSafeStructure(string root, Action<bool, string> Check)
    {
        string test = Path.Combine(root, "manifest.json");
        void Reject(string json, string label)
        {
            File.WriteAllText(test, json);
            try { ImportedDiscManifest.Read(test); throw new Exception(label); }
            catch (InvalidDataException) { Check(true, label); }
        }
        Reject("{\"assets\":[]}", "Incomplete cached manifest is rejected");
        var valid = JsonSerializer.SerializeToNode(Manifest(), LibraryStore.Json)!;
        foreach (string property in new[] { "titles", "titleSets", "menuAssets", "videoManagerMenus" })
        {
            var bad = valid.DeepClone(); bad["disc"]!.AsObject().Remove(property);
            Reject(bad.ToJsonString(), "Missing structure array rejected: " + property);
        }
        var wrong = valid.DeepClone(); wrong["schemaVersion"] = "unknown"; Reject(wrong.ToJsonString(), "Unknown schema rejected");
        wrong = valid.DeepClone(); wrong["disc"]!["menuAssets"] = new JsonArray((JsonNode?)null); Reject(wrong.ToJsonString(), "Null menu rejected");
        wrong = valid.DeepClone(); wrong["assets"] = new JsonArray(new JsonObject { ["path"] = "../escape.jpg", ["bytes"] = 1, ["sha256"] = "test" });
        Reject(wrong.ToJsonString(), "Asset traversal rejected");
        wrong = valid.DeepClone(); wrong["disc"]!["menuAssets"] = new JsonArray(new JsonObject { ["id"] = "menu", ["sourceFile"] = "VIDEO_TS.VOB", ["image"] = "images/missing.jpg" });
        Reject(wrong.ToJsonString(), "Unregistered menu reference rejected");
        File.WriteAllText(test, valid.ToJsonString());
        Check(ImportedDiscManifest.Read(test, true).Assets.Count == 0, "Valid disc without menu assets remains usable");
    }

    private static void FailedPublicationRemainsOwnedUntilCommit(ImportPaths paths, ScanGenerations generations, string sourcePath, Action<bool, string> Check)
    {
        string abandoned;
        using (var source = new ScanSource(sourcePath))
        using (var generation = new ScanGeneration(paths, Guid.NewGuid(), generations.Clean))
        {
            abandoned = generation.Published;
            try { generation.Publish(Manifest(), source, _ => throw new IOException("Injected catalog failure"), default); }
            catch (IOException) { Check(Directory.Exists(abandoned), "Moved generation remains owned until catalog commit"); }
        }
        Check(!Directory.Exists(abandoned), "Failed publication removes uncommitted generation");
    }

    private static async Task ChangedSourceAndCancellationCannotPublish(ImportPaths paths, ScanGenerations generations, LibraryStore store, string sourcePath, Action<bool, string> Check)
    {
        using (var source = new ScanSource(sourcePath))
        using (var generation = new ScanGeneration(paths, Guid.NewGuid(), generations.Clean))
        {
            File.WriteAllBytes(Path.Combine(generation.Staging, "menu.jpg"), [1, 2, 3]);
            var assets = await generation.InventoryAsync(default);
            Check(assets.Count == 1 && assets[0].Bytes == 3 && assets[0].Sha256.Length == 64, "Cancellable inventory hashes generated assets");
            // Metadata can change even while read sharing prevents ordinary writes.
            File.SetLastWriteTimeUtc(sourcePath, source.ModifiedUtc.AddMinutes(1));
            bool published = false;
            try { generation.Publish(Manifest(), source, _ => published = true, default); throw new Exception("Changed source accepted"); }
            catch (IOException) { Check(!published, "Source change after hashing prevents catalog publication"); }
        }
        using (var source = new ScanSource(sourcePath))
        using (var generation = new ScanGeneration(paths, Guid.NewGuid(), generations.Clean))
        {
            using var cancel = new CancellationTokenSource(); cancel.Cancel();
            try { generation.Publish(Manifest(), source, _ => throw new Exception("Published cancelled scan"), cancel.Token); }
            catch (OperationCanceledException) { Check(true, "Cancelled generation never switches catalog"); }
        }
        string publishedPath = "";
        using (var source = new ScanSource(sourcePath))
        using (var generation = new ScanGeneration(paths, Guid.NewGuid(), generations.Clean))
            generation.Publish(Manifest(), source, path => publishedPath = store.ResolveDataFile(path), default);
        Check(File.Exists(publishedPath), "Committed generation survives transaction disposal");
    }

    private static async Task CorruptCachedGenerationAttemptsRebuild(string root, ImportPaths paths, LibraryStore store, OperationLog log, string sourcePath, Action<bool, string> Check)
    {
        // A corrupt unchanged generation must attempt regeneration rather than skip forever.
        Guid library = Guid.NewGuid(), discId = Guid.NewGuid();
        string old = $"discs/{discId:N}/{Guid.NewGuid():N}/manifest.json";
        Directory.CreateDirectory(Path.GetDirectoryName(store.ResolveDataFile(old))!);
        File.WriteAllText(store.ResolveDataFile(old), "{\"assets\":[]}");
        var record = new DiscRecord { Id = discId, Name = "Fixture", RelativePath = "disc.iso", State = "ready", ManifestPath = old,
            SourceBytes = new FileInfo(sourcePath).Length, SourceModifiedUtc = File.GetLastWriteTimeUtc(sourcePath),
            ProcessingProfile = MenuAssetProcessor.Profile, NavigationProfile = NativeNavigationProfile.Profile };
        var definition = new LibraryRecord { Id = library, Name = "Fixture", Path = root, Discs = [record] };
        store.Update(c => c.Libraries.Add(definition));
        ScanStatus status = ScanStatus.Idle;
        await new DiscScanner(store, paths, log, null, change => status = change(status)).ProcessAsync(definition, sourcePath, "unused", default);
        Check(status.Skipped == 0 && status.Failed == 1, "Invalid cached generation triggers a real rebuild attempt");
        Check(store.FindDisc(discId)!.Value.Disc.ManifestPath == old && File.Exists(store.ResolveDataFile(old)), "Failed rebuild retains previous generation");
    }
}
