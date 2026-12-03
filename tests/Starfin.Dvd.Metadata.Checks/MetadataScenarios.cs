using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MediaBrowser.Model.Drawing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin.Import;

// One title lifecycle is intentional: identify, publish artwork, enrich, reidentify, then hide the library.
sealed partial class MetadataScenarios(WebApplication app, HttpClient client, string root, Lookup lookup, Images images, PosterProcessor processor)
{
    private int count;
    private readonly LibraryStore store = app.Services.GetRequiredService<LibraryStore>();
    private readonly MetadataStore metadata = app.Services.GetRequiredService<MetadataStore>();
    private readonly MetadataService service = app.Services.GetRequiredService<MetadataService>();
    private readonly Guid lib = Guid.NewGuid();
    private readonly DiscRecord first = Disc("Buck Rogers (1979)/Season 1 Disc-01 complete.iso");
    private readonly DiscRecord second = Disc("Buck Rogers (1979)/BUCK DISK02.iso");
    private readonly DiscRecord movie = Disc("Disney/Example Movie (1981).iso");
    private readonly DiscRecord rootDisc = Disc("Example Disc 1.iso");
    private readonly DiscRecord rootCompanion = Disc("Example Disk-02.iso");
    private readonly DiscRecord failed = Disc("Offline (2000).iso");
    private readonly DiscRecord other = Disc("Other (2001).iso");
    private (Guid Id, string Name, int? Year, int? DiscNumber, int? SideNumber) groupIdentity => DvdTitleGrouping.Identity(lib, first);
    private Guid movieId => DvdTitleGrouping.Identity(lib, movie).Id;
    private string route => $"/jellyfin/Starfin/Dvd/Configuration/Libraries/{lib:D}/Discs/{movie.Id:D}/Metadata";
    private string metadataUrl => $"/jellyfin/Starfin/Dvd/Titles/{movieId:D}/Metadata";
    private string logoUrl = "";
    private MetadataView view = null!;
    private DvdMetadata enriched = null!, visible = null!;
    private void Check(bool condition, string message) { if (!condition) throw new Exception(message); count++; }
    private static DiscRecord Disc(string path) => new() { Id = Guid.NewGuid(), Name = Path.GetFileNameWithoutExtension(path), RelativePath = path, State = "ready", ManifestPath = null };
    private static MetadataCandidate Match(string type, string name, int year, string id) => new(type, name, year, "Overview", new() { ["Tmdb"] = id }, "TheMovieDb", "https://images.example/poster.jpg");

    public async Task Run()
    {
        DiscIdentityUsesFolderAndLibraryBoundaries();
        NumberedRootFilenamesGroupByTitleAndYear();
        DiscAndSideMarkersKeepDedicatedTitleFoldersTogether();
        ACollectionCanContainOneNumberedTitle();
        CollectionsCanUseSeparateDiscNumberRanges();
        await AutomaticMatchingGroupsDiscsAndRetriesPosters();
        await ManualIdentificationRequiresAdminAndPreservesCorrections();
        await PublishedPostersHaveStableAuthenticatedIdentity();
        await PosterResizingUsesJellyfinCacheWithoutMutatingOriginals();
        await CatalogAndManifestExposeResolvedMetadata();
        await EnrichmentBackfillsWithoutRematching();
        await FailedEnrichmentRetriesWithoutDiscardingUsableData();
        await MissingArtworkRetriesOnlyDownloads();
        await RichMetadataAndArtworkHaveAuthenticatedEndpoints();
        await PosterChoicesPreserveTitleAndManualSelection();
        await ReidentificationClearsObsoleteDetailsAndArtwork();
        await DisabledLibrariesHideMetadataAndArtwork();
        await CollectionsRegroupUnidentifiedDiscsByStory();
        Console.WriteLine($"Passed {count} metadata checks. Isolated data: {root}");
    }

    private void DiscIdentityUsesFolderAndLibraryBoundaries()
    {
        store.Update(c => c.Libraries.Add(new() { Id = lib, Name = "DVDs", Path = root + "-isos", Discs = [first, second, movie, rootDisc, failed, other, rootCompanion] }));
        var b = DvdTitleGrouping.Identity(lib, second);
        Check(groupIdentity.Id == b.Id && groupIdentity.Name == "Buck Rogers" && groupIdentity.Year == 1979 && groupIdentity.DiscNumber == 1 && b.DiscNumber == 2, "Flexible disc markers share folder metadata");
        Check(DvdTitleGrouping.Identity(lib, movie).Name == "Example Movie", "Organizational folder is not a title");
        Check(DvdTitleGrouping.Identity(lib, rootDisc).Name == "Example", "Root disc uses the filename title without its disc marker");
        Check(DvdTitleGrouping.Identity(Guid.NewGuid(), first).Id != groupIdentity.Id, "Groups scoped to library");
        Check(DvdTitleGrouping.Identity(lib, Disc("Discipline 1 (2000).iso")).DiscNumber is null, "No substring marker");
        Check(DvdTitleGrouping.Identity(lib, Disc("X (2000)/disc1extra.iso")).DiscNumber is null, "Disc number requires boundary");
    }

