using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Starfin.Dvd.Plugin.Import;

public sealed class DvdMetadata
{
    public string SchemaVersion { get; set; } = "starfin-dvd-metadata/1";
    public Guid Id { get; set; }
    public string QueryName { get; set; } = "";
    public int? QueryYear { get; set; }
    public string Name { get; set; } = "";
    public int? Year { get; set; }
    public string? Type { get; set; }
    public string? Overview { get; set; }
    public Dictionary<string, string> ProviderIds { get; set; } = [];
    public string? ProviderName { get; set; }
    public string Status { get; set; } = "unmatched";
    public string? MatchSource { get; set; }
    public string? Message { get; set; }
    public string? PosterFile { get; set; }
    public string? PosterMimeType { get; set; }
    public string? PosterSourceUrl { get; set; }
    public DateTimeOffset? AttemptedUtc { get; set; }
    public int MatchingVersion { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

public sealed record MetadataView(string Name, int? Year, string? Type, string? Overview,
    Dictionary<string, string> ProviderIds, string Status, string? MatchSource, string? PosterPath, string? Message);

public sealed class MetadataStore(ImportPaths paths)
{
    public string DirectoryFor(Guid id) => Path.Combine(paths.Root, "metadata", id.ToString("N"));
    public DvdMetadata? Read(Guid? id)
    {
        if (id is null) return null;
        try
        {
            string file = Path.Combine(DirectoryFor(id.Value), "metadata.json");
            if (!File.Exists(file)) return null;
            var value = JsonSerializer.Deserialize<DvdMetadata>(File.ReadAllText(file), LibraryStore.Json);
            return value?.Id == id && value.SchemaVersion == "starfin-dvd-metadata/1" ? value : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
    public void Save(DvdMetadata value)
    {
        value.UpdatedUtc = DateTimeOffset.UtcNow;
        LibraryStore.AtomicJson(Path.Combine(DirectoryFor(value.Id), "metadata.json"), value);
        PrunePosters(value);
    }
    public void PrunePosters(DvdMetadata value)
    {
        // A grace period protects readers that resolved the previous poster before replacement.
        try
        {
            string root = DirectoryFor(value.Id);
            if (!Directory.Exists(root)) return;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("poster-*"))
                if (file.Name != value.PosterFile && file.Extension is ".jpg" or ".png"
                    && file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)) file.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Retry during the next metadata operation. */ }
    }
    public string? PosterFile(DvdMetadata value)
    {
        if (value.PosterFile is not { } file || Path.GetFileName(file) != file) return null;
        string path = Path.Combine(DirectoryFor(value.Id), file);
        return File.Exists(path) ? path : null;
    }
    public MetadataView? View(Guid? id)
    {
        var value = Read(id);
        if (value is null) return null;
        string? poster = PosterFile(value) is null ? null : $"Starfin/Dvd/Images/Titles/{value.Id:D}/Poster?tag={Uri.EscapeDataString(Path.GetFileNameWithoutExtension(value.PosterFile!))}";
        return new(value.Name, value.Year, value.Type, value.Overview, value.ProviderIds,
            value.Status, value.MatchSource, poster, value.Message);
    }

    public static (Guid Id, string Name, int? Year, int? DiscNumber, int? SideNumber) Identity(Guid libraryId, DiscRecord disc)
    {
        string relative = disc.RelativePath.Replace('\\', '/');
        string[] parts = relative.Split('/');
        string file = parts[^1];
        string stem = Path.GetFileNameWithoutExtension(file);
        const string markerPattern = @"(?<![\p{L}\p{N}])(?<kind>dis[ck]|side)[\s._-]*0*(?<number>\d+)(?![\p{L}\p{N}])";
        int? number = null, side = null;
        void ReadMarkers(string text)
        {
            foreach (Match marker in Regex.Matches(text, markerPattern, RegexOptions.IgnoreCase))
                if (int.TryParse(marker.Groups["number"].Value, out int n) && n > 0)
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
            string remaining = Regex.Replace(folder, markerPattern, "", RegexOptions.IgnoreCase);
            if (remaining == folder || remaining.Trim(' ', '.', '_', '-', '(', ')').Length != 0) break;
            ReadMarkers(folder);
            titleIndex--;
        }
        bool grouped = (number is not null || side is not null) && titleIndex >= 0;
        string parent = grouped ? string.Join("/", parts.Take(titleIndex + 1)) : "";
        string label = grouped ? parts[titleIndex] : stem;
        var year = Regex.Match(label, @"\((\d{4})\)\s*$");
        int? parsedYear = year.Success && int.TryParse(year.Groups[1].Value, out int y) && y is >= 1800 and <= 2200 ? y : null;
        string name = (parsedYear is null ? label : label[..year.Index]).Replace('_', ' ').Trim();
        string key = grouped ? "folder:" + (OperatingSystem.IsWindows() ? parent.ToUpperInvariant() : parent) : "disc:" + disc.Id.ToString("N");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(libraryId.ToString("N") + "/" + key));
        return (new Guid(hash.AsSpan(0, 16)), name, parsedYear, number, side);
    }
    public static string Normalize(string value) => string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
}
