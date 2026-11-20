using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Reflection;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

var builder = WebApplication.CreateBuilder();
builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
string root = Path.GetFullPath("artifacts/metadata-checks/" + Guid.NewGuid().ToString("N"));
builder.Services.AddSingleton(new ImportPaths(root, root + "-scratch"));
builder.Services.AddSingleton<LibraryStore>(); builder.Services.AddSingleton<MetadataStore>();
builder.Services.AddSingleton<ArtworkStore>();
builder.Services.AddSingleton<LibraryCleanup>();
var artworkPaths = DispatchProxy.Create<MediaBrowser.Common.Configuration.IApplicationPaths, ArtworkPaths>();
((ArtworkPaths)(object)artworkPaths).Root = root;
builder.Services.AddSingleton(artworkPaths);
builder.Services.AddSingleton<OperationLog>(); builder.Services.AddSingleton<MetadataService>();
var imageProcessor = DispatchProxy.Create<IImageProcessor, PosterProcessor>();
var processor = (PosterProcessor)(object)imageProcessor;
builder.Services.AddSingleton(imageProcessor);
builder.Services.AddSingleton<ScannedDiscProvider>(); builder.Services.AddSingleton<IDvdDiscProvider>(s => s.GetRequiredService<ScannedDiscProvider>());
builder.Services.AddSingleton(new DvdPlaybackSettings()); builder.Services.AddSingleton<DvdPlaybackSource>();
var lookup = new Lookup(); var images = new Images();
builder.Services.AddSingleton<IMetadataLookup>(lookup); builder.Services.AddSingleton<IHttpClientFactory>(images);
builder.Services.AddControllers().AddApplicationPart(typeof(MetadataController).Assembly).AddJsonOptions(o => o.JsonSerializerOptions.PropertyNamingPolicy = null);
builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, Auth>("Test", _ => { });
builder.Services.AddAuthorization(o => o.AddPolicy(Policies.RequiresElevation, p => p.RequireClaim("admin", "true")));
await using var app = builder.Build();
app.UsePathBase("/jellyfin"); app.UseRouting(); app.UseAuthentication(); app.UseAuthorization(); app.MapControllers();
await app.StartAsync();
using var client = app.GetTestClient();
var store = app.Services.GetRequiredService<LibraryStore>(); var metadata = app.Services.GetRequiredService<MetadataStore>();
var service = app.Services.GetRequiredService<MetadataService>();
int count = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); count++; }
Guid lib = Guid.NewGuid();
DiscRecord Disc(string path) => new() { Id = Guid.NewGuid(), Name = Path.GetFileNameWithoutExtension(path), RelativePath = path, State = "ready", ManifestPath = null };
var first = Disc("Buck Rogers (1979)/Season 1 Disc-01 complete.iso");
var second = Disc("Buck Rogers (1979)/BUCK DISK02.iso");
var movie = Disc("Disney/Example Movie (1981).iso");
var rootDisc = Disc("Example Disc 1.iso");
var failed = Disc("Offline (2000).iso");
var other = Disc("Other (2001).iso");
store.Update(c => c.Libraries.Add(new() { Id = lib, Name = "DVDs", Path = root + "-isos", Discs = [first, second, movie, rootDisc, failed, other] }));
var a = MetadataStore.Identity(lib, first); var b = MetadataStore.Identity(lib, second);
Check(a.Id == b.Id && a.Name == "Buck Rogers" && a.Year == 1979 && a.DiscNumber == 1 && b.DiscNumber == 2, "Flexible disc markers share folder metadata");
Check(MetadataStore.Identity(lib, movie).Name == "Example Movie", "Organizational folder is not a title");
Check(MetadataStore.Identity(lib, rootDisc).Name == "Example Disc 1", "Root disc does not identify the library as a series");
Check(MetadataStore.Identity(Guid.NewGuid(), first).Id != a.Id, "Groups scoped to library");
Check(MetadataStore.Identity(lib, Disc("Discipline 1 (2000).iso")).DiscNumber is null, "No substring marker");
Check(MetadataStore.Identity(lib, Disc("X (2000)/disc1extra.iso")).DiscNumber is null, "Disc number requires boundary");
MetadataCandidate Match(string type, string name, int year, string id) => new(type, name, year, "Overview", new() { ["Tmdb"] = id }, "TheMovieDb", "https://images.example/poster.jpg");
lookup.Result = new([Match("Series", "Buck Rogers", 1979, "1"), Match("Series", "Buck Rogers", 1979, "1")], []);
await service.EnsureAsync(lib, first.Id, default);
await service.EnsureAsync(lib, second.Id, default);
Check(lookup.Calls == 1, "One lookup for grouped discs");
var value = metadata.Read(a.Id)!;
Check(value.MatchSource == "automatic" && value.Type == "Series" && value.Name == "Buck Rogers", "Unique exact automatic match; duplicate provider IDs count once");
Check(metadata.PosterFile(value) is not null && value.PosterMimeType == "image/jpeg", "Poster stored locally");
Check(store.Read().Libraries[0].Discs.Take(2).All(d => d.MetadataId == a.Id), "Catalog references shared record");
await service.EnsureAsync(lib, first.Id, default);
Check(lookup.Calls == 1, "Unchanged match reused");
lookup.Result = new([Match("Movie", "Example Movie", 1981, "2"), Match("Series", "Example Movie", 1981, "3")], []);
await service.EnsureAsync(lib, movie.Id, default);
Check(metadata.Read(MetadataStore.Identity(lib, movie).Id)!.Status == "unmatched", "Movie/TV ambiguity not guessed");
int calls = lookup.Calls;
await service.EnsureAsync(lib, movie.Id, default);
Check(lookup.Calls == calls, "Unresolved record not repeatedly searched");
lookup.Result = new([Match("Movie", "Example Disc 1", 2000, "4")], []);
await service.EnsureAsync(lib, rootDisc.Id, default);
Check(metadata.Read(MetadataStore.Identity(lib, rootDisc).Id)!.Status == "matched", "Unique exact title without year matches");
lookup.Result = new([Match("Movie", "Offline", 2000, "5")], ["Series unavailable"]);
await service.EnsureAsync(lib, failed.Id, default);
Check(metadata.Read(MetadataStore.Identity(lib, failed).Id)!.Status == "error", "Partial search failure prevents automatic match");
Check(store.Read().Libraries[0].Discs.Single(d => d.Id == failed.Id).State == "ready", "Lookup failure does not fail disc");
lookup.Result = new([Match("Movie", "Offline", 2000, "5")], []);
images.Fail = true;
await service.EnsureAsync(lib, failed.Id, default);
var failedId = MetadataStore.Identity(lib, failed).Id;
Check(metadata.Read(failedId)!.Status == "matched" && metadata.View(failedId)!.PosterPath is null, "Poster failure retains metadata");
images.Fail = false; calls = lookup.Calls;
await service.EnsureAsync(lib, failed.Id, default);
Check(lookup.Calls == calls && metadata.View(failedId)!.PosterPath is not null, "Poster retry avoids metadata rematch");
string route = $"/jellyfin/Starfin/Dvd/Configuration/Libraries/{lib:D}/Discs/{movie.Id:D}/Metadata";
Check((await client.PostAsJsonAsync(route + "/Search", new { name = "Example Movie", year = 1981 })).StatusCode == HttpStatusCode.Unauthorized, "Anonymous identify denied");
client.DefaultRequestHeaders.Add("X-User", "user");
Check((await client.PostAsJsonAsync(route + "/Search", new { name = "Example Movie", year = 1981 })).StatusCode == HttpStatusCode.Forbidden, "Non-admin identify denied");
client.DefaultRequestHeaders.Remove("X-User"); client.DefaultRequestHeaders.Add("X-User", "admin");
lookup.Result = new([Match("Movie", "Correct Movie", 1982, "6")], []);
var response = await client.PostAsJsonAsync(route + "/Search", new { name = "Correct Movie", year = 1982 });
Check(response.IsSuccessStatusCode, "Admin search works with server base path");
using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
Guid choice = json.RootElement.GetProperty("results")[0].GetProperty("candidateId").GetGuid();
string preview = json.RootElement.GetProperty("results")[0].GetProperty("posterPath").GetString()!;
Check((await client.GetAsync("/jellyfin/" + preview)).Content.Headers.ContentType!.MediaType == "image/jpeg", "Authenticated poster preview");
response = await client.PostAsJsonAsync(route + "/Apply", new { candidateId = choice });
Check(response.IsSuccessStatusCode, "Manual selection saved");
var movieId = MetadataStore.Identity(lib, movie).Id;
Check(metadata.Read(movieId)!.MatchSource == "manual" && metadata.Read(movieId)!.Name == "Correct Movie", "Manual match recorded");
calls = lookup.Calls; await service.EnsureAsync(lib, movie.Id, default);
Check(lookup.Calls == calls && metadata.Read(movieId)!.Name == "Correct Movie", "Rescan preserves correction");
var wrongRoute = route.Replace(movie.Id.ToString("D"), other.Id.ToString("D"));
Check((await client.PostAsJsonAsync(wrongRoute + "/Apply", new { candidateId = choice })).StatusCode == HttpStatusCode.BadRequest, "Candidate cannot apply to unrelated title");
Check((await client.PostAsJsonAsync(route + "/Apply", new { candidateId = Guid.NewGuid() })).StatusCode == HttpStatusCode.BadRequest, "Unknown candidate rejected");
Check((await client.PostAsJsonAsync(route + "/Search", new { name = "", year = 1981 })).StatusCode == HttpStatusCode.BadRequest, "Empty query rejected");
string generation = Guid.NewGuid().ToString("N");
string manifestPath = $"discs/{movie.Id:N}/{generation}/manifest.json";
LibraryStore.AtomicJson(Path.Combine(root, manifestPath), new { disc = new { menuAssets = Array.Empty<object>(), titles = Array.Empty<object>(), titleSets = Array.Empty<object>(), sourceBytes = 0 }, assets = Array.Empty<object>(), menuMap = new { screens = new { }, aliases = new { } }, initialScreen = (string?)null, navigationStatus = "uninterpreted" });
store.Update(c => c.Libraries[0].Discs.Single(d => d.Id == movie.Id).ManifestPath = manifestPath);
var view = metadata.View(movieId)!;
Check(view.PosterPath!.StartsWith("Starfin/Dvd/Images/Titles/"), "Poster path relative to server base");
Check(view.PosterPath.Contains("?tag=") && !view.PosterPath.Contains("?v="), "Poster URLs emit tag only");
var timingOnly = metadata.Read(movieId)!;
timingOnly.UpdatedUtc = timingOnly.UpdatedUtc.AddMinutes(1);
metadata.Save(timingOnly);
Check(metadata.View(movieId)!.PosterPath == view.PosterPath, "Unrelated metadata timestamp does not invalidate poster identity");
Check(new MetadataStore(new ImportPaths(root, root + "-scratch")).View(movieId)!.PosterPath == view.PosterPath,
    "Poster tag survives metadata store recreation");
Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).IsSuccessStatusCode, "Published poster accessible");
Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Metadata/{movieId}/Poster")).StatusCode == HttpStatusCode.NotFound, "Legacy poster route removed");
client.DefaultRequestHeaders.Remove("X-User");
Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).StatusCode == HttpStatusCode.Unauthorized, "Published poster requires authentication");
client.DefaultRequestHeaders.Add("X-User", "user");
Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).IsSuccessStatusCode, "Ordinary authenticated clients can fetch posters");
Check(processor.Calls == 0, "Original poster bypasses image processor");
string resizedFile = Path.Combine(root, "test-jellyfin-cache.jpg");
await File.WriteAllBytesAsync(resizedFile, [255, 216, 255, 0, 217]);
processor.OutputPath = resizedFile;
string posterUrl = "/jellyfin/" + view.PosterPath;
using (var resized = await client.GetAsync(posterUrl + "&width=252"))
{
    Check(resized.IsSuccessStatusCode && resized.Content.Headers.ContentType!.MediaType == "image/jpeg", "Resized poster is an image response, not a redirect");
    var returnedImage = await resized.Content.ReadAsByteArrayAsync();
    var expectedImage = await File.ReadAllBytesAsync(resizedFile);
    Check(returnedImage.SequenceEqual(expectedImage), "Response serves Jellyfin processor output");
    Check(processor.Last!.Width == 252 && processor.Last.Height == 378, "Portrait ratio preserved");
    Check(processor.Last.Image.Path == metadata.PosterFile(metadata.Read(movieId)!) && processor.Last.Image.DateModified != default, "Cache receives original identity and modification date");
    Check(processor.Last.Quality == 90 && processor.Last.SupportedOutputFormats.Single() == ImageFormat.Jpg, "JPEG format and quality supplied");
}
processor.Size = new ImageDimensions(1200, 800);
await client.GetAsync(posterUrl + "&width=252");
Check(processor.Last!.Height == 168, "Landscape ratio preserved");
processor.Size = new ImageDimensions(600, 600);
await client.GetAsync(posterUrl + "&width=252");
Check(processor.Last!.Height == 252, "Square ratio preserved");
processor.Size = new ImageDimensions(640, 427);
await client.GetAsync(posterUrl + "&width=252");
Check(processor.Last!.Height == 168, "Fractional proportional height rounded");
processor.Size = new ImageDimensions(2000, 1);
await client.GetAsync(posterUrl + "&width=1");
Check(processor.Last!.Height == 1, "Height remains at least one pixel");
foreach (string invalid in new[] { "0", "-1", "2049", "text", "1.5" })
    Check((await client.GetAsync(posterUrl + "&width=" + invalid)).StatusCode == HttpStatusCode.BadRequest, "Invalid width rejected: " + invalid);
