using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Import;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;

static class LibraryChecks
{
    public static Task Run(HttpClient client, IServiceProvider services, bool populated, bool live, bool startupOnly = false) =>
        new Scenarios(client, services, populated, live, startupOnly).Run();

    // Live navigation deliberately follows authored first-play before requesting a menu.
    private sealed class Scenarios(HttpClient client, IServiceProvider services, bool populated, bool live, bool startupOnly)
    {
        private int count;
        private bool checkedRescan;
        private const string prefix = "/jellyfin/Starfin/Dvd/";
        private void Check(bool value, string reason) { if (!value) throw new Exception(reason); count++; }
        private void User(string? user) { client.DefaultRequestHeaders.Remove("X-Test-User"); if (user != null) client.DefaultRequestHeaders.Add("X-Test-User", user); }
        public async Task Run()
        {
            try
            {
                await DiscoveryRequiresAuthentication();
                await CatalogProjectsAuthenticatedDiscContracts();
                if (!populated)
                {
                    await LibraryListingsUseTheSameAlphabeticalOrder();
                    await LibraryTitlesSortByNameThenPremiereDate();
                }
                Console.WriteLine($"Passed {count} native-library client checks.");
            }
            finally { User(null); }
        }

        private async Task LibraryListingsUseTheSameAlphabeticalOrder()
        {
            var store = services.GetRequiredService<LibraryStore>();
            var paths = services.GetRequiredService<ImportPaths>();
            var catalogPath = Path.Combine(paths.Root, "libraries.json");
            var first = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var second = Guid.Parse("00000000-0000-0000-0000-000000000002");
            var last = Guid.NewGuid();
            var disabled = Guid.NewGuid();
            Guid[] expected = [first, second, last];
            Guid[] fixtures = [first, second, last, disabled];
            store.Update(c => c.Libraries.AddRange([
                new() { Id = last, Name = "Zoo" },
                new() { Id = second, Name = "alpha" },
                new() { Id = disabled, Name = "aardvark", Enabled = false },
                new() { Id = first, Name = "Alpha" }
            ]));
            try
            {
                var before = File.ReadAllBytes(catalogPath);
                User("library-check");
                using var clientCatalog = JsonDocument.Parse(await client.GetStringAsync(prefix + "Libraries"));
                var clientIds = clientCatalog.RootElement.GetProperty("libraries").EnumerateArray()
                    .Where(l => fixtures.Contains(l.GetProperty("id").GetGuid())).Select(l => l.GetProperty("id").GetGuid());
                Check(clientIds.SequenceEqual(expected), "Client catalog sorts enabled libraries by name then ID");

                User("admin");
                using var configuration = JsonDocument.Parse(await client.GetStringAsync(prefix + "Configuration/Libraries"));
                var configLibraries = configuration.RootElement.GetProperty("catalog").GetProperty("libraries").EnumerateArray()
                    .Where(l => fixtures.Contains(l.GetProperty("id").GetGuid())).ToArray();
                Check(configLibraries.Select(l => l.GetProperty("id").GetGuid()).SequenceEqual([disabled, ..expected]),
                    "Configuration catalog uses the same sort and retains disabled records");
                Check(File.ReadAllBytes(catalogPath).SequenceEqual(before), "Listing libraries does not rewrite the persisted catalog");
            }
            finally { store.Update(c => c.Libraries.RemoveAll(l => fixtures.Contains(l.Id))); }
        }

        private async Task LibraryTitlesSortByNameThenPremiereDate()
        {
            var store = services.GetRequiredService<LibraryStore>();
            var metadata = services.GetRequiredService<MetadataStore>();
            var paths = services.GetRequiredService<ImportPaths>();
            var libraryId = Guid.NewGuid();
            DvdMetadata[] releases =
            [
                new() { Id = Guid.NewGuid(), Name = "The Story" },
                new() { Id = Guid.NewGuid(), Name = "The Story", Details = new() { PremiereDate = new DateTime(2000, 11, 1) } },
                new() { Id = Guid.NewGuid(), Name = "the story", Details = new() { PremiereDate = new DateTime(2000, 1, 5) } }
            ];
            DiscRecord Disc(string name, Guid? metadataId = null) => new()
            {
                Id = Guid.NewGuid(), Name = name, MetadataId = metadataId, ManifestPath = "unloaded-fixture.json"
            };
            var unknown = Disc("Edition A", releases[0].Id);
            var newer = Disc("Edition B", releases[1].Id);
            var older = Disc("Edition C", releases[2].Id);
            var first = Disc("A Different Story");
            try
            {
                foreach (var release in releases) metadata.Save(release);
                store.Update(c => c.Libraries.Add(new()
                {
                    Id = libraryId, Name = "Title order fixture", Discs = [unknown, newer, older, first]
                }));
                User("library-check");
                using var listing = JsonDocument.Parse(await client.GetStringAsync(prefix + $"Libraries/{libraryId:D}"));
                var ordered = listing.RootElement.GetProperty("titles").EnumerateArray().Select(title => title.GetProperty("id").GetGuid());
                Check(ordered.SequenceEqual([first.Id, older.Id, newer.Id, unknown.Id]),
                    "Library detail sorts by display title, then full premiere date with unknown dates last");
            }
            finally
            {
                store.Update(c => c.Libraries.RemoveAll(library => library.Id == libraryId));
                foreach (var release in releases)
                    if (Directory.Exists(metadata.DirectoryFor(release.Id)))
                        ImportPaths.DeleteOwnedDirectory(metadata.DirectoryFor(release.Id), paths.Root);
            }
        }

