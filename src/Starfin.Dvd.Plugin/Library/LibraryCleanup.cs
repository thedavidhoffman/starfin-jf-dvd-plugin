using Starfin.Dvd.Plugin.Import;
using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Playback;
using Microsoft.Extensions.Hosting;

namespace Starfin.Dvd.Plugin.Library;

public sealed class LibraryCleanup(LibraryStore libraries, ArtworkStore artwork, OperationLog log, MetadataStore metadata, DvdBookmarkStore? bookmarks = null) : BackgroundService
{
    private readonly object gate = new();
    private readonly SemaphoreSlim requested = new(0, 1);
    public void Request() { if (requested.CurrentCount == 0) { try { requested.Release(); } catch (SemaphoreFullException) { } } }
    public void Reconcile()
    {
        lock (gate)
        {
            Attempt("Artwork maintenance", artwork.Reconcile);
            Attempt("Detached generated files", libraries.PurgeDetached);
            foreach (var job in libraries.Read().PendingDeletions)
            {
                // Do not let broken artwork settings strand large DVD assets.
                // Keep the job until both independently retryable halves succeed.
                bool artworkDone = Attempt("Library artwork", () => artwork.DeleteRemovedLibrary(job.LibraryId), job.LibraryId, job.Name);
                bool dataDone = Attempt("Library generated data", () => libraries.DeleteLibraryData(job.LibraryId), job.LibraryId, job.Name);
                if (artworkDone && dataDone && Attempt("Library completion", () => libraries.CompleteDeletion(job.LibraryId), job.LibraryId, job.Name))
                {
                    log.Write("INFO", "Removed library and unshared generated assets/metadata; source ISO files preserved.", library: job.LibraryId, libraryName: job.Name);
                }
            }
            Attempt("Retired metadata", () => libraries.ReconcileRetiredMetadata(DateTimeOffset.UtcNow));
            Attempt("DVD bookmarks", () => bookmarks?.Reconcile(libraries.Read()));
            foreach (var id in libraries.Read().Libraries.SelectMany(l => l.Discs).Where(d => d.MetadataId.HasValue)
                .Select(d => d.MetadataId!.Value).Distinct()) Attempt("Title artwork " + id, () => metadata.PruneArtwork(id));
        }
    }
    private bool Attempt(string operation, Action action, Guid? library = null, string? libraryName = null)
    {
        try { action(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        { log.Write("WARN", operation + " cleanup will retry: " + e.Message, library: library, libraryName: libraryName); return false; }
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Reconcile(); }
            catch (Exception e) { log.Write("WARN", "Library cleanup maintenance will retry: " + e.Message); }
            try { await requested.WaitAsync(TimeSpan.FromMinutes(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
