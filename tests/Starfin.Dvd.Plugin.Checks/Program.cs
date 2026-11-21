using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Starfin.Dvd.Plugin;

// Isolated pipe peer for resume transaction checks; never opens a DVD or encoder.
if (args.Contains("--resume-command-sink"))
{
    while (Console.ReadLine() is string line) Console.WriteLine(line);
    return;
}

var builder = WebApplication.CreateBuilder();
string? Option(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
builder.WebHost.UseTestServer();
builder.Logging.ClearProviders();
new ServiceRegistrator().RegisterServices(builder.Services, null!);
var encodingConfig = System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Configuration.IServerConfigurationManager, TestEncodingConfiguration>();
builder.Services.AddSingleton(encodingConfig);
var encodingSettings = new DvdEncodingSettings(encodingConfig);
var mutableEncoding = ((TestEncodingConfiguration)(object)encodingConfig).Options;
mutableEncoding.HardwareAccelerationType = MediaBrowser.Model.Entities.HardwareAccelerationType.qsv;
mutableEncoding.EnableHardwareEncoding = true; mutableEncoding.QsvDevice = "2";
if (encodingSettings.Snapshot() is not { Backend: "qsv", Enabled: true, QsvDevice: "2" }) throw new Exception("Jellyfin encoding settings not followed");
mutableEncoding.EnableHardwareEncoding = false;
if (encodingSettings.Snapshot().Enabled) throw new Exception("Updated Jellyfin settings not observed");
Console.WriteLine("PASS Jellyfin encoding preferences and settings refresh");
string? catalogData = Option("--catalog-data");
if (catalogData is not null)
    builder.Services.AddSingleton(new Starfin.Dvd.Plugin.Import.ImportPaths(catalogData, Path.GetFullPath("artifacts/client-checks-scratch")));
var paths = System.Reflection.DispatchProxy.Create<MediaBrowser.Common.Configuration.IApplicationPaths, TestPaths>();
((TestPaths)(object)paths).Root = Path.GetFullPath("artifacts/client-checks-" + Guid.NewGuid().ToString("N"));
builder.Services.AddSingleton(paths);
PlaybackDiagnosticsSettingsChecks.Run(paths);
builder.Services.AddSingleton(System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.MediaEncoding.IMediaEncoder, TestEncoder>());
builder.Services.AddSingleton(System.Reflection.DispatchProxy.Create<MediaBrowser.Controller.Drawing.IImageProcessor, ArtworkProcessor>());
builder.Services.AddSingleton(new DvdPlaybackSettings { FfmpegPath = Path.GetFullPath("tools/ffmpeg/win-x64/ffmpeg.exe") });
builder.Services.AddControllers().AddApplicationPart(typeof(Starfin.Dvd.Plugin.Import.LibraryController).Assembly)
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.PropertyNamingPolicy = null;
        o.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });
builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", _ => { });
builder.Services.AddAuthorization(o => o.AddPolicy(MediaBrowser.Common.Api.Policies.RequiresElevation, p => p.RequireClaim("admin", "true")));
await using var app = builder.Build();
app.UsePathBase("/jellyfin");
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
await app.StartAsync();
using var client = app.GetTestClient();
try
{
    if (args.Contains("--highlight-only"))
    {
        await HighlightChecks.Run(client, app.Services, Option("--highlight-disc"), Option("--highlight-menu"));
        return;
    }
    if (catalogData is null)
    {
        await HighlightChecks.Run(client, app.Services);
        await ArtworkChecks.Run(client, app.Services);
        await HomeArtworkCacheChecks.Run(client, app.Services);
        await DurationChecks.Run(client, app.Services);
        await ResumeChecks.Run(client, app.Services);
        if (Option("--resume-iso") is string resumeIso && Option("--resume-manifest") is string resumeManifest)
            await ResumeSessionChecks.Run(client, app.Services, resumeIso, resumeManifest);
    }
    await HardeningChecks.Run(app.Services);
    LibraryDeletionChecks.Run(app.Services);
    await MigrationChecks.Run(client, app.Services);
    await LibraryChecks.Run(client, app.Services, catalogData is not null, args.Contains("--library-live"), args.Contains("--startup-only"));
}
finally
{
    using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await app.StopAsync(shutdown.Token);
}

sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
        Request.Headers.ContainsKey("X-Test-User")
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.Name, "test"), new Claim("Jellyfin-UserId", Guid.TryParse(Request.Headers["X-Test-User"], out var userId) ? userId.ToString("D") : ""), new Claim("admin", Request.Headers["X-Test-User"] == "admin" ? "true" : "false"), new Claim("Jellyfin-Token", Request.Headers.ContainsKey("X-Test-Token") ? Request.Headers["X-Test-Token"].ToString() : Request.Headers["X-Test-User"].ToString())], "Test")), "Test"))
            : AuthenticateResult.NoResult());
}
