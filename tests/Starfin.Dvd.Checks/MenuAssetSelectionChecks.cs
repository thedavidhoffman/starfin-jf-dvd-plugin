using System.Text.Json;
using Starfin.Dvd;

static class MenuAssetSelectionChecks
{
    public static void Run(Action<bool, string> check)
    {
        MenuAsset Asset(string id, int set, uint sector, double seconds, bool buttons = false) => new()
        {
            Id = id, TitleSet = set, SourceFile = "menu.vob", FirstSector = sector, LastSector = sector + 9, Seconds = seconds,
            Navigation = buttons ? [new(sector, 1, 0, 0, 1, "", 0, 0, 0, [], [new(1, 1, 0, 0, 10, 10, 1, 1, 1, 1, false, 0, "")])] : []
        };
        Cell Cell(MenuAsset a) => new(1, a.Seconds, a.FirstSector, a.LastSector, 1, 1, 0, 0, 0, 0);
        var menu = Asset("interactive", 1, 10, 1, true);
        var background = Asset("background", 1, 20, 30);
        var dummy = Asset("dummy", 1, 30, 1);
        var trailer = Asset("trailer", 1, 40, 300);
        var otherSet = Asset("other-set", 2, 20, 30);
        var otherLanguage = Asset("other-language", 1, 50, 30);
        var orphan = Asset("orphan-interactive", 1, 60, .48, true);
        var vmgMenu = Asset("vmg-menu", 0, 10, 1, true);
        var vmgBackground = Asset("vmg-background", 0, 20, 10);
        var manifest = new DiscManifest
        {
            SourceFileName = "synthetic.iso", VolumeLabel = "", IfoSha256 = "",
            MenuAssets = [menu, background, dummy, trailer, otherSet, otherLanguage, orphan, vmgMenu, vmgBackground],
            VideoManagerMenus = [new("en", 0, [new() { Number = 1, Cells = [Cell(vmgMenu), Cell(vmgBackground)] }])],
            TitleSets = [new(1, new("PAL", "4:3", 720, 576), new("PAL", "4:3", 720, 576), [], [], [],
                [new("en", 0, [new() { Number = 1, Next = 2, Cells = [Cell(menu), Cell(background), Cell(dummy)] },
                    new() { Number = 2, Cells = [Cell(trailer)] }]),
                 new("fr", 0, [new() { Number = 1, Cells = [Cell(otherLanguage)] }])])]
        };
        var before = JsonSerializer.Serialize(manifest);
        var selected = MenuAssetSelection.Select(manifest).Select(a => a.Id).ToHashSet();
        check(selected.Contains(menu.Id) && selected.Contains(orphan.Id), "Keep every interactive cell, including short/unassociated cells");
        check(selected.Contains(background.Id), "Keep long background in interactive PGC");
        check(selected.Contains(vmgMenu.Id) && selected.Contains(vmgBackground.Id), "Keep VMG interactive PGC media");
        check(!selected.Contains(trailer.Id), "Do not follow Next links into standalone content");
        check(!selected.Contains(otherSet.Id), "Do not cross title sets with identical sector ranges");
        check(!selected.Contains(otherLanguage.Id), "Do not cross language units with identical PGC numbers");
        check(!selected.Contains(dummy.Id), "Do not introduce short noninteractive dummy assets");
        check(before == JsonSerializer.Serialize(manifest), "Selection preserves full disc structure");
        manifest.MenuAssets.Clear(); manifest.MenuAssets.Add(trailer);
        check(MenuAssetSelection.Select(manifest).Count == 0, "Noninteractive-only discs require no pre-encoded menus");
    }

    public static void Saved(string path, Action<bool, string> check)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var root = json.RootElement.TryGetProperty("disc", out var disc) ? disc : json.RootElement;
        var manifest = root.Deserialize<DiscManifest>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var selected = MenuAssetSelection.Select(manifest);
        var previous = manifest.MenuAssets.Where(a => a.Navigation.Count > 0 || a.Seconds >= 3).ToArray();
        check(manifest.MenuAssets.Where(a => a.Navigation.Count > 0).All(selected.Contains), manifest.SourceFileName + ": all interactive cells retained");
        check(selected.All(previous.Contains), manifest.SourceFileName + ": no new unvalidated media cells introduced");
        Console.WriteLine($"SELECTION {manifest.SourceFileName}: {previous.Length} -> {selected.Count} assets; video source {previous.Where(a => a.Seconds >= 3).Sum(a => a.Seconds):F1}s -> {selected.Where(a => a.Seconds >= 3).Sum(a => a.Seconds):F1}s");
    }
}