    private void NumberedRootFilenamesGroupByTitleAndYear()
    {
        var theatrical = DvdTitleGrouping.Identity(lib, Disc("Blade Runner - Theatrical (1982) - (Disc 1) - Side 1.iso"));
        var companion = DvdTitleGrouping.Identity(lib, Disc("BLADE_RUNNER - Disk_02 - Theatrical (1982) - Side_02.iso"));
        Check(theatrical.Id == companion.Id && theatrical.Name == "Blade Runner - Theatrical" && theatrical.Year == 1982,
            "Disc and side markers can appear before or after the title year");
        Check(theatrical.DiscNumber == 1 && theatrical.SideNumber == 1 && companion.DiscNumber == 2 && companion.SideNumber == 2,
            "Root grouping keeps each ISO's disc and side numbers");
        foreach (string distinct in new[] { "Blade Runner - Final Cut (1982) - Disc 2.iso", "Blade Runner - Theatrical (1992) - Disc 2.iso",
            "Blade Runner - Theatrical - Disc 2.iso", "Blade Runner - Theatrical (1982).iso", "Blade Runner - Theatrical (1982)/Disc 2.iso" })
            Check(DvdTitleGrouping.Identity(lib, Disc(distinct)).Id != theatrical.Id, "Distinct root or folder identity for " + distinct);
        Check(DvdTitleGrouping.Identity(lib, Disc("Side 1.iso")).Id != DvdTitleGrouping.Identity(lib, Disc("Side 2.iso")).Id,
            "Marker-only filenames do not supply a group title");
        var yearOnly = DvdTitleGrouping.Identity(lib, Disc("Disc 1 (1982).iso"));
        Check(yearOnly.Name == "Disc 1" && yearOnly.Year == 1982, "A year without a title retains the per-file lookup label");
    }

    private void DiscAndSideMarkersKeepDedicatedTitleFoldersTogether()
    {
        string[] files = ["Example (1982)/Disc 1/Side 1/movie.iso", "Example (1982)/Disc 1/Side 2/second half.iso",
            "Example (1982)/Example - Disk-02 - Side 1.iso"];
        var folders = DvdTitleGrouping.FindCollectionFolders(files);
        var titles = files.Select(file => DvdTitleGrouping.Identity(lib, Disc(file), folders)).ToArray();
        Check(folders.Count == 0 && titles.All(title => title.Id == titles[0].Id && title.Name == "Example" && title.Year == 1982),
            "Different authored slots in a dedicated folder still share the folder title");
        Check(titles.Select(title => (title.DiscNumber, title.SideNumber)).SequenceEqual(new (int?, int?)[] { (1, 1), (1, 2), (2, 1) }),
            "Nested folder and filename markers preserve each disc-and-side number");
    }

    private void ACollectionCanContainOneNumberedTitle()
    {
        const string title = "Doctor Who - The Five Doctors";
        string[] paths = [$"Peter Davison/{title} (disc 1).iso", $"Peter Davison/{title} (disc 2).iso",
            "Peter Davison/Doctor Who - Black Orchid.iso", "Peter Davison/Doctor Who - Frontios.iso",
            $"{title} (1983)/{title} - Disc 1.iso", $"{title} (1983)/{title} - Disc 2.iso", $"{title} (1983)/Extras.iso"];
        var folders = DvdTitleGrouping.FindCollectionFolders(paths);
        Check(folders.SetEquals(["Peter Davison"]), "Standalone stories identify a collection without taking over a dedicated title folder that has extras");
        var identities = paths.Select(path => DvdTitleGrouping.Identity(lib, Disc(path), folders)).ToArray();
        Check(identities[0].Id == identities[1].Id && identities[0].Name == title && identities[0].DiscNumber == 1 && identities[1].DiscNumber == 2,
            "The Five Doctors discs share the filename title inside the collection");
        Check(identities[2].Name == "Doctor Who - Black Orchid" && identities[2].Id != identities[0].Id && identities[2].Id != identities[3].Id,
            "Standalone stories retain their own metadata identities");
        Check(identities[4].Id == identities[5].Id && identities[4].Year == 1983 && identities[4].Id != identities[0].Id,
            "The dedicated title folder retains its year and grouping boundary");
    }

