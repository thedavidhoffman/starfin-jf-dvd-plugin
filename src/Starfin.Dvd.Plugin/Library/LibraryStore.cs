using Starfin.Dvd.Plugin.Import;
using Starfin.Dvd.Plugin.Playback;
using System.Text.Json;

namespace Starfin.Dvd.Plugin.Library;

public sealed partial class LibraryStore(ImportPaths paths)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private bool _scanning;
    private LibraryCatalog? _cached;
    private (DateTime Modified, long Length) _stamp;
    private Dictionary<Guid, (LibraryRecord Library, DiscRecord Disc)> _index = [];
    private LibraryCatalog Current()
    {
        var info = new FileInfo(CatalogPath);
        var stamp = info.Exists ? (info.LastWriteTimeUtc, info.Length) : (DateTime.MinValue, 0L);
        if (_cached is null || stamp != _stamp)
        {
            _cached = Load(); _stamp = stamp;
            _index = _cached.Libraries.Where(l => l.Enabled).SelectMany(l => l.Discs.Select(d => (Library: l, Disc: d))).ToDictionary(x => x.Disc.Id);
        }
        return _cached;
    }
    public (LibraryRecord Library, DiscRecord Disc)? FindDisc(Guid id)
    {
        lock (_gate)
        {
            Current();
            if (!_index.TryGetValue(id, out var match)) return null;
            // No mutable cached objects escape the store; omit unrelated disc records.
            return (new LibraryRecord { Id = match.Library.Id, Path = match.Library.Path, Name = match.Library.Name, Enabled = true }, match.Disc.Copy());
        }
    }
    private string CatalogPath => Path.Combine(paths.Root, "libraries.json");

    private LibraryCatalog Load()
    {
        if (!File.Exists(CatalogPath)) return new();
        var catalog = JsonSerializer.Deserialize<LibraryCatalog>(File.ReadAllText(CatalogPath), Json)
            ?? throw new InvalidDataException("Library catalog is empty.");
        if (catalog.SchemaVersion != "starfin-dvd-libraries/1" || catalog.Libraries is null
            || catalog.Libraries.Any(x => x is null || x.Discs is null))
            throw new InvalidDataException("Unsupported or invalid library catalog; existing data has not been changed.");
        return catalog;
    }

    public LibraryCatalog Read() { lock (_gate) return Current().Copy(); }

    public void Update(Action<LibraryCatalog> change)
    {
        lock (_gate)
        {
            var catalog = Current().Copy();
            change(catalog);
            AtomicJson(CatalogPath, catalog);
            _cached = null;
        }
    }

    public IReadOnlyList<LibraryDefinition> SaveDefinitions(IReadOnlyList<LibraryDefinition> definitions)
    {
        lock (DvdGenerationPins.Gate)
        lock (_gate)
        {
            if (_scanning) throw new InvalidOperationException("Wait for the scan to finish or cancel it before changing libraries.");
            if (definitions.Count > 100) throw new ArgumentException("At most 100 library folders are supported.");
            var saved = new List<LibraryDefinition>();
            var catalog = Current().Copy();
            foreach (var definition in definitions)
            {
                if (definition is null) throw new ArgumentException("A library entry cannot be null.");
                string value = definition.Path?.Trim() ?? "";
                if (!Path.IsPathFullyQualified(value) || value.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                    throw new ArgumentException("Each library must be an absolute folder path on the Jellyfin server.");
                string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
                if (ImportPaths.Within(path, paths.Root) || ImportPaths.Within(paths.Root, path)
                    || string.Equals(path, paths.Root, ImportPaths.PathComparison))
                    throw new ArgumentException("Library folders cannot contain or be inside generated plugin data.");
                if (saved.Any(x => string.Equals(x.Path, path, ImportPaths.PathComparison)
                    || ImportPaths.Within(x.Path, path) || ImportPaths.Within(path, x.Path)))
                    throw new ArgumentException("Library folders must not duplicate or overlap one another.");
                Guid id = definition.Id;
                if (id == Guid.Empty)
                    id = catalog.Libraries.FirstOrDefault(x => string.Equals(x.Path, path, ImportPaths.PathComparison))?.Id ?? Guid.NewGuid();
                else if (!catalog.Libraries.Any(x => x.Id == id)) throw new ArgumentException("Unknown library ID.");
                if (saved.Any(x => x.Id == id)) throw new ArgumentException("Duplicate library ID.");
                saved.Add(new(id, path));
            }
            // Legacy disabled records are left alone unless explicitly re-added.
            var removed = catalog.Libraries.Where(l => l.Enabled && !saved.Any(s => s.Id == l.Id)).ToArray();
            foreach (var library in removed)
            {
                if (library.Discs.Any(d => DvdGenerationPins.ContainsDisc(d.Id)))
                    throw new InvalidOperationException("Stop DVD playback for " + library.Name + " before removing it.");
                if (_metadataUsers.GetValueOrDefault(library.Id) != 0)
                    throw new InvalidOperationException("Wait for title identification to finish before removing " + library.Name + ".");
            }
            foreach (var library in removed)
            {
                catalog.PendingDeletions.Add(new(library.Id, library.Name, library.Discs.Select(d => d.Id).Distinct().ToArray(),
                    library.Discs.Where(d => d.MetadataId.HasValue).Select(d => d.MetadataId!.Value).Distinct().ToArray()));
                catalog.Libraries.Remove(library);
            }
            foreach (var definition in saved)
            {
                var library = catalog.Libraries.FirstOrDefault(x => x.Id == definition.Id);
                if (library is null) { library = new() { Id = definition.Id }; catalog.Libraries.Add(library); }
                if (!string.Equals(library.Path, definition.Path, ImportPaths.PathComparison))
                {
                    library.CollectionFolders = [];
                    foreach (var disc in library.Discs) disc.State = "unverified";
                }
                library.Path = definition.Path;
                library.Name = definition.Name;
                library.Enabled = true;
            }
            AtomicJson(CatalogPath, catalog);
            _cached = null;
            return saved;
        }
    }

    public LibraryRecord BeginScan(Guid libraryId)
    {
        lock (_gate)
        {
            if (_scanning) throw new InvalidOperationException("Another scan is already running.");
            var library = Current().Copy().Libraries.FirstOrDefault(x => x.Id == libraryId && x.Enabled)
                ?? throw new ArgumentException("Save the library before scanning it.");
            _scanning = true;
            return library;
        }
    }
    public void EndScan() { lock (_gate) _scanning = false; }

    public string ResolveDataFile(string relative)
    {
        string full = Path.GetFullPath(Path.Combine(paths.Root, relative));
        if (!ImportPaths.Within(full, paths.Root)) throw new InvalidDataException("Stored path leaves the data directory.");
        return full;
    }

    public static void AtomicJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
