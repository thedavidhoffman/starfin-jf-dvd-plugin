using System.Text;
using System.Text.RegularExpressions;

namespace Starfin.Dvd.Plugin.Playback;

internal static class DvdSessionMedia
{
    // Old playback URLs are invalidated immediately, but retain files briefly for in-flight reads.
    public static void Prune(string directory, Guid? active, Dictionary<string, DateTimeOffset> obsolete, Action<string> warning)
    {
        try
        {
            foreach (string child in Directory.EnumerateDirectories(directory))
            {
                if (!Guid.TryParseExact(Path.GetFileName(child), "N", out var id)) continue;
                if (id == active) { obsolete.Remove(child); continue; }
                if (!obsolete.TryGetValue(child, out var since)) { obsolete[child] = DateTimeOffset.UtcNow; continue; }
                if (DateTimeOffset.UtcNow - since < TimeSpan.FromSeconds(60)) continue;
                Import.ImportPaths.DeleteOwnedDirectory(child, directory); obsolete.Remove(child);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warning("Old playback cleanup deferred: " + e.Message); }
    }

    public static (byte[] Data, string Mime) Read(string directory, string file, bool startup = false)
    {
        if (file != "index.m3u8" && !Regex.IsMatch(file, @"\Asegment-[0-9]+\.ts\z"))
            throw new PlaybackException(404, "media-not-found", "DVD media not found.");
        try
        {
            using var input = new FileStream(Path.Combine(directory, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var data = new MemoryStream(); input.CopyTo(data);
            return file == "index.m3u8"
                ? (startup ? StartupPlaylist(data.ToArray()) : data.ToArray(), "application/vnd.apple.mpegurl")
                : (data.ToArray(), "video/mp2t");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new PlaybackException(503, "media-not-ready", "Media is not ready; retry shortly."); }
    }

    internal static byte[] StartupPlaylist(byte[] playlist)
    {
        // Only title playback uses this reader. Pin the opening three complete
        // segments until the player starts, even if encoder queues produce more.
        // Do not advertise ENDLIST for a truncated snapshot of a completed unit.
        string text = Encoding.UTF8.GetString(playlist);
        int segments = 0, offset = 0, prefixEnd = 0;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            offset += raw.Length + 1;
            if (!line.StartsWith("segment-", StringComparison.Ordinal) || !line.EndsWith(".ts", StringComparison.Ordinal)) continue;
            if (segments == 0 && line != "segment-0.ts")
                throw new PlaybackException(503, "media-not-ready", "Opening DVD media is unavailable.");
            if (++segments == 3) prefixEnd = Math.Min(offset, text.Length);
            if (segments > 3) return Encoding.UTF8.GetBytes(text[..prefixEnd]);
        }
        // Short completed streams keep their full playlist and ENDLIST.
        return playlist;
    }
}