using (var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, posterUrl + "&width=252")))
    Check(head.IsSuccessStatusCode && head.Content.Headers.ContentLength == 5 && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "Resized HEAD returns size without body");
client.DefaultRequestHeaders.Remove("X-User");
Check((await client.GetAsync(posterUrl + "&width=252")).StatusCode == HttpStatusCode.Unauthorized, "Resizing requires authentication");
client.DefaultRequestHeaders.Add("X-User", "user");
string originalPoster = metadata.PosterFile(metadata.Read(movieId)!)!;
Check((await File.ReadAllBytesAsync(originalPoster)).SequenceEqual(new byte[] { 255, 216, 255, 217 }), "Resize leaves original bytes untouched");
var replaced = metadata.Read(movieId)!;
replaced.PosterFile = "replacement.png"; replaced.PosterMimeType = "image/png";
await File.WriteAllBytesAsync(Path.Combine(metadata.DirectoryFor(movieId), replaced.PosterFile), [137, 80, 78, 71]);
metadata.Save(replaced);
Check(metadata.View(movieId)!.PosterPath != view.PosterPath, "Replacing poster changes image tag");
await client.GetAsync("/jellyfin/" + metadata.View(movieId)!.PosterPath + "&width=252");
Check(processor.Last!.Image.Path != originalPoster && processor.Last.SupportedOutputFormats.Single() == ImageFormat.Png, "Replacement uses new cache source and preserves PNG format");
using (var catalog = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Libraries/{lib:D}")))
{
    var entry = catalog.RootElement.GetProperty("titles")[0];
    Check(entry.GetProperty("name").GetString() == movie.Name && entry.GetProperty("metadata").GetProperty("name").GetString() == "Correct Movie", "Disc label preserved alongside resolved metadata");
    Check(entry.GetProperty("metadataId").GetGuid() == movieId && entry.GetProperty("year").GetInt32() == 1982, "Metadata reference and compatible year exposed");
    Check(entry.GetProperty("posterPath").GetString() == entry.GetProperty("metadata").GetProperty("posterPath").GetString(), "Compatible poster field matches metadata poster");
}
using (var manifest = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Discs/{movie.Id:D}/Manifest")))
    Check(manifest.RootElement.GetProperty("metadata").GetProperty("type").GetString() == "Movie", "Disc manifest includes resolved metadata");
Check(new MetadataStore(new ImportPaths(root, root + "-scratch")).Read(movieId)!.MatchSource == "manual", "Confirmed metadata survives store recreation");
using (var cancellation = new CancellationTokenSource())
{
    cancellation.Cancel();
    try { await service.EnsureAsync(lib, first.Id, cancellation.Token); throw new Exception("Cancellation ignored"); }
    catch (OperationCanceledException) { Check(true, "Cancelled metadata work stops"); }
}
// Simulate an existing identified title from before enrichment support.
var legacy = metadata.Read(a.Id)!;
legacy.DetailsVersion = legacy.ArtworkVersion = legacy.ArtworkDiscoveryVersion = 0;
legacy.Details = null; metadata.Save(legacy);
string stablePoster = metadata.View(a.Id)!.PosterPath!;
lookup.Detail = new TitleDetails { OriginalTitle = "Original name", Tagline = "A tagline", RuntimeSeconds = 3600,
    Genres = ["Science fiction"], Studios = ["Studio"], ProductionCountries = ["US"], CommunityRating = 7.2f,
    People = [new("Actor", "Actor", "Captain", 0, new() { ["Tmdb"] = "person1" })], SeriesStatus = "Ended", AirDays = ["Thursday"] };
lookup.Artwork = [new("Backdrop", "https://images.example/backdrop.jpg", "Provider"), new("Logo", "https://images.example/logo.png", "Provider")];
images.Payloads["/logo.png"] = [137, 80, 78, 71, 13, 10, 26, 10];
processor.Size = new ImageDimensions(1000, 500);
int searchesBefore = lookup.Calls;
await service.EnsureAsync(lib, first.Id, default);
var enriched = metadata.Read(a.Id)!;
Check(lookup.Calls == searchesBefore && enriched.Details!.People.Single().Role == "Captain", "Backfill gets full details without rematching");
Check(enriched.Details!.Genres.Single() == "Science fiction" && enriched.Details.RuntimeSeconds == 3600, "Title fields persist separately from disc timeline");
Check(enriched.DetailsVersion == MetadataService.EnrichmentVersion && enriched.ArtworkVersion == MetadataService.EnrichmentVersion, "Separate stages complete");
Check(metadata.View(a.Id)!.PosterPath == stablePoster, "Enrichment does not change unchanged poster tag");
Check(metadata.View(a.Id)!.Artwork!.Keys.Order().SequenceEqual(new[] { "Backdrop", "Logo", "Poster" }.Order()), "Available artwork only; one per type");
Check(enriched.ArtworkFiles["Logo"].Mime == "image/png", "Transparent logo keeps PNG");
int detailCalls = lookup.DetailsCalls, artworkCalls = lookup.ArtworkCalls, downloads = images.Requests;
await service.EnsureAsync(lib, second.Id, default);
Check(lookup.DetailsCalls == detailCalls && lookup.ArtworkCalls == artworkCalls && images.Requests == downloads, "Grouped completed enrichment reused without downloads");
Check(new MetadataStore(new ImportPaths(root, root + "-scratch")).Read(a.Id)!.Details!.People.Length == 1, "Full metadata survives restart");

// A completed provider result with no artwork does not trigger repeated searches.
Check(metadata.Read(movieId)!.ArtworkDiscoveryVersion == MetadataService.EnrichmentVersion, "Successful empty artwork is complete");
legacy = metadata.Read(a.Id)!; legacy.DetailsVersion = 0; legacy.ArtworkDiscoveryVersion = 0; legacy.ArtworkVersion = 0; metadata.Save(legacy);
lookup.DetailsFail = lookup.ArtworkFail = true;
var attempted = new HashSet<Guid>();
await service.EnsureAsync(lib, first.Id, default, attempted);
detailCalls = lookup.DetailsCalls; artworkCalls = lookup.ArtworkCalls;
await service.EnsureAsync(lib, second.Id, default, attempted);
Check(lookup.DetailsCalls == detailCalls && lookup.ArtworkCalls == artworkCalls, "Failed grouped title tried once per scan");
Check(metadata.Read(a.Id)!.Status == "matched" && metadata.Read(a.Id)!.Details!.Tagline == "A tagline", "Provider failure preserves identification and usable details");
Check(metadata.View(a.Id)!.Artwork!.ContainsKey("Logo") && metadata.Read(a.Id)!.DetailsMessage is not null, "Partial failure preserves artwork and exposes warning");
lookup.DetailsFail = lookup.ArtworkFail = false;
await service.EnsureAsync(lib, first.Id, default, new HashSet<Guid>());
Check(metadata.Read(a.Id)!.DetailsMessage is null && metadata.Read(a.Id)!.ArtworkVersion == MetadataService.EnrichmentVersion, "Next scan retries failed stages");

// Missing files are repaired without repeating successful provider lookups.
File.Delete(metadata.ArtworkFile(metadata.Read(a.Id)!, "Logo")!);
images.FailedPaths.Add("/logo.png");
detailCalls = lookup.DetailsCalls; artworkCalls = lookup.ArtworkCalls;
await service.EnsureAsync(lib, first.Id, default);
Check(metadata.Read(a.Id)!.ArtworkVersion == 0 && metadata.View(a.Id)!.Artwork!.ContainsKey("Backdrop"), "Download failure preserves other artwork");
images.FailedPaths.Clear();
await service.EnsureAsync(lib, first.Id, default);
Check(lookup.DetailsCalls == detailCalls && lookup.ArtworkCalls == artworkCalls && metadata.ArtworkFile(metadata.Read(a.Id)!, "Logo") is not null, "Retry downloads only the missing file");

// Expose artwork on an already-visible title; no DVD scan is needed for HTTP fixtures.
var visible = metadata.Read(movieId)!;
visible.Details = new() { PremiereDate = new DateTime(1982, 6, 25, 0, 0, 0, DateTimeKind.Utc), Tagline = "Full details", People = [new("Actor", "Actor", "Role", 0, [])] };
visible.ArtworkFiles["Logo"] = enriched.ArtworkFiles["Logo"];
File.Copy(metadata.ArtworkFile(metadata.Read(a.Id)!, "Logo")!, Path.Combine(metadata.DirectoryFor(movieId), visible.ArtworkFiles["Logo"].File), true);
metadata.Save(visible);
string logoUrl = "/jellyfin/" + metadata.View(movieId)!.Artwork!["Logo"];
string metadataUrl = $"/jellyfin/Starfin/Dvd/Titles/{movieId:D}/Metadata";
using (var catalog = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Libraries/{lib:D}")))
{
    var entry = catalog.RootElement.GetProperty("titles")[0];
    Check(entry.GetProperty("premiereDate").GetDateTime() == visible.Details.PremiereDate, "Library exposes full release date");
    Check(entry.GetProperty("metadata").GetProperty("premiereDate").GetDateTime() == visible.Details.PremiereDate, "Summary includes release date");
    Check(!entry.GetProperty("metadata").TryGetProperty("details", out _) && !entry.GetProperty("metadata").TryGetProperty("artwork", out _) && !entry.GetProperty("metadata").TryGetProperty("overview", out _), "Browse metadata omits rich payload");
    Check("/jellyfin/" + entry.GetProperty("metadataPath").GetString() == metadataUrl, "Library supplies relative detail endpoint");
}
using (var full = JsonDocument.Parse(await client.GetStringAsync(metadataUrl)))
    Check(full.RootElement.GetProperty("details").GetProperty("people").GetArrayLength() == 1 && full.RootElement.GetProperty("artwork").TryGetProperty("Logo", out _), "Detail endpoint returns credits and artwork");
Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Titles/{Guid.NewGuid():D}/Metadata")).StatusCode == HttpStatusCode.NotFound, "Unknown title metadata hidden");
Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Titles/{a.Id:D}/Metadata")).StatusCode == HttpStatusCode.NotFound, "Metadata without visible disc hidden");
using (var logo = await client.GetAsync(logoUrl))
    Check(logo.IsSuccessStatusCode && logo.Content.Headers.ContentType!.MediaType == "image/png" && logo.Headers.CacheControl!.MaxAge == TimeSpan.FromHours(1), "Authenticated tagged artwork streams bytes with private hourly caching");
await client.GetAsync(logoUrl + "&width=252");
Check(processor.Last!.Width == 252 && processor.Last.Height == 126 && processor.Last.SupportedOutputFormats.Single() == ImageFormat.Png, "Artwork uses aspect-preserving Jellyfin cache and PNG output");
Check((await client.GetAsync(logoUrl + "&width=0")).StatusCode == HttpStatusCode.BadRequest, "Artwork validates width");
Check((await client.GetAsync($"/jellyfin/Starfin/Dvd/Images/Titles/{movieId}/Unknown")).StatusCode == HttpStatusCode.NotFound, "Unknown artwork type rejected");
client.DefaultRequestHeaders.Remove("X-User");
Check((await client.GetAsync(logoUrl)).StatusCode == HttpStatusCode.Unauthorized, "Artwork requires authentication");
Check((await client.GetAsync(metadataUrl)).StatusCode == HttpStatusCode.Unauthorized, "Full metadata requires authentication");
client.DefaultRequestHeaders.Add("X-User", "admin");

// Identification replaces stale fields/images; successful completion with no
// available images must not retain an image belonging to the previous title.
lookup.Detail = new() { Tagline = "Replacement" }; lookup.Artwork = [];
lookup.Result = new([Match("Movie", "Replacement", 1990, "new-identity")], []);
var newSearch = await service.SearchAsync(lib, movie.Id, "Replacement", 1990, default);
await service.ApplyAsync(lib, movie.Id, newSearch.Results.Single().CandidateId, default);
Check(metadata.Read(movieId)!.Details!.Tagline == "Replacement" && metadata.Read(movieId)!.Details!.Genres.Length == 0, "Re-identification resets old details");
Check(metadata.View(movieId)!.Artwork!.Count == 1 && !metadata.View(movieId)!.Artwork!.ContainsKey("Logo"), "Re-identification clears old artwork references");
string oldImage = Path.Combine(metadata.DirectoryFor(movieId), visible.ArtworkFiles["Logo"].File);
File.SetLastWriteTimeUtc(oldImage, DateTime.UtcNow.AddHours(-2)); metadata.PruneArtwork(movieId, DateTimeOffset.UtcNow.AddHours(2));
Check(!File.Exists(oldImage), "Replaced artwork is pruned after grace period");
await ProviderEnrichmentChecks.Run(Check);
await MatchingSelectionChecks.Run(store, metadata, service, lookup, Check);
store.Update(c => c.Libraries[0].Enabled = false);
Check((await client.GetAsync(metadataUrl)).StatusCode == HttpStatusCode.NotFound, "Disabled library metadata hidden");
Check((await client.GetAsync(logoUrl)).StatusCode == HttpStatusCode.NotFound, "Disabled library artwork hidden");
Check((await client.GetAsync("/jellyfin/" + view.PosterPath)).StatusCode == HttpStatusCode.NotFound, "Disabled library poster hidden");
Console.WriteLine($"Passed {count} metadata checks. Isolated data: {root}");

sealed class Lookup : IMetadataLookup
{
    public int Calls;
    public int DetailsCalls, ArtworkCalls;
    public bool DetailsFail, ArtworkFail;
    public TitleDetails Detail = new();
    public MetadataArtworkCandidate[] Artwork = [];
    public MetadataSearch Result = new([], []);
    public Task<MetadataSearch> SearchAsync(string name, int? year, CancellationToken token) { token.ThrowIfCancellationRequested(); Calls++; return Task.FromResult(Result); }
    public Task<MetadataDetailsResult> DetailsAsync(MetadataCandidate identity, CancellationToken token)
    { token.ThrowIfCancellationRequested(); DetailsCalls++; return Task.FromResult(DetailsFail ? new MetadataDetailsResult(null, null, false, "Details failed") : new(identity, JsonSerializer.Deserialize<TitleDetails>(JsonSerializer.Serialize(Detail))!, true, null)); }
    public Task<MetadataArtworkResult> ArtworkAsync(MetadataCandidate identity, CancellationToken token)
    { token.ThrowIfCancellationRequested(); ArtworkCalls++; return Task.FromResult(new MetadataArtworkResult(Artwork, !ArtworkFail, ArtworkFail ? "Artwork failed" : null)); }
}
public class PosterProcessor : DispatchProxy
{
    public int Calls;
    public ImageDimensions Size = new(1000, 1500);
    public ImageProcessingOptions? Last;
    public string OutputPath = "";
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "GetImageDimensions") return Size;
        if (method?.Name == "ProcessImage")
        {
            Calls++; Last = (ImageProcessingOptions)args![0]!;
            return Task.FromResult((OutputPath, (string?)"image/jpeg", DateTime.UtcNow));
        }
        throw new NotSupportedException(method?.Name);
    }
}
sealed class Images : HttpMessageHandler, IHttpClientFactory
{
    public bool Fail;
    public int Requests;
    public Dictionary<string, byte[]> Payloads = [];
    public HashSet<string> FailedPaths = [];
    public HttpClient CreateClient(string name) => new(this, false);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    { Requests++; string path = request.RequestUri!.AbsolutePath; return Task.FromResult(new HttpResponseMessage(Fail || FailedPaths.Contains(path) ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new ByteArrayContent(Payloads.TryGetValue(path, out var bytes) ? bytes : [255, 216, 255, 217]) }); }
}
sealed class Auth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(Request.Headers.TryGetValue("X-User", out var user)
        ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim("admin", user == "admin" ? "true" : "false")], "Test")), "Test"))
        : AuthenticateResult.NoResult());
}

public class ArtworkPaths : DispatchProxy
{
    public string Root = "";
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Root;
}
