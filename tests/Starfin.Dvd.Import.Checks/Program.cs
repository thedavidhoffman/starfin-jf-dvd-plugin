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
((EncoderProxy)(object)encoder).Executable = Path.GetFullPath("tools/ffmpeg/win-x64/ffmpeg.exe");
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
const string route = "/jellyfin/Starfin/Dvd/Configuration/";
int checks = 0;
void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
var store = app.Services.GetRequiredService<LibraryStore>();
var scanner = app.Services.GetRequiredService<LibraryScanner>();
var log = app.Services.GetRequiredService<OperationLog>();
Check((await client.GetAsync(route + "Libraries")).StatusCode == HttpStatusCode.Unauthorized, "Anonymous libraries rejected");
client.DefaultRequestHeaders.Add("X-User", "user");
foreach (var endpoint in new[] { "Libraries", "Log", "Scan" })
    Check((await client.GetAsync(route + endpoint)).StatusCode == HttpStatusCode.Forbidden, "Non-admin rejected: " + endpoint);
Check((await client.DeleteAsync(route + "Log")).StatusCode == HttpStatusCode.Forbidden, "Non-admin clear rejected");
client.DefaultRequestHeaders.Remove("X-User"); client.DefaultRequestHeaders.Add("X-User", "admin");
using (var response = JsonDocument.Parse(await client.GetStringAsync(route + "Libraries")))
{
    Check(response.RootElement.GetProperty("catalog").GetProperty("libraries").GetArrayLength() == 0, "Initial libraries use client-expected casing under Jellyfin defaults");
    Check(!response.RootElement.GetProperty("scan").GetProperty("running").GetBoolean(), "Nested status uses client-expected casing");
}
using (var response = JsonDocument.Parse(await client.GetStringAsync(route + "Scan")))
    Check(response.RootElement.GetProperty("state").GetString() == "idle", "Standalone scan status casing");
using (var response = JsonDocument.Parse(await client.GetStringAsync(route + "Log")))
    Check(response.RootElement.GetProperty("lines").GetArrayLength() == 0 && response.RootElement.GetProperty("before").ValueKind == JsonValueKind.Null, "Log casing and null cursor stable under Jellyfin defaults");
string folder = Path.Combine(root, "input"); Directory.CreateDirectory(Path.Combine(folder, "nested"));
Check((await client.PutAsJsonAsync(route + "Libraries", new[] { new LibraryDefinition(Guid.Empty, "relative") })).StatusCode == HttpStatusCode.BadRequest, "Relative root rejected");
var save = await client.PutAsJsonAsync(route + "Libraries", new[] { new LibraryDefinition(Guid.Empty, folder) });
Check(save.IsSuccessStatusCode, "Save library");
var definitions = (await save.Content.ReadFromJsonAsync<LibraryDefinition[]>())!;
using (var response = JsonDocument.Parse(await save.Content.ReadAsStringAsync()))
    Check(response.RootElement[0].TryGetProperty("id", out _), "Save response casing");
Guid libraryId = definitions.Single().Id;
Check(libraryId != Guid.Empty && definitions[0].Name == "input", "Stable identity and folder label");
Check((await client.PutAsJsonAsync(route + "Libraries", new[] { definitions[0], new LibraryDefinition(Guid.Empty, Path.Combine(folder, "nested")) })).StatusCode == HttpStatusCode.BadRequest, "Overlapping roots rejected");
Check((await client.GetAsync(route + "Folders")).StatusCode == HttpStatusCode.NotFound, "Custom folder browser removed");
await File.WriteAllTextAsync(Path.Combine(folder, "nested", "broken.ISO"), "not a DVD");
var start = await client.PostAsync(route + "Libraries/" + libraryId + "/Scan", null);
Check(start.StatusCode == HttpStatusCode.Accepted, "Scan starts asynchronously");
using (var response = JsonDocument.Parse(await start.Content.ReadAsStringAsync()))
    Check(response.RootElement.TryGetProperty("jobId", out _) && response.RootElement.TryGetProperty("running", out _), "Accepted scan response casing");
