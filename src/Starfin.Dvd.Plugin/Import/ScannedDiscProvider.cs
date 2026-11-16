using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Starfin.Dvd.Plugin.Import;

/// <summary>Projects persisted imports into a path-free client contract. Catalog records are always read fresh.</summary>
public sealed class ScannedDiscProvider(LibraryStore store, ILogger<ScannedDiscProvider> logger) : IDvdDiscProvider
{
    public LibraryCatalog Catalog() => store.Read();

    public DvdDisc? Find(string discId)
    {
        if (!Guid.TryParse(discId, out Guid id)) return null;
        try
        {
            var match = store.Read().Libraries.Where(l => l.Enabled).SelectMany(l => l.Discs.Select(d => (Library: l, Disc: d)))
                .FirstOrDefault(x => x.Disc.Id == id);
            if (match.Disc is null || match.Disc.ManifestPath is null) return null;
            return Load(match.Library, match.Disc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            logger.LogWarning(e, "Could not load scanned DVD {DiscId}", discId);
            return null;
        }
    }

    private DvdDisc Load(LibraryRecord library, DiscRecord record)
    {
        string stored = store.ResolveDataFile(record.ManifestPath!);
        string root = Path.GetDirectoryName(stored)!;
        string generation = Path.GetFileName(root);
        if (!Guid.TryParseExact(generation, "N", out _)) throw new InvalidDataException("Invalid import generation.");
        var imported = JsonNode.Parse(File.ReadAllText(stored))!;
        string id = record.Id.ToString("D"), route = $"Starfin/Dvd/Discs/{id}";
        string source = Path.GetFullPath(Path.Combine(library.Path, record.RelativePath));
        if (!ImportPaths.Within(source, library.Path)) throw new InvalidDataException("ISO path leaves the configured library.");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);
        var assets = new JsonArray();
        foreach (var node in imported["assets"]!.AsArray())
        {
            string relative = node!["path"]!.GetValue<string>();
            string path = Path.GetFullPath(Path.Combine(root, relative));
            string name = Path.GetFileName(path);
            if (!ImportPaths.Within(path, root) || !(name.EndsWith(".jpg", StringComparison.Ordinal) || name.EndsWith(".mp4", StringComparison.Ordinal)))
                throw new InvalidDataException("Invalid imported asset.");
            files.Add(name, path);
            string url = $"{route}/Assets/{generation}/{Uri.EscapeDataString(name)}";
            urls.Add(relative, url);
            assets.Add(new JsonObject { ["fileName"] = name, ["path"] = url, ["contentType"] = name.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "image/jpeg",
                ["bytes"] = node["bytes"]!.DeepClone(), ["sha256"] = node["sha256"]!.DeepClone() });
        }
        var disc = imported["disc"]!.DeepClone();
        foreach (var asset in disc["menuAssets"]!.AsArray())
        {
            asset!["vob"] = null;
            foreach (string field in new[] { "image", "previewVideo" })
                if (asset[field] is JsonNode value) asset[field] = urls[value.GetValue<string>()];
            if (asset["previewVideo"] is JsonNode preview)
            {
                asset["previewRemuxVideo"] = preview.DeepClone();
                asset["previewLoop"] = $"{route}/Loops/{generation}~{asset["id"]!.GetValue<string>()}/index.m3u8";
            }
        }
        bool rescan = record.NavigationStatus == "reviewed" || imported["navigationStatus"]?.GetValue<string>() == "reviewed";
        if (rescan)
        {
            imported["menuMap"] = new JsonObject { ["screens"] = new JsonObject(), ["aliases"] = new JsonObject() };
            imported["initialScreen"] = null;
            imported["navigationStatus"] = "rescan-required";
            imported["navigation"] = new JsonObject { ["supportedButtons"] = 0, ["unsupportedButtons"] = 0,
                ["issues"] = new JsonArray("Rescan this library to replace retired prepared mappings with automatic navigation.") };
        }
        disc.AsObject().Remove("reviewedInterpretation");
        var playable = new HashSet<int>();
        var map = imported["menuMap"]?.DeepClone();
        if (map?["screens"] is JsonObject screens)
            foreach (var screen in screens)
            foreach (var button in screen.Value!["buttons"]!.AsObject())
                if (button.Value!["action"]!.GetValue<string>() == "select") playable.Add(button.Value["title"]!.GetValue<int>());
        int? defaultTitle = null;
        string? initial = imported["initialScreen"]?.GetValue<string>();
        if (initial is not null && map?["screens"]?[initial]?["buttons"] is JsonObject homeButtons)
            defaultTitle = homeButtons.FirstOrDefault(b => b.Value?["action"]?.GetValue<string>() == "select").Value?["title"]?.GetValue<int>();
        defaultTitle ??= playable.Order().Cast<int?>().FirstOrDefault();
        int? audio = null;
        if (defaultTitle is int selected)
        {
            var title = disc["titles"]!.AsArray().First(t => t!["number"]!.GetValue<int>() == selected)!;
            var set = disc["titleSets"]!.AsArray().First(t => t!["number"]!.GetValue<int>() == title["titleSet"]!.GetValue<int>())!;
            int pgc = title["chapters"]![0]!["pgc"]!.GetValue<int>();
            var mappings = set["programChains"]!.AsArray().First(p => p!["number"]!.GetValue<int>() == pgc)!["audioMappings"]!.AsArray();
            audio = mappings.FirstOrDefault()?["trackNumber"]?.GetValue<int>();
        }
        var manifest = new JsonObject
        {
            ["schemaVersion"] = "starfin-dvd-disc/1", ["id"] = id, ["libraryId"] = library.Id.ToString("D"), ["name"] = record.Name,
            ["mode"] = "scanned-disc", ["generation"] = generation, ["initialScreen"] = initial,
            ["navigationStatus"] = imported["navigationStatus"]?.DeepClone() ?? JsonValue.Create("uninterpreted"),
            ["navigation"] = imported["navigation"]?.DeepClone(), ["menuMap"] = map,
            ["defaultSelection"] = defaultTitle is null ? null : new JsonObject { ["titleNumber"] = defaultTitle, ["chapterNumber"] = 1, ["audioTrackNumber"] = audio },
            ["playableTitles"] = JsonSerializer.SerializeToNode(playable.Order()), ["disc"] = disc, ["assets"] = assets
        };
        Stream? Open(string name)
        {
            if (!files.TryGetValue(name, out string? path)) return null;
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        return new(id, record.Name, source, record.SourceModifiedUtc, !rescan && record.State is not ("missing" or "unverified"), generation,
            JsonSerializer.SerializeToElement(manifest), playable, Open);
    }
}
