using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;

namespace Starfin.Dvd.Plugin.Metadata;

public sealed record MetadataCandidate(string Type, string Name, int? Year, string? Overview,
    Dictionary<string, string> ProviderIds, string? ProviderName, string? ImageUrl);
public sealed record MetadataSearch(IReadOnlyList<MetadataCandidate> Results, IReadOnlyList<string> Errors);
public interface IMetadataLookup
{
    Task<MetadataSearch> SearchAsync(string name, int? year, CancellationToken token);
    Task<MetadataDetailsResult> DetailsAsync(MetadataCandidate identity, CancellationToken token);
    Task<MetadataArtworkResult> PostersAsync(MetadataCandidate identity, CancellationToken token);
    Task<MetadataArtworkResult> ArtworkAsync(MetadataCandidate identity, CancellationToken token);
}

public sealed partial class JellyfinMetadataLookup(IProviderManager providers,
    MediaBrowser.Controller.Configuration.IServerConfigurationManager configuration,
    MediaBrowser.Controller.Library.ILibraryManager libraryManager,
    MediaBrowser.Model.IO.IFileSystem fileSystem) : IMetadataLookup
{
    public async Task<MetadataSearch> SearchAsync(string name, int? year, CancellationToken token)
    {
        async Task<(List<MetadataCandidate> Results, string? Error)> Search(string type)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                IEnumerable<RemoteSearchResult> results = type == "Movie"
                    ? await providers.GetRemoteSearchResults<Movie, MovieInfo>(new() { SearchInfo = new() { Name = name, Year = year } }, timeout.Token).ConfigureAwait(false)
                    : await providers.GetRemoteSearchResults<Series, SeriesInfo>(new() { SearchInfo = new() { Name = name, Year = year } }, timeout.Token).ConfigureAwait(false);
                return (results.Where(r => !string.IsNullOrWhiteSpace(r.Name)).Take(50).Select(r => new MetadataCandidate(type, r.Name!,
                    r.ProductionYear, r.Overview, r.ProviderIds ?? [], r.SearchProviderName, r.ImageUrl)).ToList(), null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { return ([], type + " metadata lookup failed. Try Identify again later."); }
        }
        var searches = await Task.WhenAll(Search("Movie"), Search("Series")).ConfigureAwait(false);
        return new(searches.SelectMany(s => s.Results).ToArray(), searches.Where(s => s.Error is not null).Select(s => s.Error!).ToArray());
    }
}
