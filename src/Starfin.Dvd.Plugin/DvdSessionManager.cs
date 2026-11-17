using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin;

public sealed class DvdSessionCommand
{
    public Guid RequestId { get; set; }
    public long Revision { get; set; }
    public string Action { get; set; } = "";
    public int? Button { get; set; }
    public Guid? PlaybackId { get; set; }
    public double? PositionSeconds { get; set; }
}

/// <summary>Owns authenticated sessions, not DVD interpretation. Native events are client completion gated.</summary>
public sealed class DvdSessionManager : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Session> sessions = [];
    private readonly Dictionary<Guid, DateTimeOffset> retired = [];
    private readonly IDvdDiscProvider provider;
    private readonly DvdPlaybackSource source;
    private readonly OperationLog log;
    private readonly string root;
    private readonly Timer timer;
    private readonly CancellationTokenRegistration stopping;
    private bool disposed;
    public string HelperPath { get; } = Path.Combine(Path.GetDirectoryName(typeof(DvdSessionManager).Assembly.Location)!, "dvdnav", "Starfin.Dvd.NativeHost.exe");
    public bool Available => OperatingSystem.IsWindows() && File.Exists(HelperPath);

    public DvdSessionManager(IDvdDiscProvider provider, DvdPlaybackSource source, OperationLog log, IApplicationPaths paths, IHostApplicationLifetime lifetime)
    {
        this.provider = provider; this.source = source; this.log = log;
        root = Path.Combine(paths.TempDirectory, "starfin-dvd-sessions"); Directory.CreateDirectory(root);
        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            try { using (new FileStream(Path.Combine(directory, ".owner"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { } ImportPaths.DeleteOwnedDirectory(directory, root); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        timer = new Timer(_ => Sweep(), null, 10000, 10000);
        stopping = lifetime.ApplicationStopping.Register(Dispose);
    }
    public object Start(string owner, string discId, Guid requestId)
    {
        if (requestId == Guid.Empty) throw Error(400, "request-id-required", "A new requestId is required.");
        lock (gate)
        {
            if (disposed) throw Error(503, "server-stopping", "Server is stopping.");
            if (retired.ContainsKey(requestId)) throw Error(410, "session-expired", "Use a new requestId to open a DVD.");
            if (sessions.TryGetValue(requestId, out var existing))
            { if (existing.Owner != owner || existing.Disc.DiscId != discId) throw Missing(); return Snapshot(existing); }
            if (!Available) throw Error(503, "native-unavailable", "Native DVD helper is unavailable.");
            if (sessions.Count >= 2) throw Error(429, "session-limit", "At most two DVD sessions may be open.");
            DvdDisc disc;
            lock (DvdGenerationPins.Gate)
            {
                disc = provider.Find(discId) ?? throw Missing();
                source.RequireAvailable(discId);
                DvdGenerationPins.Add(disc);
            }
            string directory = Path.Combine(root, requestId.ToString("N"));
            Session? session = null;
            try
            {
                Directory.CreateDirectory(directory);
                var lease = new FileStream(Path.Combine(directory, ".owner"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                session = new(requestId, owner, disc, directory, lease);
                string configuration = Path.Combine(directory, "host.json");
                File.WriteAllText(configuration, JsonSerializer.Serialize(new { iso = disc.SourcePath, ffmpeg = source.FfmpegPath, output = directory }));
                var start = new ProcessStartInfo(HelperPath) { WorkingDirectory = Path.GetDirectoryName(HelperPath)!, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add(configuration);
                session.Process = Process.Start(start) ?? throw new IOException("Native helper did not start.");
                sessions.Add(session.Id, session);
                _ = Task.WhenAll(Observe(session), DrainErrors(session)).ContinueWith(_ => session.Process.Dispose(), TaskScheduler.Default);
                Send(session, new { action = "start", generation = session.NativeGeneration });
                log.Write("INFO", $"DVD session {session.Id} started", disc: Guid.Parse(discId), name: disc.Name);
                return Snapshot(session);
            }
            catch
            {
                if (session != null) Retire(session); else DvdGenerationPins.Release(disc);
                throw;
            }
        }
    }
    public object Status(string owner, string discId, Guid id)
    { lock (gate) return Snapshot(Find(owner, discId, id)); }
    public void Heartbeat(string owner, string discId, Guid id)
    { lock (gate) Find(owner, discId, id).LastAccess = DateTimeOffset.UtcNow; }
    public void Stop(string owner, string discId, Guid id)
    { lock (gate) { if (!sessions.ContainsKey(id)) return; Retire(Find(owner, discId, id)); } }

    public object Command(string owner, string discId, Guid id, DvdSessionCommand command)
    {
        lock (gate)
        {
            var s = Find(owner, discId, id);
            if (command.RequestId == Guid.Empty) throw Error(400, "request-id-required", "A command requestId is required.");
            string fingerprint = JsonSerializer.Serialize(command);
            if (s.Commands.TryGetValue(command.RequestId, out var prior))
            { if (prior != fingerprint) throw Error(409, "request-id-conflict", "Command identity was reused."); return Snapshot(s); }
            if (command.Action is not ("button" or "menu" or "returnToLastMenu" or "stillComplete" or "started" or "progress" or "pause" or "resume" or "complete" or "playbackFailed"))
                throw Error(400, "unsupported-command", "Unsupported core DVD session command.");
            bool playbackEvent = command.Action is "started" or "progress" or "pause" or "resume" or "complete" or "playbackFailed";
            if (playbackEvent && (command.PlaybackId == null || command.PlaybackId != s.Playback)) throw Error(409, "stale-playback", "Playback identity is no longer current.");
            if (!playbackEvent && command.Revision != s.Revision) throw Error(409, "stale-revision", "Refresh session state before acting.");
            if ((command.Action is "pause" or "resume") && s.State is not ("playing" or "awaitingCompletion"))
                throw Error(409, "playback-not-ready", "Pause/resume requires playable media.");
            if ((command.Action is "menu" or "returnToLastMenu") && s.State is not ("menu" or "playing" or "awaitingCompletion" or "still"))
                throw Error(409, "navigation-not-ready", "Wait for the current transition before requesting the DVD menu.");
            string? native = null;
            switch (command.Action)
            {
                case "button":
                    if (s.State != "menu" || s.Menu?["buttons"] is not JsonArray buttons || !buttons.Any(b => b?["id"]?.GetValue<int>() == command.Button))
                        throw Error(409, "invalid-button", "Button is not on the current menu.");
                    native = "button"; break;
                case "menu": native = "menu"; break;
                case "returnToLastMenu": native = "returnToLastMenu"; break;
                case "complete":
                    if (s.State != "awaitingCompletion") throw Error(409, "encoding-not-complete", "Retry completion after the finite stream is ready.");
                    native = "complete"; break;
                case "pause": native = "pause"; break;
                case "resume": native = "resume"; break;
                case "stillComplete":
                    if (s.State != "still" || s.StillUntil == null || DateTimeOffset.UtcNow < s.StillUntil) throw Error(409, "still-not-complete", "Still has not expired.");
                    native = "stillComplete"; break;
                case "started": break;
                case "progress":
                    if (command.PositionSeconds is not double position || !double.IsFinite(position) || position < 0) throw Error(400, "invalid-position", "Position must be finite and nonnegative.");
                    break;
                case "playbackFailed": Fail(s, "Client could not play the DVD stream."); break;
                default: throw Error(400, "unsupported-command", "Unsupported core DVD session command.");
            }
            if (native != null)
            {
                if (native is not ("pause" or "resume")) s.NativeGeneration++;
                Send(s, new { action = native, button = command.Button, playbackId = command.PlaybackId, generation = s.NativeGeneration });
                if (native is "pause" or "resume")
                {
                    bool paused = native == "pause";
                    if (s.Paused != paused) { s.Paused = paused; s.Revision++; }
                }
                else { s.State = "starting"; s.Menu = null; s.Playback = null; s.Paused = false; s.Revision++; s.Changed = DateTimeOffset.UtcNow; }
            }
            s.Commands.Add(command.RequestId, fingerprint);
            // Bounded replay storage; old requests still carry revisions/playback identities.
            if (s.Commands.Count > 256) s.Commands.Remove(s.Commands.Keys.First());
            if (command.Action != "progress") log.Write("INFO", $"DVD session {id}: {command.Action}", disc: Guid.Parse(discId));
            return Snapshot(s);
        }
    }
    private void Send(Session s, object command)
    {
        try { s.Process!.StandardInput.WriteLine(JsonSerializer.Serialize(command)); s.Process.StandardInput.Flush(); }
        catch (IOException) { Fail(s, "Native helper connection closed."); throw Error(503, "helper-failed", "Native DVD helper stopped."); }
    }
    private async Task Observe(Session s)
    {
        try
        {
            while (await s.Process!.StandardOutput.ReadLineAsync() is string line)
            {
                using var json = JsonDocument.Parse(line);
                lock (gate)
                {
                    if (!sessions.ContainsKey(s.Id) || s.State == "failed") return;
                    var value = json.RootElement;
                    if (!value.TryGetProperty("state", out var state)) continue;
                    // Queued events from the interrupted encoder must never restore
                    // its playback ID or overwrite the replacement menu/state.
                    if (!value.TryGetProperty("generation", out var generation))
                        throw new InvalidOperationException("Native helper protocol is outdated. Replace the complete dvdnav folder.");
                    if (generation.GetInt64() != s.NativeGeneration) continue;
                    s.State = state.GetString()!; s.Revision++; s.Changed = DateTimeOffset.UtcNow;
                    s.Playback = value.TryGetProperty("playbackId", out var playback) ? playback.GetGuid() : null;
                    s.HasMenuCheckpoint = value.TryGetProperty("hasMenuCheckpoint", out var checkpoint) && checkpoint.GetBoolean();
                    if (s.State is not ("playing" or "awaitingCompletion" or "preparingPlayback")) s.Paused = false;
                    if (value.TryGetProperty("error", out var error)) s.Error = error.GetString();
                    if (value.TryGetProperty("menu", out var menu)) s.Menu = BuildMenu(s, menu);
                    if (s.State == "still")
                    { s.StillSeconds = value.GetProperty("seconds").GetInt32(); s.StillUntil = value.GetProperty("expiresUtc").ValueKind == JsonValueKind.Null ? null : value.GetProperty("expiresUtc").GetDateTimeOffset(); }
                    log.Write("INFO", $"DVD session {s.Id}: {s.State}", disc: Guid.Parse(s.Disc.DiscId));
                }
            }
            lock (gate) if (sessions.ContainsKey(s.Id) && s.State is not ("stopped" or "failed")) Fail(s, "Native DVD helper exited.");
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        { lock (gate) if (sessions.ContainsKey(s.Id)) Fail(s, "Native DVD session failed: " + e.Message); }
    }
    private async Task DrainErrors(Session s)
    {
        try { while (await s.Process!.StandardError.ReadLineAsync() is string line) { lock (gate) { s.LastDiagnostic = line.Length > 1024 ? line[..1024] : line; } } }
        catch (IOException) { }
    }
    private static JsonObject BuildMenu(Session s, JsonElement menu)
    {
        int vts = menu.GetProperty("Vts").GetInt32(); uint sector = menu.GetProperty("Sector").GetUInt32();
        var matches = s.Disc.Manifest.GetProperty("disc").GetProperty("menuAssets").EnumerateArray().Where(a =>
            a.GetProperty("titleSet").GetInt32() == vts && a.GetProperty("firstSector").GetUInt32() <= sector && a.GetProperty("lastSector").GetUInt32() >= sector).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("Menu asset is absent or ambiguous. Rescan this disc.");
        var asset = matches[0];
        var discInfo = s.Disc.Manifest.GetProperty("disc");
        var video = vts == 0 ? discInfo.GetProperty("videoManagerMenuVideo") : discInfo.GetProperty("titleSets").EnumerateArray().Single(x => x.GetProperty("number").GetInt32() == vts).GetProperty("menuVideo");
        var buttons = new JsonArray();
        foreach (var b in menu.GetProperty("navigation").GetProperty("Buttons").EnumerateArray().Where(b => b.GetProperty("Group").GetInt32() == 1))
            buttons.Add(new JsonObject { ["id"] = b.GetProperty("Number").GetInt32(), ["x"] = b.GetProperty("X").GetInt32(), ["y"] = b.GetProperty("Y").GetInt32(),
                ["width"] = b.GetProperty("Width").GetInt32(), ["height"] = b.GetProperty("Height").GetInt32(), ["up"] = b.GetProperty("Up").GetInt32(),
                ["down"] = b.GetProperty("Down").GetInt32(), ["left"] = b.GetProperty("Left").GetInt32(), ["right"] = b.GetProperty("Right").GetInt32() });
        string? Field(string key) => asset.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
        if (Field("image") == null) throw new InvalidOperationException("Menu image was not extracted. Rescan the disc.");
        return new JsonObject { ["assetId"] = Field("id"), ["imagePath"] = Field("image"), ["videoPath"] = Field("previewVideo"), ["loopPath"] = Field("previewLoop"),
            ["sourceWidth"] = video.GetProperty("width").GetInt32(), ["sourceHeight"] = video.GetProperty("height").GetInt32(), ["aspectRatio"] = video.GetProperty("aspectRatio").GetString(),
            ["selectedButton"] = menu.GetProperty("selectedButton").GetInt32(), ["buttons"] = buttons };
    }
    private object Snapshot(Session s)
    {
        string route = $"{s.Disc.Route}/Sessions/{s.Id:D}";
        return new { schemaVersion = "starfin-dvd-session/1", sessionId = s.Id, revision = s.Revision, state = s.State, error = s.Error,
            statusPath = route, commandPath = route + "/Commands", heartbeatPath = route + "/Heartbeat", stopPath = route,
            heartbeatIntervalSeconds = 30, idleTimeoutSeconds = 120, paused = s.Paused,
            capabilities = new { canPause = true, canSeek = false, canResume = false, subtitles = false, angleSwitching = false, dvdMenu = true,
                transportVersion = 1, returnToLastMenu = true, previous = false, next = false, chapterSelection = false, titleTimeline = false },
            transport = new { canPause = s.Playback != null && s.State is ("playing" or "awaitingCompletion"),
                canRequestMenu = s.State is "menu" or "playing" or "awaitingCompletion" or "still",
                canReturnToLastMenu = s.State is "menu" or "playing" or "awaitingCompletion" or "still",
                hasMenuCheckpoint = s.HasMenuCheckpoint },
            menu = s.State == "menu" ? s.Menu?.DeepClone() : null,
            playback = s.Playback is Guid playback ? new { playbackId = playback, playlistPath = route + $"/Media/{playback:D}/index.m3u8", streamFormat = "hls", loop = false,
                encodingComplete = s.State == "awaitingCompletion", canSeek = false, canPause = true } : null,
            still = s.State == "still" ? new { seconds = s.StillSeconds, expiresUtc = s.StillUntil } : null };
    }
    public (byte[] Data, string Mime) Media(string owner, string discId, Guid id, Guid playbackId, string file)
    {
        lock (gate)
        {
            var s = Find(owner, discId, id);
            if (s.Playback != playbackId) throw Missing();
            if (file != "index.m3u8" && !Regex.IsMatch(file, "\\Asegment-[0-9]+\\.ts\\z")) throw Missing();
            string path = Path.Combine(s.Directory, playbackId.ToString("N"), file);
            if (!File.Exists(path)) throw Error(503, "media-not-ready", "Media is not ready; retry shortly.");
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var data = new MemoryStream(); stream.CopyTo(data);
                return (data.ToArray(), file == "index.m3u8" ? "application/vnd.apple.mpegurl" : "video/mp2t");
            }
            catch (IOException) { throw Error(503, "media-not-ready", "Media is being published; retry shortly."); }
        }
    }
    private Session Find(string owner, string discId, Guid id)
    {
        if (disposed || !sessions.TryGetValue(id, out var s) || s.Owner != owner || s.Disc.DiscId != discId) throw Missing();
        if (provider.Find(discId) == null) { Retire(s); throw Missing(); }
        s.LastAccess = DateTimeOffset.UtcNow; return s;
    }
    private void Fail(Session s, string error)
    { if (s.State == "failed" && s.Error != null) return; s.State = "failed"; s.Error = error; s.Revision++; try { if (s.Process is { HasExited: false }) s.Process.Kill(true); } catch (InvalidOperationException) { } log.Write("ERROR", error, disc: Guid.Parse(s.Disc.DiscId)); }
    private void Sweep()
    {
        lock (gate)
        {
            foreach (var id in retired.Where(x => x.Value < DateTimeOffset.UtcNow.AddHours(-1)).Select(x => x.Key).ToArray()) retired.Remove(id);
            foreach (var s in sessions.Values.ToArray())
            {
                if (DateTimeOffset.UtcNow - s.LastAccess > TimeSpan.FromSeconds(120) || provider.Find(s.Disc.DiscId) == null) Retire(s);
                else if (s.State is "starting" or "preparingPlayback" && DateTimeOffset.UtcNow - s.Changed > TimeSpan.FromSeconds(45)) Fail(s, "DVD session startup timed out.");
            }
        }
    }
    private void Retire(Session s)
    {
        sessions.Remove(s.Id);
        retired[s.Id] = DateTimeOffset.UtcNow;
        if (retired.Count > 4096) retired.Remove(retired.Keys.First());
        try { if (s.Process is { HasExited: false }) { s.Process.Kill(true); s.Process.WaitForExit(5000); } } catch (InvalidOperationException) { }
        s.Lease.Dispose(); DvdGenerationPins.Release(s.Disc);
        try { ImportPaths.DeleteOwnedDirectory(s.Directory, root); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        log.Write("INFO", $"DVD session {s.Id} closed", disc: Guid.Parse(s.Disc.DiscId));
    }
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; timer.Dispose(); foreach (var s in sessions.Values.ToArray()) Retire(s); } stopping.Unregister(); }
    private static PlaybackException Error(int status, string code, string message) => new(status, code, message);
    private static PlaybackException Missing() => Error(404, "session-not-found", "DVD session not found.");
    private sealed class Session(Guid id, string owner, DvdDisc disc, string directory, FileStream lease)
    {
        public Guid Id = id;
        public string Owner = owner, Directory = directory, State = "starting";
        public DvdDisc Disc = disc;
        public FileStream Lease = lease;
        public Process? Process;
        public long Revision = 1;
        public long NativeGeneration = 1;
        public DateTimeOffset LastAccess = DateTimeOffset.UtcNow, Changed = DateTimeOffset.UtcNow;
        public string? Error, LastDiagnostic;
        public Guid? Playback;
        public JsonObject? Menu;
        public bool Paused;
        public bool HasMenuCheckpoint;
        public int StillSeconds;
        public DateTimeOffset? StillUntil;
        public Dictionary<Guid, string> Commands = [];
    }
}
