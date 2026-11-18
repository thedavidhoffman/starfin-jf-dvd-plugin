using System.Text.RegularExpressions;

namespace Starfin.Dvd.Plugin;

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

    public static (byte[] Data, string Mime) Read(string directory, string file)
    {
        if (file != "index.m3u8" && !Regex.IsMatch(file, @"\Asegment-[0-9]+\.ts\z"))
            throw new PlaybackException(404, "media-not-found", "DVD media not found.");
        try
        {
            using var input = new FileStream(Path.Combine(directory, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var data = new MemoryStream(); input.CopyTo(data);
            return (data.ToArray(), file == "index.m3u8" ? "application/vnd.apple.mpegurl" : "video/mp2t");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new PlaybackException(503, "media-not-ready", "Media is not ready; retry shortly."); }
    }
}
