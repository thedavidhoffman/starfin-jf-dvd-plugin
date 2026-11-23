using System.Text.Json.Nodes;

// Existing client tests deliberately use small discs. Supply the persisted scan
// envelope explicitly so those fixtures exercise the same validated contract.
static class ImportFixture
{
    internal static void Write(string path, string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        root["schemaVersion"] ??= "starfin-dvd-import/1";
        var disc = root["disc"]!.AsObject();
        disc["sourceFileName"] ??= "fixture.iso"; disc["volumeLabel"] ??= "";
        disc["ifoSha256"] ??= new string('0', 64);
        foreach (var key in new[] { "titles", "titleSets", "menuAssets", "videoManagerMenus" }) disc[key] ??= new JsonArray();
        foreach (var menu in disc["menuAssets"]!.AsArray()) menu!["sourceFile"] ??= "VIDEO_TS/VIDEO_TS.VOB";
        File.WriteAllText(path, root.ToJsonString());
    }
}
