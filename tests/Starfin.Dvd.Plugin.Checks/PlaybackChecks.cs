using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;

static class PlaybackChecks
{
    private const string Route = "/jellyfin/Starfin/Dvd/Demos/robots-of-death-special-edition/Playback";
    public static IApplicationPaths CreatePaths()
    {
        var paths = DispatchProxy.Create<IApplicationPaths, TestPaths>();
        ((TestPaths)(object)paths).Root = Path.GetFullPath("artifacts/playback-checks");
        return paths;
    }

    public static async Task Run(HttpClient client, IServiceProvider services)
    {
        int checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new Exception(message);
            checks++;
        }
        void User(string? name)
        {
            client.DefaultRequestHeaders.Remove("X-Test-User");
            if (name is not null) client.DefaultRequestHeaders.Add("X-Test-User", name);
        }
        static string Url(string path) => "/jellyfin/" + path;
        async Task<JsonElement> Start(StartDvdPlaybackRequest request)
        {
            using var response = await client.PostAsJsonAsync(Route, request);
            var text = await response.Content.ReadAsStringAsync();
            Check(response.StatusCode == HttpStatusCode.Created, "Start failed: " + text);
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        async Task<string> Playlist(JsonElement session, string label)
        {
            var watch = Stopwatch.StartNew();
            using var response = await client.GetAsync(Url(session.GetProperty("playlistPath").GetString()!));
            var text = await response.Content.ReadAsStringAsync();
            Check(response.IsSuccessStatusCode, "Playlist failed: " + text);
            Check(text.Contains("#EXT-X-PLAYLIST-TYPE:EVENT"), "Content must use finite event HLS");
            Check(text.Contains("#EXT-X-MEDIA-SEQUENCE:0"), "Sequence starts at zero");
            Console.WriteLine($"{label}: first playable playlist in {watch.Elapsed.TotalSeconds:F2}s after POST (test host, no Roku).");
            return text;
        }

        var first = new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 2, ChapterNumber = 1, AudioTrackNumber = 1 };
        Check((await client.PostAsJsonAsync(Route, first)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous start blocked");
        User("owner-one");
        Check((await client.PostAsJsonAsync(Route, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 99 })).StatusCode == HttpStatusCode.BadRequest, "Unknown title rejected");
        Check((await client.PostAsJsonAsync(Route, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 2, ChapterNumber = 99 })).StatusCode == HttpStatusCode.BadRequest, "Unknown chapter rejected");
        Check((await client.PostAsJsonAsync(Route, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 9, AudioTrackNumber = 2 })).StatusCode == HttpStatusCode.BadRequest, "Unavailable audio rejected");
        Check((await client.PostAsJsonAsync(Route, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 2, RequestedSubtitlesEnabled = true })).StatusCode == HttpStatusCode.UnprocessableEntity, "Unsupported subtitles rejected");
        var source = services.GetRequiredService<DvdPlaybackSource>();
        var missing = new DvdPlaybackSource(services.GetRequiredService<IDvdDemoProvider>(), new DvdPlaybackSettings { IsoDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) });
        Check(!missing.IsAvailable("robots-of-death-special-edition"), "Missing ISO is unavailable");
        var mapped = source.Resolve("robots-of-death-special-edition", new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 2, ChapterNumber = 2, AudioTrackNumber = 2 });
        Check(mapped.AudioStreamId == 0x81, "Commentary resolves to physical AC-3 stream 0x81");
        Check(source.CreateArguments(mapped).Contains("0:i:0x81"), "Selected audio is mapped by stream ID");

        var session = await Start(first);
        Check(session.GetProperty("canSeek").GetBoolean() == false, "Seeking explicitly unsupported");
        Check(session.GetProperty("isLive").GetBoolean() == false && !session.GetProperty("loop").GetBoolean(), "Content is finite and non-looping");
        var retry = await Start(first);
        Check(retry.GetProperty("sessionId").GetGuid() == session.GetProperty("sessionId").GetGuid(), "POST retry reuses session");
        first.ChapterNumber = 2;
        Check((await client.PostAsJsonAsync(Route, first)).StatusCode == HttpStatusCode.Conflict, "Different selection cannot reuse request ID");
        var playlist = await Playlist(session, "Episode 1, chapter 1, feature audio");
        string firstSegment = playlist.Split('\n').First(l => l.StartsWith("segment-", StringComparison.Ordinal)).Trim();
        string segmentPath = Url(session.GetProperty("playlistPath").GetString()!).Replace("index.m3u8", firstSegment);
        using var segment = await client.GetAsync(segmentPath);
        var bytes = await segment.Content.ReadAsByteArrayAsync();
        Check(segment.StatusCode == HttpStatusCode.OK && bytes.Length > 376 && bytes[0] == 0x47 && bytes[188] == 0x47, "Actual ISO-generated TS segment delivered");
        Directory.CreateDirectory("artifacts/playback-checks");
        string sample = Path.GetFullPath("artifacts/playback-checks/episode-segment.ts");
        await File.WriteAllBytesAsync(sample, bytes);
        async Task ProbeVideo(string sample, string aspect)
        {
        var probeStart = new ProcessStartInfo(@"C:\tools\yt-dlp-gui\tools\ffmpeg\ffprobe.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-v", "error", "-show_streams", "-of", "json", sample }) probeStart.ArgumentList.Add(argument);
        using (var probe = Process.Start(probeStart)!)
        {
            var stdout = probe.StandardOutput.ReadToEndAsync();
            var stderr = probe.StandardError.ReadToEndAsync();
            await probe.WaitForExitAsync();
            Check(probe.ExitCode == 0, "Output probe failed: " + await stderr);
            using var result = JsonDocument.Parse(await stdout);
            var streams = result.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            Check(streams.Any(s => s.GetProperty("codec_name").GetString() == "h264"), "Output includes H.264");
            Check(streams.Any(s => s.GetProperty("codec_name").GetString() == "aac"), "Output includes AAC");
            var video = streams.Single(s => s.GetProperty("codec_type").GetString() == "video");
            Check(video.GetProperty("width").GetInt32() == 720 && video.GetProperty("height").GetInt32() == 480, "Native DVD pixel dimensions preserved");
            Check(video.GetProperty("display_aspect_ratio").GetString() == aspect, "DVD display aspect preserved");
            Check(video.GetProperty("r_frame_rate").GetString() == "30000/1001", "Source NTSC frame rate preserved");
            Console.WriteLine($"Output probe: 720x480, DAR {aspect}, SAR {video.GetProperty("sample_aspect_ratio").GetString()}, 30000/1001 fps, H.264/AAC.");
        }
        }
        await ProbeVideo(sample, "4:3");
        User(null);
        Check((await client.GetAsync(segmentPath)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous content segment blocked");
        User("other-owner");
        Check((await client.GetAsync(segmentPath)).StatusCode == HttpStatusCode.NotFound, "Other user cannot fetch segment");
        Check((await client.DeleteAsync(Url(session.GetProperty("stopPath").GetString()!))).StatusCode == HttpStatusCode.NotFound, "Other user cannot stop content");
        User("owner-one");
        var chapter = await Start(new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 2, ChapterNumber = 2, AudioTrackNumber = 2 });
        Check((await client.GetAsync(Url(session.GetProperty("statusPath").GetString()!))).StatusCode == HttpStatusCode.NotFound, "New selection retires previous content");
        await Playlist(chapter, "Episode 1, chapter 2, commentary 1");
        Check((await client.PostAsync(Url(chapter.GetProperty("heartbeatPath").GetString()!), null)).StatusCode == HttpStatusCode.NoContent, "Heartbeat accepted");
        User("owner-two");
        var extra = await Start(new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 9, ChapterNumber = 2, AudioTrackNumber = 1 });
        await Playlist(extra, "Continuity extra, chapter 2");
        User("owner-three");
        Check((await client.PostAsJsonAsync(Route, new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 2 })).StatusCode == HttpStatusCode.TooManyRequests, "Concurrent-session cap enforced");
        User("owner-one");
        var chapterId = chapter.GetProperty("sessionId").GetGuid();
        Check((await client.DeleteAsync(Url(chapter.GetProperty("stopPath").GetString()!))).StatusCode == HttpStatusCode.NoContent, "Stop succeeds");
        Check(!Directory.Exists(Path.Combine("artifacts/playback-checks/starfin-dvd-playback", chapterId.ToString("N"))), "Stop removes temporary output");
        var collisionId = Guid.NewGuid();
        var collisionDirectory = Path.GetFullPath(Path.Combine("artifacts/playback-checks/starfin-dvd-playback", collisionId.ToString("N")));
        Directory.CreateDirectory(collisionDirectory);
        string leaseFile = Path.Combine(collisionDirectory, ".owner");
        await File.WriteAllTextAsync(leaseFile, "not-owned-by-this-session");
        try
        {
            Check((await client.PostAsJsonAsync(Route, new StartDvdPlaybackRequest { RequestId = collisionId, TitleNumber = 2 })).StatusCode == HttpStatusCode.ServiceUnavailable, "Existing directory lease rejects a new session");
            Check(File.Exists(leaseFile), "Failed lease acquisition does not delete another session's directory");
        }
        finally { File.Delete(leaseFile); Directory.Delete(collisionDirectory); }
        User("owner-two");
        var deadline = DateTime.UtcNow.AddSeconds(65);
        string state;
        do
        {
            using var status = JsonDocument.Parse(await client.GetStringAsync(Url(extra.GetProperty("statusPath").GetString()!)));
            state = status.RootElement.GetProperty("state").GetString()!;
            Check(state != "failed", "Extra failed: " + status.RootElement.GetRawText());
            if (state == "completed") break;
            await Task.Delay(1000);
        } while (DateTime.UtcNow < deadline);
        Check(state == "completed", "Extra reaches natural EOF");
        var completed = await client.GetStringAsync(Url(extra.GetProperty("playlistPath").GetString()!));
        Check(completed.Contains("#EXT-X-ENDLIST"), "Finite stream has ENDLIST");
        Check(completed.Split('\n').Count(l => l.StartsWith("#EXTINF:")) > 3, "Extra produced content beyond startup");
        await client.DeleteAsync(Url(extra.GetProperty("stopPath").GetString()!));
        var wide = await Start(new StartDvdPlaybackRequest { RequestId = Guid.NewGuid(), TitleNumber = 11, AudioTrackNumber = 1 });
        var widePlaylist = await Playlist(wide, "Widescreen extra");
        var wideSegment = widePlaylist.Split('\n').First(l => l.StartsWith("segment-", StringComparison.Ordinal)).Trim();
        var wideBytes = await client.GetByteArrayAsync(Url(wide.GetProperty("playlistPath").GetString()!).Replace("index.m3u8", wideSegment));
        var wideSample = Path.GetFullPath("artifacts/playback-checks/widescreen-segment.ts");
        await File.WriteAllBytesAsync(wideSample, wideBytes);
        await ProbeVideo(wideSample, "16:9");
        await client.DeleteAsync(Url(wide.GetProperty("stopPath").GetString()!));
        Console.WriteLine($"Passed {checks} focused playback checks against the real ISO; output EOF confirmed. No installed server changes or Roku checks.");
    }
}

public class TestPaths : DispatchProxy
{
    public string Root { get; set; } = "";
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name is "get_TempDirectory" or "get_DataPath"
        ? Root : throw new NotSupportedException(targetMethod?.Name);
}
