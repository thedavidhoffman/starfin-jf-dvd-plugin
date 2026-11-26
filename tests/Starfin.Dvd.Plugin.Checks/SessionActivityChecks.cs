using System.Net;
using System.Reflection;
using System.Text.Json;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Starfin.Dvd.Plugin.Playback;

static class SessionActivityChecks
{
    public static async Task Run(HttpClient client, IServiceProvider services)
    {
        await Identity();
        using var fixture = new SessionPresentationFixture();
        var lastAccess = DateTimeOffset.UtcNow.AddSeconds(-45);
        fixture.Set("LastAccess", lastAccess);
        fixture.SeedPlayback();
        if (fixture.Activity()?.State != "paused") throw new Exception("Paused session was not represented");
        fixture.Set("Paused", false);
        if (fixture.Activity()?.State != "preparing") throw new Exception("Unacknowledged playback was reported as playing");
        fixture.Set("ClientStartedPlayback", fixture.Get("Playback"));
        if (fixture.Activity()?.State != "playing") throw new Exception("Acknowledged playback was not represented");
        fixture.Set("State", "awaitingCompletion");
        if (fixture.Activity()?.State != "playing") throw new Exception("Completed encoding must not imply completed client playback");
        foreach (var state in new[] { "menu", "still", "stopped", "failed" })
        {
            fixture.Set("State", state);
            if (state is "stopped" or "failed" ? fixture.Activity() is not null : fixture.Activity()?.State != state)
                throw new Exception("Incorrect activity state: " + state);
        }
        fixture.Set("State", "menu"); fixture.Set("ResourcesReleased", true);
        if (fixture.Activity() is not null) throw new Exception("Released resources remained active");
        fixture.Set("ResourcesReleased", false);
        var manager = services.GetRequiredService<DvdSessionManager>();
        fixture.Register(manager, true);
        try
        {
            foreach (var (user, expected) in new[] { ("", HttpStatusCode.Unauthorized), ("viewer", HttpStatusCode.Forbidden), ("admin", HttpStatusCode.OK) })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/jellyfin/Starfin/Dvd/Configuration/ActiveSessions");
                if (user != "") request.Headers.Add("X-Test-User", user);
                using var response = await client.SendAsync(request);
                if (response.StatusCode != expected) throw new Exception($"Activity access for {user}: {response.StatusCode}");
                if (expected != HttpStatusCode.OK) continue;
                var json = await response.Content.ReadAsStringAsync();
                using var parsed = JsonDocument.Parse(json);
                var item = parsed.RootElement.GetProperty("sessions").EnumerateArray().Single();
                if (item.GetProperty("discName").GetString() != "Fixture" || item.GetProperty("lastActivityUtc").GetDateTimeOffset() != lastAccess)
                    throw new Exception("Activity response lost session data");
                if (json.Contains("unit-test") || json.Contains("unused") || response.Headers.CacheControl?.NoStore != true)
                    throw new Exception("Activity response leaked internal data or allowed caching");
            }
            if ((DateTimeOffset)fixture.Get("LastAccess")! != lastAccess) throw new Exception("Dashboard renewed the session lease");
            fixture.Set("ResourcesReleased", true);
            if (manager.ActiveSessions().Length != 0) throw new Exception("Released session remained in dashboard");
        }
        finally { fixture.Register(manager, false); }
        Console.WriteLine("PASS active sessions authorization, lifecycle, client startup, read-only lease and safe response");
    }

    private static async Task Identity()
    {
        using var empty = new ServiceCollection().BuildServiceProvider();
        if (await DvdClientIdentity.ReadAsync(new DefaultHttpContext { RequestServices = empty }) != DvdClientIdentity.Unknown)
            throw new Exception("Missing client identity must remain supported");
        var auth = DispatchProxy.Create<IAuthorizationContext, ActivityAuthorization>();
        using var services = new ServiceCollection().AddSingleton(auth).BuildServiceProvider();
        var identity = await DvdClientIdentity.ReadAsync(new DefaultHttpContext { RequestServices = services });
        if (identity.DeviceId != "device-id" || identity.DeviceName != "TV" || identity.Client != "Starfin Roku" || identity.Version?.Length != 256)
            throw new Exception("Client identity was not read and bounded safely");
        if (JsonSerializer.Serialize(identity).Contains("secret")) throw new Exception("Identity exposed auth token");
    }
}

class ActivityAuthorization : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Task.FromResult(new AuthorizationInfo
    { DeviceId = "device-id", Device = "T\nV", Client = "Starfin Roku", Version = new string('v', 300), Token = "secret" });
}

class ActivityUsers : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) => null;
}
