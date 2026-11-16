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
        string? poster = PosterFile(value) is null ? null : $"Starfin/Dvd/Metadata/{value.Id:D}/Poster?v={value.UpdatedUtc.UtcTicks}";
        return new(value.Name, value.Year, value.Type, value.Overview, value.ProviderIds,
            value.Status, value.MatchSource, poster, value.Message);
    }

    public static (Guid Id, string Name, int? Year, int? DiscNumber) Identity(Guid libraryId, DiscRecord disc)
    {
        string relative = disc.RelativePath.Replace('\\', '/');
        string file = relative.Split('/')[^1];
        string stem = Path.GetFileNameWithoutExtension(file);
        var marker = Regex.Match(stem, @"(?<![\p{L}\p{N}])dis[ck][\s._-]*0*(\d+)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase);
        int? number = marker.Success && int.TryParse(marker.Groups[1].Value, out int n) && n > 0 ? n : null;
        string parent = relative.Contains('/') ? relative[..relative.LastIndexOf('/')] : "";
        bool grouped = number is not null && parent.Length > 0;
        string label = grouped ? parent.Split('/')[^1] : stem;
        var year = Regex.Match(label, @"\((\d{4})\)\s*$");
        int? parsedYear = year.Success && int.TryParse(year.Groups[1].Value, out int y) && y is >= 1800 and <= 2200 ? y : null;
        string name = (parsedYear is null ? label : label[..year.Index]).Replace('_', ' ').Trim();
        string key = grouped ? "folder:" + (OperatingSystem.IsWindows() ? parent.ToUpperInvariant() : parent) : "disc:" + disc.Id.ToString("N");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(libraryId.ToString("N") + "/" + key));
        return (new Guid(hash.AsSpan(0, 16)), name, parsedYear, number);
    }
    public static string Normalize(string value) => string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
}
