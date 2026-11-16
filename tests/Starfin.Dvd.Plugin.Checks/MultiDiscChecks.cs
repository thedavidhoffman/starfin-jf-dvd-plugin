using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;

static class MultiDiscChecks
{
    const string Raiders = "indiana-jones-raiders-4x3";
    const string Robots = "robots-of-death-special-edition";
    const string Root = "/jellyfin/Starfin/Dvd/Demos/";
    public static IMediaEncoder CreateEncoder() => DispatchProxy.Create<IMediaEncoder, TestEncoder>();

    public static async Task Run(HttpClient client, IServiceProvider services, bool play, bool loops)
    {
        int checks = 0;
        void Check(bool condition, string text) { if (!condition) throw new Exception(text); checks++; }
        void User(bool authenticated) {
            client.DefaultRequestHeaders.Remove("X-Test-User");
            if (authenticated) client.DefaultRequestHeaders.Add("X-Test-User", "two-disc-check");
        }
        User(true);
        var provider = services.GetRequiredService<IDvdDemoProvider>();
        foreach (var disc in provider.Discs)
        {
            using var document = JsonDocument.Parse(await client.GetStringAsync(Root + disc.DiscId + "/Manifest"));
            var manifest = document.RootElement;
            Check(manifest.GetProperty("id").GetString() == disc.DiscId, "Manifest identity");
            foreach (var asset in manifest.GetProperty("assets").EnumerateArray())
            {
                var url = "/jellyfin/" + asset.GetProperty("path").GetString();
                var bytes = await client.GetByteArrayAsync(url);
                Check(Convert.ToHexString(SHA256.HashData(bytes)).Equals(asset.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase), "Per-disc asset bytes");
            }
            var map = manifest.GetProperty("menuMap");
            var screens = map.GetProperty("screens");
            var aliases = map.GetProperty("aliases");
            var cells = manifest.GetProperty("disc").GetProperty("menuAssets").EnumerateArray().ToDictionary(a => a.GetProperty("id").GetString()!);
            foreach (var screen in screens.EnumerateObject())
            {
                var cell = cells[screen.Value.GetProperty("assetId").GetString()!];
                var geometry = cell.GetProperty("navigation")[0].GetProperty("buttons").EnumerateArray()
                    .Where(b => b.GetProperty("group").GetInt32() == 1).Select(b => b.GetProperty("number").GetInt32().ToString()).ToHashSet();
                Check(geometry.SetEquals(screen.Value.GetProperty("buttons").EnumerateObject().Select(p => p.Name)), "All mapped buttons have source geometry");
                foreach (var button in screen.Value.GetProperty("buttons").EnumerateObject())
                {
                    if (button.Value.GetProperty("action").GetString() == "navigate")
                    {
                        var target = button.Value.GetProperty("screen").GetString()!;
                        Check(screens.TryGetProperty(target, out _) || aliases.TryGetProperty(target, out _), "Navigation target exists");
                    }
                }
            }
        }
        var raiders = provider.Find(Raiders)!;
        Check(raiders.Manifest.GetProperty("menuMap").GetProperty("screens").EnumerateObject().Count() == 13, "13 Raiders screens");
        Check(raiders.Manifest.GetProperty("assets").GetArrayLength() == 35, "35 Raiders assets");
        var foreignAsset = raiders.Manifest.GetProperty("assets")[0].GetProperty("fileName").GetString();
        Check((await client.GetAsync(Root + Robots + "/Assets/" + foreignAsset)).StatusCode == HttpStatusCode.NotFound, "Other disc's asset cannot leak");
        Check(raiders.OpenAsset("../manifest.json") is null, "Raiders traversal blocked");
        var source = services.GetRequiredService<DvdPlaybackSource>();
        Check(source.IsAvailable(Raiders) == play, "Independent Raiders availability");
        for (int track = 1; track <= 3; track++)
        {
            var selection = source.Resolve(Raiders, new() { RequestId=Guid.NewGuid(), TitleNumber=1, AudioTrackNumber=track });
            Check(selection.AudioStreamId == 0x7f + track && selection.DiscId == Raiders, "Raiders physical AC-3 mapping");
        }
        if (play)
        {
            var route = Root + Raiders + "/Playback";
            foreach (int title in new[] { 3, 5, 7, 99 })
                Check((await client.PostAsJsonAsync(route, new StartDvdPlaybackRequest { RequestId=Guid.NewGuid(), TitleNumber=title })).StatusCode == HttpStatusCode.BadRequest, "Dummy and VM-driven titles rejected");
            for (int track = 1; track <= 3; track++)
            {
                var request = new StartDvdPlaybackRequest { RequestId=Guid.NewGuid(), TitleNumber=1, ChapterNumber=track == 3 ? 31 : track, AudioTrackNumber=track };
                using var response = await client.PostAsJsonAsync(route, request);
                string body = await response.Content.ReadAsStringAsync();
                Check(response.StatusCode == HttpStatusCode.Created, "Raiders POST: " + body);
                using var session = JsonDocument.Parse(body);
                var path = "/jellyfin/" + session.RootElement.GetProperty("playlistPath").GetString();
                var watch = Stopwatch.StartNew();
                string playlist = await client.GetStringAsync(path);
                Console.WriteLine($"Raiders chapter {request.ChapterNumber}, audio {track}: playlist {watch.Elapsed.TotalSeconds:F2}s after POST.");
                var segment = playlist.Split('\n').First(l => l.StartsWith("segment-", StringComparison.Ordinal)).Trim();
                var segmentUrl = path.Replace("index.m3u8", segment);
                string sample = Path.GetFullPath($"artifacts/playback-checks/raiders-audio{track}.ts");
                await File.WriteAllBytesAsync(sample, await client.GetByteArrayAsync(segmentUrl));
                using var probe = await Probe(sample, false);
                var streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
                var video = streams.Single(s => s.GetProperty("codec_type").GetString() == "video");
                Check(video.GetProperty("codec_name").GetString() == "h264" && video.GetProperty("width").GetInt32() == 720 && video.GetProperty("height").GetInt32() == 480, "Native Raiders H264 dimensions");
                Check(video.GetProperty("display_aspect_ratio").GetString() == "4:3", "Raiders movie aspect");
                Check(streams.Any(s => s.GetProperty("codec_name").GetString() == "aac"), "Raiders audio retained");
                string status = "/jellyfin/" + session.RootElement.GetProperty("statusPath").GetString();
                string wrong = status.Replace(Raiders, Robots);
                Check((await client.GetAsync(wrong)).StatusCode == HttpStatusCode.NotFound, "Cross-disc status rejected");
                Check((await client.GetAsync(segmentUrl.Replace(Raiders, Robots))).StatusCode == HttpStatusCode.NotFound, "Cross-disc segment rejected");
                Check((await client.GetAsync(path.Replace(Raiders, Robots))).StatusCode == HttpStatusCode.NotFound, "Cross-disc playlist rejected");
                Check((await client.PostAsync(wrong + "/Heartbeat", null)).StatusCode == HttpStatusCode.NotFound, "Cross-disc heartbeat rejected");
                Check((await client.DeleteAsync(wrong)).StatusCode == HttpStatusCode.NotFound, "Cross-disc stop rejected");
                if (source.IsAvailable(Robots))
                {
                    var crossRequest = new StartDvdPlaybackRequest { RequestId=request.RequestId, TitleNumber=2 };
                    Check((await client.PostAsJsonAsync(Root + Robots + "/Playback", crossRequest)).StatusCode == HttpStatusCode.Conflict, "Request ID cannot change disc");
                }
                User(false);
                Check((await client.GetAsync(path)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous Raiders playlist blocked");
                Check((await client.GetAsync(segmentUrl)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous Raiders segment blocked");
                User(true);
                Check((await client.DeleteAsync(status)).StatusCode == HttpStatusCode.NoContent, "Raiders stop");
                Check(!Directory.Exists(Path.Combine("artifacts/playback-checks/starfin-dvd-playback", request.RequestId.ToString("N"))), "Raiders files cleaned");
            }
        }
        if (loops)
        {
            var running = new List<(string Disc, string Url, string Generation, int Sequence)>();
            foreach (var disc in provider.Discs)
            {
                string home = disc.Manifest.GetProperty("menuMap").GetProperty("screens").GetProperty("home").GetProperty("assetId").GetString()!;
                string url = Root + disc.DiscId + "/Loops/" + home + "/index.m3u8";
                User(false);
                Check((await client.GetAsync(url)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous loop blocked");
                User(true);
                var first = await client.GetStringAsync(url);
                Check(!first.Contains("#EXT-X-ENDLIST"), "Live menu has no EOF");
                string segment = first.Split('\n').First(l => l.Length > 0 && l[0] != '#');
                running.Add((disc.DiscId, url, segment.Split('/')[0], Sequence(first)));
            }
            await Task.Delay(TimeSpan.FromSeconds(14));
            foreach (var loop in running)
            {
                string playlist = await client.GetStringAsync(loop.Url);
                Check(Sequence(playlist) > loop.Sequence, "Media sequence increases across source repetitions");
                string[] segments = playlist.Split('\n').Where(l => l.Length > 0 && l[0] != '#').ToArray();
                Check(segments.All(s => s.StartsWith(loop.Generation + "/", StringComparison.Ordinal)), "Generation stable across source repetitions");
                // Segments 5/6 straddle the 12-second source repetition.
                var boundary = new[] { loop.Generation + "/segment-5.ts", loop.Generation + "/segment-6.ts" };
                var bytes = new List<byte>();
                foreach (var part in boundary) bytes.AddRange(await client.GetByteArrayAsync(loop.Url.Replace("index.m3u8", part)));
                string sample = Path.GetFullPath($"artifacts/playback-checks/{loop.Disc}-loop-boundary.ts");
                await File.WriteAllBytesAsync(sample, bytes.ToArray());
                using var probe = await Probe(sample, true);
                var packets = probe.RootElement.GetProperty("packets").EnumerateArray().ToArray();
                foreach (string kind in new[] { "video", "audio" })
                {
                    var times = packets.Where(p => p.GetProperty("codec_type").GetString() == kind && p.TryGetProperty("dts_time", out _))
                        .Select(p => double.Parse(p.GetProperty("dts_time").GetString()!, CultureInfo.InvariantCulture)).ToArray();
                    Check(times.Length > 10, "Menu includes " + kind);
                    Check(times.Zip(times.Skip(1)).All(p => p.Second > p.First && p.Second - p.First < .15), "Continuous " + kind + " DTS through loop boundary");
                }
                User(false);
                Check((await client.GetAsync(loop.Url.Replace("index.m3u8", boundary[0]))).StatusCode == HttpStatusCode.Unauthorized, "Anonymous loop segment blocked");
                User(true);
                string other = loop.Disc == Raiders ? Robots : Raiders;
                Check((await client.GetAsync(loop.Url.Replace(loop.Disc, other))).StatusCode == HttpStatusCode.NotFound, "Cross-disc loop asset rejected");
                Console.WriteLine($"{loop.Disc}: live sequence advanced, audio/video DTS continuous across 12-second repetition.");
            }
        }
        Console.WriteLine($"Passed {checks} two-disc checks (Raiders playback={play}, live menus={loops}).");
    }
    static int Sequence(string text) => int.Parse(text.Split('\n').Single(l => l.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)).Split(':')[1], CultureInfo.InvariantCulture);
    static async Task<JsonDocument> Probe(string file, bool packets)
    {
        var start = new ProcessStartInfo(@"C:\tools\yt-dlp-gui\tools\ffmpeg\ffprobe.exe") { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true };
        foreach (var arg in new[] { "-v", "error", packets ? "-show_packets" : "-show_streams", "-of", "json", file }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new Exception(await stderr);
        return JsonDocument.Parse(await stdout);
    }
}

public class TestEncoder : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "get_EncoderPath"
        ? @"C:\Program Files\Jellyfin\Server\ffmpeg.exe" : throw new NotSupportedException(method?.Name);
}
