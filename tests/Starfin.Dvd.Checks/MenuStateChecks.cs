using System.Text.Json.Nodes;
using Starfin.Dvd;

static class MenuStateChecks
{
    public static void Run()
    {
        int count = 0;
        void Check(bool value, string why) { if (!value) throw new Exception(why); count++; }
        JsonObject Screen(string asset, params JsonObject[] actions) => new()
        {
            ["assetId"] = asset, ["buttonGroup"] = 1,
            ["buttons"] = new JsonObject(actions.Select((a, i) => new KeyValuePair<string, JsonNode?>((i + 1).ToString(), a)))
        };
        JsonObject Link(string target, int focus = 1) => new() { ["action"] = "navigate", ["screen"] = target, ["focusButton"] = focus };
        JsonObject Play(int title) => new() { ["action"] = "select", ["title"] = title, ["chapter"] = 1 };
        var equivalent = new JsonObject {
            ["root"] = Screen("root", Link("a", 1), Link("b", 2)),
            ["a"] = Screen("shared", Link("a")), ["b"] = Screen("shared", Link("b")),
            ["orphan"] = Screen("unused", Play(9))
        };
        var reduced = MenuStateReducer.Reduce(equivalent, "root", default);
        Check(reduced.Screens.Count == 2, "Equivalent cyclic states merge and unreachable states are removed");
        var buttons = reduced.Screens["root"]!["buttons"]!;
        Check(buttons["1"]!["screen"]!.GetValue<string>() == buttons["2"]!["screen"]!.GetValue<string>(), "Incoming edges share equivalent screen");
        Check(buttons["1"]!["focusButton"]!.GetValue<int>() == 1 && buttons["2"]!["focusButton"]!.GetValue<int>() == 2, "Incoming focus remains distinct");
        var differing = new JsonObject {
            ["root"] = Screen("root", Link("a"), Link("b")),
            ["a"] = Screen("same", Link("c")), ["b"] = Screen("same", Link("d")),
            ["c"] = Screen("same2", Play(1)), ["d"] = Screen("same2", Play(2))
        };
        Check(MenuStateReducer.Reduce(differing, "root", default).Screens.Count == 5, "Different downstream title targets remain separate even with identical media");

        MenuAsset Asset(params string[] commands) => new()
        {
            Id = "menu", TitleSet = 0, SourceFile = "VIDEO_TS.VOB", FirstSector = 1, LastSector = 2, Image = "menu.jpg", Seconds = 1,
            Navigation = [new NavigationSnapshot(1, 1, 0, 90000, 1, "", 0, 0, 0, [], commands.Select((c,i) => new Button(i+1,1,10,10,20,20,1,1,1,1,false,1,c)).ToList())]
        };
        DiscManifest Disc(List<string> pre, MenuAsset asset) => new()
        {
            SourceFileName = "synthetic.iso", VolumeLabel = "TEST", IfoSha256 = "not-a-profile",
            VideoManagerMenus = [new MenuLanguage("en", 1, [new Pgc { Number = 1, EntryMenu = "title", PreCommands = pre,
                ProgramStartCells = [1], Cells = [new Cell(1, 1, 1, 2, 1, 1, 0, 0, 255, 0)] }])], MenuAssets = [asset]
        };
        var focus = MenuNavigationBuilder.Build(Disc([], Asset("5604000004000001", "5604000008000001", "7104000000010001")));
        Check(focus.MenuScreens == 1 && !focus.LimitReached, "Different incoming highlights and an unused register do not multiply equivalent menus");
        var focusButtons = focus.MenuMap["screens"]![focus.InitialScreen!]!["buttons"]!;
        Check(focusButtons["2"]!["focusButton"]!.GetValue<int>() == 2, "Focus-only canonicalization preserves the requested highlight");
        var temporary = MenuNavigationBuilder.Build(Disc(["7100000000000000", "7A00000000400000", "4100000080000000", "5100000080000000"], Asset("2004000000000001")));
        Check(temporary.InitialScreen is not null && temporary.UnsupportedButtons == 0, "OR and register SetSTN support temporary subtitle-register changes that are restored before reaching the menu");
        var unknown = MenuNavigationBuilder.Build(Disc(["6100000000940000", "7A00000000400000", "20A4000000400001"], Asset("2004000000000001")));
        Check(unknown.InitialScreen is null && unknown.Issues.Any(i => i.Contains("unknown player register")), "Unknown input remains unknown through OR and entry failure is reported");
        var rejected = MenuNavigationBuilder.Build(Disc([], Asset("51060000C0000401")));
        Check(rejected.MenuScreens == 1 && rejected.UnsupportedButtons == 1, "Rejected subtitle action cannot leak its speculative destination into the graph");
        var deferred = Disc([], Asset("7104000500010001"));
        var entry = new Pgc { Number = 1, PreCommands = ["4100008500000000"] };
        deferred.TitleSets.Add(new TitleSet(1, new("PAL", "4:3", 720, 576), new("PAL", "4:3", 720, 576), [], [], [entry], []));
        Check(MenuNavigationBuilder.Build(deferred).UnsupportedButtons == 1, "Deferred title-entry audio write is not advertised as plain navigation");
        entry.PreCommands.Insert(0, "7100000500000000");
        Check(MenuNavigationBuilder.Build(deferred).UnsupportedButtons == 0, "A register overwritten before title stream selection is not treated as a deferred intent");
        var bounded = MenuNavigationBuilder.Build(Disc([], Asset("7304000000010001")));
        Check(bounded.LimitReached && bounded.Status == "partial" && bounded.UniqueMenuAssets == 1, "A genuine unresolved state explosion is bounded and explicitly distinguished from physical menus");
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        try { MenuStateReducer.Reduce(equivalent, "root", cancel.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { count++; }
        Console.WriteLine($"{count} menu-state equivalence and command checks passed.");
    }
}
