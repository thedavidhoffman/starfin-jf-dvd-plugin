using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Playback;
using Starfin.Dvd.Plugin.Controllers;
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
await new MetadataScenarios(app, client, root, lookup, images, processor).Run();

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
    public Task<MetadataArtworkResult> PostersAsync(MetadataCandidate identity, CancellationToken token) => ArtworkAsync(identity, token);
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