        private async Task DiscoveryRequiresAuthentication()
        {
            User(null);
            Check((await client.GetAsync(prefix + "Info")).StatusCode == HttpStatusCode.Unauthorized, "Info discovery requires authentication");
            Check((await client.GetAsync(prefix + "Libraries")).StatusCode == HttpStatusCode.Unauthorized, "Catalog requires authentication");
            User("library-check");
            using (var response = await client.GetAsync(prefix + "Info"))
            {
                Check(response.StatusCode == HttpStatusCode.OK, "Ordinary authenticated user can discover version through server base path");
                Check(response.Headers.CacheControl?.NoStore == true, "Info discovery is not cached");
                using var version = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Check(version.RootElement.GetProperty("version").GetString() == typeof(Plugin).Assembly.GetName().Version!.ToString(3),
                    "Discovery reports loaded assembly version without requiring configured libraries");
                var artwork = services.GetRequiredService<ArtworkStore>();
                Check(version.RootElement.GetProperty("homeImageTag").GetString() == artwork.HomeImageTag
                    && artwork.Get(null).ImagePath == "Starfin/Dvd/Images/Home?tag=" + artwork.HomeImageTag,
                    "Discovery tag matches Home artwork without loading libraries");
                Check(version.RootElement.EnumerateObject().Count() == 3 && version.RootElement.TryGetProperty("capabilities", out _), "Discovery exposes version, home image tag and capabilities");
            }
            Check((await client.GetAsync(prefix + "Version")).StatusCode == HttpStatusCode.NotFound, "Removed Version route has no alias");
        }

        private async Task CatalogProjectsAuthenticatedDiscContracts()
        {
            using var catalog = JsonDocument.Parse(await client.GetStringAsync(prefix + "Libraries"));
            foreach (var library in catalog.RootElement.GetProperty("libraries").EnumerateArray())
            {
                using var listing = JsonDocument.Parse(await client.GetStringAsync("/jellyfin/" + library.GetProperty("libraryPath").GetString()));
                foreach (var title in listing.RootElement.GetProperty("titles").EnumerateArray())
                {
                    string id = title.GetProperty("id").GetString()!;
                    string manifestUrl = "/jellyfin/" + title.GetProperty("manifestPath").GetString();
                    using var manifest = JsonDocument.Parse(await client.GetStringAsync(manifestUrl));
                    var disc = manifest.RootElement;
                    Check(disc.GetProperty("schemaVersion").GetString() == "starfin-dvd-disc/2", "Native disc contract");
                    Check(!disc.TryGetProperty("menuMap", out _) && !disc.TryGetProperty("defaultSelection", out _), "No static action shortcuts");
                    Check(disc.GetProperty("session").GetProperty("schemaVersion").GetString() == "starfin-dvd-session/1", "Session contract advertised");
                    if (live && await LiveSessionPreservesOwnershipAndAuthoredNavigation(title, library, disc, id)) continue;
                    User(null); Check((await client.GetAsync(manifestUrl)).StatusCode == HttpStatusCode.Unauthorized, "Manifest authenticated"); User("library-check");
                }
            }
        }

