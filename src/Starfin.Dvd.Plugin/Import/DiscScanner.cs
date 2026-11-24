using Starfin.Dvd.Plugin.Configuration;
using Starfin.Dvd.Plugin.Library;
namespace Starfin.Dvd.Plugin.Import;

/// <summary>Processes one source; scheduling and missing-file reconciliation belong to LibraryScanner.</summary>
internal sealed class DiscScanner(LibraryStore store, ImportPaths paths, OperationLog log,
    DvdEncodingSettings? encodingSettings, Action<Func<ScanStatus, ScanStatus>> status)
{
    private readonly ScanGenerations generations = new(store, paths, log);
    public async Task ProcessAsync(LibraryRecord library, string file, string ffmpeg, CancellationToken token)
    {
        string relative = Path.GetRelativePath(library.Path, file);
        var disc = store.Read().Libraries.Single(x => x.Id == library.Id).Discs
            .FirstOrDefault(x => string.Equals(x.RelativePath, relative, ImportPaths.PathComparison))
            ?? new DiscRecord { Id = Guid.NewGuid(), RelativePath = relative, Name = Path.GetFileNameWithoutExtension(file) };
        status(s => s with { DiscId = disc.Id, DiscName = disc.Name, Stage = "Scanning disc" });
        log.Write("INFO", "Scanning disc " + relative, library.Id, disc.Id, disc.Name, library.Name);
        void Persist() => store.Update(c =>
        {
            var discs = c.Libraries.Single(x => x.Id == library.Id).Discs;
            int index = discs.FindIndex(x => x.Id == disc.Id);
            if (index >= 0 && discs[index].MetadataId is not null)
            { disc.MetadataId = discs[index].MetadataId; disc.DiscNumber = discs[index].DiscNumber; disc.SideNumber = discs[index].SideNumber; }
            if (index < 0) discs.Add(disc); else discs[index] = disc;
        });
        try
        {
            using var source = new ScanSource(file);
            long size = source.Bytes;
            DateTime modified = source.ModifiedUtc;
            ImportedDiscManifest? previous = null;
            bool reuseMedia = disc.State is "ready" or "missing" && disc.SourceBytes == size && disc.SourceModifiedUtc == modified
                && disc.ProcessingProfile == MenuAssetProcessor.Profile && TryReadPublished(disc, out previous);
            if (reuseMedia && disc.NavigationProfile == NativeNavigationProfile.Profile)
            {
                token.ThrowIfCancellationRequested();
                source.Verify();
                disc.State = "ready"; disc.Error = null; Persist();
                status(s => s with { Processed = s.Processed + 1, Skipped = s.Skipped + 1 });
                log.Write("INFO", "Disc unchanged; skipping", library.Id, disc.Id, disc.Name, library.Name);
                generations.Cleanup(disc);
                return;
            }
            disc.State = "scanning"; disc.Error = null; Persist();
            void Progress(string message)
            {
                if (!DvdEncodingLog.IsDiagnostic(message)) status(s => s with { Stage = message });
                log.Write(message.StartsWith("Asset failed", StringComparison.Ordinal) ? "ERROR" : "INFO", message, library.Id, disc.Id, disc.Name, library.Name);
            }
            using var generation = new ScanGeneration(paths, disc.Id, generations.Clean);
            string staging = generation.Staging, scratch = generation.Scratch;
            DiscManifest manifest;
            if (reuseMedia)
            {
                Progress("Updating menu navigation; reusing unchanged images and videos");
                manifest = previous!.Disc;
                await generation.CopyAssetsAsync(previous, Path.GetDirectoryName(store.ResolveDataFile(disc.ManifestPath!))!, token).ConfigureAwait(false);
            }
            else
            {
                using var inspector = new DiscInspector(file);
                manifest = inspector.Inspect(cancellationToken: token, progress: Progress);
                Progress("Reading menu video through native DVD reader");
                string helper = Path.Combine(Path.GetDirectoryName(typeof(LibraryScanner).Assembly.Location)!, "dvdnav",
                    OperatingSystem.IsWindows() ? "Starfin.Dvd.NativeHost.exe" : "Starfin.Dvd.NativeHost");
                await using var extraction = new NativeMenuExtraction(helper, file, scratch);
                var encoding = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, encodingSettings?.Snapshot() ?? new(), false, token, log: Progress).ConfigureAwait(false);
                int failures = await MenuAssetProcessor.ExportAsync(inspector, manifest, staging, scratch, ffmpeg, Progress, token,
                    extraction.ExtractAsync, encoding: encoding).ConfigureAwait(false);
                if (failures != 0) throw new IOException($"{failures} menu assets failed conversion. Previous results retained; see log.");
            }
            Progress("Preparing native DVD session assets");
            token.ThrowIfCancellationRequested();
            var assets = await generation.InventoryAsync(token).ConfigureAwait(false);
            var imported = new ImportedDiscManifest
            {
                SchemaVersion = "starfin-dvd-import/1", Id = disc.Id, LibraryId = library.Id, Name = disc.Name,
                ProcessingProfile = MenuAssetProcessor.Profile, GeneratedUtc = DateTimeOffset.UtcNow,
                NavigationProfile = NativeNavigationProfile.Profile, Disc = manifest, Assets = assets
            };
            generation.Publish(imported, source, manifestPath =>
            {
                disc.ManifestPath = manifestPath;
                disc.SourceBytes = size; disc.SourceModifiedUtc = modified; disc.IfoSha256 = manifest.IfoSha256;
                disc.ProcessingProfile = MenuAssetProcessor.Profile;
                disc.NavigationProfile = NativeNavigationProfile.Profile; disc.NavigationStatus = "session-required";
                disc.State = "ready"; disc.Error = null; disc.CompletedUtc = DateTimeOffset.UtcNow;
                Persist();
            }, token);
            status(s => s with { Processed = s.Processed + 1, Imported = s.Imported + 1 });
            log.Write("INFO", $"Disc scan complete; {assets.Count} assets", library.Id, disc.Id, disc.Name, library.Name);
            generations.Cleanup(disc);
        }
        catch (OperationCanceledException)
        {
            MarkFailure("cancelled", "Scan cancelled; previous results retained.");
            throw;
        }
        catch (Exception e)
        {
            MarkFailure("failed", e.Message);
            status(s => s with { Processed = s.Processed + 1, Failed = s.Failed + 1 });
            log.Write("ERROR", "Disc scan failed: " + e.Message, library.Id, disc.Id, disc.Name, library.Name);
        }

        void MarkFailure(string state, string message)
        {
            // Reload to preserve the last committed generation if publishing the new one failed.
            disc = store.Read().Libraries.Single(x => x.Id == library.Id).Discs.FirstOrDefault(x => x.Id == disc.Id) ?? disc;
            disc.State = state; disc.Error = message;
            Persist();
            if (state == "cancelled") log.Write("WARN", message, library.Id, disc.Id, disc.Name, library.Name);
        }
    }

    private bool TryReadPublished(DiscRecord disc, out ImportedDiscManifest? manifest)
    {
        manifest = null;
        if (disc.ManifestPath is null) return false;
        try
        {
            manifest = ImportedDiscManifest.Read(store.ResolveDataFile(disc.ManifestPath), verifyFiles: true);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            log.Write("WARN", "Published generation cannot be reused; rebuilding: " + e.Message, disc: disc.Id, name: disc.Name);
            return false;
        }
    }
}
