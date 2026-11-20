using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Starfin.Dvd.Plugin.Import;

/// <summary>Projects persisted imports into a path-free client contract. Catalog records are always read fresh.</summary>
public sealed class ScannedDiscProvider(LibraryStore store, ILogger<ScannedDiscProvider> logger) : IDvdDiscProvider
{
    private readonly object _cacheGate = new();
    private readonly Dictionary<Guid, (string Key, DvdDisc Disc)> _cache = [];
    public bool IsAvailable(string discId) => Guid.TryParse(discId, out var id) && store.FindDisc(id) is { } match && IsVisible(match.Disc);
    public LibraryCatalog Catalog() => store.Read();

    // Retain missing records/assets internally for recovery, but withdraw them
    // from the client catalog and direct disc lookup after a complete scan.
    public static bool IsVisible(DiscRecord disc) => disc.ManifestPath is not null && disc.State != "missing";

    public DvdDisc? Find(string discId)
    {
        if (!Guid.TryParse(discId, out Guid id)) return null;
        try
        {
            var found = store.FindDisc(id);
            if (found is not { } match || !IsVisible(match.Disc)) { lock (_cacheGate) _cache.Remove(id); return null; }
            string key = JsonSerializer.Serialize(new { match.Library.Path, match.Disc.RelativePath, match.Disc.Name,
                match.Disc.ManifestPath, match.Disc.SourceModifiedUtc, Current = match.Disc.State is not ("missing" or "unverified") });
            lock (_cacheGate)
            {
                if (_cache.TryGetValue(id, out var cached) && cached.Key == key) return cached.Disc;
            }
            var disc = Load(match.Library, match.Disc);
            lock (_cacheGate)
            {
                if (_cache.Count >= 128) _cache.Remove(_cache.Keys.First());
                _cache[id] = (key, disc);
            }
            return disc;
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
            if (!ImportPaths.Within(path, root) || !(name.EndsWith(".jpg", StringComparison.Ordinal) || name.EndsWith(".png", StringComparison.Ordinal) || name.EndsWith(".mp4", StringComparison.Ordinal)))
                throw new InvalidDataException("Invalid imported asset.");
            files.Add(name, path);
            string url = $"{route}/Assets/{generation}/{Uri.EscapeDataString(name)}";
            urls.Add(relative, url);
            assets.Add(new JsonObject { ["fileName"] = name, ["path"] = url, ["contentType"] = AssetContentType(name),
                ["bytes"] = node["bytes"]!.DeepClone(), ["sha256"] = node["sha256"]!.DeepClone() });
        }
        var disc = imported["disc"]!.DeepClone();
        foreach (var asset in disc["menuAssets"]!.AsArray())
        {
            asset!["vob"] = null;
            foreach (string field in new[] { "image", "previewVideo" })
                if (asset[field] is JsonNode value) asset[field] = urls[value.GetValue<string>()];
            // Sheets belong to immutable scan generations, just like backgrounds.
            // Resolve only registered assets; never expose a persisted file path.
            asset.AsObject().Remove("highlightSheet"); // retired manual experiment
            if (asset["highlightSheets"] is JsonArray sheets)
                foreach (var sheet in sheets)
                    sheet!["path"] = urls[sheet["path"]!.GetValue<string>()];
            if (asset["previewVideo"] is JsonNode preview)
            {
                asset["previewRemuxVideo"] = preview.DeepClone();
                asset["previewLoop"] = $"{route}/Loops/{generation}~{asset["id"]!.GetValue<string>()}/index.m3u8";
            }
        }
        disc.AsObject().Remove("reviewedInterpretation");
        var manifest = new JsonObject
        {
            ["schemaVersion"] = "starfin-dvd-disc/2", ["id"] = id, ["libraryId"] = library.Id.ToString("D"), ["name"] = record.Name,
            ["mode"] = "native-session", ["generation"] = generation,
            ["navigationStatus"] = "session-required", ["disc"] = disc, ["assets"] = assets
        };
        Stream? Open(string name)
        {
            if (!files.TryGetValue(name, out string? path)) return null;
            try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
        return new(id, record.Name, source, record.SourceModifiedUtc, record.State is not ("missing" or "unverified"), generation,
            JsonSerializer.SerializeToElement(manifest), Open);
    }

    internal static string AssetContentType(string name) => Path.GetExtension(name) switch
    {
        ".mp4" => "video/mp4",
        ".png" => "image/png",
        _ => "image/jpeg"
    };
}