Check((await client.PostAsync(route + "Libraries/" + libraryId + "/Scan", null)).StatusCode == HttpStatusCode.Conflict, "Concurrent scan rejected");
await Wait();
var broken = store.Read().Libraries.Single().Discs.Single();
Check(broken.State == "failed" && broken.RelativePath.Contains("nested"), "Recursive ISO discovery and per-disc failure");
Check(scanner.Status.State == "completed-with-errors", "Failed ISO does not abort library job");
Check(log.Read(null).Lines.Any(x => x.Contains("Scanning disc")), "Disc events logged");
var reloaded = new LibraryStore(app.Services.GetRequiredService<ImportPaths>());
Check(reloaded.Read().Libraries.Single().Id == libraryId, "Catalog survives store restart");
File.Delete(Path.Combine(folder, "nested", "broken.ISO"));
scanner.Start(libraryId); await Wait();
Check(store.Read().Libraries.Single().Discs.Single().State == "missing", "Absent source marked missing");

// Removal deletes records; re-adding the source creates a fresh library identity.
store.SaveDefinitions([]);
Check(store.Read().Libraries.Count == 0 && store.Read().PendingDeletions.Count == 1, "Remove queues generated-data cleanup and removes catalog entry");
app.Services.GetRequiredService<LibraryCleanup>().Reconcile();
Guid removedLibraryId = libraryId;
libraryId = store.SaveDefinitions([new(Guid.Empty, folder)]).Single().Id;
Check(libraryId != removedLibraryId && store.Read().PendingDeletions.Count == 0, "Re-add root creates fresh identity after cleanup");
store.Update(c => c.Libraries.Single().Discs.Add(broken)); // Existing generation-recovery fixture below.
string unavailable = Path.Combine(root, "offline");
var offline = store.SaveDefinitions([new(libraryId, folder), new(Guid.Empty, unavailable)]).Last();
scanner.Start(offline.Id); await Wait();
Check(scanner.Status.State == "failed", "Unavailable root is a failed scan, not an empty library");

// Simulate shutdown between generation creation and catalog publication.
var paths = app.Services.GetRequiredService<ImportPaths>();
string old = Path.Combine(paths.Root, "discs", broken.Id.ToString("N"), "retained");
string abandoned = Path.Combine(paths.Root, "discs", broken.Id.ToString("N"), "abandoned");
Directory.CreateDirectory(old); Directory.CreateDirectory(abandoned);
File.WriteAllText(Path.Combine(old, "manifest.json"), "{}");
Directory.CreateDirectory(Path.Combine(paths.Root, "staging", "interrupted"));
Directory.CreateDirectory(Path.Combine(paths.Scratch, "interrupted"));
store.Update(c => { var d = c.Libraries.Single(x => x.Id == libraryId).Discs.Single(); d.State = "scanning"; d.ManifestPath = Path.GetRelativePath(paths.Root, Path.Combine(old, "manifest.json")); });
await scanner.StartAsync(CancellationToken.None);
Check(store.Read().Libraries.Single(x => x.Id == libraryId).Discs.Single().State == "interrupted", "Interrupted state recovered");
Check(Directory.Exists(old) && !Directory.Exists(abandoned) && !Directory.Exists(Path.Combine(paths.Root, "staging")), "Recovery retains committed generation and removes abandoned work");

