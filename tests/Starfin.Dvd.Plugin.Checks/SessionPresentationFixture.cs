using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Starfin.Dvd.Plugin;

// Shared only by the transition and response unit checks. No manager, registry,
// host, filesystem, native helper or encoder is created. Reflection keeps the
// private session implementation out of the plugin's public API.
sealed class SessionPresentationFixture : IDisposable
{
    private static readonly Type Manager = typeof(DvdSessionManager);
    private static readonly Type SessionType = Nested("Session");
    private static readonly Type Responses = Nested("SessionResponses");
    private readonly object session = Activator.CreateInstance(SessionType, Guid.NewGuid(), "unit-test", Guid.NewGuid().ToString(), "unused")!;
    public static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public SessionPresentationFixture()
    {
        Set("Disc", new DvdDisc(Guid.NewGuid().ToString(), "Fixture", "", default, true, "fixture",
            JsonSerializer.SerializeToElement(new { }), _ => null));
    }

    public object? Get(string name) => SessionType.GetField(name)!.GetValue(session);
    public DvdSessionActivity? Activity() => (DvdSessionActivity?)Invoke(Manager, "Activity", [session]);
    public void Register(DvdSessionManager manager, bool add)
    {
        var sessions = (System.Collections.IDictionary)Manager.GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager)!;
        if (add) sessions.Add(Get("Id")!, session); else sessions.Remove(Get("Id")!);
    }
    public void Set(string name, object? value) => SessionType.GetField(name)!.SetValue(session, value);
    public static object Record(string name, params object?[] args) => Activator.CreateInstance(Nested(name), args)!;
    private static Type Nested(string name) => Manager.GetNestedType(name, BindingFlags.NonPublic)!;

    public void Transition(string name, params object?[] args)
    {
        lock (Get("Sync")!) Invoke(Manager, name, [session, .. args]);
    }

    public object Response()
    {
        lock (Get("Sync")!) return Invoke(Responses, "Build", [session])!;
    }

    public JsonElement Snapshot() => JsonSerializer.SerializeToElement(Response(), Json);
    public static JsonObject Menu(JsonNode manifest, JsonNode menu) => (JsonObject)Invoke(Responses, "BuildMenu",
        [JsonSerializer.SerializeToElement(manifest), JsonSerializer.SerializeToElement(menu)])!;

    private static object? Invoke(Type type, string name, object?[] args)
    {
        try { return type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, args); }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    public void SeedPlayback()
    {
        Set("State", "playing"); Set("Playback", Guid.NewGuid()); Set("Paused", true);
        Set("DurationSeconds", 120d);
        Set("TitleIdentity", Record("TitleIdentity", Guid.NewGuid(), 2));
        Set("TitleTimeline", Record("TitleTimeline", "available", null, Record("TimelineMapping", "linear", 30d)));
        Set("SelectedFilter", "mono"); Set("AppliedFilter", "mono"); Set("FilterPosition", 0d);
        Set("HasMenuCheckpoint", true);
        Set("Menu", JsonNode.Parse("""{"buttons":[{"id":1}]}"""));
        var menuId = Guid.NewGuid();
        Set("MenuInstance", menuId);
        Set("AutomaticContinuation", Record("AutomaticContinuationView", Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(10)));
        Set("MenuContinuation", Record("MenuContinuationView", menuId, "scheduled", 0L));
    }

    public void Dispose() => ((SemaphoreSlim)Get("CommandGate")!).Dispose();
}