        private async Task<bool> LiveSessionPreservesOwnershipAndAuthoredNavigation(JsonElement title, JsonElement library, JsonElement disc, string id)
        {
            string start = prefix + $"Discs/{id}/Sessions";
            Guid requestId = Guid.NewGuid();
            using var created = await client.PostAsJsonAsync(start, new { requestId });
            Check(created.StatusCode == HttpStatusCode.Created, "Session starts: " + await created.Content.ReadAsStringAsync());
            string sessionPath = start + "/" + requestId;
            try
            {
                await SessionOwnershipAndCommandAdmission(start, sessionPath, requestId);
                await WaitForPlayableStartup(sessionPath);
                Console.WriteLine("PASS native startup: " + title.GetProperty("name").GetString());
                if (startupOnly)
                {
                    await ClientFailurePreservesOriginalError(sessionPath);
                    return true; // Startup-only checks skip the remaining per-title assertions, as before.
                }
                await AuthoredMenuNavigationRetainsAssetsAcrossRescan(sessionPath, title, library, disc);
            }
            finally { User("library-check"); await client.DeleteAsync(sessionPath); }
            Check((await client.GetAsync(sessionPath)).StatusCode == HttpStatusCode.NotFound, "Closed sessions inaccessible");
            return false;
        }

        private async Task SessionOwnershipAndCommandAdmission(string start, string sessionPath, Guid requestId)
        {
            using var repeated = await client.PostAsJsonAsync(start, new { requestId });
            Check(repeated.StatusCode == HttpStatusCode.Created, "Repeated start is idempotent");
            User("other-client");
            Check((await client.GetAsync(sessionPath)).StatusCode == HttpStatusCode.NotFound, "Other token cannot access session");
            User("library-check");
            Guid second = Guid.NewGuid();
            using var secondStart = await client.PostAsJsonAsync(start, new { requestId = second });
            Check(secondStart.StatusCode == HttpStatusCode.Created, "Same token supports separate sessions");
            using var third = await client.PostAsJsonAsync(start, new { requestId = Guid.NewGuid() });
            Check(third.StatusCode == HttpStatusCode.TooManyRequests, "Two-session bound enforced");
            await client.DeleteAsync(start + "/" + second);
            using var invalid = await client.PostAsJsonAsync(sessionPath + "/Commands", new { requestId = Guid.NewGuid(), revision = -1, action = "button", button = 1 });
            Check(invalid.StatusCode == HttpStatusCode.Conflict, "Stale menu revision rejected");
        }

