using System.Text.Json;
using System.Text.Json.Nodes;
using Starfin.Dvd;

static class AuthoredTimelineChecks
{
    internal static void Run()
    {
        NaturalCompletionAndEarlyExitAreDistinct();
        RegisterOnlyPostCommandsPreserveCompletion();
        using var stream = typeof(AuthoredTimelineChecks).Assembly.GetManifestResourceStream("Starfin.Dvd.Plugin.Checks.Fixtures.time-warrior-timing.json")!;
        using var reader = new StreamReader(stream);
        string fixture = reader.ReadToEnd();
        using var disc = JsonDocument.Parse(fixture);
        double[] expected = [1454.84, 1453.40, 1413.76, 1500.96];
        for (int episode = 0; episode < 4; episode++)
        {
            var result = AuthoredTimelineManifest.Analyze(disc.RootElement, episode + 3, 2, episode + 1).Timeline;
            Expect(result is not null && result.DurationSeconds == expected[episode], $"Time Warrior episode {episode + 1} counts angle alternatives once and skips terminal dummy cell");
        }
        foreach (string mutation in new[] { "unequal-angle", "missing-angle", "still", "branch", "missing-field", "null-programs" })
        {
            var bad = JsonNode.Parse(fixture)!;
            var chain = bad["titleSets"]!.AsArray().Single(s => s!["number"]!.GetValue<int>() == 2)!["programChains"]![0]!;
            var cells = chain["cells"]!.AsArray();
            var alternative = cells.First(c => c!["blockType"]!.GetValue<int>() == 1 && c["blockMode"]!.GetValue<int>() == 3)!;
            if (mutation == "unequal-angle") alternative["seconds"] = alternative["seconds"]!.GetValue<double>() + 1;
            if (mutation == "missing-angle") alternative["blockMode"] = 2;
            if (mutation == "still") cells[0]!["stillSeconds"] = 255;
            if (mutation == "branch") chain["cellCommands"]![0] = "2004000000000001";
            if (mutation == "null-programs") chain["programStartCells"] = null;
            if (mutation == "missing-field") cells[0]!.AsObject().Remove("blockType");
            using var invalid = JsonDocument.Parse(bad.ToJsonString());
            Expect(AuthoredTimelineManifest.Analyze(invalid.RootElement, 3, 2, 1).Timeline is null, mutation + " leaves duration unknown");
        }
        Console.WriteLine("PASS 10 authored angle and terminal-path duration scenarios");
    }
    private static void NaturalCompletionAndEarlyExitAreDistinct()
    {
        foreach (var post in new List<string>[] { [], ["0000000000000000"], ["7100000C00010000"], ["0000000000000000", "7100000C00010000"] })
        {
            var chain = new Pgc { Number = 1, ProgramStartCells = [1], Cells = [new(1, 10, 0, 100, 1, 1, 0, 0, 0, 0)], PostCommands = post };
            var result = AuthoredTitleTimeline.Analyze(chain, 1);
            Expect(result.Timeline?.DurationSeconds == 10 && result.Reason == "natural-completion", "Harmless post commands preserve natural completion");
        }
        foreach (bool early in new[] { false, true })
        {
            var chain = new Pgc { Number = 1, Next = early ? 0 : 2, ProgramStartCells = [1],
                Cells = [new(1, 10, 0, 100, 1, 1, 0, 0, 0, early ? 1 : 0)],
                CellCommands = ["200100000000000D"], PostCommands = ["0000000000000000"] };
            Expect(AuthoredTitleTimeline.Analyze(chain, 1).Timeline is null,
                early ? "Early LinkTail still needs an explicit exit" : "Natural completion cannot silently follow a next PGC");
        }
        Console.WriteLine("PASS 6 natural completion and early-exit scenarios");
    }

    private static void RegisterOnlyPostCommandsPreserveCompletion()
    {
        foreach (int operation in new[] { 1, 3, 4, 5, 6, 7, 9, 10, 11 })
        {
            var chain = new Pgc { Number = 1, ProgramStartCells = [1], Cells = [new(1, 10, 0, 100, 1, 1, 0, 0, 0, 0)],
                PostCommands = [$"7{operation:X}00000100FF0000", $"6{operation:X}00000200810000"] };
            var result = AuthoredTitleTimeline.Analyze(chain, 1);
            Expect(result.Timeline?.DurationSeconds == 10 && result.Reason == "natural-completion",
                $"Register-only post operation {operation:X} accepts immediate and register operands");
        }
        Console.WriteLine("PASS register-only post commands preserve natural completion");
    }

    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }
}
