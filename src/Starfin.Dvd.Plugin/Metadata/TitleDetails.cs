namespace Starfin.Dvd.Plugin.Metadata;

/// <summary>Provider title data only; no Jellyfin entities, user state or disc timeline.</summary>
public sealed class TitleDetails
{
    public string? OriginalTitle { get; set; }
    public string? Tagline { get; set; }
    public DateTime? PremiereDate { get; set; }
    public DateTime? EndDate { get; set; }
    public double? RuntimeSeconds { get; set; }
    public string? OfficialRating { get; set; }
    public float? CommunityRating { get; set; }
    public float? CriticRating { get; set; }
    public string[] Genres { get; set; } = [];
    public string[] Studios { get; set; } = [];
    public string[] ProductionCountries { get; set; } = [];
    public string[] Tags { get; set; } = [];
    public TitlePerson[] People { get; set; } = [];
    public TitleLink[] ExternalUrls { get; set; } = [];
    public string? SeriesStatus { get; set; }
    public string[] AirDays { get; set; } = [];
    public string? AirTime { get; set; }
    public string? CollectionName { get; set; }
    public string? ResultLanguage { get; set; }

    public void FillMissing(TitleDetails other)
    {
        OriginalTitle ??= other.OriginalTitle; Tagline ??= other.Tagline;
        PremiereDate ??= other.PremiereDate; EndDate ??= other.EndDate; RuntimeSeconds ??= other.RuntimeSeconds;
        OfficialRating ??= other.OfficialRating; CommunityRating ??= other.CommunityRating; CriticRating ??= other.CriticRating;
        if (Genres.Length == 0) Genres = other.Genres;
        if (Studios.Length == 0) Studios = other.Studios;
        if (ProductionCountries.Length == 0) ProductionCountries = other.ProductionCountries;
        if (Tags.Length == 0) Tags = other.Tags;
        if (People.Length == 0) People = other.People;
        if (ExternalUrls.Length == 0) ExternalUrls = other.ExternalUrls;
        SeriesStatus ??= other.SeriesStatus; AirTime ??= other.AirTime;
        if (AirDays.Length == 0) AirDays = other.AirDays;
        CollectionName ??= other.CollectionName; ResultLanguage ??= other.ResultLanguage;
    }
}
public sealed record TitlePerson(string Name, string Type, string? Role, int? SortOrder, Dictionary<string, string> ProviderIds);
public sealed record TitleLink(string Name, string Url);
public sealed record MetadataDetailsResult(MetadataCandidate? Identity, TitleDetails? Details, bool Complete, string? Message);
public sealed record MetadataArtworkCandidate(string Type, string Url, string? ProviderName, int? Width = null, int? Height = null);
public sealed record MetadataArtworkResult(IReadOnlyList<MetadataArtworkCandidate> Images, bool Complete, string? Message);
public sealed record TitleArtworkFile(string File, string Mime, string SourceUrl);
public static class TitleArtworkTypes
{
    public static readonly IReadOnlyList<string> All = Array.AsReadOnly(new[] { "Poster", "Backdrop", "Logo", "Banner", "Thumb", "Art", "Disc", "Box", "BoxRear" });
    public static string? Canonical(string type) => All.FirstOrDefault(t => t.Equals(type, StringComparison.OrdinalIgnoreCase));
}
