using System.Text.Json;

namespace Starfin.Dvd;

public static class AuthoredTimelineManifest
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    public static AuthoredTitleTimeline.Analysis Analyze(JsonElement disc, int titleNumber, int titleSet, int pgcNumber)
    {
        try
        {
            var title = disc.GetProperty("titles").EnumerateArray().Single(t => t.GetProperty("number").GetInt32() == titleNumber);
            if (title.GetProperty("titleSet").GetInt32() != titleSet || title.GetProperty("pgcs").GetArrayLength() != 1 ||
                title.GetProperty("pgcs")[0].GetInt32() != pgcNumber) return new(null, "unknown-title");
            var set = disc.GetProperty("titleSets").EnumerateArray().Single(t => t.GetProperty("number").GetInt32() == titleSet);
            var chain = set.GetProperty("programChains").EnumerateArray().Single(p => p.GetProperty("number").GetInt32() == pgcNumber);
            foreach (string key in new[] { "playbackMode", "stillSeconds", "programStartCells", "cells" }) _ = chain.GetProperty(key);
            if (chain.GetProperty("programStartCells").ValueKind != JsonValueKind.Array) return new(null, "invalid-programs");
            foreach (var cell in chain.GetProperty("cells").EnumerateArray())
                foreach (string key in new[] { "number", "seconds", "blockType", "blockMode", "stillSeconds", "commandNumber", "firstSector", "lastSector" }) _ = cell.GetProperty(key);
            _ = title.GetProperty("angles");
            foreach (var chapter in title.GetProperty("chapters").EnumerateArray())
            { _ = chapter.GetProperty("pgc"); _ = chapter.GetProperty("startCell"); }
            var titles = disc.GetProperty("titles").Deserialize<List<Title>>(Json)!;
            var typedSet = set.Deserialize<TitleSet>(Json)!;
            if (titles is null || titles.Any(t => t is null || t.Pgcs is null || t.Chapters is null) ||
                typedSet is null || typedSet.ProgramChains is null || typedSet.ProgramChains.Any(p => p is null))
                return new(null, "missing-or-malformed-authored-timing");
            return AuthoredTitleTimeline.AnalyzeTitle(titles.Single(t => t.Number == titleNumber), titles, typedSet);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException or JsonException)
        { return new(null, "missing-or-malformed-authored-timing"); }
    }
}
