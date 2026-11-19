using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class DurationChecks
{
    public static async Task Run(HttpClient client, IServiceProvider services)
    {
        int count = 0;
        void Check(bool value, string why) { if (!value) throw new Exception(why); count++; }
        var manager = services.GetRequiredService<DvdSessionManager>();
        var type = typeof(DvdSessionManager);
        var sessionType = type.GetNestedType("Session", BindingFlags.NonPublic)!;
        var registry = (IDictionary)type.GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
        var apply = type.GetMethod("ApplyNativeEvent", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Guid id = Guid.NewGuid(), discId = Guid.NewGuid(), playback = Guid.NewGuid();
        string owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("duration-check")));
        var session = Activator.CreateInstance(sessionType, id, owner, discId.ToString("D"),
            Path.Combine(services.GetRequiredService<MediaBrowser.Common.Configuration.IApplicationPaths>().TempDirectory, "starfin-dvd-sessions", id.ToString("N")))!;
        void Set(string key, object? value) => sessionType.GetField(key)!.SetValue(session, value);
        const string manifest = """{"disc":{"titles":[{"number":2,"titleSet":1,"pgcs":[3],"linearDurationSeconds":6120}]}}""";
        void Manifest(string json) => Set("Disc", new DvdDisc(discId.ToString("D"), "Fixture", "", default, true, "fixture", JsonSerializer.Deserialize<JsonElement>(json), _ => null));
        void Event(string state, Guid? pid, long generation = 1, int title = 2, int titleSet = 1, int pgc = 3, int domain = 2, int chapter = 1)
        {
            var node = new JsonObject { ["state"] = state, ["generation"] = generation, ["title"] = title,
                ["titleSet"] = titleSet, ["pgc"] = pgc, ["domain"] = domain, ["chapter"] = chapter };
            if (pid.HasValue) node["playbackId"] = pid.Value;
            apply.Invoke(manager, [session, JsonSerializer.Deserialize<JsonElement>(node.ToJsonString())]);
        }
        async Task<JsonElement> Snapshot()
        {
            using var response = await client.GetAsync($"/jellyfin/Starfin/Dvd/Discs/{discId}/Sessions/{id}");
            response.EnsureSuccessStatusCode();
            return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
        }
        async Task Duration(double? expected, string why)
        {
            var snapshot = await Snapshot();
            var actual = snapshot.GetProperty("playback").GetProperty("durationSeconds");
            Check(expected is null ? actual.ValueKind == JsonValueKind.Null : actual.GetDouble() == expected, why);
        }
        var store = services.GetRequiredService<LibraryStore>();
        Guid libraryId = Guid.NewGuid();
        store.Update(c => c.Libraries.Add(new() { Id = libraryId, Name = "Duration fixture", Path = services.GetRequiredService<ImportPaths>().Root,
            Discs = [new() { Id = discId, Name = "Fixture", State = "ready", ManifestPath = "fixture-only.json" }] }));
        Manifest(manifest); Set("NativeGeneration", 1L); registry.Add(id, session);
        client.DefaultRequestHeaders.Add("X-Test-User", "duration-check");
        try
        {
            Event("preparingPlayback", playback);
            await Duration(6120, "Exact native title coordinates publish full runtime via HTTP");
            Event("playing", playback); await Duration(6120, "Playing event retains duration without timing data changes");
            Event("awaitingCompletion", playback); await Duration(6120, "Encoder completion retains runtime until viewer completion");
            var snapshot = await Snapshot();
            Check(snapshot.GetProperty("capabilities").GetProperty("subtitles").GetBoolean(), "Session advertises DVD-menu-controlled subtitle burn-in");
            Check(!snapshot.GetProperty("capabilities").GetProperty("titleTimeline").GetBoolean()
                && !snapshot.GetProperty("playback").GetProperty("canSeek").GetBoolean(), "Duration does not enable timeline or seeking");
            Event("preparingPlayback", Guid.NewGuid(), chapter: 4); await Duration(6120, "Chapter entry reports full runtime");
            foreach (var coords in new[] { (9, 1, 3, 2), (2, 9, 3, 2), (2, 1, 9, 2), (2, 1, 3, 1), (0, 1, 3, 2) })
            {
                Event("preparingPlayback", Guid.NewGuid(), title: coords.Item1, titleSet: coords.Item2, pgc: coords.Item3, domain: coords.Item4);
                await Duration(null, "Mismatched or menu coordinates have explicit null duration: " + coords);
            }
            apply.Invoke(manager, [session, JsonSerializer.SerializeToElement(new
                { state = "preparingPlayback", generation = 1, playbackId = Guid.NewGuid() })]);
            await Duration(null, "Helper events without optional title coordinates remain playable");
            foreach (string json in new[] {
                "{}", """{"disc":{"titles":[]}}""",
                manifest.Replace("6120", "null"), manifest.Replace("6120", "0"), manifest.Replace("6120", "-1"),
                manifest.Replace("6120", "\"invalid\""), manifest.Replace("6120", "1e999"),
                manifest.Replace("[3]", "[3,4]"), manifest.Replace("[3]", "[]"), manifest.Replace("[3]", "\"invalid\""),
                """{"disc":{"titles":[{"number":2,"titleSet":1,"pgcs":[3]}]}}""",
                """{"disc":{"titles":[{"number":2,"titleSet":1,"pgcs":[3],"linearDurationSeconds":6120},{"number":2,"titleSet":1,"pgcs":[3],"linearDurationSeconds":6120}]}}"""
            })
            {
                Manifest(json); Event("preparingPlayback", Guid.NewGuid());
                await Duration(null, "Missing, malformed or ambiguous manifest does not fail playback");
            }
            Manifest(manifest); Event("preparingPlayback", playback);
            Set("NativeGeneration", 2L);
            Event("preparingPlayback", Guid.NewGuid(), generation: 1, title: 9);
            await Duration(6120, "Old generation cannot replace current duration");
            Check((await Snapshot()).GetProperty("playback").GetProperty("playbackId").GetGuid() == playback, "Old generation cannot replace playback identity");
            Event("starting", null, generation: 2);
            Check(sessionType.GetField("DurationSeconds")!.GetValue(session) is null, "Navigation clears duration");
            Event("playing", Guid.NewGuid(), generation: 2);
            await Duration(null, "Replacement playback never inherits prior duration");
            Event("preparingPlayback", Guid.NewGuid(), generation: 2);
            Event("stopped", null, generation: 1);
            await Duration(6120, "Stale terminal event cannot clear active timing");
            void Raw(object value) => apply.Invoke(manager, [session, JsonSerializer.SerializeToElement(value)]);
            Raw(new { state = "menu", generation = 2 });
            var initialMenu = await Snapshot();
            Check(initialMenu.GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null, "Inactive timer explicitly null over HTTP");
            Guid timerId = Guid.NewGuid(); var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
            var timing = new { timerId, expiresUtc = deadline };
            Raw(new { state = "menu", generation = 2, automaticContinuation = timing });
            var scheduled = await Snapshot(); var polled = await Snapshot();
            Check(scheduled.GetProperty("revision").GetInt64() > initialMenu.GetProperty("revision").GetInt64(), "Scheduling publishes a new revision");
            Check(scheduled.GetProperty("revision").GetInt64() == polled.GetProperty("revision").GetInt64(), "Polling clock does not increment revision");
            Check(polled.GetProperty("automaticContinuation").GetProperty("timerId").GetGuid() == timerId &&
                polled.GetProperty("automaticContinuation").GetProperty("expiresUtc").GetDateTimeOffset() == deadline, "Polling preserves timer identity/deadline");
            Check(polled.GetProperty("serverTimeUtc").GetDateTimeOffset() >= scheduled.GetProperty("serverTimeUtc").GetDateTimeOffset(), "Snapshot samples current server time");
            Raw(new { state = "starting", generation = 1 });
            Check((await Snapshot()).GetProperty("automaticContinuation").GetProperty("timerId").GetGuid() == timerId, "Stale events cannot clear timer");
            Raw(new { state = "starting", generation = 2 });
            Check((await Snapshot()).GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null, "Continuation/navigation clears descriptor");
            Raw(new { state = "still", generation = 2, seconds = 5, expiresUtc = (DateTimeOffset?)deadline });
            var finite = await Snapshot();
            Check(finite.GetProperty("still").GetProperty("seconds").GetInt32() == 5 && finite.GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null, "Finite still stays separate from menu timing");
            Raw(new { state = "still", generation = 2, seconds = 255, expiresUtc = (DateTimeOffset?)null });
            Check(sessionType.GetField("StillUntil")!.GetValue(session) is null, "Indefinite still keeps null deadline");
            Event("stopped", null, generation: 2);
            Check(sessionType.GetField("DurationSeconds")!.GetValue(session) is null, "Terminal state clears runtime");
        }
        finally
        {
            client.DefaultRequestHeaders.Remove("X-Test-User");
            registry.Remove(id);
            store.Update(c => c.Libraries.RemoveAll(l => l.Id == libraryId));
        }
        Console.WriteLine($"Passed {count} duration checks.");
    }
}