    private void CollectionsCanUseSeparateDiscNumberRanges()
    {
        string[] paths = ["Double Feature/Film A - Disc 1.iso", "Double Feature/Film A - Disc 2.iso",
            "Double Feature/Film B - Disc 3.iso", "Double Feature/Film B - Disc 4.iso"];
        var folders = DvdTitleGrouping.FindCollectionFolders(paths);
        Check(folders.SetEquals(["Double Feature"]), "Two named sets identify a collection when their disc numbers do not overlap");
        var titles = paths.Select(path => DvdTitleGrouping.Identity(lib, Disc(path), folders)).ToArray();
        Check(titles[0].Id == titles[1].Id && titles[0].Name == "Film A" && titles[2].Id == titles[3].Id &&
            titles[2].Name == "Film B" && titles[0].Id != titles[2].Id, "Each numbered set receives the filename title and its own metadata ID");
        Check(titles.Select(title => title.DiscNumber).SequenceEqual(new int?[] { 1, 2, 3, 4 }), "Grouping preserves disc numbers across sets");
    }

    private async Task CollectionsRegroupUnidentifiedDiscsByStory()
    {
        var libraryId = Guid.NewGuid();
        string[] stories = ["Carnival of Monsters", "Day of the Daleks", "Frontier in Space"];
        var discs = stories.SelectMany(story => new[] { 1, 2 }.Select(number => Disc($"Jon Pertwee/Doctor Who - {story} (disc {number}).iso"))).ToList();
        var legacy = DvdTitleGrouping.Identity(libraryId, discs[0]);
        metadata.Save(new() { Id = legacy.Id, Name = legacy.Name, QueryName = legacy.Name, Status = "unmatched" });
        foreach (var disc in discs) disc.MetadataId = legacy.Id;
        store.Update(c => c.Libraries.Add(new() { Id = libraryId, Name = "Doctor Who", Path = root + "-collection", Discs = discs }));

        var folders = DvdTitleGrouping.FindCollectionFolders(discs.Select(disc => disc.RelativePath));
        Check(folders.SetEquals(["Jon Pertwee"]), "Same disc numbers on different stories identify a collection folder");
        store.Update(c => c.Libraries.Single(l => l.Id == libraryId).CollectionFolders = [..folders]);
        var attempted = new HashSet<Guid>();
        lookup.Result = new([], []);
        int calls = lookup.Calls;
        foreach (var disc in discs) await service.EnsureAsync(libraryId, disc.Id, default, attempted);

        var saved = store.Read().Libraries.Single(l => l.Id == libraryId).Discs;
        var groups = saved.GroupBy(disc => disc.MetadataId).ToArray();
        Check(lookup.Calls == calls + 3 && groups.Length == 3 && groups.All(group => group.Key != legacy.Id),
            "Rescan replaces the old unidentified collection with three separately queried stories");
        foreach (string story in stories)
        {
            var first = saved.Single(disc => disc.Name.Contains(story, StringComparison.Ordinal) && disc.DiscNumber == 1);
            var second = saved.Single(disc => disc.Name.Contains(story, StringComparison.Ordinal) && disc.DiscNumber == 2);
            var reopened = await service.GetAsync(libraryId, second.Id, default);
            Check(first.MetadataId == second.MetadataId && reopened.Id == first.MetadataId && reopened.QueryName == "Doctor Who - " + story,
                "Both discs keep the same story identity when reopened: " + story);
        }
        var remaining = saved.First(disc => disc.Name.Contains(stories[0], StringComparison.Ordinal));
        store.Update(c =>
        {
            foreach (var disc in c.Libraries.Single(l => l.Id == libraryId).Discs.Where(disc => !disc.Name.Contains(stories[0], StringComparison.Ordinal)))
                disc.State = "missing";
        });
        var afterRemoval = await service.GetAsync(libraryId, remaining.Id, default);
        Check(afterRemoval.Id == remaining.MetadataId && afterRemoval.QueryName == "Doctor Who - " + stories[0],
            "Identify retains an unmatched story identity after the other stories disappear");
    }

