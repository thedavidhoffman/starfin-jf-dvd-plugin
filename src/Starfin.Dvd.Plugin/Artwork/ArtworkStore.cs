using Starfin.Dvd.Plugin.Library;
using System.Text.Json;
using System.Security.Cryptography;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Artwork;

public sealed record ArtworkEntry(string Name, string ImagePath, bool CanReset);
public sealed class ArtworkSettings
{
    public string? Home { get; set; }
    public Dictionary<Guid, string> Libraries { get; set; } = [];
    public Dictionary<string, DateTimeOffset> Retired { get; set; } = [];
}

public sealed class ArtworkStore(ImportPaths paths, LibraryStore libraries, IApplicationPaths applicationPaths, OperationLog log) : BackgroundService
{
    private readonly object gate = new();
    private string Root => Path.Combine(paths.Root, "artwork");
    private string SettingsPath => Path.Combine(Root, "artwork.json");
    private static readonly Lazy<string> DefaultTag = new(() =>
    {
        using var source = typeof(Plugin).Assembly.GetManifestResourceStream("Starfin.Dvd.Plugin.default-library.png")
            ?? throw new InvalidOperationException("Default artwork is missing.");
        return "default-" + Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
    });
    private ArtworkSettings Read() => File.Exists(SettingsPath)
        ? JsonSerializer.Deserialize<ArtworkSettings>(File.ReadAllText(SettingsPath), LibraryStore.Json)
            ?? throw new InvalidDataException("Artwork settings are empty.") : new();
    private void Save(ArtworkSettings value) => LibraryStore.AtomicJson(SettingsPath, value);
    private string Resolve(string relative)
    {
        string full = Path.GetFullPath(Path.Combine(Root, relative));
        if (!ImportPaths.Within(full, Root)) throw new InvalidDataException("Invalid artwork path.");
        return full;
    }
    private LibraryRecord RequireLibrary(Guid id) => libraries.Read().Libraries.FirstOrDefault(l => l.Id == id && l.Enabled)
        ?? throw new KeyNotFoundException("Library not found.");
    private static string? Reference(ArtworkSettings settings, Guid? id) => id is Guid library ? settings.Libraries.GetValueOrDefault(library) : settings.Home;
    private static string Route(Guid? id) => id is Guid library ? $"Starfin/Dvd/Images/Libraries/{library:D}" : "Starfin/Dvd/Images/Home";
    private string ImageTag(ArtworkSettings settings, Guid? id)
    {
        string? reference = Reference(settings, id);
        return reference is not null && File.Exists(Resolve(reference))
            ? Path.GetFileNameWithoutExtension(reference) : DefaultTag.Value;
    }
    public string HomeImageTag
    {
        get { lock (gate) return ImageTag(Read(), null); }
    }
    private ArtworkEntry Entry(ArtworkSettings settings, Guid? id, string name)
    {
        string? reference = Reference(settings, id);
        return new(name, Route(id) + "?tag=" + ImageTag(settings, id), reference is not null);
    }
    public ArtworkEntry Get(Guid? id)
    {
        lock (gate) return Entry(Read(), id, id is Guid library ? RequireLibrary(library).Name : "DVD collection");
    }
    public object Catalog()
    {
        lock (gate)
        {
            var settings = Read();
            return new { home = Entry(settings, null, "DVD collection"), libraries = libraries.Read().Libraries.Where(l => l.Enabled)
                .Select(l => new { id = l.Id, artwork = Entry(settings, l.Id, l.Name) }).ToArray() };
        }
    }
    public (string Path, string Mime) Source(Guid? id)
    {
        lock (gate)
        {
            if (id is Guid library) RequireLibrary(library);
            string? reference = Reference(Read(), id);
            if (reference is not null && File.Exists(Resolve(reference)))
                return (Resolve(reference), reference.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg");
            string cached = Path.Combine(applicationPaths.CachePath, "starfin-dvd-artwork", DefaultTag.Value + ".png");
            if (!File.Exists(cached))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                string temp = cached + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var source = typeof(Plugin).Assembly.GetManifestResourceStream("Starfin.Dvd.Plugin.default-library.png")
                        ?? throw new InvalidOperationException("Default artwork is missing."))
                    using (var output = File.Create(temp)) source.CopyTo(output);
                    File.Move(temp, cached, true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            return (cached, "image/png");
        }
    }
    public void Replace(Guid? id, string? validatedFile, string extension = ".jpg")
    {
        lock (gate)
        {
            if (id is Guid library) RequireLibrary(library);
            var settings = Read();
            string? old = Reference(settings, id), relative = null;
            if (validatedFile is not null)
            {
                if (extension is not (".jpg" or ".png")) throw new ArgumentException("Unsupported image format.");
                relative = (id is Guid key ? $"libraries/{key:D}/" : "home/") + Guid.NewGuid().ToString("N") + extension;
                string target = Resolve(relative); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(validatedFile, target);
            }
            if (old is not null) settings.Retired[old] = DateTimeOffset.UtcNow;
            if (id is Guid value) { if (relative is null) settings.Libraries.Remove(value); else settings.Libraries[value] = relative; }
            else settings.Home = relative;
            try { Save(settings); }
            catch { if (relative is not null) File.Delete(Resolve(relative)); throw; }
            log.Write("INFO", validatedFile is null ? "Artwork reset to default" : "Artwork updated", library: id);
        }
    }
    internal void DeleteRemovedLibrary(Guid id)
    {
        lock (gate)
        {
            if (libraries.Read().Libraries.Any(l => l.Id == id)) throw new IOException("Library still exists; artwork cleanup deferred.");
            string parent = Path.Combine(Root, "libraries");
            ImportPaths.RejectReparseAncestors(parent, paths.Root);
            GeneratedTrash.Detach(paths.Root, Path.Combine(parent, id.ToString("D")), "artwork", id);
            var settings = Read();
            settings.Libraries.Remove(id);
            string prefix = $"libraries/{id:D}/";
            foreach (string key in settings.Retired.Keys.Where(k => k.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                settings.Retired.Remove(key);
            Save(settings);
        }
        GeneratedTrash.Purge(paths.Root, "artwork", id);
    }

    public void Reconcile()
    {
        lock (gate)
        {
            var settings = Read(); bool changed = false;
            var enabled = libraries.Read().Libraries.Where(l => l.Enabled).Select(l => l.Id).ToHashSet();
            foreach (var id in settings.Libraries.Keys.Where(id => !enabled.Contains(id)).ToArray())
            {
                settings.Retired[settings.Libraries[id]] = DateTimeOffset.UtcNow;
                settings.Libraries.Remove(id); changed = true;
            }
            // Recover orphaned uploads after a crash between writing an image and
            // publishing its reference. Only generated image names in owned folders qualify.
            var folders = new List<string> { Path.Combine(Root, "home") };
            string libraryRoot = Path.Combine(Root, "libraries");
            if (Directory.Exists(libraryRoot)) folders.AddRange(Directory.EnumerateDirectories(libraryRoot)
                .Where(folder => Guid.TryParse(Path.GetFileName(folder), out _)));
            var current = settings.Libraries.Values.ToHashSet(StringComparer.Ordinal);
            if (settings.Home is not null) current.Add(settings.Home);
            foreach (string folder in folders.Where(Directory.Exists))
            {
                if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (string file in Directory.EnumerateFiles(folder))
                {
                    if (Path.GetExtension(file) is not (".jpg" or ".png") || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) continue;
                    string relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
                    if (current.Contains(relative) || settings.Retired.ContainsKey(relative)) continue;
                    settings.Retired[relative] = DateTimeOffset.UtcNow; changed = true;
                }
            }
            // Persist retirement before attempting cleanup, including across server restarts.
            if (changed) Save(settings);
            foreach (var item in settings.Retired.ToArray())
            {
                if (DateTimeOffset.UtcNow - item.Value < TimeSpan.FromHours(1)) continue;
                if (item.Key == settings.Home || settings.Libraries.ContainsValue(item.Key)) continue;
                string file = Resolve(item.Key);
                try
                {
                    File.Delete(file);
                    string folder = Path.GetDirectoryName(file)!;
                    if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                    settings.Retired.Remove(item.Key); changed = true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Write("WARN", "Artwork cleanup will retry: " + e.Message); }
            }
            if (changed) Save(settings);
        }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try { Reconcile(); }
            catch (Exception e) { log.Write("WARN", "Artwork maintenance will retry: " + e.Message); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
