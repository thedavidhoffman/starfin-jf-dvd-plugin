using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class ArtworkChecks
{
    public static Task Run(HttpClient client, IServiceProvider services) => new Scenarios(client, services).Run();

    // Each phase deliberately continues the same library artwork's upload/replace/reset/removal lifecycle.
    private sealed class Scenarios(HttpClient client, IServiceProvider services)
    {
        private const string prefix = "/jellyfin/Starfin/Dvd/";
        private int count;
        private readonly Guid id = Guid.NewGuid();
        private readonly ArtworkStore artwork = services.GetRequiredService<ArtworkStore>();
        private readonly LibraryStore store = services.GetRequiredService<LibraryStore>();
        private readonly ImportPaths paths = services.GetRequiredService<ImportPaths>();
        private byte[] defaultBytes = [];
        private string fixture = "", defaultUrl = "", customUrl = "", firstFile = "";
        private void Check(bool valid, string message) { if (!valid) throw new Exception(message); count++; }
        private void User(string? value) { client.DefaultRequestHeaders.Remove("X-Test-User"); if (value is not null) client.DefaultRequestHeaders.Add("X-Test-User", value); }
        public async Task Run()
        {
            try
            {
                await DefaultArtworkRequiresAuthenticationAndSurvivesEmptyCatalog();
                await LibraryCatalogPublishesDefaultArtwork();
                await UploadsValidateContentAndIgnoreUntrustedFilenames();
                await ResizingAndStoreReloadPreserveOriginalArtwork();
                await ReplacementAndResetRespectReadGracePeriod();
                await LibraryRemovalCollectsOnlyRetiredArtwork();
            }
            finally
            {
                store.Update(c => c.Libraries.RemoveAll(l => l.Id == id));
                artwork.Replace(null, null);
                artwork.Reconcile();
                User(null);
            }
            Console.WriteLine($"Passed {count} artwork checks.");
        }

        private async Task<HttpResponseMessage> Upload(byte[] bytes)
        {
            using var body = new MultipartFormDataContent(); body.Add(new ByteArrayContent(bytes), "image", "../../untrusted-name.png");
            return await client.PutAsync(prefix + $"Configuration/Artwork/Libraries/{id}", body);
        }

        private async Task DefaultArtworkRequiresAuthenticationAndSurvivesEmptyCatalog()
        {
            User(null);
            Check((await client.GetAsync(prefix + "Images/Home")).StatusCode == HttpStatusCode.Unauthorized, "Artwork requires authentication");
            User("viewer");
            Check((await client.GetAsync(prefix + "Configuration/Artwork")).StatusCode == HttpStatusCode.Forbidden, "Artwork management requires admin");
            using var defaultResponse = await client.GetAsync(prefix + "Images/Home");
            defaultBytes = await defaultResponse.Content.ReadAsByteArrayAsync();
            Check(defaultResponse.StatusCode == HttpStatusCode.OK && defaultResponse.Content.Headers.ContentType?.MediaType == "image/png" && defaultBytes.Length > 1000,
                "Embedded default served without libraries");
            Check(defaultResponse.Headers.CacheControl?.Private == true, "Image cache is private");
            Check((await client.GetAsync(prefix + "Images/Home?width=0")).StatusCode == HttpStatusCode.BadRequest, "Invalid width rejected");

            Check((await client.GetAsync(prefix + $"Images/Libraries/{id}")).StatusCode == HttpStatusCode.NotFound, "Unknown libraries do not expose default");
            store.Update(c => c.Libraries.Add(new() { Id = id, Name = "Artwork library", Path = paths.Root }));
        }

        private async Task LibraryCatalogPublishesDefaultArtwork()
        {
            Check((await client.GetByteArrayAsync(prefix + $"Images/Libraries/{id}")).SequenceEqual(defaultBytes), "Home and library share default");
            using var listing = JsonDocument.Parse(await client.GetStringAsync(prefix + "Libraries"));
            Check(listing.RootElement.GetProperty("artworkPath").GetString()!.StartsWith("Starfin/Dvd/Images/Home?tag="), "Catalog supplies home artwork URL");
            Check(listing.RootElement.GetProperty("libraries").EnumerateArray().Single(l => l.GetProperty("id").GetGuid() == id)
                .GetProperty("artworkPath").GetString()!.Contains(id.ToString()), "Catalog supplies library artwork URL");
            fixture = Path.Combine(paths.Root, "artwork-fixture.png"); File.WriteAllBytes(fixture, defaultBytes);
            defaultUrl = artwork.Get(id).ImagePath;
        }

        private async Task UploadsValidateContentAndIgnoreUntrustedFilenames()
        {
            using (var denied = await Upload(defaultBytes)) Check(denied.StatusCode == HttpStatusCode.Forbidden, "Non-admin cannot upload");
            User("admin");
            using (var invalid = await Upload(new byte[20])) Check(invalid.StatusCode == HttpStatusCode.BadRequest, "Invalid image signature rejected");
            using (var invalid = await Upload(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) Check(invalid.StatusCode == HttpStatusCode.BadRequest, "Truncated PNG rejected by image processing");
            using (var oversized = await Upload(new byte[10 * 1024 * 1024 + 1])) Check(oversized.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge, "Oversized upload rejected");
            using (var uploaded = await Upload(defaultBytes)) Check(uploaded.StatusCode == HttpStatusCode.OK, "Valid multipart image upload saved");
            customUrl = artwork.Get(id).ImagePath;
            firstFile = artwork.Source(id).Path;
            Check(Path.GetFileName(firstFile) != "untrusted-name.png", "Original upload filename is never used for storage");
        }

        private async Task ResizingAndStoreReloadPreserveOriginalArtwork()
        {
            User("viewer");
            using (var resized = await client.GetAsync(prefix + $"Images/Libraries/{id}?width=300"))
                Check(resized.StatusCode == HttpStatusCode.OK, "Artwork resizing uses image processor");
            var processor = (ArtworkProcessor)(object)services.GetRequiredService<MediaBrowser.Controller.Drawing.IImageProcessor>();
            Check(processor.Last?.Width == 300 && processor.Last.Height == 169, "Artwork resize preserves original aspect ratio");
            Check(File.ReadAllBytes(firstFile).SequenceEqual(defaultBytes), "Resizing preserves stored original");
            Check(customUrl != defaultUrl && artwork.Get(id).CanReset, "Upload reference changes URL and reset availability");
            using (var reloaded = new ArtworkStore(paths, store,
                services.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>(), services.GetRequiredService<OperationLog>()))
                Check(reloaded.Get(id).ImagePath == customUrl, "Library artwork tag survives store recreation");
            store.Update(c => c.Libraries.Single(l => l.Id == id).Name = "Renamed library");
            Check(artwork.Get(id).ImagePath == customUrl, "Renaming preserves artwork by stable ID");
        }

        private async Task ReplacementAndResetRespectReadGracePeriod()
        {
            artwork.Reconcile();
            Check(File.Exists(firstFile), "Maintenance preserves referenced custom artwork");
            artwork.Replace(id, fixture, ".png");
            Check(artwork.Get(id).ImagePath != customUrl && File.Exists(firstFile), "Replacement invalidates URL with read grace period");
            User("admin");
            using var management = JsonDocument.Parse(await client.GetStringAsync(prefix + "Configuration/Artwork"));
            Check(management.RootElement.GetProperty("libraries").GetArrayLength() >= 1, "Admin reads artwork management data");
            Check((await client.DeleteAsync(prefix + $"Configuration/Artwork/Libraries/{id}")).StatusCode == HttpStatusCode.OK, "Admin reset works");
            Check(artwork.Get(id).ImagePath == defaultUrl && !artwork.Get(id).CanReset, "Reset returns shared default");
        }

        private async Task LibraryRemovalCollectsOnlyRetiredArtwork()
        {
            artwork.Replace(id, fixture, ".png");
            string removedFile = artwork.Source(id).Path;
            artwork.Replace(null, fixture, ".png"); string homeFile = artwork.Source(null).Path;
            // Saving definitions is the removal boundary; test that actual endpoint.
            Check((await client.PutAsJsonAsync(prefix + "Configuration/Libraries", Array.Empty<LibraryDefinition>())).StatusCode == HttpStatusCode.OK, "Library removal saved");
            Check((await client.GetAsync(prefix + $"Images/Libraries/{id}")).StatusCode == HttpStatusCode.NotFound, "Removed library image withdrawn");
            var cleanupWait = System.Diagnostics.Stopwatch.StartNew();
            while (services.GetRequiredService<LibraryStore>().Read().PendingDeletions.Count != 0 && cleanupWait.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(20);
            Check(!File.Exists(removedFile), "Removed library image is deleted with its library");
            string settingsFile = Path.Combine(paths.Root, "artwork/artwork.json");
            string orphan = Path.Combine(paths.Root, "artwork/home", Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(orphan, defaultBytes); artwork.Reconcile();
            var settings = JsonSerializer.Deserialize<ArtworkSettings>(File.ReadAllText(settingsFile), LibraryStore.Json)!;
            Check(settings.Retired.ContainsKey("home/" + Path.GetFileName(orphan)), "Interrupted unreferenced upload is retired");
            Check(!settings.Libraries.ContainsKey(id), "Removal clears custom reference immediately");
            foreach (var key in settings.Retired.Keys.ToArray()) settings.Retired[key] = DateTimeOffset.UtcNow.AddHours(-2);
            LibraryStore.AtomicJson(settingsFile, settings); artwork.Reconcile();
            Check(!File.Exists(removedFile) && !File.Exists(firstFile), "Retired library files collected after grace period");
            Check(!File.Exists(orphan), "Interrupted upload collected after grace period");
            Check(File.Exists(homeFile), "Library cleanup preserves home artwork");
            User("viewer");
            Check((await client.DeleteAsync(prefix + "Configuration/Artwork/Home")).StatusCode == HttpStatusCode.Forbidden, "Non-admin cannot reset");
            using var head = await client.SendAsync(new(HttpMethod.Head, prefix + "Images/Home"));
            Check(head.StatusCode == HttpStatusCode.OK && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "Artwork HEAD has no body");
        }
    }
}

public class ArtworkProcessor : System.Reflection.DispatchProxy
{
    public MediaBrowser.Controller.Drawing.ImageProcessingOptions? Last;
    public string? OutputPath;
    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "GetImageDimensions")
        {
            byte[] bytes = File.ReadAllBytes((string)args![0]!);
            if (bytes.Length < 24) throw new InvalidDataException("Truncated image");
            return new MediaBrowser.Model.Drawing.ImageDimensions(
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)),
                System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
        }
        if (method?.Name == "ProcessImage")
        {
            Last = (MediaBrowser.Controller.Drawing.ImageProcessingOptions)args![0]!;
            return Task.FromResult((OutputPath ?? Last.Image.Path, (string?)"image/png", DateTime.UtcNow));
        }
        throw new NotSupportedException(method?.Name);
    }
}