    private async Task AutomaticMatchingGroupsDiscsAndRetriesPosters()
    {
        lookup.Result = new([Match("Series", "Buck Rogers", 1979, "1"), Match("Series", "Buck Rogers", 1979, "1")], []);
        await service.EnsureAsync(lib, first.Id, default);
        await service.EnsureAsync(lib, second.Id, default);
        Check(lookup.Calls == 1, "One lookup for grouped discs");
        var value = metadata.Read(groupIdentity.Id)!;
        Check(value.MatchSource == "automatic" && value.Type == "Series" && value.Name == "Buck Rogers", "Unique exact automatic match; duplicate provider IDs count once");
        Check(metadata.PosterFile(value) is not null && value.PosterMimeType == "image/jpeg", "Poster stored locally");
        Check(store.Read().Libraries[0].Discs.Take(2).All(d => d.MetadataId == groupIdentity.Id), "Catalog references shared record");
        await service.EnsureAsync(lib, first.Id, default);
        Check(lookup.Calls == 1, "Unchanged match reused");
        lookup.Result = new([Match("Movie", "Example Movie", 1981, "2"), Match("Series", "Example Movie", 1981, "3")], []);
        await service.EnsureAsync(lib, movie.Id, default);
        Check(metadata.Read(DvdTitleGrouping.Identity(lib, movie).Id)!.Status == "unmatched", "Movie/TV ambiguity not guessed");
        int calls = lookup.Calls;
        await service.EnsureAsync(lib, movie.Id, default);
        Check(lookup.Calls == calls, "Unresolved record not repeatedly searched");
        lookup.Result = new([Match("Movie", "Example", 2000, "4")], []);
        await service.EnsureAsync(lib, rootDisc.Id, default);
        Check(metadata.Read(DvdTitleGrouping.Identity(lib, rootDisc).Id)!.Status == "matched", "Unique exact title without year matches");
        calls = lookup.Calls;
        await service.EnsureAsync(lib, rootCompanion.Id, default);
        var rootEntries = store.Read().Libraries.Single(library => library.Id == lib).Discs.Where(disc => disc.Id == rootDisc.Id || disc.Id == rootCompanion.Id).ToArray();
        Check(lookup.Calls == calls && rootEntries.Length == 2 && rootEntries.All(disc => disc.MetadataId == DvdTitleGrouping.Identity(lib, rootDisc).Id)
            && rootEntries.Select(disc => disc.DiscNumber).SequenceEqual(new int?[] { 1, 2 }), "Root ISOs publish one shared metadata entry and individual disc numbers");
        lookup.Result = new([Match("Movie", "Offline", 2000, "5")], ["Series unavailable"]);
        await service.EnsureAsync(lib, failed.Id, default);
        Check(metadata.Read(DvdTitleGrouping.Identity(lib, failed).Id)!.Status == "error", "Partial search failure prevents automatic match");
        Check(store.Read().Libraries[0].Discs.Single(d => d.Id == failed.Id).State == "ready", "Lookup failure does not fail disc");
        lookup.Result = new([Match("Movie", "Offline", 2000, "5")], []);
        images.Fail = true;
        await service.EnsureAsync(lib, failed.Id, default);
        var failedId = DvdTitleGrouping.Identity(lib, failed).Id;
        Check(metadata.Read(failedId)!.Status == "matched" && metadata.View(failedId)!.PosterPath is null, "Poster failure retains metadata");
        images.Fail = false; calls = lookup.Calls;
        await service.EnsureAsync(lib, failed.Id, default);
        Check(lookup.Calls == calls && metadata.View(failedId)!.PosterPath is not null, "Poster retry avoids metadata rematch");
    }

    private async Task ManualIdentificationRequiresAdminAndPreservesCorrections()
    {
        Check((await client.PostAsJsonAsync(route + "/Search", new { name = "Example Movie", year = 1981 })).StatusCode == HttpStatusCode.Unauthorized, "Anonymous identify denied");
        client.DefaultRequestHeaders.Add("X-User", "user");
        Check((await client.PostAsJsonAsync(route + "/Search", new { name = "Example Movie", year = 1981 })).StatusCode == HttpStatusCode.Forbidden, "Non-admin identify denied");
        client.DefaultRequestHeaders.Remove("X-User"); client.DefaultRequestHeaders.Add("X-User", "admin");
        lookup.Result = new([Match("Movie", "Correct Movie", 1982, "6")], []);
        var response = await client.PostAsJsonAsync(route + "/Search", new { name = "Correct Movie", year = 1982 });
        Check(response.IsSuccessStatusCode, "Admin search works with server base path");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Guid choice = json.RootElement.GetProperty("results")[0].GetProperty("candidateId").GetGuid();
        string preview = json.RootElement.GetProperty("results")[0].GetProperty("posterPath").GetString()!;
        Check((await client.GetAsync("/jellyfin/" + preview)).Content.Headers.ContentType!.MediaType == "image/jpeg", "Authenticated poster preview");
        response = await client.PostAsJsonAsync(route + "/Apply", new { candidateId = choice });
        Check(response.IsSuccessStatusCode, "Manual selection saved");
        Check(metadata.Read(movieId)!.MatchSource == "manual" && metadata.Read(movieId)!.Name == "Correct Movie", "Manual match recorded");
        int calls = lookup.Calls; await service.EnsureAsync(lib, movie.Id, default);
        Check(lookup.Calls == calls && metadata.Read(movieId)!.Name == "Correct Movie", "Rescan preserves correction");
        var wrongRoute = route.Replace(movie.Id.ToString("D"), other.Id.ToString("D"));
        Check((await client.PostAsJsonAsync(wrongRoute + "/Apply", new { candidateId = choice })).StatusCode == HttpStatusCode.BadRequest, "Candidate cannot apply to unrelated title");
        Check((await client.PostAsJsonAsync(route + "/Apply", new { candidateId = Guid.NewGuid() })).StatusCode == HttpStatusCode.BadRequest, "Unknown candidate rejected");
        Check((await client.PostAsJsonAsync(route + "/Search", new { name = "", year = 1981 })).StatusCode == HttpStatusCode.BadRequest, "Empty query rejected");
    }

