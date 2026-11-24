using Starfin.Dvd.Plugin.Library;
using System.Text.Json;

namespace Starfin.Dvd.Plugin.Import;

/// <summary>The persisted generation contract shared by publication, reuse and client projection.</summary>
internal sealed class ImportedDiscManifest
{
    public required string SchemaVersion { get; init; }
    public Guid Id { get; init; }
    public Guid LibraryId { get; init; }
    public string Name { get; init; } = "";
    public string? ProcessingProfile { get; init; }
    public string? NavigationProfile { get; init; }
    public string NavigationStatus { get; init; } = "session-required";
    public bool PlaybackAvailable { get; init; }
    public DateTimeOffset GeneratedUtc { get; init; }
    public required DiscManifest Disc { get; init; }
    public required List<ImportedAsset> Assets { get; init; }

    public static ImportedDiscManifest Read(string file, bool verifyFiles = false)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            // Model defaults must not turn an absent structure into a valid empty disc.
            var disc = json.RootElement.GetProperty("disc");
            foreach (string name in new[] { "titles", "titleSets", "menuAssets", "videoManagerMenus" })
                if (disc.GetProperty(name).ValueKind != JsonValueKind.Array) throw new InvalidDataException("Invalid DVD structure: " + name);
            var value = json.RootElement.Deserialize<ImportedDiscManifest>(LibraryStore.Json)
                ?? throw new InvalidDataException("Empty import manifest.");
            value.Validate(Path.GetDirectoryName(file)!, verifyFiles);
            return value;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or OverflowException)
        { throw new InvalidDataException("Invalid import manifest: " + e.Message, e); }
    }

    public void Validate(string root, bool verifyFiles)
    {
        if (SchemaVersion != "starfin-dvd-import/1" || Disc is null || Assets is null ||
            Disc.SourceFileName is null || Disc.VolumeLabel is null || Disc.IfoSha256 is null || Disc.SourceBytes < 0 ||
            Disc.Titles is null || Disc.TitleSets is null || Disc.MenuAssets is null || Disc.VideoManagerMenus is null)
            throw new InvalidDataException("Unsupported or incomplete import manifest.");
        var registered = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(ImportPaths.PathComparer);
        foreach (var asset in Assets)
        {
            if (asset is null || string.IsNullOrWhiteSpace(asset.Path) || asset.Bytes < 0 || string.IsNullOrWhiteSpace(asset.Sha256))
                throw new InvalidDataException("Incomplete imported asset.");
            string path = AssetPath(root, asset.Path);
            if (Path.GetExtension(path) is not (".jpg" or ".png" or ".mp4") || !registered.Add(asset.Path) || !names.Add(Path.GetFileName(path)))
                throw new InvalidDataException("Unsupported or duplicate imported asset.");
            if (verifyFiles && (!File.Exists(path) || new FileInfo(path).Length != asset.Bytes))
                throw new InvalidDataException("Missing or incomplete imported asset: " + asset.Path);
        }
        void Reference(string? path)
        {
            if (path is not null && !registered.Contains(path)) throw new InvalidDataException("Unregistered menu asset: " + path);
        }
        foreach (var menu in Disc.MenuAssets)
        {
            if (menu is null || string.IsNullOrWhiteSpace(menu.Id) || menu.SourceFile is null || menu.HighlightSheets is null || menu.Navigation is null || menu.UsedBy is null)
                throw new InvalidDataException("Incomplete menu asset.");
            Reference(menu.Image); Reference(menu.PreviewVideo);
            foreach (var sheet in menu.HighlightSheets)
            {
                if (sheet is null || sheet.Path is null || sheet.Sprites is null) throw new InvalidDataException("Incomplete highlight sheet.");
                Reference(sheet.Path);
            }
        }
        // Preserve unusual authored values; reject missing containers, not DVD tricks.
        foreach (var title in Disc.Titles)
            if (title is null || title.Chapters is null || title.Pgcs is null || title.Chapters.Any(c => c is null))
                throw new InvalidDataException("Incomplete title structure.");
        IEnumerable<Pgc> Chains(IEnumerable<MenuLanguage> languages)
        {
            foreach (var language in languages)
            {
                if (language is null || language.ProgramChains is null) throw new InvalidDataException("Incomplete menu language.");
                foreach (var chain in language.ProgramChains) yield return chain;
            }
        }
        var chains = new List<Pgc>(Chains(Disc.VideoManagerMenus));
        foreach (var set in Disc.TitleSets)
        {
            if (set is null || set.ProgramChains is null || set.Menus is null || set.Audio is null || set.Subtitles is null || set.Video is null || set.MenuVideo is null)
                throw new InvalidDataException("Incomplete title set.");
            chains.AddRange(set.ProgramChains); chains.AddRange(Chains(set.Menus));
        }
        foreach (var chain in chains)
            if (chain is null || chain.Cells is null || chain.ProgramStartCells is null || chain.AudioMappings is null ||
                chain.SubtitleMappings is null || chain.PaletteYCrCb is null || chain.PreCommands is null || chain.PostCommands is null ||
                chain.CellCommands is null || chain.Cells.Any(c => c is null)) throw new InvalidDataException("Incomplete program chain.");
    }

    internal static string AssetPath(string root, string relative)
    {
        if (Path.IsPathRooted(relative)) throw new InvalidDataException("Imported asset path must be relative.");
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!ImportPaths.Within(path, root)) throw new InvalidDataException("Asset leaves its generation directory.");
        return path;
    }
}

internal sealed record ImportedAsset(string Path, long Bytes, string Sha256);
