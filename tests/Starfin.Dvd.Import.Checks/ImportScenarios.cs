using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin.Import;

// Scenarios follow one catalog lifecycle: create, fail, remove, recover, then optional real-disc verification.
sealed class ImportScenarios(WebApplication app, HttpClient client, string root, string[] args)
{
    private const string route = "/jellyfin/Starfin/Dvd/Configuration/";
    private int checks;
    private Guid libraryId;
    private DiscRecord broken = null!;
    private readonly string folder = Path.Combine(root, "input");
    private readonly LibraryStore store = app.Services.GetRequiredService<LibraryStore>();
    private readonly LibraryScanner scanner = app.Services.GetRequiredService<LibraryScanner>();
    private readonly OperationLog log = app.Services.GetRequiredService<OperationLog>();
    private readonly ImportPaths paths = app.Services.GetRequiredService<ImportPaths>();
    private void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }

    public async Task Run()
    {
        await ConfigurationRequiresAdministrator();
        await LibraryDefinitionsValidatePathsAndIdentity();
        await FailedAndMissingDiscsDoNotAbortLibrary();
        await LibraryRemovalAndOfflineRoots();
        await InterruptedGenerationRecovery();
        await LogRotationPaginationAndConcurrentClear();
        await DiscoveryHidesOldPathsAndPersistsCollectionFolders();
        await PartialDiscoveryHidesOnlyVerifiedMissingPaths();
        await PartialDiscoveryDefersCollectionDecisions();
        await OptionalDiscIntegration();
        Console.WriteLine($"Passed {checks} import checks; no installed server changes.");
    }

    private async Task ConfigurationRequiresAdministrator()
    {
        Check((await client.GetAsync(route + "Libraries")).StatusCode == HttpStatusCode.Unauthorized, "Anonymous libraries rejected");
        client.DefaultRequestHeaders.Add("X-User", "user");
        foreach (var endpoint in new[] { "Libraries", "Log", "Scan" })
            Check((await client.GetAsync(route + endpoint)).StatusCode == HttpStatusCode.Forbidden, "Non-admin rejected: " + endpoint);
        Check((await client.DeleteAsync(route + "Log")).StatusCode == HttpStatusCode.Forbidden, "Non-admin clear rejected");
        client.DefaultRequestHeaders.Remove("X-User"); client.DefaultRequestHeaders.Add("X-User", "admin");
        using (var response = JsonDocument.Parse(await client.GetStringAsync(route + "Libraries")))
        {
            Check(response.RootElement.GetProperty("catalog").GetProperty("libraries").GetArrayLength() == 0, "Initial libraries use client-expected casing under Jellyfin defaults");
            Check(!response.RootElement.GetProperty("scan").GetProperty("running").GetBoolean(), "Nested status uses client-expected casing");
        }
        using (var response = JsonDocument.Parse(await client.GetStringAsync(route + "Scan")))
            Check(response.RootElement.GetProperty("state").GetString() == "idle", "Standalone scan status casing");
        using (var response = JsonDocument.Parse(await client.GetStringAsync(route + "Log")))
            Check(response.RootElement.GetProperty("lines").GetArrayLength() == 0 && response.RootElement.GetProperty("before").ValueKind == JsonValueKind.Null, "Log casing and null cursor stable under Jellyfin defaults");
    }

    private async Task LibraryDefinitionsValidatePathsAndIdentity()
    {
        Directory.CreateDirectory(Path.Combine(folder, "nested"));
        Check((await client.PutAsJsonAsync(route + "Libraries", new[] { new LibraryDefinition(Guid.Empty, "relative") })).StatusCode == HttpStatusCode.BadRequest, "Relative root rejected");
        var save = await client.PutAsJsonAsync(route + "Libraries", new[] { new LibraryDefinition(Guid.Empty, folder) });
        Check(save.IsSuccessStatusCode, "Save library");
        var definitions = (await save.Content.ReadFromJsonAsync<LibraryDefinition[]>())!;
        using (var response = JsonDocument.Parse(await save.Content.ReadAsStringAsync()))
            Check(response.RootElement[0].TryGetProperty("id", out _), "Save response casing");
        libraryId = definitions.Single().Id;
        Check(libraryId != Guid.Empty && definitions[0].Name == "input", "Stable identity and folder label");
        Check((await client.PutAsJsonAsync(route + "Libraries", new[] { definitions[0], new LibraryDefinition(Guid.Empty, Path.Combine(folder, "nested")) })).StatusCode == HttpStatusCode.BadRequest, "Overlapping roots rejected");
        Check((await client.GetAsync(route + "Folders")).StatusCode == HttpStatusCode.NotFound, "Custom folder browser removed");
    }

    private async Task FailedAndMissingDiscsDoNotAbortLibrary()
    {
        await File.WriteAllTextAsync(Path.Combine(folder, "nested", "broken.ISO"), "not a DVD");
        var start = await client.PostAsync(route + "Libraries/" + libraryId + "/Scan", null);
        Check(start.StatusCode == HttpStatusCode.Accepted, "Scan starts asynchronously");
        using (var response = JsonDocument.Parse(await start.Content.ReadAsStringAsync()))
            Check(response.RootElement.TryGetProperty("jobId", out _) && response.RootElement.TryGetProperty("running", out _), "Accepted scan response casing");
        Check((await client.PostAsync(route + "Libraries/" + libraryId + "/Scan", null)).StatusCode == HttpStatusCode.Conflict, "Concurrent scan rejected");
        await Wait();
        broken = store.Read().Libraries.Single().Discs.Single();
        Check(broken.State == "failed" && broken.RelativePath.Contains("nested"), "Recursive ISO discovery and per-disc failure");
        Check(scanner.Status.State == "completed-with-errors", "Failed ISO does not abort library job");
        Check(log.Read(null).Lines.Any(x => x.Contains("Scanning disc")), "Disc events logged");
        var reloaded = new LibraryStore(app.Services.GetRequiredService<ImportPaths>());
        Check(reloaded.Read().Libraries.Single().Id == libraryId, "Catalog survives store restart");
        File.Delete(Path.Combine(folder, "nested", "broken.ISO"));
        scanner.Start(libraryId); await Wait();
        Check(store.Read().Libraries.Single().Discs.Single().State == "missing", "Absent source marked missing");
    }

    private async Task LibraryRemovalAndOfflineRoots()
    {
        // Removal deletes records; re-adding the source creates a fresh library identity.
        store.SaveDefinitions([]);
        Check(store.Read().Libraries.Count == 0 && store.Read().PendingDeletions.Count == 1, "Remove queues generated-data cleanup and removes catalog entry");
        app.Services.GetRequiredService<LibraryCleanup>().Reconcile();
        Guid removedLibraryId = libraryId;
        libraryId = store.SaveDefinitions([new(Guid.Empty, folder)]).Single().Id;
        Check(libraryId != removedLibraryId && store.Read().PendingDeletions.Count == 0, "Re-add root creates fresh identity after cleanup");
        store.Update(c => c.Libraries.Single().Discs.Add(broken)); // Existing generation-recovery fixture below.
        string unavailable = Path.Combine(root, "offline");
        var offline = store.SaveDefinitions([new(libraryId, folder), new(Guid.Empty, unavailable)]).Last();
        var offlineDisc = new DiscRecord { Id = Guid.NewGuid(), RelativePath = "Retained.iso", State = "ready" };
        store.Update(c => c.Libraries.Single(l => l.Id == offline.Id).Discs.Add(offlineDisc));
        scanner.Start(offline.Id); await Wait();
        Check(scanner.Status.State == "failed", "Unavailable root is a failed scan, not an empty library");
        var offlineAfter = store.Read().Libraries.Single(l => l.Id == offline.Id);
        Check(offlineAfter.Discs.Single().State == "ready" && offlineAfter.LastScanUtc is null,
            "A failed root scan preserves existing entries and the last scan timestamp");
    }

    private async Task InterruptedGenerationRecovery()
    {
        // Simulate shutdown between generation creation and catalog publication.
        string old = Path.Combine(paths.Root, "discs", broken.Id.ToString("N"), "retained");
        string abandoned = Path.Combine(paths.Root, "discs", broken.Id.ToString("N"), "abandoned");
        Directory.CreateDirectory(old); Directory.CreateDirectory(abandoned);
        File.WriteAllText(Path.Combine(old, "manifest.json"), "{}");
        Directory.CreateDirectory(Path.Combine(paths.Root, "staging", "interrupted"));
        Directory.CreateDirectory(Path.Combine(paths.Scratch, "interrupted"));
        store.Update(c => { var d = c.Libraries.Single(x => x.Id == libraryId).Discs.Single(); d.State = "scanning"; d.ManifestPath = Path.GetRelativePath(paths.Root, Path.Combine(old, "manifest.json")); });
        await scanner.StartAsync(CancellationToken.None);
        Check(store.Read().Libraries.Single(x => x.Id == libraryId).Discs.Single().State == "interrupted", "Interrupted state recovered");
        Check(Directory.Exists(old) && !Directory.Exists(abandoned) && !Directory.Exists(Path.Combine(paths.Root, "staging")), "Recovery retains committed generation and removes abandoned work");
    }

    private async Task LogRotationPaginationAndConcurrentClear()
    {
        // Force a genuine rotation, then exercise the combined cursor view and clear endpoint.
        for (int i = 0; i < 1400; i++) log.Write("INFO", "rotation-" + i + new string('x', 4000));
        Check(File.Exists(Path.Combine(paths.Root, "logs", "log.1.txt")), "5 MB rotation occurred");
        Check(new FileInfo(Path.Combine(paths.Root, "logs", "log.txt")).Length <= 5 * 1024 * 1024, "Current log bounded");
        var first = log.Read(null, 30); var older = log.Read(first.Before, 30);
        Check(first.HasOlder && older.Lines.Length == 30 && !first.Lines.Intersect(older.Lines).Any(), "Older log pagination has no duplicates");
        var retained = new List<string>();
        string? cursor = null;
        do { var page = log.Read(cursor, 500); retained.InsertRange(0, page.Lines); cursor = page.HasOlder ? page.Before : null; } while (cursor is not null);
        Check(retained.Any(x => x.Contains("rotation-0x")) && retained.Any(x => x.Contains("rotation-1399x")), "Viewer crosses rotation boundary");
        Check((await client.GetAsync(route + "Log?before=bad")).StatusCode == HttpStatusCode.BadRequest, "Bad log cursor rejected");
        Check((await client.DeleteAsync(route + "Log")).StatusCode == HttpStatusCode.NoContent, "Clear log endpoint");
        Check(log.Read(null).Lines.Length == 0 && !File.Exists(Path.Combine(paths.Root, "logs", "log.1.txt")), "Both logs cleared");
        await Task.WhenAll(Task.Run(() => { for (int i = 0; i < 50; i++) log.Write("INFO", "concurrent " + i); }), Task.Run(log.Clear));
        log.Write("INFO", "after-clear");
        Check(log.Read(null).Lines.Last().Contains("after-clear"), "Logging continues safely after concurrent clear");
    }

    private async Task DiscoveryHidesOldPathsAndPersistsCollectionFolders()
    {
        string moveRoot = Path.Combine(root, "moved-isos");
        string collection = Path.Combine(moveRoot, "Collection");
        Directory.CreateDirectory(collection);
        Guid movedLibrary = store.SaveDefinitions([new(Guid.Empty, moveRoot)]).Single().Id;
        var old = new DiscRecord
        {
            Id = Guid.NewGuid(), Name = "Story One disc 1", State = "ready", ManifestPath = "retained-manifest.json",
            RelativePath = Path.Combine("Collection", "Story One", "Story One (disc 1).iso")
        };
        store.Update(c => c.Libraries.Single().Discs.Add(old));
        string moved = Path.Combine(collection, "Story One (disc 1).iso");
        string sibling = Path.Combine(collection, "Story Two (disc 1).iso");
        await File.WriteAllTextAsync(moved, "invalid ISO for discovery check");
        await File.WriteAllTextAsync(sibling, "invalid ISO for discovery check");

        log.Clear();
        scanner.Start(movedLibrary);
        await Wait();
        var firstScan = store.Read().Libraries.Single();
        var retired = firstScan.Discs.Single(disc => disc.Id == old.Id);
        Check(retired.State == "missing" && retired.ManifestPath == old.ManifestPath, "Discovery hides the moved source's former path and retains its manifest");
        var lines = log.Read(null).Lines.ToList();
        int missing = lines.FindIndex(line => line.Contains("ISO missing;", StringComparison.Ordinal));
        int processing = lines.FindIndex(line => line.Contains("Scanning disc", StringComparison.Ordinal));
        Check(missing >= 0 && processing > missing, "The old path is hidden before import of the new path begins");
        Check(firstScan.CollectionFolders is ["Collection"], "Discovery publishes grouping for the complete listing before processing");

        File.Delete(sibling);
        scanner.Start(movedLibrary);
        await Wait();
        Check(store.Read().Libraries.Single().CollectionFolders is ["Collection"], "A later scan retains the collection decision after a numbering collision disappears");
    }

    private async Task PartialDiscoveryHidesOnlyVerifiedMissingPaths()
    {
        var library = store.Read().Libraries.Single();
        DiscRecord Entry(string path) => new() { Id = Guid.NewGuid(), Name = Path.GetFileName(path), RelativePath = path,
            State = "ready", ManifestPath = "retained-manifest.json" };
        var old = Entry(Path.Combine("Blocked-neighbor", "Moved.iso"));
        var protectedDisc = Entry(Path.Combine("Blocked", "Nested", "Retained.iso"));
        var linkedDisc = Entry("Linked.iso");
        var neighbor = Entry("Unchanged.iso");
        store.Update(c => c.Libraries.Single().Discs.AddRange([old, protectedDisc, linkedDisc, neighbor]));
        var inventory = Inventory(library, [Path.Combine("New", "Moved.iso"), neighbor.RelativePath], ["Blocked", linkedDisc.RelativePath]);
        await scanner.CommitDiscoveryAsync(library, inventory, default);

        var discs = store.Read().Libraries.Single().Discs.ToDictionary(disc => disc.Id);
        Check(!ScannedDiscProvider.IsVisible(discs[old.Id]) && discs[old.Id].ManifestPath == old.ManifestPath,
            "Partial discovery hides the moved ISO's old path in a verified branch and retains its assets");
        Check(ScannedDiscProvider.IsVisible(discs[protectedDisc.Id]) && ScannedDiscProvider.IsVisible(discs[linkedDisc.Id]),
            "Partial discovery retains entries below unverified folders and at skipped links");
        Check(ScannedDiscProvider.IsVisible(discs[neighbor.Id]), "A found ISO remains visible on a partial scan");
    }

    private static IsoScanInventory Inventory(LibraryRecord library, string[] found, string[] unverified) =>
        new(found.Select(path => IsoScanSource.FromPath(library.Path, Path.Combine(library.Path, path))).ToArray(), unverified);

    private async Task PartialDiscoveryDefersCollectionDecisions()
    {
        var library = store.Read().Libraries.Single();
        string[] found = ["Film/Alternate Title Disc 2.iso", "Film/Alternate Title Disc 3.iso", "Film/Extras.iso",
            "Film-neighbor/Story A Disc 1.iso", "Film-neighbor/Story B Disc 1.iso"];
        var partial = Inventory(library, found, [Path.Combine("Film", "Disc 1")]);
        Check(DvdTitleGrouping.FindCollectionFolders(partial.RelativePaths).Contains("Film"), "The incomplete listing would suggest a collection");

        await scanner.CommitDiscoveryAsync(library, partial, default);
        var folders = store.Read().Libraries.Single().CollectionFolders!;
        Check(!folders.Contains("Film") && folders.Contains("Film-neighbor"), "Partial discovery defers classification only for folders with unverified content");

        await scanner.CommitDiscoveryAsync(library, Inventory(library, [..found, "Film/Disc 1/Film.iso"], []), default);
        folders = store.Read().Libraries.Single().CollectionFolders!;
        Check(!folders.Contains("Film"), "The recovered disc keeps the dedicated folder title on a complete scan");
    }

    private async Task OptionalDiscIntegration()
    {
        if (args.Length == 2 && args[0] == "--native-extraction")
            await NativeExtractionChecks.Run(Path.GetFullPath(args[1]), Path.Combine(root, "native-extraction"), Check);
        else if (args.Length == 2 && args[0] == "--single-iso")
            await SingleDiscPublishesHighlightsAndSkipsUnchangedSource();
        else if (args.Length > 1 && args[0] is "--upgrade-data" or "--metadata-data")
            await ExistingCatalogUpgradesWithoutReplacingMedia();
        else if (args.Length > 0)
            await RealLibraryRescanAndCancellationPreservePublishedGeneration();
    }

    private async Task SingleDiscPublishesHighlightsAndSkipsUnchangedSource()
    {
        // Exercise the production per-disc scan/publication path without scanning
        // unrelated ISOs or copying a multi-gigabyte source into the test workspace.
        string iso = Path.GetFullPath(args[1]);
        var definition = store.SaveDefinitions([new(Guid.Empty, Path.GetDirectoryName(iso)!)]).Single();
        var library = store.Read().Libraries.Single(l => l.Id == definition.Id);
        ScanStatus status = ScanStatus.Idle;
        var importer = new DiscScanner(store, paths, log, null, change => status = change(status));
        Task<DiscRecord> Process() => importer.ProcessAsync(library, IsoScanSource.FromPath(library.Path, iso),
            Path.GetFullPath("tools/ffmpeg/win-x64/ffmpeg.exe"), CancellationToken.None);
        await Process();
        var disc = store.Read().Libraries.Single(l => l.Id == library.Id).Discs.Single();
        Check(disc.State == "ready", "Single ISO published: " + disc.Error);
        using var manifest = JsonDocument.Parse(File.ReadAllText(store.ResolveDataFile(disc.ManifestPath!)));
        Check(manifest.RootElement.GetProperty("disc").GetProperty("menuAssets").EnumerateArray().Any(a => a.GetProperty("highlightSheets").GetArrayLength() > 0), "Production scanner publishes highlight descriptors");
        var pngs = manifest.RootElement.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("path").GetString()!.EndsWith(".png")).ToArray();
        Check(pngs.Length > 0, "Production scanner registers PNG assets");
        string generationRoot = Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath!))!;
        Check(pngs.All(a => File.Exists(Path.Combine(generationRoot, a.GetProperty("path").GetString()!))), "All published PNG files exist");
        Check(!Directory.EnumerateFiles(generationRoot, "*.vob", SearchOption.AllDirectories).Any(), "No raw VOBs published");
        await Process();
        Check(status.Skipped == 1, "Highlight profile skips unchanged disc on subsequent scan");
        Console.WriteLine("Published isolated manifest: " + store.ResolveDataFile(disc.ManifestPath!));
    }

    private async Task ExistingCatalogUpgradesWithoutReplacingMedia()
    {
        // Copy only into this test's freshly created workspace. Never modify installed data.
        string originalRoot = Path.GetFullPath(args[1]);
        var originalCatalog = JsonSerializer.Deserialize<LibraryCatalog>(File.ReadAllText(Path.Combine(originalRoot, "libraries.json")), LibraryStore.Json)!;
        var library = originalCatalog.Libraries.Single(l => l.Enabled);
        if (args[0] == "--metadata-data")
        {
            // Normalize only the isolated fixture if the real source files were reorganized
            // since its catalog was scanned. This is not production move detection.
            var sources = Directory.EnumerateFiles(library.Path, "*.iso", SearchOption.AllDirectories).Select(p => new FileInfo(p)).ToArray();
            foreach (var disc in library.Discs.Where(d => !File.Exists(Path.Combine(library.Path, d.RelativePath))))
            {
                var matches = sources.Where(f => f.Length == disc.SourceBytes && f.LastWriteTimeUtc == disc.SourceModifiedUtc).ToArray();
                if (matches.Length != 1) throw new Exception("Cannot locate unchanged source for metadata fixture: " + disc.Name);
                disc.RelativePath = Path.GetRelativePath(library.Path, matches[0].FullName);
            }
        }
        foreach (var disc in library.Discs)
        {
            string oldManifest = Path.Combine(originalRoot, disc.ManifestPath!);
            string oldDirectory = Path.GetDirectoryName(oldManifest)!;
            string newDirectory = Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath!))!;
            foreach (string file in Directory.EnumerateFiles(oldDirectory, "*", SearchOption.AllDirectories))
            {
                string destination = Path.Combine(newDirectory, Path.GetRelativePath(oldDirectory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
        }
        store.Update(c => { foreach (var l in c.Libraries) l.Enabled = false; c.Libraries.Add(library); });
        scanner.Start(library.Id); await Wait();
        var upgraded = store.Read().Libraries.Single(l => l.Id == library.Id);
        Check(upgraded.Discs.All(d => d.State == "ready" && d.NavigationProfile == Starfin.Dvd.NativeNavigationProfile.Profile), "Old import upgrades navigation profile");
        if (args[0] == "--upgrade-data") Check(log.Read(null, 500).Lines.Any(l => l.Contains("reusing unchanged images")), "Upgrade reuses extracted media");
        else Check(scanner.Status.Skipped == library.Discs.Count && scanner.Status.Imported == 0, "Metadata-only scan skips all media/navigation processing");
        Check(upgraded.Discs.All(d => d.MetadataId is not null && app.Services.GetRequiredService<MetadataStore>().Read(d.MetadataId) is not null), "Scans create metadata for every ready disc");
        foreach (var disc in upgraded.Discs)
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(store.ResolveDataFile(disc.ManifestPath!)));
            Check(manifest.RootElement.GetProperty("navigationStatus").GetString() != "reviewed", "Upgrade uses only generic navigation");
            Console.WriteLine($"{disc.Name}: {disc.NavigationStatus}");
            var previous = library.Discs.Single(d => d.Id == disc.Id);
            if (args[0] == "--metadata-data") Check(previous.ManifestPath == disc.ManifestPath, "Metadata does not replace published asset generation");
            using var before = JsonDocument.Parse(File.ReadAllText(Path.Combine(originalRoot, previous.ManifestPath!)));
            Check(before.RootElement.GetProperty("assets").GetRawText() == manifest.RootElement.GetProperty("assets").GetRawText(), "Asset hashes/paths/sizes unchanged during navigation-only upgrade");
        }
        scanner.Start(library.Id); await Wait();
        Check(scanner.Status.Skipped == upgraded.Discs.Count, "Upgraded discs skip on next scan");
    }

    private async Task RealLibraryRescanAndCancellationPreservePublishedGeneration()
    {
        string isoFolder = Path.GetFullPath(args[0]);
        var real = store.SaveDefinitions([new(Guid.Empty, isoFolder)]).Single();
        scanner.Start(real.Id); await Wait();
        var discs = store.Read().Libraries.Single(x => x.Id == real.Id).Discs;
        foreach (var disc in discs) Console.WriteLine($"{disc.Name}: {disc.State} {disc.Error}");
        Check(discs.Count > 0 && discs.All(d => d.State == "ready"), "Test ISOs imported successfully");
        await NativeExtractionChecks.Run(Path.Combine(isoFolder, discs[0].RelativePath), Path.Combine(root, "native-extraction"), Check);
        foreach (var disc in discs)
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(store.ResolveDataFile(disc.ManifestPath!)));
            Check(manifest.RootElement.GetProperty("navigationStatus").GetString() != "reviewed", "Scan does not use prepared overrides");
            Check(manifest.RootElement.GetProperty("assets").GetArrayLength() > 0, "Imported assets recorded");
            Check(!Directory.EnumerateFiles(Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath!))!, "*.vob", SearchOption.AllDirectories).Any(), "VOB intermediates not persisted");
        }
        var identities = discs.Select(d => d.Id).ToArray();
        scanner.Start(real.Id); await Wait();
        Check(scanner.Status.Skipped == discs.Count && scanner.Status.Imported == 0, "Unchanged discs skipped on second scan");
        Check(store.Read().Libraries.Single(x => x.Id == real.Id).Discs.Select(d => d.Id).SequenceEqual(identities), "Disc IDs stable");
        var previousManifest = discs[0].ManifestPath;
        store.Update(c => c.Libraries.Single(x => x.Id == real.Id).Discs[0].NavigationProfile = null);
        scanner.Start(real.Id); await Wait();
        Check(scanner.Status.Imported == 1 && scanner.Status.Skipped == discs.Count - 1, "Navigation-profile upgrade refreshes one manifest");
        discs = store.Read().Libraries.Single(x => x.Id == real.Id).Discs;
        Check(discs[0].ManifestPath != previousManifest && log.Read(null, 500).Lines.Any(x => x.Contains("reusing unchanged images")), "Navigation upgrade reuses media and publishes atomically");
        // Force regeneration without touching the ISO, then cancel and retain the previous manifest.
        var original = discs[0];
        store.Update(c => c.Libraries.Single(x => x.Id == real.Id).Discs[0].ProcessingProfile = "force-check");
        scanner.Start(real.Id);
        for (int i = 0; i < 500 && !scanner.Status.Stage.StartsWith("Encoding full", StringComparison.Ordinal); i++) await Task.Delay(100);
        var job = scanner.Status;
        Check(job.Running, "Regeneration active before cancel");
        Check((await client.PutAsJsonAsync(route + "Libraries", new[] { real })).StatusCode == HttpStatusCode.Conflict, "Library edits rejected during scan");
        scanner.Cancel(job.JobId!.Value); await Wait();
        var cancelled = store.Read().Libraries.Single(x => x.Id == real.Id).Discs.Single(d => d.Id == original.Id);
        Check(scanner.Status.State == "cancelled" && cancelled.ManifestPath == original.ManifestPath && File.Exists(store.ResolveDataFile(cancelled.ManifestPath!)), "Cancel preserves old generation");
        Check(!Directory.EnumerateDirectories(paths.Scratch).Any(), "Scratch cleaned after cancel");
    }

    private async Task Wait()
    {
        string? previous = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        while (scanner.Status.Running)
        {
            string stage = scanner.Status.Stage;
            if (stage != previous) { Console.WriteLine(stage); previous = stage; }
            await Task.Delay(200, timeout.Token);
        }
        // Status switches immediately before worker releases the scan reservation.
        await Task.Delay(100);
    }
}
