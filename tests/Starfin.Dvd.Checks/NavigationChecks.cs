using System.Text.Json;
using System.Text.Json.Nodes;
using Starfin.Dvd;

static class NavigationChecks
{
    public static void Run()
    {
        int count = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); count++; }
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        {
            var buck = JsonSerializer.Deserialize<DiscManifest>(File.ReadAllText("tests/Fixtures/buck-rogers-navigation.json"), json)!;
            var result = MenuNavigationBuilder.Build(buck);
            Directory.CreateDirectory("artifacts/buck-rogers");
            File.WriteAllText("artifacts/buck-rogers/navigation.json", JsonSerializer.Serialize(result, new JsonSerializerOptions(json) { WriteIndented = true }));
            Console.WriteLine($"Buck Rogers: {result.Status}, initial={result.InitialScreen}, supported={result.SupportedButtons}, unsupported={result.UnsupportedButtons}");
            Check(result.InitialScreen is not null, "Buck Rogers starting menu resolves");
            var screens = result.MenuMap["screens"]!.AsObject();
            var buckHome = screens[result.InitialScreen!]!["buttons"]!;
            Check(buckHome["1"]!["title"]!.GetValue<int>() == 3, "Main menu Play All resolves through register assignment, transition cells and conditional jumps");
            var episodes = screens[buckHome["2"]!["screen"]!.GetValue<string>()]!["buttons"]!;
            Check(episodes["1"]!["title"]!.GetValue<int>() == 1 && episodes["2"]!["title"]!.GetValue<int>() == 2,
                "The same routing PGC selects distinct episode titles using register state");
            Check(episodes["3"]!["title"]!.GetValue<int>() == 3, "Episode Play All resolves the alternate conditional path");
            Check(episodes["4"]!["action"]!.GetValue<string>() == "navigate", "Return to main menu resolves");
            var setup = screens[buckHome["3"]!["screen"]!.GetValue<string>()]!["buttons"]!;
            Check(setup["1"]!["action"]!.GetValue<string>() == "unsupported", "Subtitle changes cannot silently become navigation");
            Check(setup["5"]!["title"]!.GetValue<int>() == 3, "LinkTailPGC executes post commands with retained Play All state");
            foreach (var screen in screens)
            foreach (var button in screen.Value!["buttons"]!.AsObject())
                if (button.Value!["screen"] is JsonNode destination)
                    Check(screens.ContainsKey(destination.GetValue<string>()), "All generated navigation destinations exist");
            Check(JsonNode.DeepEquals(result.MenuMap, MenuNavigationBuilder.Build(buck).MenuMap), "State graph IDs and actions are deterministic");
            var entryCommands = buck.VideoManagerMenus.Single().ProgramChains.Single(p => p.EntryMenu == "title").PreCommands;
            entryCommands.Clear(); entryCommands.Add("2004000000000001");
            Check(MenuNavigationBuilder.Build(buck).InitialScreen is null, "Cyclic title-menu command terminates without inventing a starting screen");
            entryCommands.Clear(); entryCommands.Add("20A4009400000001");
            Check(MenuNavigationBuilder.Build(buck).InitialScreen is null, "Invalid/unknown commands cannot manufacture an initial menu");
        }
        foreach (string fixture in new[] { "robots", "raiders" })
        {
            var disc = JsonSerializer.Deserialize<DiscManifest>(File.ReadAllText($"artifacts/{fixture}/disc.json"), json)!;
            var result = MenuNavigationBuilder.Build(disc);
            string file = fixture == "robots" ? "robots-of-death" : "raiders";
            var expected = JsonNode.Parse(File.ReadAllText($"examples/{file}.menu-map.json"));
            Check(result.Status == "reviewed" && result.InitialScreen == "home", "Reviewed profile applied by fingerprint");
            Check(JsonNode.DeepEquals(result.MenuMap, expected), "Reviewed menu actions preserved exactly");
            Check(result.SupportedButtons > 0, "Reviewed actions counted");
            var generic = MenuNavigationBuilder.Build(disc, useReviewedProfiles: false);
            Check(generic.Status != "reviewed", "Static analysis cannot claim reviewed interpretation");
            Check(generic.UnsupportedButtons > 0, "Real VM-dependent commands remain explicit unsupported actions");
            string assetId = result.MenuMap["screens"]!["home"]!["assetId"]!.GetValue<string>();
            disc.MenuAssets.Single(a => a.Id == assetId).Image = null;
            try { MenuNavigationBuilder.Build(disc); throw new Exception("Missing reviewed asset was accepted"); }
            catch (InvalidDataException) { count++; }
        }

        Cell CellAt(uint sector) => new(1, 10, sector, sector + 1, 1, 1, 0, 0, 0, 0);
        var home = new Pgc { Number = 1, EntryMenu = "root", Cells = [CellAt(1)] };
        var other = new Pgc { Number = 2, Cells = [CellAt(3)] };
        var cycle = new Pgc { Number = 3, PreCommands = ["2004000000000003"] };
        MenuAsset Asset(uint sector, string[] commands) => new()
        {
            Id = "asset" + sector, TitleSet = 1, SourceFile = "VTS_01_0.VOB", FirstSector = sector, LastSector = sector + 1, Seconds = 10,
            Image = "images/asset" + sector + ".jpg",
            Navigation = [new NavigationSnapshot(sector, 1, 0, 900000, 1, "", 0, 0, 0, [],
                commands.Select((command, i) => new Button(i + 1, 1, 10, 10, 40, 20, 1, 1, 1, 1, false, 1, command)).ToList())]
        };
        var test = new DiscManifest
        {
            SourceFileName = "synthetic.iso", SourceBytes = 100, SourceModifiedUtc = DateTime.UtcNow, VolumeLabel = "TEST", IfoSha256 = "unknown",
            Titles = [new Title { Number = 7, TitleSet = 1, TitleWithinSet = 1, Angles = 1, LinearDurationSeconds = 100,
                Chapters = [new(1, 1, 1, 1, 0), new(2, 1, 2, 2, 10)] }],
            TitleSets = [new TitleSet(1, new("PAL", "4:3", 720, 576), new("PAL", "4:3", 720, 576),
                [new AudioTrack(1, "AC3", "en", 2, 48000, 0, "")], [], [], [new MenuLanguage("en", 1, [home, other, cycle])])],
            MenuAssets = [Asset(1, ["2004000000000002", "3005000200010000", "5100008000000000", "20A4000000000002", "2004000000000003", "3005000300010000", "5604000004000002", "5604000010000002"]), Asset(3, ["2004000000000001"])]
        };
        var built = MenuNavigationBuilder.Build(test);
        var actions = built.MenuMap["screens"]!["vts01-en-pgc1"]!["buttons"]!;
        Check(built.InitialScreen == "vts01-en-pgc1", "Unique root selected");
        Check(actions["1"]!["screen"]!.GetValue<string>() == "vts01-en-pgc2", "Direct PGC link resolves");
        Check(actions["2"]!["title"]!.GetValue<int>() == 7 && actions["2"]!["chapter"]!.GetValue<int>() == 2, "VTS-local title maps to global title and chapter");
        Check(actions["3"]!["track"]!.GetValue<int>() == 1, "Immediate zero-based DVD audio maps to one-based track");
        foreach (string button in new[] { "4", "5", "6" }) Check(actions[button]!["action"]!.GetValue<string>() == "unsupported", "Conditional/cyclic/invalid target rejected");
        Check(built.Status == "partial", "Incomplete maps marked partial");
        Check(actions["7"]!["focusButton"]!.GetValue<int>() == 1, "Immediate highlight preserved with link");
        Check(actions["8"]!["action"]!.GetValue<string>() == "unsupported", "Absent destination focus button rejected");
        test.MenuAssets[0].Navigation.Add(test.MenuAssets[0].Navigation[0]);
        var timed = MenuNavigationBuilder.Build(test);
        Check(timed.MenuMap["screens"]!["vts01-en-pgc1"]!["buttons"]!["1"]!["action"]!.GetValue<string>() == "unsupported", "Changing snapshots not collapsed to guessed actions");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { MenuNavigationBuilder.Build(test, cancelled.Token); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { count++; }
        Console.WriteLine($"{count} navigation checks passed.");
    }
}
