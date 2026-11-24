using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;
using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class ResumeChecks
{
    public static async Task Run(HttpClient client, IServiceProvider services)
    {
        int count = 0;
        void Check(bool value, string reason) { if (!value) throw new Exception(reason); count++; }
        var store = services.GetRequiredService<DvdBookmarkStore>();
        var paths = services.GetRequiredService<ImportPaths>();
        var libraries = services.GetRequiredService<LibraryStore>();
        var provider = services.GetRequiredService<ScannedDiscProvider>();
        Guid user = Guid.NewGuid(), other = Guid.NewGuid(), id = Guid.NewGuid(), library = Guid.NewGuid(), session = Guid.NewGuid(), playback = Guid.NewGuid();
        string source = Path.Combine(paths.Root, "resume-fixture.iso"); Directory.CreateDirectory(paths.Root); File.WriteAllText(source, "isolated fixture");
        var changed = File.GetLastWriteTimeUtc(source);
        string manifestPath = $"discs/{id:N}/{Guid.NewGuid():N}/manifest.json";
        string absolute = libraries.ResolveDataFile(manifestPath); Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        ImportFixture.Write(absolute, JsonSerializer.Serialize(new { assets = Array.Empty<object>(), disc = new { sourceBytes = new FileInfo(source).Length, menuAssets = Array.Empty<object>() } }));
        libraries.Update(c => c.Libraries.Add(new LibraryRecord { Id = library, Name = "Resume fixture", Path = paths.Root,
            Discs = [new DiscRecord { Id = id, Name = "Disc", RelativePath = Path.GetFileName(source), ManifestPath = manifestPath, State = "ready", SourceModifiedUtc = changed }] }));
        var disc = provider.Find(id.ToString("D"))!;
        var (bytes, checkpoint) = CreateValidCheckpoint();
        try
        {
            Check(store.Summary(user, disc) == null, "Missing bookmark");
            store.Claim(user, id, session, playback, false);
            Check(store.Save(user, disc, session, playback, checkpoint, true), "Save owned checkpoint");
            Check(store.Summary(user, disc)?.PositionSeconds == 3271.3, "Title position saved independently of stream position");
            Check(store.Summary(other, disc) == null && store.Load(Guid.Empty, disc) == null, "User isolation and no anonymous bookmark");
            var restarted = new DvdBookmarkStore(paths, services.GetRequiredService<OperationLog>());
            Check(restarted.Load(user, disc).HasValue, "Bookmark survives store/server restart");
            Guid newer = Guid.NewGuid(), newerPlayback = Guid.NewGuid();
            store.Claim(user, id, newer, newerPlayback, true);
            Check(!store.Save(user, disc, session, playback, checkpoint, true), "Older session cannot overwrite newer playback");
            store.Clear(user, id, session); Check(store.Summary(user, disc) != null, "Old completion cannot erase new bookmark");
            store.Claim(user, id, newer, newerPlayback, false); Check(store.Summary(user, disc) == null, "Successful new playback clears previous content");
            Check(store.Save(user, disc, newer, newerPlayback, checkpoint, true), "New owner saves progress");
            client.DefaultRequestHeaders.Add("X-Test-User", user.ToString("D"));
            using (var response = await client.GetAsync($"/jellyfin/Starfin/Dvd/Libraries/{library}"))
            {
                Check(response.Headers.CacheControl?.NoStore == true, "Personal library response cannot be shared from cache");
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var resume = json.RootElement.GetProperty("titles")[0].GetProperty("userData").GetProperty("resume");
                Check(resume.GetProperty("titleNumber").GetInt32() == 5 && !resume.TryGetProperty("checkpoint", out _), "HTTP exposes only public resume summary");
            }
            client.DefaultRequestHeaders.Remove("X-Test-User");client.DefaultRequestHeaders.Add("X-Test-User", other.ToString("D"));
            using (var json = JsonDocument.Parse(await client.GetStringAsync($"/jellyfin/Starfin/Dvd/Libraries/{library}")))
                Check(json.RootElement.GetProperty("titles")[0].GetProperty("userData").GetProperty("resume").ValueKind == JsonValueKind.Null, "Other user receives explicit null resume");
            File.SetLastWriteTimeUtc(source, changed.AddSeconds(2)); Check(store.Load(user, disc) == null, "Changed source rejects checkpoint");
            File.SetLastWriteTimeUtc(source, changed);
            bytes[20] ^= 1;
            var damaged = JsonSerializer.SerializeToElement(new { Version = 1, Native = bytes, TitleNumber = 5, PgcPositionSeconds = 1 });
            Check(!store.Save(user, disc, newer, newerPlayback, damaged, true), "Corrupt native checkpoint rejected before helper launch");
            Check(store.Summary(user, disc)?.PositionSeconds == 3271.3, "Rejected save preserves last valid progress");
            store.Clear(user, id); Check(store.Summary(user, disc) == null && !store.Save(user, disc, newer, newerPlayback, checkpoint, true), "Start over clears and invalidates prior writer");
            store.Claim(user, id, session, playback, false);store.Save(user, disc, session, playback, checkpoint, true);
            var manager = services.GetRequiredService<DvdSessionManager>();
            NaturalCompletionClearsBookmark(manager, store, disc, paths, user, id, session, Check);
            await ResumeConcurrencyChecks.Run(manager, store, disc, checkpoint, paths, user);
            store.Claim(user, id, session, playback, false);store.Save(user, disc, session, playback, checkpoint, true);
            libraries.Update(c => c.Libraries.RemoveAll(l => l.Id == library));store.Reconcile(libraries.Read());
            Check(store.Summary(user, disc) == null && File.Exists(source), "Removing library deletes bookmarks, preserves ISO");
        }
        finally { client.DefaultRequestHeaders.Remove("X-Test-User"); libraries.Update(c => c.Libraries.RemoveAll(l => l.Id == library)); }
        Console.WriteLine($"Resume checks passed: {count}");
    }

    // The checksum must be valid so rejection tests exercise ownership/source validation first.
    private static (byte[] Bytes, JsonElement Checkpoint) CreateValidCheckpoint()
    {
        byte[] bytes = new byte[480]; BinaryPrimitives.WriteUInt32LittleEndian(bytes, 0x53464456); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 1);
        uint hash = 2166136261; for (int i = 0; i < 476; i++) hash = unchecked((hash ^ bytes[i]) * 16777619);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(476), hash);
        var checkpoint = JsonSerializer.SerializeToElement(new { Version = 1, Native = bytes, Menu = (byte[]?)null, TitleNumber = 5, PgcPositionSeconds = 3271.3 });
        return (bytes, checkpoint);
    }

    private static void NaturalCompletionClearsBookmark(DvdSessionManager manager, DvdBookmarkStore store,
        DvdDisc disc, ImportPaths paths, Guid user, Guid id, Guid session, Action<bool, string> Check)
    {
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var type = typeof(DvdSessionManager);var sessionType = type.GetNestedType("Session", System.Reflection.BindingFlags.NonPublic)!;
        var live = Activator.CreateInstance(sessionType, session, "fixture", id.ToString("D"), Path.Combine(paths.Scratch, session.ToString("N")))!;
        sessionType.GetField("UserId")!.SetValue(live, user);sessionType.GetField("Disc")!.SetValue(live, disc);
        sessionType.GetField("NaturalCompletion")!.SetValue(live, true);
        var registry = (System.Collections.IDictionary)type.GetField("sessions", flags)!.GetValue(manager)!;
        registry.Add(session, live);
        try
        {
            type.GetMethod("ApplyNativeEvent", flags)!.Invoke(manager, [live, JsonSerializer.SerializeToElement(new { state = "stopped", generation = 1 })]);
            Check(store.Summary(user, disc) == null, "Natural DVD completion clears progress before releasing writer ownership");
        }
        finally { registry.Remove(session); }
    }
}
