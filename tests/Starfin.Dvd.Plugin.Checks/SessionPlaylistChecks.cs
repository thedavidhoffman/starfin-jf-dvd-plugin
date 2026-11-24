using Starfin.Dvd.Plugin.Playback;
using System.Text;
using Starfin.Dvd.Plugin;

static class SessionPlaylistChecks
{
    public static void Run()
    {
        StartupPinsExactlyThreeSegments();
        ShortCompletedStreamsKeepTheirEndMarker();
        MediaReadReleasesPinWithoutChangingSource();
        Console.WriteLine("PASS 3 startup playlist unit scenarios");
    }

    internal static string Playlist(int count, bool complete, string newline = "\n") =>
        "#EXTM3U" + newline + "#EXT-X-VERSION:6" + newline + "#EXT-X-TARGETDURATION:2" + newline + "#EXT-X-MEDIA-SEQUENCE:0" + newline +
        string.Concat(Enumerable.Range(0, count).Select(i => $"#EXTINF:2.002000,{newline}segment-{i}.ts{newline}")) +
        (complete ? "#EXT-X-ENDLIST" + newline : "");

    private static void StartupPinsExactlyThreeSegments()
    {
        foreach (string newline in new[] { "\n", "\r\n" })
        foreach (bool complete in new[] { false, true })
        foreach (int count in new[] { 4, 5, 15 })
        {
            string result = Project(Playlist(count, complete, newline));
            Require(result == Playlist(3, false, newline), $"Startup exposes exactly first three segments: count={count}, complete={complete}");
            Require(Project(result) == result, "Pinned playlist remains stable on repeated projection");
        }
        try { Project(Playlist(4, false).Replace("segment-0.ts", "segment-99.ts")); }
        catch (PlaybackException e) when (e.Code == "media-not-ready") { return; }
        throw new Exception("Startup must not silently begin after missing opening segment");
    }

    private static void ShortCompletedStreamsKeepTheirEndMarker()
    {
        foreach (int count in new[] { 1, 2, 3 })
        {
            string source = Playlist(count, true);
            Require(Project(source) == source, $"Completed {count}-segment unit preserves ENDLIST");
        }
    }

    private static void MediaReadReleasesPinWithoutChangingSource()
    {
        string directory = Path.Combine(Path.GetTempPath(), "starfin-playlist-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] source = Encoding.UTF8.GetBytes(Playlist(15, false));
            byte[] segment = [0x47, 0, 255, 1, 2];
            File.WriteAllBytes(Path.Combine(directory, "index.m3u8"), source);
            File.WriteAllBytes(Path.Combine(directory, "segment-0.ts"), segment);
            var pinned = DvdSessionMedia.Read(directory, "index.m3u8", startup: true);
            Require(pinned.Mime == "application/vnd.apple.mpegurl" && Encoding.UTF8.GetString(pinned.Data) == Playlist(3, false), "Startup endpoint pins opening playlist");
            Require(DvdSessionMedia.Read(directory, "index.m3u8", startup: false).Data.SequenceEqual(source), "Acknowledged playback receives full original playlist");
            Require(File.ReadAllBytes(Path.Combine(directory, "index.m3u8")).SequenceEqual(source), "FFmpeg source playlist remains unchanged");
            var media = DvdSessionMedia.Read(directory, "segment-0.ts", startup: true);
            Require(media.Mime == "video/mp2t" && media.Data.SequenceEqual(segment), "Startup does not alter binary segments");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static string Project(string playlist) => Encoding.UTF8.GetString(DvdSessionMedia.StartupPlaylist(Encoding.UTF8.GetBytes(playlist)));
    private static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
}
