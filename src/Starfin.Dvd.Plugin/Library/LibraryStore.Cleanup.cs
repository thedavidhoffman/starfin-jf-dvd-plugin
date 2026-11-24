using Starfin.Dvd.Plugin.Import;
using Starfin.Dvd.Plugin.Playback;
namespace Starfin.Dvd.Plugin.Library;

public sealed partial class LibraryStore
{
    private readonly Dictionary<Guid, int> _metadataUsers = [];

    // Identification can outlive an HTTP request; prevent it recreating removed metadata.
    internal IDisposable BeginMetadata(Guid libraryId)
    {
        lock (_gate)
        {
            if (!Current().Libraries.Any(l => l.Id == libraryId && l.Enabled)) throw new ArgumentException("Library not found.");
            _metadataUsers[libraryId] = _metadataUsers.GetValueOrDefault(libraryId) + 1;
            return new MetadataLease(this, libraryId);
        }
    }
    private sealed class MetadataLease(LibraryStore owner, Guid id) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (disposed) return;
                disposed = true;
                if (--owner._metadataUsers[id] == 0) owner._metadataUsers.Remove(id);
            }
        }
    }

    internal void DeleteLibraryData(Guid libraryId)
    {
        LibraryDeletion? job;
        lock (DvdGenerationPins.Gate)
        lock (_gate)
        {
            var catalog = Current().Copy();
            job = catalog.PendingDeletions.SingleOrDefault(d => d.LibraryId == libraryId);
            if (job is null) return;
            if (catalog.Libraries.Any(l => l.Id == libraryId)) throw new IOException("Removed library is referenced again; cleanup deferred.");
            var retained = catalog.Libraries.SelectMany(l => l.Discs).ToArray();
            foreach (Guid id in job.DiscIds)
            {
                if (retained.Any(d => d.Id == id)) continue;
                if (DvdGenerationPins.ContainsDisc(id)) throw new IOException("Disc is still in use; cleanup deferred.");
                DetachGenerated("discs", id);
            }
            foreach (Guid id in job.MetadataIds)
                if (!retained.Any(d => d.MetadataId == id)) DetachGenerated("metadata", id);
        }
        // The persisted job remains until every trash directory has been removed.
        foreach (Guid id in job.DiscIds) GeneratedTrash.Purge(paths.Root, "discs", id);
        foreach (Guid id in job.MetadataIds) GeneratedTrash.Purge(paths.Root, "metadata", id);
    }

    // Called only after artwork AND generated disc/metadata cleanup succeed.
    // Until then the job survives restart and each half can retry independently.
    internal void CompleteDeletion(Guid libraryId)
    {
        lock (_gate)
        {
            var catalog = Current().Copy();
            catalog.PendingDeletions.RemoveAll(d => d.LibraryId == libraryId);
            AtomicJson(CatalogPath, catalog); _cached = null;
        }
    }

    private void DetachGenerated(string category, Guid id)
    {
        string parent = Path.Combine(paths.Root, category);
        // Never traverse a replaced data/category directory into source files.
        ImportPaths.RejectReparseAncestors(parent, paths.Root);
        GeneratedTrash.Detach(paths.Root, Path.Combine(parent, id.ToString("N")), category, id);
    }

    internal void PurgeDetached()
    {
        string trash = Path.Combine(paths.Root, "trash");
        ImportPaths.RejectReparseAncestors(trash, paths.Root);
        if (!Directory.Exists(trash)) return;
        foreach (var directory in Directory.GetDirectories(trash))
        {
            string name = Path.GetFileName(directory);
            int dash = name.IndexOf('-');
            if (dash < 0 || name[..dash] is not ("discs" or "metadata" or "artwork") ||
                !Guid.TryParseExact(name[(dash + 1)..], "N", out var id)) continue;
            GeneratedTrash.Purge(paths.Root, name[..dash], id);
        }
    }

    internal void ReconcileRetiredMetadata(DateTimeOffset now)
    {
        string parent = Path.Combine(paths.Root, "metadata");
        ImportPaths.RejectReparseAncestors(parent, paths.Root);
        var candidates = Directory.Exists(parent) ? Directory.GetDirectories(parent)
            .Select(Path.GetFileName).Select(n => Guid.TryParseExact(n, "N", out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty).ToArray() : [];
        Guid[] retired;
        lock (_gate)
        {
            // Writers can create metadata before attaching its catalog reference.
            // Keep this check and detachment under the same lease-registration lock.
            if (_metadataUsers.Count != 0) return;
            var catalog = Current().Copy();
            var referenced = catalog.Libraries.SelectMany(l => l.Discs).Where(d => d.MetadataId.HasValue)
                .Select(d => d.MetadataId!.Value).ToHashSet();
            bool changed = false;
            foreach (var id in candidates)
                if (!referenced.Contains(id)) changed |= catalog.RetiredMetadata.TryAdd(id, now);
            foreach (var id in referenced) changed |= catalog.RetiredMetadata.Remove(id);
            // Persist retirement before any move so crash recovery retains the grace period.
            if (changed) { AtomicJson(CatalogPath, catalog); _cached = null; }
            retired = catalog.RetiredMetadata.Where(p => now - p.Value >= TimeSpan.FromHours(1)).Select(p => p.Key).ToArray();
            foreach (var id in retired) DetachGenerated("metadata", id);
        }
        foreach (var id in retired) GeneratedTrash.Purge(paths.Root, "metadata", id);
        if (retired.Length > 0) lock (_gate)
        {
            var catalog = Current().Copy();
            foreach (var id in retired) catalog.RetiredMetadata.Remove(id);
            AtomicJson(CatalogPath, catalog); _cached = null;
        }
    }
}
