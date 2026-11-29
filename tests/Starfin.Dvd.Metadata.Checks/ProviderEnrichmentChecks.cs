using Starfin.Dvd.Plugin.Metadata;
using System.Reflection;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Providers;
using Starfin.Dvd.Plugin.Import;
using Moq;

static class ProviderEnrichmentChecks
{
    private static T Proxy<T>(Func<MethodInfo, object?[]?, object?> call) where T : class
    { var value = DispatchProxy.Create<T, EnrichmentProxy>(); ((EnrichmentProxy)(object)value).Call = call; return value; }
    public static async Task Run(Action<bool, string> check)
    {
        var calls = new List<string>();
        var preferred = new DetailProvider<Movie, MovieInfo>("Preferred", calls)
        {
            Result = info => new() { HasMetadata = true, ResultLanguage = "fr", Item = new Movie { Name = "Full title", ProductionYear = 1982,
                OriginalTitle = "Original", Overview = "Full overview", Tagline = "Preferred tagline", RunTimeTicks = TimeSpan.FromMinutes(90).Ticks,
                OfficialRating = "PG", CommunityRating = 8, CriticRating = 90, Genres = ["Drama"], ProductionLocations = ["France"],
                TmdbCollectionName = "Collection", ProviderIds = new() { ["Tmdb"] = info.ProviderIds["Tmdb"], ["Imdb"] = "tt1" } },
                People = [new() { Name = "Person", Role = "Role", SortOrder = 1, Type = Jellyfin.Data.Enums.PersonKind.Actor }] }
        };
        var fallback = new DetailProvider<Movie, MovieInfo>("Fallback", calls)
        {
            Result = info => new() { HasMetadata = true, Item = new Movie { Name = "Fallback title", Tagline = "Fallback tagline", Studios = ["Studio"], ProviderIds = new(info.ProviderIds) } }
        };
        var conflict = new DetailProvider<Movie, MovieInfo>("Conflict", calls)
        {
            Result = _ => new() { HasMetadata = true, Item = new Movie { Name = "Wrong title", ProviderIds = new() { ["Tmdb"] = "999" } } }
        };
        var series = new DetailProvider<Series, SeriesInfo>("Series", calls)
        {
            Result = info => new() { HasMetadata = true, Item = new Series { Name = info.Name, AirTime = "20:00", AirDays = [DayOfWeek.Thursday],
                Status = SeriesStatus.Ended, ProviderIds = new(info.ProviderIds) } }
        };
        var imageProvider = new ImageProvider
        {
            Images = [new() { Type = ImageType.Logo, Url = "https://example/logo-en.png", Language = "en" },
                new() { Type = ImageType.Logo, Url = "https://example/logo-fr.png", Language = "fr" },
                new() { Type = ImageType.Logo, Url = "https://example/other-logo-fr.png", Language = "fr" },
                new() { Type = ImageType.Backdrop, Url = "https://example/background.jpg" },
                new() { Type = ImageType.Chapter, Url = "https://example/chapter.jpg" }]
        };
        IMetadataProvider<Movie>[] movies = [fallback, preferred];
        // DispatchProxy cannot emit this interface's constrained generic methods.
        // Strict mocks also reject unexpected episode/season/catalog calls.
        var manager = new Mock<IProviderManager>(MockBehavior.Strict);
        manager.Setup(p => p.GetMetadataProviders<Movie>(It.IsAny<BaseItem>(), It.IsAny<LibraryOptions>())).Returns(() => movies);
        manager.Setup(p => p.GetMetadataProviders<Series>(It.IsAny<BaseItem>(), It.IsAny<LibraryOptions>())).Returns(new IMetadataProvider<Series>[] { series });
        manager.Setup(p => p.GetExternalUrls(It.IsAny<BaseItem>())).Returns(new ExternalUrl[] { new() { Name = "Provider", Url = "https://example/title" } });
        manager.Setup(p => p.GetImageProviders(It.IsAny<BaseItem>(), It.IsAny<ImageRefreshOptions>())).Returns(new IImageProvider[] { imageProvider });
        var config = Proxy<IServerConfigurationManager>((_, _) => new ServerConfiguration { PreferredMetadataLanguage = "fr", MetadataCountryCode = "FR" });
        var libraries = Proxy<ILibraryManager>((_, _) => new LibraryOptions());
        var files = Proxy<IFileSystem>((_, _) => throw new Exception("Remote lookup must not access files"));
        var lookup = new JellyfinMetadataLookup(manager.Object, config, libraries, files);
        var candidate = new MetadataCandidate("Movie", "Search title", 1982, "Short", new() { ["Tmdb"] = "1" }, "Preferred", null);
        var result = await lookup.DetailsAsync(candidate, default);
        check(result.Complete && calls.SequenceEqual(new[] { "Preferred", "Fallback" }), "Matched provider first, fallback in configured order");
        check(result.Identity!.Name == "Full title" && result.Identity.ProviderIds["Imdb"] == "tt1", "Detailed identity expands verified provider identifiers");
        check(result.Details!.Tagline == "Preferred tagline" && result.Details.Studios.Single() == "Studio", "Fallback fills missing fields without overwriting preferred provider");
        check(result.Details.People.Single().Role == "Role" && result.Details.RuntimeSeconds == 5400 && result.Details.CollectionName == "Collection", "Provider projection captures people, runtime and collection");
        check(preferred.Last!.MetadataLanguage == "fr" && preferred.Last.MetadataCountryCode == "FR" && fallback.Last!.ProviderIds.ContainsKey("Imdb"), "Configured locale and verified IDs supplied to providers");
        movies = [preferred, conflict];
        result = await lookup.DetailsAsync(candidate, default);
        check(!result.Complete && result.Identity!.Name == "Full title" && result.Message!.Contains("conflicting"), "Conflicting identity is rejected, successful details retained");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await lookup.DetailsAsync(candidate, cancelled.Token); throw new Exception("Ignored cancellation"); }
            catch (OperationCanceledException) { check(true, "Provider enrichment respects cancellation"); }
        }
        calls.Clear();
        result = await lookup.DetailsAsync(candidate with { Type = "Series" }, default);
        check(result.Complete && calls.SequenceEqual(new[] { "Series" }) && result.Details!.AirDays.Single() == "Thursday", "Series enrichment is title-only");
        var artwork = await lookup.ArtworkAsync(candidate, default);
        check(artwork.Complete && artwork.Images.Count == 2 && artwork.Images.Single(i => i.Type == "Logo").Url.EndsWith("logo-fr.png"), "One image per type uses configured language; excludes chapter images");
        imageProvider.Images = [new() { Type = ImageType.Primary, Url = "https://example/poster-en.jpg", Language = "en", Width = 1000, Height = 1500 },
            new() { Type = ImageType.Primary, Url = "https://example/poster-ja.jpg", Language = "ja" },
            new() { Type = ImageType.Primary, Url = "https://example/poster-ja.jpg", Language = "ja" },
            new() { Type = ImageType.Logo, Url = "https://example/logo.png" }];
        var posters = await lookup.PostersAsync(candidate, default);
        check(posters.Images[0].Width == 1000 && posters.Images[0].Height == 1500 && posters.Images[1].Width is null,
            "Poster dimensions preserve provider values and leave unknown dimensions absent");
        check(posters.Complete && posters.Images.Count == 2 && posters.Images.All(i => i.Type == "Poster"),
            "Poster picker includes alternate languages, deduplicates URLs and excludes other artwork");
        imageProvider.Fail = true;
        artwork = await lookup.ArtworkAsync(candidate, default);
        check(!artwork.Complete && artwork.Message is not null, "Artwork provider failure is not mistaken for no images");
        imageProvider.Fail = false; imageProvider.Images = [];
        artwork = await lookup.ArtworkAsync(candidate, default);
        check(artwork.Complete && artwork.Images.Count == 0, "Successful no-artwork response completes enrichment");
    }

    private sealed class DetailProvider<T, TInfo>(string name, List<string> calls) : IRemoteMetadataProvider<T, TInfo>
        where T : BaseItem, IHasLookupInfo<TInfo> where TInfo : ItemLookupInfo, new()
    {
        public string Name => name;
        public TInfo? Last;
        public Func<TInfo, MetadataResult<T>> Result { get; set; } = _ => new();
        public Task<MetadataResult<T>> GetMetadata(TInfo info, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Last = info; calls.Add(Name); return Task.FromResult(Result(info)); }
        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(TInfo info, CancellationToken token) => throw new Exception("No second search");
        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken token) => throw new NotSupportedException();
    }
    private sealed class ImageProvider : IRemoteImageProvider
    {
        public string Name => "Images";
        public RemoteImageInfo[] Images { get; set; } = [];
        public bool Fail { get; set; }
        public bool Supports(BaseItem item) => true;
        public IEnumerable<ImageType> GetSupportedImages(BaseItem item) => [ImageType.Primary, ImageType.Backdrop, ImageType.Logo];
        public Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken token) => Fail ? throw new IOException("Offline") : Task.FromResult<IEnumerable<RemoteImageInfo>>(Images);
        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken token) => throw new NotSupportedException();
    }
}
public class EnrichmentProxy : DispatchProxy
{
    public Func<MethodInfo, object?[]?, object?> Call { get; set; } = (_, _) => throw new NotSupportedException();
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Call(method!, args);
}
