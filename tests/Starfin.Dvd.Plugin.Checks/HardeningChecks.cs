using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Playback;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Configuration;
using Starfin.Dvd.Plugin.Import;

static class HardeningChecks
{
    public static async Task Run(IServiceProvider services)
    {
        int count = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); count++; }
        string root = Path.GetFullPath("artifacts/hardening-checks/" + Guid.NewGuid().ToString("N"));
        var paths = new ImportPaths(root, root + "-scratch");
        Guid disc = Guid.NewGuid();
        CatalogSnapshotsAndProjectionCache(paths, root, disc, Check);
        await MetadataLocksSerializeOnlyTheSameLibrary(Check);
        var artwork = ArtworkRetirementHonorsGracePeriod(paths, Check);
        await RepublishedArtworkSurvivesConcurrentPruning(artwork.Metadata, artwork.Value, artwork.Posters, Check);
        MediaCleanupPreservesActivePlayback(root, Check);
        ReaderDiscoveryRetainsWarmCacheUntilRefreshCompletes(services, root, Check);
        FailedSessionsReleaseCapacityAndCannotExtendRetention(services, disc, Check);
        Console.WriteLine($"Passed {count} hardening checks. Isolated data: {root}");
    }

    private static void CatalogSnapshotsAndProjectionCache(ImportPaths paths, string root, Guid disc, Action<bool, string> Check)
    {
        var store = new LibraryStore(paths);
        Guid library = Guid.NewGuid();
        string manifest = $"discs/{disc:N}/{Guid.NewGuid():N}/manifest.json";
        string absolute = store.ResolveDataFile(manifest);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        ImportFixture.Write(absolute, """{"disc":{"menuAssets":[],"sourceBytes":0},"assets":[]}""");
        store.Update(c => c.Libraries.Add(new() { Id = library, Name = "Test", Path = root,
            Discs = [new() { Id = disc, Name = "Disc", RelativePath = "disc.iso", State = "ready", ManifestPath = manifest }] }));
        var detached = store.Read(); detached.Libraries[0].Discs[0].Name = "Changed";
        Check(store.FindDisc(disc)!.Value.Disc.Name == "Disc", "Catalog snapshots must be detached");
        var found = store.FindDisc(disc)!.Value; found.Disc.State = "missing";
        Check(store.FindDisc(disc)!.Value.Disc.State == "ready", "Indexed lookup must be detached");
        var provider = new ScannedDiscProvider(store, NullLogger<ScannedDiscProvider>.Instance);
        var first = provider.Find(disc.ToString());
        Check(first is not null && ReferenceEquals(first, provider.Find(disc.ToString())), "Immutable manifests are reused");
        store.Update(c => c.Libraries[0].Discs[0].Name = "Renamed");
        Check(provider.Find(disc.ToString())?.Name == "Renamed", "Catalog writes invalidate cached projections");
        var external = store.Read(); external.Libraries[0].Discs[0].State = "missing";
        LibraryStore.AtomicJson(Path.Combine(root, "libraries.json"), external);
        Check(!provider.IsAvailable(disc.ToString()) && provider.Find(disc.ToString()) is null, "External catalog changes withdraw missing discs");
    }

    private static async Task MetadataLocksSerializeOnlyTheSameLibrary(Action<bool, string> Check)
    {
        var locks = new MetadataLocks();
        Guid one = Guid.NewGuid();
        using var lease = await locks.AcquireAsync(one, default);
        var waiting = locks.AcquireAsync(one, default);
        Check(!waiting.IsCompleted, "Same library waits for current metadata work");
        using (await locks.AcquireAsync(Guid.NewGuid(), default).WaitAsync(TimeSpan.FromSeconds(2)))
            Check(!waiting.IsCompleted, "Unrelated library proceeds independently");
        using (var cancelled = new CancellationTokenSource())
        {
            var task = locks.AcquireAsync(one, cancelled.Token); cancelled.Cancel();
            try { await task; throw new Exception("Cancelled waiter acquired lock"); }
            catch (OperationCanceledException) { Check(true, "Cancelled metadata lock waiter is released"); }
        }
        lease.Dispose(); lease.Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(2))).Dispose();
        using (await locks.AcquireAsync(one, default).WaitAsync(TimeSpan.FromSeconds(2))) Check(true, "Metadata lock can be reacquired after disposal");
    }

    private static (MetadataStore Metadata, DvdMetadata Value, string Posters) ArtworkRetirementHonorsGracePeriod(ImportPaths paths, Action<bool, string> Check)
    {
        var metadata = new MetadataStore(paths);
        var value = new DvdMetadata { Id = Guid.NewGuid(), PosterFile = "poster-current.jpg" };
        string posters = metadata.DirectoryFor(value.Id); Directory.CreateDirectory(posters);
        foreach (string name in new[] { "poster-current.jpg", "poster-old.jpg", "poster-new.jpg", "unrelated.txt" })
            File.WriteAllText(Path.Combine(posters, name), "fixture");
        foreach (string name in new[] { "poster-current.jpg", "poster-old.jpg", "unrelated.txt" })
            File.SetLastWriteTimeUtc(Path.Combine(posters, name), DateTime.UtcNow.AddHours(-2));
        metadata.Save(value);
        Check(File.Exists(Path.Combine(posters, "poster-old.jpg")), "Old files receive a full grace period when first retired");
        value.PosterFile = "poster-old.jpg"; metadata.Save(value);
        Check(!metadata.Read(value.Id)!.RetiredArtwork.ContainsKey("poster-old.jpg"), "Reused artwork is no longer retired");
        value.PosterFile = "poster-current.jpg"; metadata.Save(value);
        metadata.PruneArtwork(value.Id, DateTimeOffset.UtcNow.AddMinutes(61));
        Check(!File.Exists(Path.Combine(posters, "poster-old.jpg")), "Retired posters are collected after the grace period");
        Check(File.Exists(Path.Combine(posters, "poster-current.jpg"))
            && File.Exists(Path.Combine(posters, "unrelated.txt")), "Current posters, grace period and unrelated files survive");
        return (metadata, value, posters);
    }

    private static async Task RepublishedArtworkSurvivesConcurrentPruning(MetadataStore metadata, DvdMetadata value, string posters, Action<bool, string> Check)
    {
        // Reuse a hash-identical image whose retirement already expired. Block a
        // queued prune at the actual store gate while publication revives it.
        string reused = Path.Combine(posters, "poster-reused.jpg"), temporary = Path.Combine(posters, "pending.fixture");
        File.WriteAllText(reused, "same bytes"); File.WriteAllText(temporary, "same bytes");
        value.RetiredArtwork["poster-reused.jpg"] = DateTimeOffset.UtcNow.AddHours(-2);
        LibraryStore.AtomicJson(Path.Combine(posters, "metadata.json"), value);
        object metadataGate = typeof(MetadataStore).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(metadata)!;
        Task prune;
        using (var entered = new ManualResetEventSlim())
        {
            lock (metadataGate)
            {
                prune = Task.Run(() => { entered.Set(); metadata.PruneArtwork(value.Id); });
                Check(entered.Wait(TimeSpan.FromSeconds(5)), "Concurrent prune reaches publication barrier");
                metadata.PublishArtwork(value, temporary, "poster-reused.jpg", "Poster", "image/jpeg", "fixture");
            }
            await prune.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check(metadata.Read(value.Id)!.PosterFile == "poster-reused.jpg" && File.Exists(reused), "Concurrent retirement cannot remove republished artwork");
        Check(!metadata.Read(value.Id)!.RetiredArtwork.ContainsKey("poster-reused.jpg"), "Publication cancels expired retirement");
        File.Delete(reused); // A prior prune may win before publication starts.
        metadata.PublishArtwork(value, temporary, "poster-reused.jpg", "Poster", "image/jpeg", "fixture");
        Check(File.Exists(reused), "Publication recreates image when pruning won first");
        File.WriteAllText(temporary, "new bytes");
        using (var locked = new FileStream(Path.Combine(posters, "metadata.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { metadata.PublishArtwork(value, temporary, "poster-failed.jpg", "Poster", "image/jpeg", "fixture"); throw new Exception("Publication unexpectedly succeeded"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Check(true, "Locked metadata prevents artwork publication"); }
        }
        Check(value.PosterFile == "poster-reused.jpg" && metadata.Read(value.Id)!.PosterFile == "poster-reused.jpg", "Failed publication preserves saved and caller references");
    }

    private static void MediaCleanupPreservesActivePlayback(string root, Action<bool, string> Check)
    {
        string media = Path.Combine(root, "media"); Guid active = Guid.NewGuid(), old = Guid.NewGuid();
        string activePath = Path.Combine(media, active.ToString("N")), oldPath = Path.Combine(media, old.ToString("N"));
        Directory.CreateDirectory(activePath); Directory.CreateDirectory(oldPath);
        var obsolete = new Dictionary<string, DateTimeOffset>();
        DvdSessionMedia.Prune(media, active, obsolete, _ => throw new Exception("Unexpected cleanup failure"));
        Check(Directory.Exists(oldPath), "Interrupted media has in-flight grace period");
        obsolete[oldPath] = DateTimeOffset.UtcNow.AddMinutes(-2);
        DvdSessionMedia.Prune(media, active, obsolete, _ => throw new Exception("Unexpected cleanup failure"));
        Check(!Directory.Exists(oldPath) && Directory.Exists(activePath), "Only obsolete playback directories are collected");
        File.WriteAllText(Path.Combine(activePath, "index.m3u8"), "#EXTM3U");
        Check(DvdSessionMedia.Read(activePath, "index.m3u8").Mime == "application/vnd.apple.mpegurl", "Playlist remains readable");
        try { DvdSessionMedia.Read(activePath, "../libraries.json"); throw new Exception("Traversal accepted"); }
        catch (PlaybackException) { Check(true, "Media traversal is rejected"); }
    }

    private static void ReaderDiscoveryRetainsWarmCacheUntilRefreshCompletes(IServiceProvider services, string root, Action<bool, string> Check)
    {
        var discovery = new DvdFfmpegDiscovery(services.GetRequiredService<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(),
            services.GetRequiredService<IHostApplicationLifetime>());
        void Set(string name, object value) => typeof(DvdFfmpegDiscovery).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(discovery, value);
        string reader = Path.Combine(root, "reader.fixture"); File.WriteAllText(reader, "fixture");
        var ready = new DvdReaderStatus("ready", reader, "fixture");
        Set("_pending", Task.FromResult(ready)); Set("_expires", DateTimeOffset.MinValue);
        Check(discovery.GetStatus() == ready, "Expiry starts refresh without losing working reader");
        // Replace the probe with a controlled in-flight task to exercise warm-cache behavior deterministically.
        Set("_pending", new TaskCompletionSource<DvdReaderStatus>().Task);
        Check(discovery.GetStatus() == ready, "Pending refresh retains reader");
        Set("_pending", Task.FromResult(new DvdReaderStatus("unavailable", null, "fixture")));
        Set("_expires", DateTimeOffset.UtcNow.AddMinutes(1));
        Check(discovery.GetStatus().State == "unavailable", "Failed completed refresh withdraws stale reader");
    }

    private static void FailedSessionsReleaseCapacityAndCannotExtendRetention(IServiceProvider services, Guid disc, Action<bool, string> Check)
    {
        // Seed session state without launching a DVD/helper: failure and heartbeat cleanup
        // must not require a playable ISO or keep terminal sessions alive indefinitely.
        var manager = services.GetRequiredService<DvdSessionManager>();
        var managerType = typeof(DvdSessionManager);
        var sessionType = managerType.GetNestedType("Session", BindingFlags.NonPublic)!;
        var registry = (System.Collections.IDictionary)managerType.GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
        Guid sessionId = Guid.NewGuid();
        string sessionPath = Path.Combine(services.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().TempDirectory,
            "starfin-dvd-sessions", sessionId.ToString("N"));
        var session = Activator.CreateInstance(sessionType, sessionId, "fixture", disc.ToString(), sessionPath)!;
        registry.Add(sessionId, session);
        try
        {
            managerType.GetMethod("Fail", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(manager, [session, "fixture failure"]);
            Check((bool)sessionType.GetField("ResourcesReleased")!.GetValue(session)!, "Failed session releases active capacity immediately");
            var expired = DateTimeOffset.UtcNow.AddMinutes(-3);
            sessionType.GetField("TerminalSince")!.SetValue(session, expired);
            managerType.GetMethod("Touch", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(manager, [session]);
            Check((DateTimeOffset)sessionType.GetField("TerminalSince")!.GetValue(session)! == expired, "Heartbeat cannot extend terminal retention");
            managerType.GetMethod("SafeSweep", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(manager, null);
            Check(!registry.Contains(sessionId), "Maintenance retires terminal session despite heartbeat");
        }
        finally { registry.Remove(sessionId); }
    }
}
