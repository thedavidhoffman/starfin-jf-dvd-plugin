using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

/// <summary>Explicit ISO inputs only; all catalog/checkpoint/session writes use isolated test data.</summary>
static class ResumeSessionChecks
{
    public static async Task Run(HttpClient client, IServiceProvider services, string iso, string manifestFile)
    {
        int checks = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); checks++; }
        var libraries = services.GetRequiredService<LibraryStore>();
        var manager = services.GetRequiredService<DvdSessionManager>();
        typeof(DvdSessionManager).GetField("<HelperPath>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, Path.GetFullPath("src/Starfin.Dvd.NativeHost/bin/Release/net10.0/Starfin.Dvd.NativeHost.exe"));
        Guid disc = Guid.NewGuid(), library = Guid.NewGuid(), user = Guid.NewGuid();
        string relative = $"discs/{disc:N}/{Guid.NewGuid():N}/manifest.json", absolute = libraries.ResolveDataFile(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!); File.Copy(manifestFile, absolute);
        var source = new FileInfo(Path.GetFullPath(iso));
        libraries.Update(c => c.Libraries.Add(new LibraryRecord { Id = library, Name = "Isolated resume", Path = source.DirectoryName!,
            Discs = [new DiscRecord { Id = disc, Name = "Resume fixture", RelativePath = source.Name, ManifestPath = relative, State = "ready", SourceBytes = source.Length, SourceModifiedUtc = source.LastWriteTimeUtc }] }));
        client.DefaultRequestHeaders.Add("X-Test-User", user.ToString("D"));
        string route = $"/jellyfin/Starfin/Dvd/Discs/{disc}/Sessions";
        var opened = new List<Guid>();
        async Task<JsonElement> Json(HttpResponseMessage response)
        {
            string body = await response.Content.ReadAsStringAsync();
            Check(response.IsSuccessStatusCode, $"HTTP {response.StatusCode}: {body}");
            return JsonSerializer.Deserialize<JsonElement>(body);
        }
        async Task<(Guid Id, JsonElement Value)> Start(string mode)
        {
            Guid id = Guid.NewGuid();opened.Add(id);
            return (id, await Json(await client.PostAsJsonAsync(route, new { requestId = id, startMode = mode })));
        }
        async Task<JsonElement> Wait(Guid id, string state)
        {
            var until = DateTimeOffset.UtcNow.AddSeconds(40);
            while (DateTimeOffset.UtcNow < until)
            {
                var value = await Json(await client.GetAsync(route + "/" + id));
                if (value.GetProperty("state").GetString() == state) return value;
                if (value.GetProperty("state").GetString() == "failed") throw new Exception(value.ToString());
                await Task.Delay(200);
            }
            throw new TimeoutException(state);
        }
        async Task<JsonElement> Send(Guid id, object command) => await Json(await client.PostAsJsonAsync(route + "/" + id + "/Commands", command));
        async Task<JsonElement> Resume()
        {
            var listing = await Json(await client.GetAsync($"/jellyfin/Starfin/Dvd/Libraries/{library}"));
            return listing.GetProperty("titles")[0].GetProperty("userData").GetProperty("resume");
        }
        try
        {
            var first = await Start("normal");var menu = await Wait(first.Id, "menu");
            await Send(first.Id, new { requestId = Guid.NewGuid(), action = "button", revision = menu.GetProperty("revision").GetInt64(), button = 1 });
            var playing = await Wait(first.Id, "playing");Guid playback = playing.GetProperty("playback").GetProperty("playbackId").GetGuid();
            var started = await Send(first.Id, new { requestId = Guid.NewGuid(), action = "started", playbackId = playback });
            Check(started.GetProperty("resume").GetProperty("status").GetString() == "saved", "Initial content checkpoint persisted");
            await Task.Delay(16000);
            var progress = await Send(first.Id, new { requestId = Guid.NewGuid(), action = "progress", playbackId = playback, positionSeconds = 15 });
            Check(progress.GetProperty("resume").GetProperty("status").GetString() == "saved", "Periodic progress persisted");
            await Send(first.Id, new { requestId = Guid.NewGuid(), action = "stop", playbackId = playback, positionSeconds = 16 });
            var bookmark = await Resume();double position = bookmark.GetProperty("positionSeconds").GetDouble();
            Check(position >= 13 && position <= 16, "Final save follows viewer, not encoder read-ahead");
            // Same user with a renewed token must still see the bookmark.
            client.DefaultRequestHeaders.Add("X-Test-Token", Guid.NewGuid().ToString());
            Check((await Resume()).GetProperty("positionSeconds").GetDouble() == position, "Bookmark belongs to user, not token");
            var second = await Start("resume");var restored = await Wait(second.Id, "playing");
            Guid restoredPlayback = restored.GetProperty("playback").GetProperty("playbackId").GetGuid();
            Check(restoredPlayback != playback, "Restoration creates a new playback identity");
            await Send(second.Id, new { requestId = Guid.NewGuid(), action = "started", playbackId = restoredPlayback });
            var returned = await Send(second.Id, new { requestId = Guid.NewGuid(), action = "returnToLastMenu", revision = (await Json(await client.GetAsync(route + "/" + second.Id))).GetProperty("revision").GetInt64(), playbackId = restoredPlayback, positionSeconds = 2 });
            await Wait(second.Id, "menu");Check((await Resume()).ValueKind == JsonValueKind.Object, "User menu navigation preserves bookmark");
            await client.DeleteAsync(route + "/" + second.Id);
            var restart = await Start("startOver");await Wait(restart.Id, "menu");
            Check((await Resume()).ValueKind == JsonValueKind.Null, "Explicit start over clears bookmark");
        }
        finally
        {
            foreach (var id in opened) await client.DeleteAsync(route + "/" + id);
            client.DefaultRequestHeaders.Remove("X-Test-User");client.DefaultRequestHeaders.Remove("X-Test-Token");
            libraries.Update(c => c.Libraries.RemoveAll(l => l.Id == library));
        }
        Console.WriteLine($"Live isolated resume checks passed: {checks}");
    }
}