// Force a genuine rotation, then exercise the combined cursor view and clear endpoint.
for (int i = 0; i < 1400; i++) log.Write("INFO", "rotation-" + i + new string('x', 4000));
Check(File.Exists(Path.Combine(paths.Root, "logs", "log.1.txt")), "5 MB rotation occurred");
Check(new FileInfo(Path.Combine(paths.Root, "logs", "log.txt")).Length <= 5 * 1024 * 1024, "Current log bounded");
var first = log.Read(null, 30); var older = log.Read(first.Before, 30);
Check(first.HasOlder && older.Lines.Length == 30 && !first.Lines.Intersect(older.Lines).Any(), "Older log pagination has no duplicates");
var retained = new List<string>();
string? cursor = null;
do { var page = log.Read(cursor, 500); retained.InsertRange(0, page.Lines); cursor = page.HasOlder ? page.Before : null; } while (cursor is not null);
Check(retained.Any(x => x.Contains("rotation-0x")) && retained.Any(x => x.Contains("rotation-1399x")), "Viewer crosses rotation boundary");
Check((await client.GetAsync(route + "Log?before=bad")).StatusCode == HttpStatusCode.BadRequest, "Bad log cursor rejected");
Check((await client.DeleteAsync(route + "Log")).StatusCode == HttpStatusCode.NoContent, "Clear log endpoint");
Check(log.Read(null).Lines.Length == 0 && !File.Exists(Path.Combine(paths.Root, "logs", "log.1.txt")), "Both logs cleared");
await Task.WhenAll(Task.Run(() => { for (int i = 0; i < 50; i++) log.Write("INFO", "concurrent " + i); }), Task.Run(log.Clear));
log.Write("INFO", "after-clear");
Check(log.Read(null).Lines.Last().Contains("after-clear"), "Logging continues safely after concurrent clear");

if (args.Length == 2 && args[0] == "--native-extraction")
    await NativeExtractionChecks.Run(Path.GetFullPath(args[1]), Path.Combine(root, "native-extraction"), Check);
