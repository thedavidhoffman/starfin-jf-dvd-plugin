using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class MigrationChecks
{
    public static async Task Run(HttpClient client, IServiceProvider services)
    {
        int count = 0;
        void Check(bool value, string reason) { if (!value) throw new Exception(reason); count++; }
        var store = services.GetRequiredService<LibraryStore>();
        var paths = services.GetRequiredService<ImportPaths>();
        Guid libraryId = Guid.NewGuid(), discId = Guid.NewGuid();
        string generation = Guid.NewGuid().ToString("N");
        string manifestPath = $"discs/{discId:N}/{generation}/manifest.json";
        string absolute = store.ResolveDataFile(manifestPath);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        var original = new JsonObject {
            ["navigationStatus"] = "reviewed", ["initialScreen"] = "home", ["assets"] = new JsonArray(),
            ["menuMap"] = new JsonObject { ["screens"] = new JsonObject { ["home"] = new JsonObject { ["buttons"] = new JsonObject {
                ["1"] = new JsonObject { ["action"] = "select", ["title"] = 1, ["chapter"] = 1 } } } } },
            ["disc"] = new JsonObject { ["sourceBytes"] = 10, ["menuAssets"] = new JsonArray(), ["reviewedInterpretation"] = new JsonObject { ["privatePreparedLabels"] = true } }
        };
        File.WriteAllText(absolute, original.ToJsonString());
        store.Update(c => c.Libraries.Add(new LibraryRecord { Id = libraryId, Name = "Migration check", Path = paths.Root,
            Discs = [new DiscRecord { Id = discId, Name = "Imported DVD", RelativePath = "missing.iso", State = "ready", ManifestPath = manifestPath, NavigationStatus = "reviewed" }] }));
        client.DefaultRequestHeaders.Add("X-Test-User", "migration");
        try
        {
            async Task Verify()
            {
                using var response = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Discs/{discId}/Manifest"));
                var m = response.RootElement;
                Check(m.GetProperty("navigationStatus").GetString() == "rescan-required", "Old mappings require rescan");
                Check(m.GetProperty("initialScreen").ValueKind == JsonValueKind.Null && m.GetProperty("defaultSelection").ValueKind == JsonValueKind.Null, "Old entry/default selection suppressed");
                Check(!m.GetProperty("menuMap").GetProperty("screens").EnumerateObject().Any() && m.GetProperty("playableTitles").GetArrayLength() == 0, "Old actions cannot be served");
                Check(!m.GetProperty("playbackAvailable").GetBoolean(), "Old mapped playback unavailable");
                Check(!m.GetProperty("disc").TryGetProperty("reviewedInterpretation", out _), "Old annotations removed from client contract");
                using var listing = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Libraries/{libraryId}"));
                Check(listing.RootElement.GetProperty("titles")[0].GetProperty("navigationStatus").GetString() == "rescan-required", "Catalog exposes rescan requirement");
                using var start = await client.PostAsJsonAsync($"/jellyfin/Starfin/Dvd/Discs/{discId}/Playback", new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 1 });
                Check(start.StatusCode == HttpStatusCode.Conflict, "Cached prepared selection requires rescan before playback");
            }
            await Verify();
            store.Update(c => c.Libraries.Single(l => l.Id == libraryId).Discs[0].NavigationStatus = "partial");
            await Verify(); // Stored manifest itself is authoritative even if catalog status differs.
            original["navigationStatus"] = "partial";
            original["menuMap"] = new JsonObject { ["screens"] = new JsonObject() };
            original["initialScreen"] = null;
            File.WriteAllText(absolute, original.ToJsonString());
            using var refreshed = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Discs/{discId}/Manifest"));
            Check(refreshed.RootElement.GetProperty("navigationStatus").GetString() == "partial", "Published generic result becomes visible without restart");
            Check((await client.GetAsync("/jellyfin/Starfin/Dvd/Demos")).StatusCode == HttpStatusCode.NotFound, "Demo catalog removed");
            Check(!typeof(Plugin).Assembly.GetManifestResourceNames().Any(n => n.Contains("Demo")), "Plugin contains no embedded demo resources");
            Check(!typeof(Starfin.Dvd.MenuNavigationBuilder).Assembly.GetManifestResourceNames().Any(n => n.EndsWith("menu-map.json")), "Core contains no prepared maps");
        }
        finally
        {
            client.DefaultRequestHeaders.Remove("X-Test-User");
            store.Update(c => c.Libraries.RemoveAll(l => l.Id == libraryId));
            ImportPaths.DeleteOwnedDirectory(Path.GetDirectoryName(absolute)!, paths.Root);
        }
        Console.WriteLine($"Passed {count} migration checks.");
    }
}
