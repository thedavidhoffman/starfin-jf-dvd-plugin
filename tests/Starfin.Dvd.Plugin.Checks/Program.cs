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

var builder = WebApplication.CreateBuilder();
string? Option(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
string? isoDirectory = Option("--iso-directory");
string? raidersIso = Option("--raiders-iso");
builder.WebHost.UseTestServer();
builder.Logging.ClearProviders();
new ServiceRegistrator().RegisterServices(builder.Services, null!);
string? catalogData = Option("--catalog-data");
if (catalogData is not null)
    builder.Services.AddSingleton(new Starfin.Dvd.Plugin.Import.ImportPaths(catalogData, Path.GetFullPath("artifacts/client-checks-scratch")));
builder.Services.AddSingleton(PlaybackChecks.CreatePaths());
builder.Services.AddSingleton(MultiDiscChecks.CreateEncoder());
builder.Services.AddSingleton(new DvdPlaybackSettings {
    IsoDirectory = isoDirectory ?? Path.Combine(Path.GetTempPath(), "starfin-no-test-isos"),
    IsoPaths = raidersIso is null ? new Dictionary<string,string>() : new Dictionary<string,string> { ["indiana-jones-raiders-4x3"] = raidersIso }
});
builder.Services.AddControllers().AddApplicationPart(typeof(DemoController).Assembly);
builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", _ => { });
builder.Services.AddAuthorization();
await using var app = builder.Build();
app.UsePathBase("/jellyfin");
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
await app.StartAsync();
using var client = app.GetTestClient();
const string route = "/jellyfin/Starfin/Dvd/Demos";
const string demo = route + "/robots-of-death-special-edition";
int checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    checks++;
}

Check((await client.GetAsync(route)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous catalog must be blocked");
Check((await client.GetAsync(demo + "/Manifest")).StatusCode == HttpStatusCode.Unauthorized, "Anonymous manifest must be blocked");
client.DefaultRequestHeaders.Add("X-Test-User", "fixture-test");
using var catalog = JsonDocument.Parse(await client.GetStringAsync(route));
Check(catalog.RootElement.GetProperty("demos").GetArrayLength() == 2, "Both demos are discoverable");
using var manifest = JsonDocument.Parse(await client.GetStringAsync(demo + "/Manifest"));
var data = manifest.RootElement;
Check(data.GetProperty("playbackAvailable").GetBoolean() == (isoDirectory is not null), "Playback availability reflects source prerequisites");
Check(data.GetProperty("menuMap").GetProperty("screens").EnumerateObject().Count() == 22, "All 22 original screens");
var assets = data.GetProperty("assets").EnumerateArray().ToArray();
Check(assets.Length == 30, "22 images, four originals and four prepared videos");
var paths = assets.Select(a => a.GetProperty("path").GetString()!).ToHashSet();
foreach (var menu in data.GetProperty("disc").GetProperty("menuAssets").EnumerateArray())
{
    Check(paths.Contains(menu.GetProperty("image").GetString()!), "Every screen image resolves");
    var preview = menu.GetProperty("previewVideo");
    Check(preview.ValueKind == JsonValueKind.Null || paths.Contains(preview.GetString()!), "Every video resolves");
}
foreach (var asset in assets)
{
    using var response = await client.GetAsync("/jellyfin/" + asset.GetProperty("path").GetString());
    var bytes = await response.Content.ReadAsByteArrayAsync();
    Check(response.StatusCode == HttpStatusCode.OK, "Asset GET succeeds");
    Check(response.Content.Headers.ContentType!.MediaType == asset.GetProperty("contentType").GetString(), "Correct MIME type");
    Check(Convert.ToHexString(SHA256.HashData(bytes)).Equals(asset.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase), "Asset bytes match source hash");
}
var video = "/jellyfin/" + assets.First(a => a.GetProperty("contentType").GetString() == "video/mp4").GetProperty("path").GetString();
using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, video);
rangeRequest.Headers.Range = new(0, 99);
using var range = await client.SendAsync(rangeRequest);
Check(range.StatusCode == HttpStatusCode.PartialContent && (await range.Content.ReadAsByteArrayAsync()).Length == 100, "Video byte ranges work");
using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, video));
Check(head.IsSuccessStatusCode && head.Content.Headers.ContentLength > 100 && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD exposes size without body");
using var badRangeRequest = new HttpRequestMessage(HttpMethod.Get, video);
badRangeRequest.Headers.Range = new(long.MaxValue - 1, long.MaxValue);
Check((await client.SendAsync(badRangeRequest)).StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable, "Invalid byte range rejected");
Check((await client.GetAsync(route + "/unknown/Manifest")).StatusCode == HttpStatusCode.NotFound, "Unknown disc rejected");
Check((await client.GetAsync(demo + "/Assets/manifest.json")).StatusCode == HttpStatusCode.NotFound, "Non-media resources cannot be fetched as assets");
Check(new DemoProvider().Find("robots-of-death-special-edition")!.OpenAsset("../manifest.json") is null, "Traversal is not an asset name");
client.DefaultRequestHeaders.Remove("X-Test-User");
Check((await client.GetAsync(video)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous media blocked");
Console.WriteLine($"Passed {checks} plugin HTTP/fixture checks. Authentication uses a test handler, not a running Jellyfin server.");
if (isoDirectory is not null) await PlaybackChecks.Run(client, app.Services);
await MultiDiscChecks.Run(client, app.Services, raidersIso is not null, args.Contains("--loops"));
await LibraryChecks.Run(client, app.Services, catalogData is not null, args.Contains("--library-live"));

sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
        Request.Headers.ContainsKey("X-Test-User")
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.Name, "test"), new Claim("Jellyfin-Token", Request.Headers["X-Test-User"].ToString())], "Test")), "Test"))
            : AuthenticateResult.NoResult());
}
