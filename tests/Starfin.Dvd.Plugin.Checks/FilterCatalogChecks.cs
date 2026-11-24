using Starfin.Dvd.Plugin.Configuration;
using Starfin.Dvd.Plugin.Controllers;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Starfin.Dvd;
using Starfin.Dvd.Plugin;

static class FilterCatalogChecks
{
    internal static async Task Run(HttpClient client)
    {
        await AuthenticatedDiscovery(client);
        await CatalogSurvivesCapabilityChanges();
        Console.WriteLine("PASS grouped filter catalog, ordering, descriptions and all capability states");
    }

    private static async Task AuthenticatedDiscovery(HttpClient client)
    {
        using var unauthorized = await client.GetAsync("/jellyfin/Starfin/Dvd/Filters");
        Require(unauthorized.StatusCode == HttpStatusCode.Unauthorized, "Catalog requires authentication");
        client.DefaultRequestHeaders.Add("X-Test-User", "filter-check");
        try
        {
            using var response = await client.GetAsync("/jellyfin/Starfin/Dvd/Filters");
            response.EnsureSuccessStatusCode();
            Require(response.Headers.CacheControl?.NoStore == true, "Catalog is not cached");
            using var catalog = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            ValidateCatalog(catalog.RootElement);
            using var info = JsonDocument.Parse(await client.GetStringAsync("/jellyfin/Starfin/Dvd/Info"));
            Require(info.RootElement.GetProperty("capabilities").GetRawText() == catalog.RootElement.GetProperty("capabilities").GetRawText(),
                "Info and Filters capability shapes match");
            Require(catalog.RootElement.GetProperty("capabilities").GetProperty("videoFilters").GetProperty("state").GetString() == "available", "Available discovery fixture");
        }
        finally { client.DefaultRequestHeaders.Remove("X-Test-User"); }
    }

    private static async Task CatalogSurvivesCapabilityChanges()
    {
        foreach (bool available in new[] { false, true })
        {
            var answer = new TaskCompletionSource<FilterProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var service = new DvdFilterCapabilities(_ => answer.Task, _ => { }, TimeProvider.System);
            var controller = new DvdFiltersController(service)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            JsonElement Read() => JsonSerializer.SerializeToElement(((JsonResult)controller.Get()).Value,
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var checking = Read();
            ValidateCatalog(checking);
            var pending = checking.GetProperty("capabilities").GetProperty("videoFilters");
            Require(pending.GetProperty("state").GetString() == "checking" && pending.GetProperty("checkedAtUtc").ValueKind == JsonValueKind.Null,
                "Checking retains explicit null timestamp");
            answer.SetResult(new(available, available ? "Video filters are available." : "Fixture unavailable.", "fixture"));
            var expected = await FilterCapabilityChecks.Completed(service);
            var completed = Read();
            ValidateCatalog(completed);
            Require(completed.GetProperty("noFilter").GetRawText() == checking.GetProperty("noFilter").GetRawText() &&
                completed.GetProperty("categories").GetRawText() == checking.GetProperty("categories").GetRawText(), "Capability state never removes catalog entries");
            Require(completed.GetProperty("capabilities").GetProperty("videoFilters").GetRawText() == JsonSerializer.Serialize(expected),
                "Capability state, message and timestamp are preserved");
        }
    }

    private static void ValidateCatalog(JsonElement value)
    {
        Fields(value, "noFilter", "categories", "capabilities");
        Fields(value.GetProperty("capabilities"), "videoFilters");
        Fields(value.GetProperty("capabilities").GetProperty("videoFilters"), "state", "message", "checkedAtUtc");
        var categories = value.GetProperty("categories");
        string[] categoryNames = ["CRT Displays", "Picture Effects", "Stylized"];
        string[][] ids = [["crt-tv", "soft-crt", "newpixie", "newpixie-mini", "pvm-grille"],
            ["grain", "mono", "saturation", "chroma-shift"],
            ["eink", "gameboy", "amber-terminal", "green-terminal", "paper-terminal"]];
        string[][] names = [["CRT TV", "Soft CRT", "NewPixie CRT", "NewPixie Mini", "PVM Grille"],
            ["Grain", "Mono", "Saturation", "Chroma Shift"],
            ["Eink", "Game Boy", "Amber Terminal", "Green Terminal", "Paper Terminal"]];
        Require(categories.GetArrayLength() == 3, "Exactly three categories");
        var seen = new HashSet<string>();
        var expectedDescriptions = new Dictionary<string, string>
        {
            ["none"] = "Plays the video without an added visual effect.",
            ["grain"] = "Adds animated film grain, especially in darker areas.",
            ["mono"] = "Converts the picture to black and white.",
            ["saturation"] = "Boosts color intensity for a more vivid picture.",
            ["crt-tv"] = "Recreates a classic television with curved edges, scanlines, color bleed, and static.",
            ["eink"] = "Simulates a paper display with limited gray tones and refresh ghosting.",
            ["amber-terminal"] = "An amber monochrome display with scanlines, glow, and lingering image trails.",
            ["green-terminal"] = "A green monochrome display with scanlines, glow, and lingering image trails.",
            ["paper-terminal"] = "A crisp white monochrome display with scanlines and lighter glow and image trails.",
            ["pvm-grille"] = "A sharp broadcast-monitor look with fine scanlines and subtle highlight glow.",
            ["soft-crt"] = "Softens the picture with gentle glow, scanlines, and film grain.",
            ["chroma-shift"] = "Adds colored fringes near the edges of the picture.",
            ["newpixie"] = "Recreates an aged CRT display with curved edges, rolling scanlines, blur, and ghosting.",
            ["newpixie-mini"] = "A lighter CRT look with curved edges and static scanlines, without motion trails.",
            ["gameboy"] = "Recreates a green Game Boy LCD with 480 dots across, dithering, and motion trails.",
        };
        void Filter(JsonElement filter, string id, string name)
        {
            Fields(filter, "id", "name", "description");
            Require(filter.GetProperty("id").GetString() == id && filter.GetProperty("name").GetString() == name, "Filter order and name: " + id);
            Require(seen.Add(id), "Duplicate filter: " + id);
            Require(expectedDescriptions.Remove(id, out var description) && filter.GetProperty("description").GetString() == description, "Preserved description: " + id);
        }
        Filter(value.GetProperty("noFilter"), "none", "None");
        for (int i = 0; i < categories.GetArrayLength(); i++)
        {
            var category = categories[i];
            Fields(category, "name", "filters");
            Require(category.GetProperty("name").GetString() == categoryNames[i], "Category order");
            var filters = category.GetProperty("filters");
            Require(filters.GetArrayLength() == ids[i].Length, "Category size: " + categoryNames[i]);
            for (int j = 0; j < filters.GetArrayLength(); j++) Filter(filters[j], ids[i][j], names[i][j]);
        }
        Require(expectedDescriptions.Count == 0, "All previous descriptions retained");
        Require(seen.SetEquals(DvdFilterCatalog.Presets.Select(p => p.Name).Append("none")), "Every supported effect appears exactly once");
    }

    private static void Fields(JsonElement value, params string[] names) => Require(
        value.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(names.Order()), "Exact public fields: " + string.Join(", ", names));
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
