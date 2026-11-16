using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;

static class LibraryChecks
{
    public static async Task Run(HttpClient client, IServiceProvider services, bool populated, bool live)
    {
        int count = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); count++; }
        const string prefix = "/jellyfin/Starfin/Dvd/";
        client.DefaultRequestHeaders.Remove("X-Test-User");
        Check((await client.GetAsync(prefix + "Libraries")).StatusCode == HttpStatusCode.Unauthorized, "Catalog requires authentication");
        client.DefaultRequestHeaders.Add("X-Test-User", "library-check");
        using var catalog = JsonDocument.Parse(await client.GetStringAsync(prefix + "Libraries"));
        var libraries = catalog.RootElement.GetProperty("libraries");
        if (populated) Check(libraries.GetArrayLength() == 1, "Disabled libraries excluded");
        else Check(libraries.GetArrayLength() == 0, "Empty catalog does not inject demos");
        foreach (var library in libraries.EnumerateArray())
        {
            string text = await client.GetStringAsync("/jellyfin/" + library.GetProperty("libraryPath").GetString());
            Check(!text.Contains("relativePath") && !text.Contains("C:\\") && !text.Contains("robots-of-death-special-edition"), "Catalog hides local paths and fixture IDs");
            using var listing = JsonDocument.Parse(text);
            var titles = listing.RootElement.GetProperty("titles");
            if (populated) Check(titles.GetArrayLength() > 0, "Published scanned ISOs listed");
            foreach (var title in titles.EnumerateArray())
            {
                string id = title.GetProperty("id").GetString()!;
                Check(Guid.TryParse(id, out _), "Scanned identity is stable UUID");
                string manifestUrl = "/jellyfin/" + title.GetProperty("manifestPath").GetString();
                string json = await client.GetStringAsync(manifestUrl);
                Check(!json.Contains("C:\\") && !json.Contains("Demos/"), "Manifest contains no server paths or demo URLs");
                using var manifest = JsonDocument.Parse(json);
                var data = manifest.RootElement;
                bool hasHome = data.GetProperty("initialScreen").ValueKind == JsonValueKind.String;
                Check(data.GetProperty("navigationStatus").GetString() != "reviewed", "No prepared navigation served");
                Console.WriteLine($"{title.GetProperty("name")}: navigation={data.GetProperty("navigationStatus")}, initialScreen={hasHome}");
                Check(data.GetProperty("playback").GetProperty("startPath").GetString() == $"Starfin/Dvd/Discs/{id}/Playback", "Playback uses scanned route");
                var source = services.GetRequiredService<DvdPlaybackSource>();
                Check(source.Route(id) == $"Starfin/Dvd/Discs/{id}", "Session URLs use scanned route");
                var selection = data.GetProperty("defaultSelection");
                if (selection.ValueKind != JsonValueKind.Null)
                    source.Resolve(id, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = selection.GetProperty("titleNumber").GetInt32(), AudioTrackNumber = selection.GetProperty("audioTrackNumber").ValueKind == JsonValueKind.Null ? null : selection.GetProperty("audioTrackNumber").GetInt32() });
                foreach (var asset in data.GetProperty("assets").EnumerateArray())
                {
                    string url = "/jellyfin/" + asset.GetProperty("path").GetString();
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new(0, 99);
                    using var response = await client.SendAsync(request);
                    Check(response.StatusCode == HttpStatusCode.PartialContent && (await response.Content.ReadAsByteArrayAsync()).Length == 100, "Scanned asset range works");
                    using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
                    Check(head.IsSuccessStatusCode && head.Content.Headers.ContentLength == asset.GetProperty("bytes").GetInt64(), "Scanned asset HEAD reports inventory size");
                }
                foreach (var asset in data.GetProperty("disc").GetProperty("menuAssets").EnumerateArray())
                    if (asset.TryGetProperty("previewLoop", out var loop))
                        Check(services.GetRequiredService<MenuLoopManager>().Contains(id + "/" + loop.GetString()!.Split('/')[^2]), "Imported optimized preview resolves for HLS");
                string baseAsset = prefix + $"Discs/{id}/Assets/{data.GetProperty("generation").GetString()}/";
                if (live && hasHome && selection.ValueKind != JsonValueKind.Null)
                {
                    async Task Media(string url)
                    {
                        string playlist = await client.GetStringAsync(url);
                        string segment = playlist.Split('\n').First(line => line.Trim().Length > 0 && !line.StartsWith('#')).Trim();
                        string segmentUrl = url[..(url.LastIndexOf('/') + 1)] + segment;
                        using var response = await client.GetAsync(segmentUrl);
                        Check(response.IsSuccessStatusCode && (await response.Content.ReadAsByteArrayAsync()).Length > 188, "Authenticated HLS segment succeeds");
                        client.DefaultRequestHeaders.Remove("X-Test-User");
                        Check((await client.GetAsync(segmentUrl)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous segment blocked");
                        client.DefaultRequestHeaders.Add("X-Test-User", "library-check");
                    }
                    var menu = data.GetProperty("disc").GetProperty("menuAssets").EnumerateArray().First(a => a.TryGetProperty("previewLoop", out _));
                    await Media("/jellyfin/" + menu.GetProperty("previewLoop").GetString());
                    string startUrl = "/jellyfin/" + data.GetProperty("playback").GetProperty("startPath").GetString();
                    var request = new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = selection.GetProperty("titleNumber").GetInt32(), AudioTrackNumber = selection.GetProperty("audioTrackNumber").GetInt32() };
                    using var invalid = await client.PostAsJsonAsync(startUrl, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = int.MaxValue });
                    Check(invalid.StatusCode == HttpStatusCode.BadRequest, "Client cannot request an arbitrary title");
                    using var subtitles = await client.PostAsJsonAsync(startUrl, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = request.TitleNumber, RequestedSubtitlesEnabled = true });
                    Check(subtitles.StatusCode == HttpStatusCode.UnprocessableEntity, "Unsupported subtitle playback rejected");
                    using var started = await client.PostAsJsonAsync(startUrl, request);
                    string result = await started.Content.ReadAsStringAsync();
                    Check(started.StatusCode == HttpStatusCode.Created, "Scanned ISO starts: " + result);
                    using var session = JsonDocument.Parse(result);
                    using var repeated = await client.PostAsJsonAsync(startUrl, request);
                    using var repeatedBody = JsonDocument.Parse(await repeated.Content.ReadAsStringAsync());
                    Check(repeatedBody.RootElement.GetProperty("sessionId").GetGuid() == session.RootElement.GetProperty("sessionId").GetGuid(), "Retry reuses playback session");
                    string statusUrl = "/jellyfin/" + session.RootElement.GetProperty("statusPath").GetString();
                    Check((await client.PostAsync("/jellyfin/" + session.RootElement.GetProperty("heartbeatPath").GetString(), null)).StatusCode == HttpStatusCode.NoContent, "Playback heartbeat succeeds");
                    client.DefaultRequestHeaders.Remove("X-Test-User"); client.DefaultRequestHeaders.Add("X-Test-User", "other-owner");
                    Check((await client.GetAsync(statusUrl)).StatusCode == HttpStatusCode.NotFound, "Playback sessions are owner-isolated");
                    client.DefaultRequestHeaders.Remove("X-Test-User"); client.DefaultRequestHeaders.Add("X-Test-User", "library-check");
                    try { await Media("/jellyfin/" + session.RootElement.GetProperty("playlistPath").GetString()); }
                    finally { await client.DeleteAsync("/jellyfin/" + session.RootElement.GetProperty("stopPath").GetString()); }
                    Check((await client.GetAsync(statusUrl)).StatusCode == HttpStatusCode.NotFound, "Stopped session is removed");
                    int? alternate = data.GetProperty("playableTitles").EnumerateArray().Select(v => (int?)v.GetInt32()).FirstOrDefault(v => v != request.TitleNumber);
                    if (alternate is int secondTitle)
                    {
                        // Exercise another actual menu target, rather than checking only
                        // an introductory/default title that happens to start successfully.
                        using var second = await client.PostAsJsonAsync(startUrl, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = secondTitle, AudioTrackNumber = request.AudioTrackNumber });
                        string secondText = await second.Content.ReadAsStringAsync();
                        Check(second.StatusCode == HttpStatusCode.Created, "Alternate menu target starts: " + secondText);
                        using var secondSession = JsonDocument.Parse(secondText);
                        try { await Media("/jellyfin/" + secondSession.RootElement.GetProperty("playlistPath").GetString()); }
                        finally { await client.DeleteAsync("/jellyfin/" + secondSession.RootElement.GetProperty("stopPath").GetString()); }
                    }
                }
                Check((await client.GetAsync(baseAsset + "manifest.json")).StatusCode == HttpStatusCode.NotFound, "Private manifest not served as media");
                client.DefaultRequestHeaders.Remove("X-Test-User");
                Check((await client.GetAsync(manifestUrl)).StatusCode == HttpStatusCode.Unauthorized, "Scanned manifest protected");
                client.DefaultRequestHeaders.Add("X-Test-User", "library-check");
            }
        }
        Check((await client.GetAsync(prefix + "Discs/robots-of-death-special-edition/Manifest")).StatusCode == HttpStatusCode.NotFound, "Demo absent from scanned disc endpoint");
        Console.WriteLine($"Passed {count} scanned-library client checks.");
    }
}
