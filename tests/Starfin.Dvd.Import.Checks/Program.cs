using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Controllers;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Starfin.Dvd.Plugin.Configuration;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

string root = Path.GetFullPath(Path.Combine("artifacts", "import-checks", Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
await ScannerGenerationChecks.Run(Path.Combine(root, "generation-checks"));
Console.WriteLine("Isolated check directory: " + root);
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseTestServer(); builder.Logging.ClearProviders();
builder.Services.AddSingleton(new ImportPaths(Path.Combine(root, "data"), Path.Combine(root, "scratch")));
builder.Services.AddSingleton<LibraryStore>(); builder.Services.AddSingleton<OperationLog>();
builder.Services.AddSingleton<MetadataStore>();
builder.Services.AddSingleton<ArtworkStore>();
builder.Services.AddSingleton<LibraryCleanup>();
var artworkPaths = DispatchProxy.Create<MediaBrowser.Common.Configuration.IApplicationPaths, ImportArtworkPaths>();
((ImportArtworkPaths)(object)artworkPaths).Root = root;
builder.Services.AddSingleton(artworkPaths);
builder.Services.AddHttpClient(); builder.Services.AddSingleton<MetadataService>();
builder.Services.AddSingleton<IMetadataLookup, EmptyMetadataLookup>();
var encoder = DispatchProxy.Create<IMediaEncoder, EncoderProxy>();
((EncoderProxy)(object)encoder).Executable = Path.GetFullPath(OperatingSystem.IsWindows()
    ? "tools/ffmpeg/win-x64/ffmpeg.exe" : "tools/ffmpeg/linux-x64/ffmpeg");
builder.Services.AddSingleton(encoder); builder.Services.AddSingleton<DvdFfmpegDiscovery>();
builder.Services.AddSingleton<LibraryScanner>();
builder.Services.AddHostedService(s => s.GetRequiredService<LibraryScanner>());
builder.Services.AddControllers().AddApplicationPart(typeof(ImportController).Assembly).AddJsonOptions(options =>
{
    // Match the installed Jellyfin server instead of ASP.NET's default web naming policy.
    options.JsonSerializerOptions.PropertyNamingPolicy = null;
    options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});
builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, Auth>("Test", _ => { });
builder.Services.AddAuthorization(o => o.AddPolicy(Policies.RequiresElevation, p => p.RequireClaim("admin", "true")));
await using var app = builder.Build();
app.UsePathBase("/jellyfin"); app.UseRouting(); app.UseAuthentication(); app.UseAuthorization(); app.MapControllers();
await app.StartAsync();
using var client = app.GetTestClient();
await new ImportScenarios(app, client, root, args).Run();
await app.StopAsync();

public class EncoderProxy : DispatchProxy
{
    public string Executable { get; set; } = "";
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "get_EncoderPath" ? Executable : throw new NotSupportedException(method?.Name);
}
public sealed class EmptyMetadataLookup : IMetadataLookup
{
    public Task<MetadataSearch> SearchAsync(string name, int? year, CancellationToken token) => Task.FromResult(new MetadataSearch([], []));
    public Task<MetadataDetailsResult> DetailsAsync(MetadataCandidate identity, CancellationToken token) => Task.FromResult(new MetadataDetailsResult(null, null, false, "Not matched"));
    public Task<MetadataArtworkResult> PostersAsync(MetadataCandidate identity, CancellationToken token) => ArtworkAsync(identity, token);
    public Task<MetadataArtworkResult> ArtworkAsync(MetadataCandidate identity, CancellationToken token) => Task.FromResult(new MetadataArtworkResult([], true, null));
}
public class Auth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string user = Request.Headers["X-User"].ToString();
        if (user.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, user), new Claim("admin", user == "admin" ? "true" : "false") };
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")), "Test")));
    }
}

public class ImportArtworkPaths : DispatchProxy
{
    public string Root = "";
    protected override object? Invoke(MethodInfo? method, object?[]? args)
        => method?.Name == "get_CachePath" ? Path.Combine(Root, "cache") : throw new NotSupportedException(method?.Name);
}
