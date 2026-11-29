using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Starfin.Dvd.Plugin.Metadata;

public sealed partial class JellyfinMetadataLookup
{
    public Task<MetadataDetailsResult> DetailsAsync(MetadataCandidate identity, CancellationToken token) => identity.Type switch
    {
        "Movie" => Details<Movie, MovieInfo>(identity, token),
        "Series" => Details<Series, SeriesInfo>(identity, token),
        _ => Task.FromResult(new MetadataDetailsResult(null, null, false, "Unsupported title type."))
    };

    private async Task<MetadataDetailsResult> Details<T, TInfo>(MetadataCandidate identity, CancellationToken token)
        where T : BaseItem, IHasLookupInfo<TInfo>, new() where TInfo : ItemLookupInfo, new()
    {
        if (identity.ProviderIds.Count == 0) return new(null, null, false, "Title has no provider identifier; use Identify again.");
        T item = new(); Configure(item, identity);
        var ids = new Dictionary<string, string>(identity.ProviderIds, StringComparer.OrdinalIgnoreCase);
        TitleDetails? details = null; string? name = null, overview = null; int? year = null;
        var errors = new List<string>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token); budget.CancelAfter(TimeSpan.FromSeconds(90));
        var available = providers.GetMetadataProviders<T>(item, libraryManager.GetLibraryOptions(item))
            .OfType<IRemoteMetadataProvider<T, TInfo>>()
            .OrderBy(p => string.Equals(p.Name, identity.ProviderName, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToArray();
        foreach (var provider in available)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget.Token); timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var info = new TInfo { Name = identity.Name, Year = identity.Year, ProviderIds = new(ids, StringComparer.OrdinalIgnoreCase),
                    MetadataLanguage = configuration.Configuration.PreferredMetadataLanguage, MetadataCountryCode = configuration.Configuration.MetadataCountryCode };
                var result = await provider.GetMetadata(info, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                if (!result.HasMetadata || result.Item is null) continue;
                var returned = result.Item;
                if (!SameIdentity(ids, returned.ProviderIds))
                { errors.Add(provider.Name + " returned an unverified/conflicting title identity."); continue; }
                var projected = Project(returned, result.People, result.ResultLanguage);
                if (details is null) details = projected; else details.FillMissing(projected);
                name ??= Text(returned.Name); year ??= returned.ProductionYear; overview ??= Text(returned.Overview);
                foreach (var id in returned.ProviderIds) if (!string.IsNullOrWhiteSpace(id.Value)) ids.TryAdd(id.Key, id.Value);
                item.ProviderIds = new(ids, StringComparer.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { errors.Add(provider.Name + " details lookup failed."); }
        }
        if (details is null) errors.Add("No enabled provider returned verified title details.");
        return new(details is null ? null : identity with { Name = name ?? identity.Name, Year = year ?? identity.Year,
            Overview = overview ?? identity.Overview, ProviderIds = ids }, details, errors.Count == 0,
            errors.Count == 0 ? null : string.Join(" ", errors));
    }

    internal static bool SameIdentity(Dictionary<string, string> expected, Dictionary<string, string> actual)
    {
        var normalized = new Dictionary<string, string>(actual, StringComparer.OrdinalIgnoreCase);
        bool shared = false;
        foreach (var id in expected.Where(p => !string.IsNullOrWhiteSpace(p.Value)))
            if (normalized.TryGetValue(id.Key, out string? value) && !string.IsNullOrWhiteSpace(value))
            { if (!string.Equals(id.Value, value, StringComparison.OrdinalIgnoreCase)) return false; shared = true; }
        return shared;
    }

    private void Configure(BaseItem item, MetadataCandidate identity)
    {
        item.Name = identity.Name; item.ProductionYear = identity.Year;
        item.ProviderIds = new(identity.ProviderIds, StringComparer.OrdinalIgnoreCase);
        item.PreferredMetadataLanguage = configuration.Configuration.PreferredMetadataLanguage;
        item.PreferredMetadataCountryCode = configuration.Configuration.MetadataCountryCode;
    }
    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private TitleDetails Project(BaseItem item, IReadOnlyList<PersonInfo>? people, string? language) => new()
    {
        OriginalTitle = Text(item.OriginalTitle), Tagline = Text(item.Tagline), PremiereDate = item.PremiereDate, EndDate = item.EndDate,
        RuntimeSeconds = item.RunTimeTicks > 0 ? TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalSeconds : null,
        OfficialRating = Text(item.OfficialRating), CommunityRating = item.CommunityRating, CriticRating = item.CriticRating,
        Genres = item.Genres ?? [], Studios = item.Studios ?? [], ProductionCountries = item.ProductionLocations ?? [], Tags = item.Tags ?? [],
        People = (people ?? []).Where(p => !string.IsNullOrWhiteSpace(p.Name)).Select(p => new TitlePerson(p.Name, p.Type.ToString(), Text(p.Role), p.SortOrder, new(p.ProviderIds ?? [], StringComparer.OrdinalIgnoreCase))).ToArray(),
        ExternalUrls = providers.GetExternalUrls(item).Select(u => new TitleLink(u.Name, u.Url)).ToArray(),
        SeriesStatus = (item as Series)?.Status?.ToString(), AirDays = (item as Series)?.AirDays?.Select(d => d.ToString()).ToArray() ?? [],
        AirTime = Text((item as Series)?.AirTime), CollectionName = Text((item as Movie)?.TmdbCollectionName), ResultLanguage = Text(language)
    };

    public Task<MetadataArtworkResult> ArtworkAsync(MetadataCandidate identity, CancellationToken token) => ImagesAsync(identity, false, token);
    public Task<MetadataArtworkResult> PostersAsync(MetadataCandidate identity, CancellationToken token) => ImagesAsync(identity, true, token);

    private async Task<MetadataArtworkResult> ImagesAsync(MetadataCandidate identity, bool postersOnly, CancellationToken token)
    {
        if (identity.Type is not ("Movie" or "Series")) return new([], false, "Unsupported title type.");
        if (identity.ProviderIds.Count == 0) return new([], false, "Title has no provider identifier; use Identify again.");
        BaseItem item = identity.Type == "Movie" ? new Movie() : new Series(); Configure(item, identity);
        var images = new Dictionary<string, MetadataArtworkCandidate>(); var errors = new List<string>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token); budget.CancelAfter(TimeSpan.FromSeconds(90));
        // The convenience image lookup swallows provider failures. Retain them so
        // a temporary outage is not permanently cached as "no artwork".
        var available = providers.GetImageProviders(item, new ImageRefreshOptions(new DirectoryService(fileSystem)))
            .OfType<IRemoteImageProvider>().ToArray();
        foreach (var provider in available)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget.Token); timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var candidates = await provider.GetImages(item, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                string preferred = configuration.Configuration.PreferredMetadataLanguage;
                foreach (var image in candidates.Where(i => (!postersOnly || i.Type == ImageType.Primary)).Where(i => postersOnly || string.IsNullOrWhiteSpace(i.Language) || i.Language.Equals(preferred, StringComparison.OrdinalIgnoreCase) || i.Language.Equals("en", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(i => string.Equals(i.Language, preferred, StringComparison.OrdinalIgnoreCase) ? 0 : string.IsNullOrWhiteSpace(i.Language) ? 1 : 2))
                {
                    string? type = image.Type == ImageType.Primary ? "Poster" : TitleArtworkTypes.Canonical(image.Type.ToString());
                    if (type is not null && Uri.TryCreate(image.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                        images.TryAdd(postersOnly ? image.Url : type, new(type, image.Url, provider.Name,
                            image.Width > 0 ? image.Width : null, image.Height > 0 ? image.Height : null));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { errors.Add(provider.Name + " artwork lookup failed."); }
        }
        if (available.Length == 0) errors.Add("No enabled artwork provider is available.");
        return new(images.Values.ToArray(), errors.Count == 0, errors.Count == 0 ? null : string.Join(" ", errors));
    }
}
