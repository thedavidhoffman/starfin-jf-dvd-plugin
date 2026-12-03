using Starfin.Dvd.Plugin.Import;
using Starfin.Dvd.Plugin.Library;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Starfin.Dvd.Plugin.Metadata;

/// <summary>Resolves title groups and metadata identities from library paths.</summary>
public static class DvdTitleGrouping
{
    private const string NumberedMarker = @"(?<![\p{L}\p{N}])(?<kind>dis[ck]|side)[\s._-]*0*(?<number>\d+)(?![\p{L}\p{N}])";
    private const string MarkerWithSeparators = @"[\s._-]*(?:\(" + NumberedMarker + @"\)|" + NumberedMarker + @")[\s._-]*";
    private sealed record DiscLocation(string Stem, string? Folder, string? FolderTitle, int? Number, int? Side, bool AtRoot)
    {
        public bool Numbered => Number is not null || Side is not null;
    }

    internal static HashSet<string> ReadCollectionFolders(LibraryRecord library)
    {
        if (library.CollectionFolders is { } saved) return new(saved, ImportPaths.PathComparer);
        var folders = new HashSet<string>(ImportPaths.PathComparer);
        // Older scans could already assign a collection title before the decision was persisted.
        foreach (var disc in library.Discs.Where(disc => disc.State is not ("missing" or "unverified")))
        {
            if (disc.MetadataId is not Guid existing) continue;
            var location = ReadDiscLocation(disc.RelativePath);
            if (!location.Numbered || location.Folder is not { } folder || folders.Contains(folder)) continue;
            var (title, year) = ReadNumberedFilename(location.Stem);
            if (title.Any(char.IsLetterOrDigit) && existing == MetadataId(library.Id, FilenameKey(folder, title, year)))
                folders.Add(folder);
        }
        return folders;
    }

    public static IReadOnlySet<string> FindCollectionFolders(IEnumerable<string> relativePaths)
    {
        return relativePaths.Select(ReadDiscLocation).Where(disc => disc.Folder is not null)
            .GroupBy(disc => disc.Folder!, ImportPaths.PathComparer)
            .Where(IsCollectionFolder).Select(folder => folder.Key).ToHashSet(ImportPaths.PathComparer);
    }

    private static bool IsCollectionFolder(IEnumerable<DiscLocation> discs)
    {
        var named = discs.Select(disc => (Disc: disc, Title: ReadNumberedFilename(disc.Stem)))
            .Where(entry => entry.Title.Name.Any(char.IsLetterOrDigit)).ToArray();
        var numbered = named.Where(entry => entry.Disc.Numbered).Select(entry =>
            (Slot: (entry.Disc.Number, entry.Disc.Side), Title: (Name: NormalizeGroupedTitle(entry.Title.Name), entry.Title.Year))).ToArray();
        if (numbered.Length == 0) return false;

        // Competing names for one numbered slot indicate multiple sets in this folder.
        if (numbered.GroupBy(entry => entry.Slot).Any(slot => slot.Select(entry => entry.Title).Distinct().Skip(1).Any())) return true;

        var sets = numbered.GroupBy(entry => entry.Title)
            .Where(title => title.Select(entry => entry.Slot).Distinct().Skip(1).Any()).Select(title => title.Key).ToArray();
        // Two independently named sets can use different ranges of disc numbers.
        if (sets.Length >= 2) return true;

        // A named multi-disc title beside a different standalone title also identifies a collection.
        // Keep a named title folder authoritative when its numbered files agree with it.
        string folderTitle = NormalizeGroupedTitle(ReadTitleLabel(named[0].Disc.FolderTitle!).Name);
        if (numbered.Any(entry => entry.Title.Name == folderTitle)) return false;
        var standalone = named.Where(entry => !entry.Disc.Numbered)
            .Select(entry => NormalizeGroupedTitle(entry.Title.Name)).ToHashSet(StringComparer.Ordinal);
        return sets.Any(title => standalone.Any(name => name != title.Name && name != folderTitle));
    }

