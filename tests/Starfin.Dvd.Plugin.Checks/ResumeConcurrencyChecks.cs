using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Starfin.Dvd.Plugin;
using Starfin.Dvd.Plugin.Import;

static class ResumeConcurrencyChecks
{
    public static async Task Run(DvdSessionManager manager, DvdBookmarkStore store, DvdDisc disc,
        JsonElement checkpoint, ImportPaths paths, Guid user)
    {
        int count = 0;
        void Check(bool value, string reason) { if (!value) throw new Exception(reason); count++; }
        async Task Reject(Task task, string code)
        {
            try { await task; throw new Exception("Expected " + code); }
            catch (PlaybackException e) { Check(e.Code == code, "Expected " + code + ", received " + e.Code); }
        }

        // Hold the helper reply so the duplicate really overlaps the final save.
        using (var f = new Fixture(manager, store, disc, paths, user))
        {
            var command = f.Request("stop", 16);
            var first = f.Send(command);
            await f.ReadRequest();
            var duplicate = f.Send(command);
            var conflict = f.Send(new DvdSessionCommand { RequestId = command.RequestId,
                Action = "stop", PlaybackId = f.Playback, PositionSeconds = 32 });
            Check(!duplicate.IsCompleted && !conflict.IsCompleted && !f.Get<bool>("ResourcesReleased"),
                "Overlapping retries cannot tear down an outstanding final save");
            f.Reply(command, checkpoint);
            await Task.WhenAll(first, duplicate).WaitAsync(TimeSpan.FromSeconds(5));
            await Reject(conflict, "request-id-conflict");
            Check(f.Get<bool>("ResourcesReleased") && store.Load(user, disc).HasValue,
                "Final checkpoint survives stop and its duplicate");
            Check(f.Get<double>("LastSavedPosition") == 16, "Conflicting retry cannot save a different position");
        }

        using (var f = new Fixture(manager, store, disc, paths, user))
        {
            var stale = f.Request("progress", 20);
            f.Set("Playback", Guid.NewGuid());
            // Exercise the second lock directly: validation happened for the old
            // stream, then a native event replaced it before saving could begin.
            var save = (Task)typeof(DvdSessionManager).GetMethod("SaveBookmark", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(manager, [f.Session, stale])!;
            await Reject(save, "stale-playback");
            Check(f.Get<Dictionary<Guid, TaskCompletionSource<JsonElement?>>>("CheckpointRequests").Count == 0,
                "Stale report never requests a checkpoint for replacement playback");
        }

        using (var f = new Fixture(manager, store, disc, paths, user))
        {
            store.Save(user, disc, f.Id, f.Playback, checkpoint, true);
            var old = f.Request("progress", 20);
            var pending = f.Send(old);
            await f.ReadRequest();
            f.Set("Playback", Guid.NewGuid());
            // A late helper response must not overwrite progress after navigation.
            f.Get<Dictionary<Guid, TaskCompletionSource<JsonElement?>>>("CheckpointRequests")[old.RequestId]
                .SetResult(checkpoint);
            await Reject(pending, "stale-playback");
            Check(f.Get<double>("LastSavedPosition") == -15, "Late response is discarded after playback replacement");
        }

        using (var f = new Fixture(manager, store, disc, paths, user))
        {
            store.Save(user, disc, f.Id, f.Playback, checkpoint, true);
            // Actual completion marks a new native transport unit as continuation.
            f.Set("State", "awaitingCompletion");
            await f.Send(f.Request("complete", null));
            await f.ReadRequest();
            var next = Guid.NewGuid();
            f.Event(new { state = "preparingPlayback", playbackId = next, generation = 2, domain = 2 });
            f.Event(new { state = "playing", playbackId = next, generation = 2 });
            var started = f.Request("started", 0);
            var pending = f.Send(started);
            await f.ReadRequest();
            Check(store.Load(user, disc).HasValue, "Automatic unit transition retains prior checkpoint while saving");
            f.Reply(started, null);
            await pending;
            Check(store.Load(user, disc).HasValue, "Unmappable continuation retains previous valid resume");
            var progress = f.Request("progress", 15);
            pending = f.Send(progress);
            await f.ReadRequest();
            f.Reply(progress, checkpoint);
            await pending;
            Check(f.Get<double>("LastSavedPosition") == 15, "Continuation can replace progress once mapping is valid");
        }
        Console.WriteLine($"Resume concurrency checks passed: {count}");
    }

    private sealed class Fixture : IDisposable
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly DvdSessionManager manager;
        private readonly DvdDisc disc;
        private readonly IDictionary registry;
        private readonly Process peer;
        public Guid Id { get; } = Guid.NewGuid();
        public object Session { get; }
        public Guid Playback => Get<Guid?>("Playback")!.Value;
        public Fixture(DvdSessionManager manager, DvdBookmarkStore store, DvdDisc disc, ImportPaths paths, Guid user)
        {
            this.manager = manager; this.disc = disc;
            var type = typeof(DvdSessionManager).GetNestedType("Session", BindingFlags.NonPublic)!;
            Session = Activator.CreateInstance(type, Id, "resume-check", disc.DiscId, Path.Combine(paths.Scratch, Id.ToString("N")))!;
            Set("Disc", disc); Set("UserId", user); Set("Playback", Guid.NewGuid()); Set("State", "playing");
            Set("BookmarkStarted", true); Set("CheckpointEligible", true); Set("DurationSeconds", 4000d);
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true };
            start.ArgumentList.Add(typeof(ResumeConcurrencyChecks).Assembly.Location);
            start.ArgumentList.Add("--resume-command-sink");
            peer = Process.Start(start)!; Set("Process", peer);
            registry = (IDictionary)typeof(DvdSessionManager).GetField("sessions", Private)!.GetValue(manager)!;
            registry.Add(Id, Session);
            store.Claim(user, Guid.Parse(disc.DiscId), Id, Playback, false);
        }
        public T Get<T>(string name) => (T)Session.GetType().GetField(name)!.GetValue(Session)!;
        public void Set(string name, object value) => Session.GetType().GetField(name)!.SetValue(Session, value);
        public DvdSessionCommand Request(string action, double? position) => new() {
            RequestId = Guid.NewGuid(), Action = action, PlaybackId = Playback, PositionSeconds = position };
        public Task<object> Send(DvdSessionCommand command) => manager.CommandAsync("resume-check", disc.DiscId, Id, command);
        public async Task ReadRequest() => _ = await peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5))
            ?? throw new Exception("Fixture pipe closed before checkpoint request");
        public void Event(object value) => typeof(DvdSessionManager).GetMethod("ApplyNativeEvent", Private)!
            .Invoke(manager, [Session, JsonSerializer.SerializeToElement(value)]);
        public void Reply(DvdSessionCommand command, JsonElement? checkpoint) => Event(new {
            signal = "checkpoint", requestId = command.RequestId, playbackId = command.PlaybackId, checkpoint });
        public void Dispose()
        {
            manager.Stop("resume-check", disc.DiscId, Id);
            registry.Remove(Id);
            // Manager owns asynchronous process disposal after Stop.
        }
    }
}
