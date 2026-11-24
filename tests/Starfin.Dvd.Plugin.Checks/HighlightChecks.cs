using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;
using Starfin.Dvd;
using Starfin.Dvd.Plugin;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin.Import;

static class HighlightChecks
{
    public static async Task Run(HttpClient client, IServiceProvider services, string? discFile = null, string? menuFile = null)
    {
        int count = 0;
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); count++; }
        var store = services.GetRequiredService<LibraryStore>();
        var paths = services.GetRequiredService<ImportPaths>();
        Guid library = Guid.NewGuid(), disc = Guid.NewGuid();
        string generation = Guid.NewGuid().ToString("N");
        string relative = $"discs/{disc:N}/{generation}/manifest.json";
        var (directory, png, manifest, nav) = CreateHighlightFixture(paths, relative);
        store.Update(c => c.Libraries.Add(new() { Id = library, Name = "Highlight fixture", Path = paths.Root,
            Discs = [new() { Id = disc, Name = "Fixture", RelativePath = "fixture.iso", State = "ready", ManifestPath = relative }] }));
        string route = $"/jellyfin/Starfin/Dvd/Discs/{disc:D}";
        try
        {
            client.DefaultRequestHeaders.Remove("X-Test-User");
            using var anonymous = await client.GetAsync($"{route}/Assets/{generation}/sheet.png");
            Check(anonymous.StatusCode == HttpStatusCode.Unauthorized, "PNG requires authentication");
            client.DefaultRequestHeaders.Add("X-Test-User", "highlight-check");
            var response = JsonNode.Parse(await client.GetStringAsync(route + "/Manifest"))!;
            var sheet = response["disc"]!["menuAssets"]![0]!["highlightSheets"]![0]!;
            string imagePath = sheet["path"]!.GetValue<string>();
            Check(imagePath == $"Starfin/Dvd/Discs/{disc:D}/Assets/{generation}/sheet.png", "Sheet path uses generation asset route");
            Check(sheet["sprites"]![0]!["destination"]!["x"]!.GetValue<int>() == 20, "Sprite coordinates survive projection");
            Check(response["assets"]![0]!["contentType"]!.GetValue<string>() == "image/png", "Manifest advertises PNG MIME");
            using var image = await client.GetAsync("/jellyfin/" + imagePath);
            Check(image.StatusCode == HttpStatusCode.OK, "PNG works with server base path");
            Check(image.Content.Headers.ContentType?.MediaType == "image/png", "PNG response MIME");
            Check((await image.Content.ReadAsByteArrayAsync()).SequenceEqual(png), "PNG bytes unchanged");
            Check(image.Headers.CacheControl?.Private == true && image.Headers.CacheControl.MaxAge == TimeSpan.FromHours(1), "PNG private one-hour cache");
            using var head = await client.SendAsync(new(HttpMethod.Head, "/jellyfin/" + imagePath));
            Check(head.IsSuccessStatusCode && head.Content.Headers.ContentType?.MediaType == "image/png", "PNG HEAD supported");
            foreach (var pair in new[] { ("background.jpg", "image/jpeg"), ("preview.mp4", "video/mp4") })
            {
                using var old = await client.GetAsync($"{route}/Assets/{generation}/{pair.Item1}");
                Check(old.IsSuccessStatusCode && old.Content.Headers.ContentType?.MediaType == pair.Item2, "Existing asset MIME preserved");
            }
            Check((await client.GetAsync($"{route}/Assets/{Guid.NewGuid():N}/sheet.png")).StatusCode == HttpStatusCode.NotFound, "Wrong generation rejected");
            Check((await client.GetAsync($"{route}/Assets/{generation}/unregistered.png")).StatusCode == HttpStatusCode.NotFound, "Unregistered PNG rejected");
            ExactLiveNavigationSelectsOnlyUnambiguousSheets(response, nav, imagePath, Check);
            // Fresh provider for the edited isolated fixture; production scans publish new generations.
            manifest["disc"]!["menuAssets"]![0]!.AsObject().Remove("highlightSheets");
            ImportFixture.Write(Path.Combine(directory, "manifest.json"), manifest.ToJsonString());
            var fresh = new ScannedDiscProvider(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<ScannedDiscProvider>.Instance);
            Check(fresh.Find(disc.ToString()) is not null, "Manifests without optional sheet remain supported");
        }
        finally
        {
            client.DefaultRequestHeaders.Remove("X-Test-User");
            store.Update(c => c.Libraries.RemoveAll(l => l.Id == library));
        }
        Console.WriteLine($"PASS {count} highlight asset checks");
        if (discFile is not null && menuFile is not null)
        {
            using var saved = JsonDocument.Parse(File.ReadAllText(discFile));
            using var native = JsonDocument.Parse(File.ReadAllText(menuFile));
            var menu = native.RootElement;
            int vts = menu.GetProperty("Vts").GetInt32(); uint sector = menu.GetProperty("Sector").GetUInt32();
            var asset = saved.RootElement.GetProperty("menuAssets").EnumerateArray().Single(a =>
                a.GetProperty("titleSet").GetInt32() == vts && a.GetProperty("firstSector").GetUInt32() <= sector
                && a.GetProperty("lastSector").GetUInt32() >= sector);
            var selected = DvdMenuHighlights.Select(asset, menu);
            Check(selected is not null && selected["sprites"]!.AsArray().Count > 0, "Actual native event selects scanned artwork");
            Console.WriteLine("PASS native/scanner highlight match: " + Path.GetFileName(Path.GetDirectoryName(discFile)));
        }
    }

    private static (string Directory, byte[] Png, JsonNode Manifest, NavigationSnapshot Navigation) CreateHighlightFixture(ImportPaths paths, string relative)
    {
        string directory = Path.GetDirectoryName(Path.Combine(paths.Root, relative))!;
        Directory.CreateDirectory(Path.Combine(directory, "images"));
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(directory, "images", "sheet.png"), png);
        File.WriteAllBytes(Path.Combine(directory, "images", "background.jpg"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(directory, "preview.mp4"), [4, 5, 6]);
        var manifest = JsonNode.Parse("""
            {"disc":{"menuAssets":[{"id":"menu-fixture","vob":null,"image":"images/background.jpg","previewVideo":"preview.mp4",
            "highlightSheets":[{"schemaVersion":"starfin-dvd-highlight-sheet/1","path":"images/sheet.png","width":1,"height":1,
            "sprites":[{"buttonId":1,"state":"selected","source":{"x":0,"y":0,"width":1,"height":1},"destination":{"x":20,"y":30,"width":1,"height":1}}]}]}]},
            "assets":[{"path":"images/sheet.png","bytes":68,"sha256":"fixture"},{"path":"images/background.jpg","bytes":3,"sha256":"fixture"},{"path":"preview.mp4","bytes":3,"sha256":"fixture"}]}
            """)!;
        var nav = new NavigationSnapshot(0, 1, 0, 0, 1, "1000", 0, 0, 0, ["001000F0", "00200080"],
            [new(1, 1, 20, 30, 1, 1, 1, 1, 1, 1, false, 1, "")]);
        var preparedSheet = manifest["disc"]!["menuAssets"]![0]!["highlightSheets"]![0]!;
        preparedSheet["pgc"] = 2; preparedSheet["cell"] = 1; preparedSheet["palette"] = "fixture";
        preparedSheet["subpictureStream"] = 0; preparedSheet["navigationKey"] = NavReader.HighlightKey(nav);
        ImportFixture.Write(Path.Combine(directory, "manifest.json"), manifest.ToJsonString());
        return (directory, png, manifest, nav);
    }

    private static void ExactLiveNavigationSelectsOnlyUnambiguousSheets(JsonNode response, NavigationSnapshot nav, string imagePath, Action<bool, string> Check)
    {
        var projected = response["disc"]!["menuAssets"]![0]!;
        var menu = JsonSerializer.SerializeToNode(new { Pgc = 2, Cell = 1, Palette = "fixture", Subtitle = 0, navigation = nav })!;
        JsonNode? Select() => DvdMenuHighlights.Select(JsonSerializer.SerializeToElement(projected), JsonSerializer.SerializeToElement(menu));
        var active = Select();
        Check(active?["path"]?.GetValue<string>() == imagePath && active["navigationKey"] is null, "Session selects exact variant without internal matching fields");
        foreach (string field in new[] { "Pgc", "Cell", "Subtitle" })
        {
            var old = menu[field]!.DeepClone(); menu[field] = 9;
            Check(Select() is null, "Different " + field + " falls back"); menu[field] = old;
        }
        menu["Palette"] = "different"; Check(Select() is null, "Palette mismatch falls back"); menu["Palette"] = "fixture";
        menu["Subtitle"] = -128; Check(Select() is not null, "Forced-only SPU flag preserves physical stream match");
        menu["Subtitle"] = -1; Check(Select() is null, "Unavailable subpicture falls back"); menu["Subtitle"] = 0;
        var variants = projected["highlightSheets"]!.AsArray(); variants.Add(variants[0]!.DeepClone());
        Check(Select() is null, "Ambiguous sheets fall back"); variants.RemoveAt(1);
        menu["navigation"] = JsonSerializer.SerializeToNode(nav with { HighlightColors = ["00000000"] });
        Check(Select() is null, "Changed live button palette falls back");
    }
}