    private async Task PublishedPostersHaveStableAuthenticatedIdentity()
    {
        string generation = Guid.NewGuid().ToString("N");
        string manifestPath = $"discs/{movie.Id:N}/{generation}/manifest.json";
        LibraryStore.AtomicJson(Path.Combine(root, manifestPath), new { schemaVersion = "starfin-dvd-import/1", disc = new { sourceFileName = "fixture.iso", volumeLabel = "", ifoSha256 = new string('0', 64), videoManagerMenus = Array.Empty<object>(), menuAssets = Array.Empty<object>(), titles = Array.Empty<object>(), titleSets = Array.Empty<object>(), sourceBytes = 0 }, assets = Array.Empty<object>(), menuMap = new { screens = new { }, aliases = new { } }, initialScreen = (string?)null, navigationStatus = "uninterpreted" });
        store.Update(c => c.Libraries[0].Discs.Single(d => d.Id == movie.Id).ManifestPath = manifestPath);
        view = metadata.View(movieId)!;
        Check(view.PosterPath!.StartsWith("Starfin/Dvd/Images/Titles/"), "Poster path relative to server base");
        Check(view.PosterPath.Contains("?tag=") && !view.PosterPath.Contains("?v="), "Poster URLs emit tag only");
        var timingOnly = metadata.Read(movieId)!;
        timingOnly.UpdatedUtc = timingOnly.UpdatedUtc.AddMinutes(1);
        metadata.Save(timingOnly);
        Check(metadata.View(movieId)!.PosterPath == view.PosterPath, "Unrelated metadata timestamp does not invalidate poster identity");
        Check(new MetadataStore(new ImportPaths(root, root + "-scratch")).View(movieId)!.PosterPath == view.PosterPath,
            "Poster tag survives metadata store recreation");
        Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).IsSuccessStatusCode, "Published poster accessible");
        Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Metadata/{movieId}/Poster")).StatusCode == HttpStatusCode.NotFound, "Legacy poster route removed");
        client.DefaultRequestHeaders.Remove("X-User");
        Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).StatusCode == HttpStatusCode.Unauthorized, "Published poster requires authentication");
        client.DefaultRequestHeaders.Add("X-User", "user");
        Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).IsSuccessStatusCode, "Ordinary authenticated clients can fetch posters");
        Check(processor.Calls == 0, "Original poster bypasses image processor");
    }

    private async Task PosterResizingUsesJellyfinCacheWithoutMutatingOriginals()
    {
        string resizedFile = Path.Combine(root, "test-jellyfin-cache.jpg");
        await File.WriteAllBytesAsync(resizedFile, [255, 216, 255, 0, 217]);
        processor.OutputPath = resizedFile;
        string posterUrl = "/jellyfin/" + view.PosterPath;
        using (var resized = await client.GetAsync(posterUrl + "&width=252"))
        {
            Check(resized.IsSuccessStatusCode && resized.Content.Headers.ContentType!.MediaType == "image/jpeg", "Resized poster is an image response, not a redirect");
            var returnedImage = await resized.Content.ReadAsByteArrayAsync();
            var expectedImage = await File.ReadAllBytesAsync(resizedFile);
            Check(returnedImage.SequenceEqual(expectedImage), "Response serves Jellyfin processor output");
            Check(processor.Last!.Width == 252 && processor.Last.Height == 378, "Portrait ratio preserved");
            Check(processor.Last.Image.Path == metadata.PosterFile(metadata.Read(movieId)!) && processor.Last.Image.DateModified != default, "Cache receives original identity and modification date");
            Check(processor.Last.Quality == 90 && processor.Last.SupportedOutputFormats.Single() == ImageFormat.Jpg, "JPEG format and quality supplied");
        }
        processor.Size = new ImageDimensions(1200, 800);
        await client.GetAsync(posterUrl + "&width=252");
        Check(processor.Last!.Height == 168, "Landscape ratio preserved");
        processor.Size = new ImageDimensions(600, 600);
        await client.GetAsync(posterUrl + "&width=252");
        Check(processor.Last!.Height == 252, "Square ratio preserved");
        processor.Size = new ImageDimensions(640, 427);
        await client.GetAsync(posterUrl + "&width=252");
        Check(processor.Last!.Height == 168, "Fractional proportional height rounded");
        processor.Size = new ImageDimensions(2000, 1);
        await client.GetAsync(posterUrl + "&width=1");
        Check(processor.Last!.Height == 1, "Height remains at least one pixel");
        foreach (string invalid in new[] { "0", "-1", "2049", "text", "1.5" })
            Check((await client.GetAsync(posterUrl + "&width=" + invalid)).StatusCode == HttpStatusCode.BadRequest, "Invalid width rejected: " + invalid);
        using (var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, posterUrl + "&width=252")))
            Check(head.IsSuccessStatusCode && head.Content.Headers.ContentLength == 5 && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "Resized HEAD returns size without body");
        client.DefaultRequestHeaders.Remove("X-User");
        Check((await client.GetAsync(posterUrl + "&width=252")).StatusCode == HttpStatusCode.Unauthorized, "Resizing requires authentication");
        client.DefaultRequestHeaders.Add("X-User", "user");
        string originalPoster = metadata.PosterFile(metadata.Read(movieId)!)!;
        Check((await File.ReadAllBytesAsync(originalPoster)).SequenceEqual(new byte[] { 255, 216, 255, 217 }), "Resize leaves original bytes untouched");
        var replaced = metadata.Read(movieId)!;
        replaced.PosterFile = "replacement.png"; replaced.PosterMimeType = "image/png";
        await File.WriteAllBytesAsync(Path.Combine(metadata.DirectoryFor(movieId), replaced.PosterFile), [137, 80, 78, 71]);
        metadata.Save(replaced);
        Check(metadata.View(movieId)!.PosterPath != view.PosterPath, "Replacing poster changes image tag");
        await client.GetAsync("/jellyfin/" + metadata.View(movieId)!.PosterPath + "&width=252");
        Check(processor.Last!.Image.Path != originalPoster && processor.Last.SupportedOutputFormats.Single() == ImageFormat.Png, "Replacement uses new cache source and preserves PNG format");
    }

    private async Task CatalogAndManifestExposeResolvedMetadata()
    {
        using (var catalog = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Libraries/{lib:D}")))
        {
            var entry = catalog.RootElement.GetProperty("titles")[0];
            Check(entry.GetProperty("name").GetString() == movie.Name && entry.GetProperty("metadata").GetProperty("name").GetString() == "Correct Movie", "Disc label preserved alongside resolved metadata");
            Check(entry.GetProperty("metadataId").GetGuid() == movieId && entry.GetProperty("year").GetInt32() == 1982, "Metadata reference and compatible year exposed");
            Check(entry.GetProperty("posterPath").GetString() == entry.GetProperty("metadata").GetProperty("posterPath").GetString(), "Compatible poster field matches metadata poster");
        }
        using (var manifest = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Discs/{movie.Id:D}/Manifest")))
            Check(manifest.RootElement.GetProperty("metadata").GetProperty("type").GetString() == "Movie", "Disc manifest includes resolved metadata");
        Check(new MetadataStore(new ImportPaths(root, root + "-scratch")).Read(movieId)!.MatchSource == "manual", "Confirmed metadata survives store recreation");
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try { await service.EnsureAsync(lib, first.Id, cancellation.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { Check(true, "Cancelled metadata work stops"); }
        }
    }

    private async Task EnrichmentBackfillsWithoutRematching()
    {
        // Simulate an existing identified title from before enrichment support.
        var legacy = metadata.Read(groupIdentity.Id)!;
        legacy.DetailsVersion = legacy.ArtworkVersion = legacy.ArtworkDiscoveryVersion = 0;
        legacy.Details = null; metadata.Save(legacy);
        string stablePoster = metadata.View(groupIdentity.Id)!.PosterPath!;
        lookup.Detail = new TitleDetails { OriginalTitle = "Original name", Tagline = "A tagline", RuntimeSeconds = 3600,
            Genres = ["Science fiction"], Studios = ["Studio"], ProductionCountries = ["US"], CommunityRating = 7.2f,
            People = [new("Actor", "Actor", "Captain", 0, new() { ["Tmdb"] = "person1" })], SeriesStatus = "Ended", AirDays = ["Thursday"] };
        lookup.Artwork = [new("Backdrop", "https://images.example/backdrop.jpg", "Provider"), new("Logo", "https://images.example/logo.png", "Provider")];
        images.Payloads["/logo.png"] = [137, 80, 78, 71, 13, 10, 26, 10];
        processor.Size = new ImageDimensions(1000, 500);
        int searchesBefore = lookup.Calls;
        await service.EnsureAsync(lib, first.Id, default);
        enriched = metadata.Read(groupIdentity.Id)!;
        Check(lookup.Calls == searchesBefore && enriched.Details!.People.Single().Role == "Captain", "Backfill gets full details without rematching");
        Check(enriched.Details!.Genres.Single() == "Science fiction" && enriched.Details.RuntimeSeconds == 3600, "Title fields persist separately from disc timeline");
        Check(enriched.DetailsVersion == MetadataService.EnrichmentVersion && enriched.ArtworkVersion == MetadataService.EnrichmentVersion, "Separate stages complete");
        Check(metadata.View(groupIdentity.Id)!.PosterPath == stablePoster, "Enrichment does not change unchanged poster tag");
        Check(metadata.View(groupIdentity.Id)!.Artwork!.Keys.Order().SequenceEqual(new[] { "Backdrop", "Logo", "Poster" }.Order()), "Available artwork only; one per type");
        Check(enriched.ArtworkFiles["Logo"].Mime == "image/png", "Transparent logo keeps PNG");
        int detailCalls = lookup.DetailsCalls, artworkCalls = lookup.ArtworkCalls, downloads = images.Requests;
        await service.EnsureAsync(lib, second.Id, default);
        Check(lookup.DetailsCalls == detailCalls && lookup.ArtworkCalls == artworkCalls && images.Requests == downloads, "Grouped completed enrichment reused without downloads");
        Check(new MetadataStore(new ImportPaths(root, root + "-scratch")).Read(groupIdentity.Id)!.Details!.People.Length == 1, "Full metadata survives restart");
    }

    private async Task FailedEnrichmentRetriesWithoutDiscardingUsableData()
    {
        // A completed provider result with no artwork does not trigger repeated searches.
        Check(metadata.Read(movieId)!.ArtworkDiscoveryVersion == MetadataService.EnrichmentVersion, "Successful empty artwork is complete");
        var legacy = metadata.Read(groupIdentity.Id)!; legacy.DetailsVersion = 0; legacy.ArtworkDiscoveryVersion = 0; legacy.ArtworkVersion = 0; metadata.Save(legacy);
        lookup.DetailsFail = lookup.ArtworkFail = true;
        var attempted = new HashSet<Guid>();
        await service.EnsureAsync(lib, first.Id, default, attempted);
        int detailCalls = lookup.DetailsCalls, artworkCalls = lookup.ArtworkCalls;
        await service.EnsureAsync(lib, second.Id, default, attempted);
        Check(lookup.DetailsCalls == detailCalls && lookup.ArtworkCalls == artworkCalls, "Failed grouped title tried once per scan");
        Check(metadata.Read(groupIdentity.Id)!.Status == "matched" && metadata.Read(groupIdentity.Id)!.Details!.Tagline == "A tagline", "Provider failure preserves identification and usable details");
        Check(metadata.View(groupIdentity.Id)!.Artwork!.ContainsKey("Logo") && metadata.Read(groupIdentity.Id)!.DetailsMessage is not null, "Partial failure preserves artwork and exposes warning");
        lookup.DetailsFail = lookup.ArtworkFail = false;
        await service.EnsureAsync(lib, first.Id, default, new HashSet<Guid>());
        Check(metadata.Read(groupIdentity.Id)!.DetailsMessage is null && metadata.Read(groupIdentity.Id)!.ArtworkVersion == MetadataService.EnrichmentVersion, "Next scan retries failed stages");
    }

    private async Task MissingArtworkRetriesOnlyDownloads()
    {
        // Missing files are repaired without repeating successful provider lookups.
        File.Delete(metadata.ArtworkFile(metadata.Read(groupIdentity.Id)!, "Logo")!);
        images.FailedPaths.Add("/logo.png");
        int detailCalls = lookup.DetailsCalls, artworkCalls = lookup.ArtworkCalls;
        await service.EnsureAsync(lib, first.Id, default);
        Check(metadata.Read(groupIdentity.Id)!.ArtworkVersion == 0 && metadata.View(groupIdentity.Id)!.Artwork!.ContainsKey("Backdrop"), "Download failure preserves other artwork");
        images.FailedPaths.Clear();
        await service.EnsureAsync(lib, first.Id, default);
        Check(lookup.DetailsCalls == detailCalls && lookup.ArtworkCalls == artworkCalls && metadata.ArtworkFile(metadata.Read(groupIdentity.Id)!, "Logo") is not null, "Retry downloads only the missing file");
    }

    private async Task RichMetadataAndArtworkHaveAuthenticatedEndpoints()
    {
        // Expose artwork on an already-visible title; no DVD scan is needed for HTTP fixtures.
        visible = metadata.Read(movieId)!;
        visible.Details = new() { PremiereDate = new DateTime(1982, 6, 25, 0, 0, 0, DateTimeKind.Utc), Tagline = "Full details", People = [new("Actor", "Actor", "Role", 0, [])] };
        visible.ArtworkFiles["Logo"] = enriched.ArtworkFiles["Logo"];
        File.Copy(metadata.ArtworkFile(metadata.Read(groupIdentity.Id)!, "Logo")!, Path.Combine(metadata.DirectoryFor(movieId), visible.ArtworkFiles["Logo"].File), true);
        metadata.Save(visible);
        logoUrl = "/jellyfin/" + metadata.View(movieId)!.Artwork!["Logo"];

        using (var catalog = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Libraries/{lib:D}")))
        {
            var entry = catalog.RootElement.GetProperty("titles")[0];
            Check(entry.GetProperty("premiereDate").GetDateTime() == visible.Details.PremiereDate, "Library exposes full release date");
            Check(entry.GetProperty("metadata").GetProperty("premiereDate").GetDateTime() == visible.Details.PremiereDate, "Summary includes release date");
            Check(!entry.GetProperty("metadata").TryGetProperty("details", out _) && !entry.GetProperty("metadata").TryGetProperty("artwork", out _) && !entry.GetProperty("metadata").TryGetProperty("overview", out _), "Browse metadata omits rich payload");
            Check("/jellyfin/" + entry.GetProperty("metadataPath").GetString() == metadataUrl, "Library supplies relative detail endpoint");
        }
        using (var full = JsonDocument.Parse(await client.GetStringAsync(metadataUrl)))
            Check(full.RootElement.GetProperty("details").GetProperty("people").GetArrayLength() == 1 && full.RootElement.GetProperty("artwork").TryGetProperty("Logo", out _), "Detail endpoint returns credits and artwork");
        Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Titles/{Guid.NewGuid():D}/Metadata")).StatusCode == HttpStatusCode.NotFound, "Unknown title metadata hidden");
        Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Titles/{groupIdentity.Id:D}/Metadata")).StatusCode == HttpStatusCode.NotFound, "Metadata without visible disc hidden");
        using (var logo = await client.GetAsync(logoUrl))
            Check(logo.IsSuccessStatusCode && logo.Content.Headers.ContentType!.MediaType == "image/png" && logo.Headers.CacheControl!.MaxAge == TimeSpan.FromHours(1), "Authenticated tagged artwork streams bytes with private hourly caching");
        await client.GetAsync(logoUrl + "&width=252");
        Check(processor.Last!.Width == 252 && processor.Last.Height == 126 && processor.Last.SupportedOutputFormats.Single() == ImageFormat.Png, "Artwork uses aspect-preserving Jellyfin cache and PNG output");
        Check((await client.GetAsync(logoUrl + "&width=0")).StatusCode == HttpStatusCode.BadRequest, "Artwork validates width");
        Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Images/Titles/{movieId}/Unknown")).StatusCode == HttpStatusCode.NotFound, "Unknown artwork type rejected");
        client.DefaultRequestHeaders.Remove("X-User");
        Check((await client.GetAsync(logoUrl)).StatusCode == HttpStatusCode.Unauthorized, "Artwork requires authentication");
        Check((await client.GetAsync(metadataUrl)).StatusCode == HttpStatusCode.Unauthorized, "Full metadata requires authentication");
        client.DefaultRequestHeaders.Add("X-User", "admin");
    }

    private async Task ReidentificationClearsObsoleteDetailsAndArtwork()
    {
        // Identification replaces stale fields/images; successful completion with no
        // available images must not retain an image belonging to the previous title.
        lookup.Detail = new() { Tagline = "Replacement" }; lookup.Artwork = [];
        lookup.Result = new([Match("Movie", "Replacement", 1990, "new-identity")], []);
        var newSearch = await service.SearchAsync(lib, movie.Id, "Replacement", 1990, default);
        await service.ApplyAsync(lib, movie.Id, newSearch.Results.Single().CandidateId, default);
        Check(metadata.Read(movieId)!.Details!.Tagline == "Replacement" && metadata.Read(movieId)!.Details!.Genres.Length == 0, "Re-identification resets old details");
        Check(metadata.View(movieId)!.Artwork!.Count == 1 && !metadata.View(movieId)!.Artwork!.ContainsKey("Logo"), "Re-identification clears old artwork references");
        string oldImage = Path.Combine(metadata.DirectoryFor(movieId), visible.ArtworkFiles["Logo"].File);
        File.SetLastWriteTimeUtc(oldImage, DateTime.UtcNow.AddHours(-2)); metadata.PruneArtwork(movieId, DateTimeOffset.UtcNow.AddHours(2));
        Check(!File.Exists(oldImage), "Replaced artwork is pruned after grace period");
        await ProviderEnrichmentChecks.Run(Check);
        await MatchingSelectionChecks.Run(store, metadata, service, lookup, Check);
    }

    private async Task DisabledLibrariesHideMetadataAndArtwork()
    {
        store.Update(c => c.Libraries[0].Enabled = false);
        Check((await client.GetAsync(metadataUrl)).StatusCode == HttpStatusCode.NotFound, "Disabled library metadata hidden");
        Check((await client.GetAsync(logoUrl)).StatusCode == HttpStatusCode.NotFound, "Disabled library artwork hidden");
        Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).StatusCode == HttpStatusCode.NotFound, "Disabled library poster hidden");
    }
}
