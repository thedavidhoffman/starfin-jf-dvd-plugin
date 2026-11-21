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

        var logField = typeof(DvdSessionManager).GetField("log", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var previousLog = logField.GetValue(manager);
        bool diagnosticsEnabled = false;
        var capture = new DiagnosticLogger();
        var diagnosticLog = new OperationLog(paths, capture, () => diagnosticsEnabled);
        logField.SetValue(manager, diagnosticLog);
        try
        {
            using var f = new Fixture(manager, store, disc, paths, user);
            var controller = new DvdSessionController(manager) { ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
                { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };
            var media = controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "index.m3u8");
            Check(media is Microsoft.AspNetCore.Mvc.UnauthorizedResult && capture.Messages.Count == 0, "Diagnostics disabled preserves HLS rejection without verbose logging");
            diagnosticsEnabled = true;
            controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "index.m3u8");
            Check(capture.Messages.Any(m => m.Contains("hls-request") && m.Contains("401")), "HLS status logged when diagnostics enabled");
            const string token = "diagnostic-test-token";
            f.Set("Owner", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))));
            controller.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim("Jellyfin-Token", token)], "test"));
            string mediaDirectory = Path.Combine(f.Get<string>("Directory"), f.Playback.ToString("N"));
            Directory.CreateDirectory(mediaDirectory);
            File.WriteAllBytes(Path.Combine(mediaDirectory, "segment-1.ts"), new byte[2048]);
            File.WriteAllText(Path.Combine(mediaDirectory, "index.m3u8"), "#EXTM3U\n");
            Check(controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "segment-1.ts") is Microsoft.AspNetCore.Mvc.FileContentResult,
                "Diagnostic HLS segment retains its response");
            Check(controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "index.m3u8") is Microsoft.AspNetCore.Mvc.FileContentResult,
                "Diagnostic HLS playlist retains its response");
            Check(controller.Media(Guid.Parse(disc.DiscId), f.Id, f.Playback, "segment-999.ts") is Microsoft.AspNetCore.Mvc.ObjectResult { StatusCode: 503 },
                "Diagnostic missing media retains retry status");
            Check(capture.Messages.All(m => !m.Contains(token)), "HLS authentication token excluded");
            f.Set("Owner", "resume-check");
            Check(capture.Messages.Any(m => m.Contains("response-prepared") && m.Contains("2048")), "HLS log identifies prepared bytes without claiming delivery");
            f.Set("LastSavedPosition", 0d);
            var throttled = f.Request("progress", 1);
            await f.Send(throttled);
            await f.Send(throttled);
            Check(capture.Messages.Any(m => m.Contains("skipped-save-interval")) && capture.Messages.Any(m => m.Contains("duplicate")), "Throttled and duplicate reports explained");
            var save = f.Request("progress", 20);
            var pending = f.Send(save); await f.ReadRequest(); f.Reply(save, checkpoint); await pending;
            Check(capture.Messages.Any(m => m.Contains("\"outcome\":\"saved\"") && m.Contains("3271.3") && m.Contains("reportedStreamPositionSeconds\":20")), "Saved DVD position distinguished from reported stream position");
            var rejected = f.Request("progress", 40);
            pending = f.Send(rejected); await f.ReadRequest(); f.Reply(rejected, null); await pending;
            Check(capture.Messages.Any(m => m.Contains("\"outcome\":\"unavailable\"")), "Unavailable checkpoint logged");
            var timeout = f.Request("progress", 60);
            pending = f.Send(timeout); await f.ReadRequest(); await pending;
            Check(capture.Messages.Any(m => m.Contains("timed-out")), "Checkpoint timeout logged");
            var stale = f.Request("progress", 70); stale.PlaybackId = Guid.NewGuid();
            await Reject(f.Send(stale), "stale-playback");
            Check(capture.Messages.Any(m => m.Contains("stale-playback")), "Stale playback report logged");
            Check(capture.Messages.All(m => !m.Contains("resume-check") && !m.Contains(Convert.ToBase64String(checkpoint.GetProperty("Native").GetBytesFromBase64()))), "Diagnostics exclude owner token and native checkpoint payload");
            diagnosticsEnabled = false;
            int before = capture.Messages.Count;
            await f.Send(f.Request("progress", 21));
            manager.LogMediaRequest(Guid.Parse(disc.DiscId), f.Id, f.Playback, "segment-2.ts", 200, 2048, 1);
            Check(capture.Messages.Count == before, "Disabling diagnostics affects the active session immediately");
            Check(diagnosticLog.Read(null, 500).Lines.Any(l => l.Contains("hls-request")), "Diagnostics also reach plugin operation log");
        }
        finally { logField.SetValue(manager, previousLog); }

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

    private sealed class DiagnosticLogger : Microsoft.Extensions.Logging.ILogger<OperationLog>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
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