        private async Task WaitForPlayableStartup(string sessionPath)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(50);
            bool reached = false;
            while (DateTimeOffset.UtcNow < deadline)
            {
                using var status = JsonDocument.Parse(await client.GetStringAsync(sessionPath));
                var current = status.RootElement;
                string state = current.GetProperty("state").GetString()!;
                Check(state != "failed", "Native state is healthy: " + current.GetRawText());
                if (state == "menu") { Check(current.GetProperty("menu").GetProperty("buttons").GetArrayLength() > 0, "Live buttons are available"); reached = true; break; }
                if (state is "playing" or "awaitingCompletion")
                {
                    var playback = current.GetProperty("playback");
                    string url = "/jellyfin/" + playback.GetProperty("playlistPath").GetString();
                    string playlist = await client.GetStringAsync(url);
                    Check(!playlist.Contains("#EXT-X-TARGETDURATION:0"), "Startup HLS has a positive target duration");
                    string segment = playlist.Split('\n').First(l => l.Trim().Length > 0 && !l.StartsWith('#')).Trim();
                    string segmentUrl = url[..(url.LastIndexOf('/') + 1)] + segment;
                    using var response = await client.GetAsync(segmentUrl);
                    Check(response.IsSuccessStatusCode && (await response.Content.ReadAsByteArrayAsync()).Length > 188, "Authenticated HLS works under server base path");
                    User(null); Check((await client.GetAsync(segmentUrl)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous HLS denied");
                    User("other-client"); Check((await client.GetAsync(segmentUrl)).StatusCode == HttpStatusCode.NotFound, "Other client HLS denied");
                    User("library-check");
                    using var wrong = await client.PostAsJsonAsync(sessionPath + "/Commands", new { requestId = Guid.NewGuid(), action = "complete", playbackId = Guid.NewGuid() });
                    Check(wrong.StatusCode == HttpStatusCode.Conflict, "Wrong playback completion rejected");
                    reached = true; break;
                }
                await Task.Delay(200);
            }
            Check(reached, "Native session reaches media within startup budget");
        }

        private async Task ClientFailurePreservesOriginalError(string sessionPath)
        {
            using var stateBeforeFailure = JsonDocument.Parse(await client.GetStringAsync(sessionPath));
            if (stateBeforeFailure.RootElement.GetProperty("state").GetString() == "menu")
            {
                Check(stateBeforeFailure.RootElement.GetProperty("playback").ValueKind == JsonValueKind.Null,
                    "Opening menu does not publish startup video");
                return;
            }
            var playbackId = stateBeforeFailure.RootElement.GetProperty("playback").GetProperty("playbackId").GetGuid();
            using var failed = await client.PostAsJsonAsync(sessionPath + "/Commands", new { requestId = Guid.NewGuid(), action = "playbackFailed", playbackId });
            Check(failed.IsSuccessStatusCode, "Client failure accepted");
            await Task.Delay(750);
            using var stateAfterExit = JsonDocument.Parse(await client.GetStringAsync(sessionPath));
            Check(stateAfterExit.RootElement.GetProperty("state").GetString() == "failed"
                && stateAfterExit.RootElement.GetProperty("error").GetString() == "Client could not play the DVD stream.",
                "Helper shutdown preserves the original client failure");
            return;
        }

        private async Task AuthoredMenuNavigationRetainsAssetsAcrossRescan(string sessionPath, JsonElement title, JsonElement library, JsonElement disc)
        {
            // Follow authored startup rather than interrupting first-play with Menu.
            bool selected = false;
            bool requestedMenu = false;
            var menuRequestAfter = DateTimeOffset.UtcNow.AddSeconds(10);
            var deadline = DateTimeOffset.UtcNow.AddMinutes(4);
            while (DateTimeOffset.UtcNow < deadline)
            {
                using var status = JsonDocument.Parse(await client.GetStringAsync(sessionPath));
                var current = status.RootElement;
                string state = current.GetProperty("state").GetString()!;
                Check(state != "failed", "Menu navigation remains healthy: " + current.GetRawText());
                if (!requestedMenu && state != "menu" && DateTimeOffset.UtcNow > menuRequestAfter)
                {
                    using var request = await client.PostAsJsonAsync(sessionPath + "/Commands", new { requestId = Guid.NewGuid(), revision = current.GetProperty("revision").GetInt64(), action = "menu" });
                    Check(request.IsSuccessStatusCode, "User can request Menu during authored startup");
                    requestedMenu = true;
                    continue;
                }
                if (state == "awaitingCompletion")
                {
                    using var complete = await client.PostAsJsonAsync(sessionPath + "/Commands", new { requestId = Guid.NewGuid(), action = "complete", playbackId = current.GetProperty("playback").GetProperty("playbackId").GetGuid() });
                    Check(complete.IsSuccessStatusCode, "Authored intro continuation accepted");
                }
                if (state == "still" && current.GetProperty("still").GetProperty("expiresUtc").ValueKind == JsonValueKind.String
                    && current.GetProperty("still").GetProperty("expiresUtc").GetDateTimeOffset() <= DateTimeOffset.UtcNow)
                {
                    using var skip = await client.PostAsJsonAsync(sessionPath + "/Commands", new { requestId = Guid.NewGuid(), revision = current.GetProperty("revision").GetInt64(), action = "stillComplete" });
                    Check(skip.IsSuccessStatusCode, "Finite authored still completes");
                }
                if (state == "menu")
                {
                    var menu = current.GetProperty("menu");
                    Check(menu.GetProperty("sourceWidth").GetInt32() > 0, "Menu supplies coordinate dimensions");
                    var command = new { requestId = Guid.NewGuid(), revision = current.GetProperty("revision").GetInt64(), action = "button", button = menu.GetProperty("buttons")[0].GetProperty("id").GetInt32() };
                    using var activated = await client.PostAsJsonAsync(sessionPath + "/Commands", command);
                    Check(activated.IsSuccessStatusCode, "Native menu button accepted");
                    using var duplicate = await client.PostAsJsonAsync(sessionPath + "/Commands", command);
                    Check(duplicate.IsSuccessStatusCode, "Duplicate button command is idempotent");
                    selected = true; break;
                }
                await Task.Delay(200);
            }
            Check(selected, "DVD Menu reaches interactive menu");
            await Task.Delay(500);
            using (var status = JsonDocument.Parse(await client.GetStringAsync(sessionPath)))
                Check(status.RootElement.GetProperty("state").GetString() != "failed", "Native button execution succeeds");
            Console.WriteLine("PASS native menu/button: " + title.GetProperty("name").GetString());
            if (!checkedRescan)
            {
                var scanner = services.GetRequiredService<Starfin.Dvd.Plugin.Import.LibraryScanner>();
                var job = scanner.Start(library.GetProperty("id").GetGuid());
                var scanDeadline = DateTimeOffset.UtcNow.AddMinutes(2);
                while (scanner.Status.State == "running" && DateTimeOffset.UtcNow < scanDeadline) await Task.Delay(100);
                Check(scanner.Status.State == "completed", "Isolated rescan completes while session is active: " + scanner.Status);
                string retainedAsset = disc.GetProperty("assets")[0].GetProperty("path").GetString()!;
                Check((await client.GetAsync("/jellyfin/" + retainedAsset)).IsSuccessStatusCode, "Active session retains its old asset generation across rescan");
                checkedRescan = true;
            }
        }
    }
}
