using Starfin.Dvd.Plugin.Import;
using Starfin.Dvd.Plugin.Library;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Starfin.Dvd.Plugin.Metadata;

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
    public bool PosterSelectedManually { get; set; }
    public DateTimeOffset? AttemptedUtc { get; set; }
    public int MatchingVersion { get; set; }
    public TitleDetails? Details { get; set; }
    public int DetailsVersion { get; set; }
    public int ArtworkDiscoveryVersion { get; set; }
    public int ArtworkVersion { get; set; }
    public string? DetailsMessage { get; set; }
    public string? ArtworkMessage { get; set; }
    public DateTimeOffset? DetailsFetchedUtc { get; set; }
    public DateTimeOffset? ArtworkFetchedUtc { get; set; }
    public Dictionary<string, MetadataArtworkCandidate> ArtworkSources { get; set; } = [];
    public Dictionary<string, TitleArtworkFile> ArtworkFiles { get; set; } = [];
    public Dictionary<string, DateTimeOffset> RetiredArtwork { get; set; } = [];
    public DateTimeOffset UpdatedUtc { get; set; }
}

public sealed record MetadataView(string Name, int? Year, string? Type, string? Overview,
    Dictionary<string, string> ProviderIds, string Status, string? MatchSource, string? PosterPath, string? Message,
    TitleDetails? Details = null, Dictionary<string, string>? Artwork = null, string? DetailsMessage = null, string? ArtworkMessage = null);

public sealed record MetadataSummary(string Name, int? Year, string? Type, DateTime? PremiereDate,
    string Status, string? PosterPath);