    public static (Guid Id, string Name, int? Year, int? DiscNumber, int? SideNumber) Identity(
        Guid libraryId, DiscRecord disc, IReadOnlySet<string>? collectionFolders = null)
    {
        var location = ReadDiscLocation(disc.RelativePath);
        var (name, year) = ReadTitleLabel(location.Stem);
        string key = "disc:" + disc.Id.ToString("N");
        bool groupByFilename = location.Numbered && (location.AtRoot ||
            (location.Folder is { } folder && collectionFolders?.Contains(folder) == true));
        if (groupByFilename)
        {
            var (title, titleYear) = ReadNumberedFilename(location.Stem);
            if (title.Any(char.IsLetterOrDigit))
            {
                (name, year) = (title, titleYear);
                key = FilenameKey(location.Folder, name, year);
            }
        }
        else if (location.Numbered && location.Folder is { } titleFolder)
        {
            (name, year) = ReadTitleLabel(location.FolderTitle!);
            key = "folder:" + NormalizeFolder(titleFolder);
        }
        return (MetadataId(libraryId, key), name, year, location.Number, location.Side);
    }

    private static string FilenameKey(string? folder, string name, int? year)
    {
        string title = FormattableString.Invariant($"{year}:{NormalizeGroupedTitle(name)}");
        return folder is null ? "root-title:" + title : $"collection-title:{NormalizeFolder(folder)}/{title}";
    }

    private static Guid MetadataId(Guid libraryId, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(libraryId.ToString("N") + "/" + key));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static DiscLocation ReadDiscLocation(string relativePath)
    {
        string[] parts = relativePath.Replace('\\', '/').Split('/');
        string stem = Path.GetFileNameWithoutExtension(parts[^1]);
        int? number = null, side = null;
        void ReadMarkers(string text)
        {
            foreach (Match marker in Regex.Matches(text, NumberedMarker, RegexOptions.IgnoreCase))
                if (TryReadMarkerNumber(marker, out int n))
                {
                    if (marker.Groups["kind"].Value.Equals("side", StringComparison.OrdinalIgnoreCase)) side ??= n;
                    else number ??= n;
                }
        }
        ReadMarkers(stem);
        int titleIndex = parts.Length - 2;
        // Walk only explicitly numbered organizational folders. Never climb past
        // the nearest title folder into a collection such as Disney or Doctor Who.
        while (titleIndex >= 0)
        {
            string folder = parts[titleIndex];
            string remaining = Regex.Replace(folder, NumberedMarker, "", RegexOptions.IgnoreCase);
            if (remaining == folder || remaining.Trim(' ', '.', '_', '-', '(', ')').Length != 0) break;
            ReadMarkers(folder);
            titleIndex--;
        }
        bool hasTitleFolder = titleIndex >= 0;
        return new(stem, hasTitleFolder ? string.Join("/", parts.Take(titleIndex + 1)) : null,
            hasTitleFolder ? parts[titleIndex] : null, number, side, parts.Length == 1);
    }

    private static bool TryReadMarkerNumber(Match marker, out int value) => int.TryParse(marker.Groups["number"].Value, out value) && value > 0;

    private static (string Name, int? Year) ReadNumberedFilename(string stem) => ReadTitleLabel(
        Regex.Replace(stem, MarkerWithSeparators, marker => TryReadMarkerNumber(marker, out _) ? " " : marker.Value, RegexOptions.IgnoreCase).Trim());

    private static string NormalizeFolder(string folder) => OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder;

    private static string NormalizeGroupedTitle(string name) => Regex.Replace(name, @"\s+(?:[-.]\s+)*", " ").ToUpperInvariant();

    internal static bool SameQueryTitle(string? first, string second) =>
        first is not null && NormalizeGroupedTitle(first) == NormalizeGroupedTitle(second);

    private static (string Name, int? Year) ReadTitleLabel(string label)
    {
        var year = Regex.Match(label, @"\((\d{4})\)\s*$");
        int? parsedYear = year.Success && int.TryParse(year.Groups[1].Value, out int y) && y is >= 1800 and <= 2200 ? y : null;
        return ((parsedYear is null ? label : label[..year.Index]).Replace('_', ' ').Trim(), parsedYear);
    }
}
