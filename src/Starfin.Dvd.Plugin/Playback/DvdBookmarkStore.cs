using Starfin.Dvd.Plugin.Library;
using System.Security.Claims;
using System.Text.Json;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Playback;

public sealed record DvdResumeSummary(DateTimeOffset SavedUtc, int TitleNumber, double? PositionSeconds);

/// <summary>Atomic, user-owned bookmarks; live session tokens never enter persistent data.</summary>
public sealed class DvdBookmarkStore(ImportPaths paths, OperationLog log)
{
    private readonly object gate = new();
    private readonly Dictionary<(Guid User, Guid Disc), (Guid Session, Guid Playback)> writers = [];
    private string Root => Path.Combine(paths.Root, "bookmarks");
    private sealed record Bookmark(int Version, long SourceModifiedTicks, long SourceBytes,
        DvdResumeSummary Summary, JsonElement Checkpoint);
    public static Guid UserId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;

    private string PathFor(Guid user, Guid disc) => Path.Combine(Root, user.ToString("N"), disc.ToString("N") + ".json");
    private static bool ValidCheckpoint(JsonElement checkpoint)
    {
        static bool Native(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.String || !element.TryGetBytesFromBase64(out byte[]? bytes) || bytes.Length != 480) return false;
            uint Read(int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            if (Read(0) != 0x53464456 || Read(4) != 1) return false;
            uint hash = 2166136261;
            for (int i = 0; i < 476; i++) hash = unchecked((hash ^ bytes[i]) * 16777619);
            return hash == Read(476);
        }
        return checkpoint.ValueKind == JsonValueKind.Object && checkpoint.TryGetProperty("Version", out var version) &&
            version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int v) && v == 1 &&
            checkpoint.TryGetProperty("TitleNumber", out var title) && title.ValueKind == JsonValueKind.Number && title.TryGetInt32(out int t) && t > 0 &&
            checkpoint.TryGetProperty("PgcPositionSeconds", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetDouble(out double seconds) && double.IsFinite(seconds) && seconds >= 0 &&
            checkpoint.TryGetProperty("Native", out var native) && Native(native) &&
            (!checkpoint.TryGetProperty("Menu", out var menu) || menu.ValueKind == JsonValueKind.Null || Native(menu));
    }

    private Bookmark? Read(Guid user, DvdDisc? disc)
    {
        if (user == Guid.Empty || disc is null || !disc.SourceCurrent || !Guid.TryParse(disc.DiscId, out var id)) return null;
        string path = PathFor(user, id);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16384) return null;
            var bookmark = JsonSerializer.Deserialize<Bookmark>(File.ReadAllText(path), LibraryStore.Json);
            var source = new FileInfo(disc.SourcePath);
            return bookmark is { Version: 1, Summary: not null } && source.Exists && bookmark.SourceModifiedTicks == source.LastWriteTimeUtc.Ticks &&
                bookmark.SourceBytes == source.Length && bookmark.SourceModifiedTicks == disc.SourceModifiedUtc.Ticks && ValidCheckpoint(bookmark.Checkpoint)
                ? bookmark : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException) { return null; }
    }
    public DvdResumeSummary? Summary(Guid user, DvdDisc? disc) { lock (gate) return Read(user, disc)?.Summary; }
    public JsonElement? Load(Guid user, DvdDisc disc) { lock (gate) return Read(user, disc)?.Checkpoint.Clone(); }

    public void Claim(Guid user, Guid disc, Guid session, Guid playback, bool preserve)
    {
        if (user == Guid.Empty) return;
        lock (gate)
        {
            writers[(user, disc)] = (session, playback);
            if (!preserve) Delete(user, disc);
        }
    }
    public void Clear(Guid user, Guid disc, Guid? session = null)
    {
        if (user == Guid.Empty) return;
        lock (gate)
        {
            if (session.HasValue && (!writers.TryGetValue((user, disc), out var writer) || writer.Session != session)) return;
            writers.Remove((user, disc)); Delete(user, disc);
        }
    }
    public void Release(Guid user, Guid disc, Guid session)
    {
        lock (gate) if (writers.TryGetValue((user, disc), out var writer) && writer.Session == session) writers.Remove((user, disc));
    }
    private void Delete(Guid user, Guid disc)
    {
        string path = PathFor(user, disc);
        if (!File.Exists(path)) return;
        ImportPaths.RejectReparseAncestors(Path.GetDirectoryName(path)!, paths.Root);
        File.Delete(path);
    }
    public bool Save(Guid user, DvdDisc disc, Guid session, Guid playback, JsonElement checkpoint, bool linearTitle)
    {
        if (user == Guid.Empty || !ValidCheckpoint(checkpoint)) return false;
        lock (gate)
        {
            var id = Guid.Parse(disc.DiscId);
            if (!writers.TryGetValue((user, id), out var writer) || writer != (session, playback)) return false;
            var source = new FileInfo(disc.SourcePath);
            if (!source.Exists || source.LastWriteTimeUtc != disc.SourceModifiedUtc) return false;
            int title = checkpoint.GetProperty("TitleNumber").GetInt32();
            double position = checkpoint.GetProperty("PgcPositionSeconds").GetDouble();
            if (title <= 0 || !double.IsFinite(position) || position < 0) return false;
            var bookmark = new Bookmark(1, source.LastWriteTimeUtc.Ticks, source.Length,
                new(DateTimeOffset.UtcNow, title, linearTitle ? position : null), checkpoint.Clone());
            string path = PathFor(user, id), directory = Path.GetDirectoryName(path)!;
            ImportPaths.RejectReparseAncestors(directory, paths.Root);
            Directory.CreateDirectory(directory);
            string temporary = path + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(bookmark, LibraryStore.Json));
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return true;
        }
    }
    public void Reconcile(LibraryCatalog catalog)
    {
        lock (gate)
        {
            if (!Directory.Exists(Root)) return;
            ImportPaths.RejectReparseAncestors(Root, paths.Root);
            var active = catalog.Libraries.Where(l => l.Enabled).SelectMany(l => l.Discs).Select(d => d.Id).ToHashSet();
            foreach (string user in Directory.EnumerateDirectories(Root))
            {
                if (!Guid.TryParseExact(Path.GetFileName(user), "N", out _)) continue;
                ImportPaths.RejectReparseAncestors(user, paths.Root);
                foreach (string file in Directory.EnumerateFiles(user, "*.json"))
                    if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var disc) && !active.Contains(disc)) File.Delete(file);
            }
            foreach (var key in writers.Keys.Where(k => !active.Contains(k.Disc)).ToArray()) writers.Remove(key);
        }
    }
    public void Warn(Exception exception) => log.Write("WARN", "DVD resume progress could not be saved: " + exception.Message);
}
