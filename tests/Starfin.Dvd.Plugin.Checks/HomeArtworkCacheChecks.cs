using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using System.Net;
using System.Security.Cryptography;
using MediaBrowser.Controller.Drawing;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class HomeArtworkCacheChecks
{
    public static Task Run(HttpClient client, IServiceProvider services) => new Scenarios(client, services).Run();

    private sealed class Scenarios(HttpClient client, IServiceProvider services)
    {
        private const string url = "/jellyfin/Starfin/Dvd/Images/Home";
        private int count;
        private readonly ArtworkStore artwork = services.GetRequiredService<ArtworkStore>();
        private readonly ArtworkProcessor processor = (ArtworkProcessor)(object)services.GetRequiredService<IImageProcessor>();
        private readonly ImportPaths paths = services.GetRequiredService<ImportPaths>();
        private byte[] bytes = [], resizedBytes = [];
        private string tag = "", defaultTag = "", resized = "";
        private void Check(bool condition, string message) { if (!condition) throw new Exception(message); count++; }
        public async Task Run()
        {
            client.DefaultRequestHeaders.Add("X-Test-User", "viewer");
            try
            {
                await DefaultRepresentationSupportsConditionalRequests();
                await ResizedRepresentationUsesItsOwnContentHash();
                await ReplacementAndResetPublishNewCacheIdentity();
            }
            finally
            {
                processor.OutputPath = null;
                artwork.Replace(null, null);
                client.DefaultRequestHeaders.Remove("X-Test-User");
            }
            Console.WriteLine($"Passed {count} home artwork cache checks.");
        }

        private static string Tag(byte[] bytes) => "\"" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + "\"";
        private async Task<HttpResponseMessage> Request(string path, string? tag = null, bool head = false)
        {
            using var request = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, path);
            if (tag is not null) request.Headers.TryAddWithoutValidation("If-None-Match", tag);
            return await client.SendAsync(request);
        }
        private async Task CheckDiscovery(string expected)
        {
            using var response = await client.GetAsync("/jellyfin/Starfin/Dvd/Info");
            response.EnsureSuccessStatusCode();
            using var info = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check(info.RootElement.GetProperty("homeImageTag").GetString() == expected
                && artwork.Get(null).ImagePath == "Starfin/Dvd/Images/Home?tag=" + expected,
                "Info and Home URL publish the same current tag");
        }

        private async Task DefaultRepresentationSupportsConditionalRequests()
        {
            using var original = await Request(url);
            bytes = await original.Content.ReadAsByteArrayAsync();
            tag = Tag(bytes);
            defaultTag = artwork.HomeImageTag;
            Check(defaultTag == "default-" + tag.Trim('"'), "Default URL tag derives from bundled image content");
            await CheckDiscovery(defaultTag);
            Check(original.StatusCode == HttpStatusCode.OK && original.Headers.ETag?.ToString() == tag, "Home ETag hashes served bytes");
            Check(original.Headers.CacheControl?.Private == true && original.Headers.CacheControl.NoCache && original.Headers.CacheControl.MaxAge is null, "Unversioned home requires private revalidation");
            foreach (string validator in new[] { tag, "W/" + tag, "\"other\", " + tag, "*" })
            {
                using var response = await Request(url, validator);
                Check(response.StatusCode == HttpStatusCode.NotModified && (await response.Content.ReadAsByteArrayAsync()).Length == 0, "Matching validators return empty 304: " + validator);
                Check(response.Headers.ETag?.ToString() == tag && response.Headers.CacheControl?.NoCache == true && response.Headers.CacheControl.Private, "304 preserves validator and cache policy");
            }
            using (var head = await Request(url, tag, head: true))
                Check(head.StatusCode == HttpStatusCode.NotModified && (await head.Content.ReadAsByteArrayAsync()).Length == 0 && head.Headers.ETag?.ToString() == tag, "Conditional HEAD returns empty 304");
            using (var mismatch = await Request(url, "\"stale\""))
                Check(mismatch.StatusCode == HttpStatusCode.OK && (await mismatch.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes), "Stale validator gets complete current image");
            foreach (string query in new[] { "?v=", "?v=legacy", "?tag=", "?tag=&v=legacy", "?session=123", "?width=300" })
            {
                using var response = await Request(url + query);
                Check(response.Headers.CacheControl?.NoCache == true, "Unversioned variant revalidates: " + query);
            }
            using (var versioned = await Request(url + "?tag=" + artwork.HomeImageTag, tag))
                Check(versioned.StatusCode == HttpStatusCode.NotModified && versioned.Headers.CacheControl?.MaxAge == TimeSpan.FromHours(1) && versioned.Headers.CacheControl.Private && !versioned.Headers.CacheControl.NoCache, "Versioned URL keeps private one-hour cache on 304");
        }

        private async Task ResizedRepresentationUsesItsOwnContentHash()
        {
            // Distinct processor output tests the controller's representation selection;
            // this test double does not exercise Jellyfin's actual image encoder.
            resized = Path.Combine(paths.Root, "etag-resized.png");
            resizedBytes = [.. bytes, 1];
            File.WriteAllBytes(resized, resizedBytes);
            processor.OutputPath = resized;
            using (var response = await Request(url + "?width=300", tag))
                Check(response.StatusCode == HttpStatusCode.OK && response.Headers.ETag?.ToString() == Tag(resizedBytes) && (await response.Content.ReadAsByteArrayAsync()).SequenceEqual(resizedBytes), "Resized ETag describes processor output, not original");
            using (var response = await Request(url + "?width=300", Tag(resizedBytes)))
                Check(response.StatusCode == HttpStatusCode.NotModified, "Resized representation revalidates");
            processor.OutputPath = null;
            Check(File.ReadAllBytes(artwork.Source(null).Path).SequenceEqual(bytes), "Resizing leaves original untouched");
        }

        private async Task ReplacementAndResetPublishNewCacheIdentity()
        {
            artwork.Replace(null, resized, ".png");
            string customTag = artwork.HomeImageTag;
            Check(customTag != defaultTag, "Custom artwork gets a new source tag");
            await CheckDiscovery(customTag);
            using (var reloaded = new ArtworkStore(paths, services.GetRequiredService<LibraryStore>(),
                services.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>(), services.GetRequiredService<OperationLog>()))
                Check(reloaded.HomeImageTag == customTag, "Custom tag survives store recreation");
            client.DefaultRequestHeaders.Remove("X-Test-User"); client.DefaultRequestHeaders.Add("X-Test-User", "admin");
            using (var invalid = new MultipartFormDataContent())
            {
                invalid.Add(new ByteArrayContent(new byte[20]), "image", "bad.png");
                using var rejected = await client.PutAsync("/jellyfin/Starfin/Dvd/Configuration/Artwork/Home", invalid);
                Check(rejected.StatusCode == HttpStatusCode.BadRequest && artwork.HomeImageTag == customTag,
                    "Failed Home upload preserves published tag");
            }
            using (var valid = new MultipartFormDataContent())
            {
                valid.Add(new ByteArrayContent(resizedBytes), "image", "valid.png");
                using var accepted = await client.PutAsync("/jellyfin/Starfin/Dvd/Configuration/Artwork/Home", valid);
                Check(accepted.StatusCode == HttpStatusCode.OK && artwork.HomeImageTag != customTag,
                    "Successful Home upload updates source tag even for identical bytes");
            }
            await CheckDiscovery(artwork.HomeImageTag);
            using (var changed = await Request(url, tag))
                Check(changed.StatusCode == HttpStatusCode.OK && changed.Headers.ETag?.ToString() == Tag(resizedBytes), "Replacing artwork invalidates prior ETag");
            artwork.Replace(null, null);
            Check(artwork.HomeImageTag == defaultTag, "Reset restores default source tag");
            await CheckDiscovery(defaultTag);
            using (var reset = await Request(url, Tag(resizedBytes)))
                Check(reset.StatusCode == HttpStatusCode.OK && reset.Headers.ETag?.ToString() == tag, "Reset restores default representation ETag");
            client.DefaultRequestHeaders.Remove("X-Test-User");
            using (var denied = await Request(url, tag))
                Check(denied.StatusCode == HttpStatusCode.Unauthorized && denied.Headers.ETag is null, "Conditional requests still require authentication");
        }
    }
}