public sealed class MetadataStore(ImportPaths paths)
{
    private readonly object gate = new();
    public string DirectoryFor(Guid id) => Path.Combine(paths.Root, "metadata", id.ToString("N"));
    public DvdMetadata? Read(Guid? id)
    {
        if (id is null) return null;
        try
        {
            string file = Path.Combine(DirectoryFor(id.Value), "metadata.json");
            if (!File.Exists(file)) return null;
            // Atomic publication must be able to replace the old file while a
            // library/image request reads its previous immutable contents on Windows.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var value = JsonSerializer.Deserialize<DvdMetadata>(stream, LibraryStore.Json);
            return value?.Id == id && value.SchemaVersion == "starfin-dvd-metadata/1" ? value : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
    public void Save(DvdMetadata value)
    {
        lock (gate)
        {
            // A caller may have loaded before background retirement maintenance.
            value.RetiredArtwork = new(Read(value.Id)?.RetiredArtwork ?? value.RetiredArtwork);
            SaveAndPrune(value, DateTimeOffset.UtcNow);
        }
    }
    public void PruneArtwork(Guid id, DateTimeOffset? now = null)
    {
        lock (gate)
        {
            var value = Read(id);
            if (value != null) SaveAndPrune(value, now ?? DateTimeOffset.UtcNow, updateMetadata: false);
        }
    }
    internal void PublishArtwork(DvdMetadata value, string temporary, string file, string type, string mime, string? sourceUrl)
    {
        if (!IsArtwork(file) || TitleArtworkTypes.Canonical(type) != type) throw new ArgumentException("Invalid title artwork.");
        lock (gate)
        {
            // Hash-identical artwork can already be retired. Reuse/publication,
            // retirement cancellation and the reference save share the pruning
            // lock, so cleanup cannot remove it between File.Exists and Save.
            string destination = Path.Combine(DirectoryFor(value.Id), file);
            if (!File.Exists(destination)) File.Move(temporary, destination);
            var previousPoster = (value.PosterFile, value.PosterMimeType, value.Message);
            value.ArtworkFiles.TryGetValue(type, out var previousArtwork);
            try
            {
                if (type == "Poster") { value.PosterFile = file; value.PosterMimeType = mime; value.Message = null; }
                else value.ArtworkFiles[type] = new(file, mime, sourceUrl!);
                Save(value);
            }
            catch
            {
                (value.PosterFile, value.PosterMimeType, value.Message) = previousPoster;
                if (previousArtwork is null) value.ArtworkFiles.Remove(type); else value.ArtworkFiles[type] = previousArtwork;
                // Leave any newly published file for orphan retirement. A save
                // may have succeeded before later maintenance failed.
                throw;
            }
        }
    }
    private void SaveAndPrune(DvdMetadata value, DateTimeOffset now, bool updateMetadata = true)
    {
        var previousRetirement = new Dictionary<string, DateTimeOffset>(value.RetiredArtwork);
        string root = DirectoryFor(value.Id);
        var retained = value.ArtworkFiles.Values.Select(a => a.File).Append(value.PosterFile).ToHashSet(StringComparer.Ordinal);
        foreach (var name in retained) if (name != null) value.RetiredArtwork.Remove(name);
        if (Directory.Exists(root))
            foreach (var file in new DirectoryInfo(root).EnumerateFiles())
                if (IsArtwork(file.Name) && !retained.Contains(file.Name)) value.RetiredArtwork.TryAdd(file.Name, now);
        if (updateMetadata) value.UpdatedUtc = now;
        if (updateMetadata || previousRetirement.Count != value.RetiredArtwork.Count ||
            previousRetirement.Any(p => !value.RetiredArtwork.TryGetValue(p.Key, out var date) || date != p.Value))
            LibraryStore.AtomicJson(Path.Combine(root, "metadata.json"), value);
        // Retirement is durable before deletion. A reused image is removed from
        // this list above; its original file timestamp never controls its lifetime.
        bool collected = false;
        foreach (var retired in value.RetiredArtwork.ToArray())
        {
            if (!IsArtwork(retired.Key) || now - retired.Value < TimeSpan.FromHours(1)) continue;
            try { File.Delete(Path.Combine(root, retired.Key)); value.RetiredArtwork.Remove(retired.Key); collected = true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Retry later. */ }
        }
        if (collected) LibraryStore.AtomicJson(Path.Combine(root, "metadata.json"), value);
    }
    private static bool IsArtwork(string name) => Path.GetFileName(name) == name &&
        (name.StartsWith("poster-", StringComparison.Ordinal) || name.StartsWith("artwork-", StringComparison.Ordinal)) &&
        Path.GetExtension(name) is ".jpg" or ".png";
    public string? PosterFile(DvdMetadata value)
    {
        if (value.PosterFile is not { } file || Path.GetFileName(file) != file) return null;
        string path = Path.Combine(DirectoryFor(value.Id), file);
        return File.Exists(path) ? path : null;
    }
    private string? PosterPath(DvdMetadata value) => PosterFile(value) is null ? null
        : $"Starfin/Dvd/Images/Titles/{value.Id:D}/Poster?tag={Uri.EscapeDataString(Path.GetFileNameWithoutExtension(value.PosterFile!))}";

    public MetadataSummary? Summary(Guid? id)
    {
        var value = Read(id);
        return value is null ? null : new(value.Name, value.Year, value.Type, value.Details?.PremiereDate, value.Status, PosterPath(value));
    }

    public MetadataView? View(Guid? id)
    {
        var value = Read(id);
        if (value is null) return null;
        string? poster = PosterPath(value);
        var artwork = new Dictionary<string, string>();
        if (poster is not null) artwork["Poster"] = poster;
        foreach (string type in TitleArtworkTypes.All.Where(t => t != "Poster"))
            if (ArtworkFile(value, type) is not null)
                artwork[type] = $"Starfin/Dvd/Images/Titles/{value.Id:D}/{type}?tag={Uri.EscapeDataString(Path.GetFileNameWithoutExtension(value.ArtworkFiles[type].File))}";
        return new(value.Name, value.Year, value.Type, value.Overview, value.ProviderIds,
            value.Status, value.MatchSource, poster, value.Message, value.Details, artwork, value.DetailsMessage, value.ArtworkMessage);
    }

    public string? ArtworkFile(DvdMetadata value, string type)
    {
        if (type == "Poster") return PosterFile(value);
        if (!TitleArtworkTypes.All.Contains(type) || !value.ArtworkFiles.TryGetValue(type, out var image)
            || string.IsNullOrEmpty(image.File) || Path.GetFileName(image.File) != image.File) return null;
        string path = Path.Combine(DirectoryFor(value.Id), image.File);
        return File.Exists(path) ? path : null;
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