else if (args.Length == 2 && args[0] == "--single-iso")
{
    // Exercise the production per-disc scan/publication path without scanning
    // unrelated ISOs or copying a multi-gigabyte source into the test workspace.
    string iso = Path.GetFullPath(args[1]);
    var definition = store.SaveDefinitions([new(Guid.Empty, Path.GetDirectoryName(iso)!)]).Single();
    var library = store.Read().Libraries.Single(l => l.Id == definition.Id);
    var processDisc = typeof(LibraryScanner).GetMethod("ProcessDiscAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    async Task Process() => await (Task)processDisc.Invoke(scanner, [library, iso, Path.GetFullPath("tools/ffmpeg/win-x64/ffmpeg.exe"), CancellationToken.None])!;
    await Process();
    var disc = store.Read().Libraries.Single(l => l.Id == library.Id).Discs.Single();
    Check(disc.State == "ready", "Single ISO published: " + disc.Error);
    using var manifest = JsonDocument.Parse(File.ReadAllText(store.ResolveDataFile(disc.ManifestPath!)));
    Check(manifest.RootElement.GetProperty("disc").GetProperty("menuAssets").EnumerateArray().Any(a => a.GetProperty("highlightSheets").GetArrayLength() > 0), "Production scanner publishes highlight descriptors");
    var pngs = manifest.RootElement.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("path").GetString()!.EndsWith(".png")).ToArray();
    Check(pngs.Length > 0, "Production scanner registers PNG assets");
    string generationRoot = Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath!))!;
    Check(pngs.All(a => File.Exists(Path.Combine(generationRoot, a.GetProperty("path").GetString()!))), "All published PNG files exist");
    Check(!Directory.EnumerateFiles(generationRoot, "*.vob", SearchOption.AllDirectories).Any(), "No raw VOBs published");
    await Process();
    Check(scanner.Status.Skipped == 1, "Highlight profile skips unchanged disc on subsequent scan");
    Console.WriteLine("Published isolated manifest: " + store.ResolveDataFile(disc.ManifestPath!));
}
else if (args.Length > 1 && args[0] is "--upgrade-data" or "--metadata-data")
{
    // Copy only into this test's freshly created workspace. Never modify installed data.
    string originalRoot = Path.GetFullPath(args[1]);
    var originalCatalog = JsonSerializer.Deserialize<LibraryCatalog>(File.ReadAllText(Path.Combine(originalRoot, "libraries.json")), LibraryStore.Json)!;
    var library = originalCatalog.Libraries.Single(l => l.Enabled);
    if (args[0] == "--metadata-data")
    {
        // Normalize only the isolated fixture if the real source files were reorganized
        // since its catalog was scanned. This is not production move detection.
        var sources = Directory.EnumerateFiles(library.Path, "*.iso", SearchOption.AllDirectories).Select(p => new FileInfo(p)).ToArray();
        foreach (var disc in library.Discs.Where(d => !File.Exists(Path.Combine(library.Path, d.RelativePath))))
        {
            var matches = sources.Where(f => f.Length == disc.SourceBytes && f.LastWriteTimeUtc == disc.SourceModifiedUtc).ToArray();
            if (matches.Length != 1) throw new Exception("Cannot locate unchanged source for metadata fixture: " + disc.Name);
            disc.RelativePath = Path.GetRelativePath(library.Path, matches[0].FullName);
        }
    }
    foreach (var disc in library.Discs)
    {
        string oldManifest = Path.Combine(originalRoot, disc.ManifestPath!);
        string oldDirectory = Path.GetDirectoryName(oldManifest)!;
        string newDirectory = Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath!))!;
        foreach (string file in Directory.EnumerateFiles(oldDirectory, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(newDirectory, Path.GetRelativePath(oldDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }
    store.Update(c => { foreach (var l in c.Libraries) l.Enabled = false; c.Libraries.Add(library); });
    scanner.Start(library.Id); await Wait();
    var upgraded = store.Read().Libraries.Single(l => l.Id == library.Id);
    Check(upgraded.Discs.All(d => d.State == "ready" && d.NavigationProfile == Starfin.Dvd.NativeNavigationProfile.Profile), "Old import upgrades navigation profile");
    if (args[0] == "--upgrade-data") Check(log.Read(null, 500).Lines.Any(l => l.Contains("reusing unchanged images")), "Upgrade reuses extracted media");
    else Check(scanner.Status.Skipped == library.Discs.Count && scanner.Status.Imported == 0, "Metadata-only scan skips all media/navigation processing");
    Check(upgraded.Discs.All(d => d.MetadataId is not null && app.Services.GetRequiredService<MetadataStore>().Read(d.MetadataId) is not null), "Scans create metadata for every ready disc");
    foreach (var disc in upgraded.Discs)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(store.ResolveDataFile(disc.ManifestPath!)));
        Check(manifest.RootElement.GetProperty("navigationStatus").GetString() != "reviewed", "Upgrade uses only generic navigation");
        Console.WriteLine($"{disc.Name}: {disc.NavigationStatus}");
        var previous = library.Discs.Single(d => d.Id == disc.Id);
        if (args[0] == "--metadata-data") Check(previous.ManifestPath == disc.ManifestPath, "Metadata does not replace published asset generation");
        using var before = JsonDocument.Parse(File.ReadAllText(Path.Combine(originalRoot, previous.ManifestPath!)));
        Check(before.RootElement.GetProperty("assets").GetRawText() == manifest.RootElement.GetProperty("assets").GetRawText(), "Asset hashes/paths/sizes unchanged during navigation-only upgrade");
    }
    scanner.Start(library.Id); await Wait();
    Check(scanner.Status.Skipped == upgraded.Discs.Count, "Upgraded discs skip on next scan");
}
else if (args.Length > 0)
{
    string isoFolder = Path.GetFullPath(args[0]);
    var real = store.SaveDefinitions([new(Guid.Empty, isoFolder)]).Single();
    scanner.Start(real.Id); await Wait();
    var discs = store.Read().Libraries.Single(x => x.Id == real.Id).Discs;
    foreach (var disc in discs) Console.WriteLine($"{disc.Name}: {disc.State} {disc.Error}");
    Check(discs.Count > 0 && discs.All(d => d.State == "ready"), "Test ISOs imported successfully");
    await NativeExtractionChecks.Run(Path.Combine(isoFolder, discs[0].RelativePath), Path.Combine(root, "native-extraction"), Check);
    foreach (var disc in discs)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(store.ResolveDataFile(disc.ManifestPath!)));
        Check(manifest.RootElement.GetProperty("navigationStatus").GetString() != "reviewed", "Scan does not use prepared overrides");
        Check(manifest.RootElement.GetProperty("assets").GetArrayLength() > 0, "Imported assets recorded");
        Check(!Directory.EnumerateFiles(Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath!))!, "*.vob", SearchOption.AllDirectories).Any(), "VOB intermediates not persisted");
    }
    var identities = discs.Select(d => d.Id).ToArray();
    scanner.Start(real.Id); await Wait();
    Check(scanner.Status.Skipped == discs.Count && scanner.Status.Imported == 0, "Unchanged discs skipped on second scan");
    Check(store.Read().Libraries.Single(x => x.Id == real.Id).Discs.Select(d => d.Id).SequenceEqual(identities), "Disc IDs stable");
    var previousManifest = discs[0].ManifestPath;
    store.Update(c => c.Libraries.Single(x => x.Id == real.Id).Discs[0].NavigationProfile = null);
    scanner.Start(real.Id); await Wait();
    Check(scanner.Status.Imported == 1 && scanner.Status.Skipped == discs.Count - 1, "Navigation-profile upgrade refreshes one manifest");
    discs = store.Read().Libraries.Single(x => x.Id == real.Id).Discs;
    Check(discs[0].ManifestPath != previousManifest && log.Read(null, 500).Lines.Any(x => x.Contains("reusing unchanged images")), "Navigation upgrade reuses media and publishes atomically");
    // Force regeneration without touching the ISO, then cancel and retain the previous manifest.
    var original = discs[0];
    store.Update(c => c.Libraries.Single(x => x.Id == real.Id).Discs[0].ProcessingProfile = "force-check");
    scanner.Start(real.Id);
    for (int i = 0; i < 500 && !scanner.Status.Stage.StartsWith("Encoding full", StringComparison.Ordinal); i++) await Task.Delay(100);
    var job = scanner.Status;
    Check(job.Running, "Regeneration active before cancel");
    Check((await client.PutAsJsonAsync(route + "Libraries", new[] { real })).StatusCode == HttpStatusCode.Conflict, "Library edits rejected during scan");
    scanner.Cancel(job.JobId!.Value); await Wait();
    var cancelled = store.Read().Libraries.Single(x => x.Id == real.Id).Discs.Single(d => d.Id == original.Id);
    Check(scanner.Status.State == "cancelled" && cancelled.ManifestPath == original.ManifestPath && File.Exists(store.ResolveDataFile(cancelled.ManifestPath!)), "Cancel preserves old generation");
    Check(!Directory.EnumerateDirectories(paths.Scratch).Any(), "Scratch cleaned after cancel");
}
Console.WriteLine($"Passed {checks} import checks; no installed server changes.");
await app.StopAsync();

async Task Wait()
{
    string? previous = null;
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
    while (scanner.Status.Running)
    {
        string stage = scanner.Status.Stage;
        if (stage != previous) { Console.WriteLine(stage); previous = stage; }
        await Task.Delay(200, timeout.Token);
    }
    // Status switches immediately before worker releases the scan reservation.
    await Task.Delay(100);
}

public class EncoderProxy : DispatchProxy
{
    public string Executable { get; set; } = "";
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "get_EncoderPath" ? Executable : throw new NotSupportedException(method?.Name);
}
public sealed class EmptyMetadataLookup : IMetadataLookup
{
    public Task<MetadataSearch> SearchAsync(string name, int? year, CancellationToken token) => Task.FromResult(new MetadataSearch([], []));
    public Task<MetadataDetailsResult> DetailsAsync(MetadataCandidate identity, CancellationToken token) => Task.FromResult(new MetadataDetailsResult(null, null, false, "Not matched"));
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
