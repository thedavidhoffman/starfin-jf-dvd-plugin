using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin;

public sealed class DvdSessionCommand
{
    public Guid RequestId { get; set; }
    public long Revision { get; set; }
    public string Action { get; set; } = "";
    public string? FilterId { get; set; }
    public int? Button { get; set; }
    public Guid? PlaybackId { get; set; }
    public double? PositionSeconds { get; set; }
}

/// <summary>Owns authenticated sessions, not DVD interpretation. Native events are client completion gated.</summary>
public sealed partial class DvdSessionManager : IDisposable
{
    private readonly object gate = new();
    private readonly ConcurrentDictionary<Guid, Session> sessions = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> retired = new();
    private readonly ConcurrentDictionary<Guid, Task> cleanups = new();
    private readonly IDvdDiscProvider provider;
    private readonly DvdPlaybackSource source;
    private readonly OperationLog log;
    private readonly DvdEncodingSettings? encodingSettings;
    private readonly DvdFilterCapabilities filterCapabilities;
    private readonly string root;
    private readonly Timer timer;
    private readonly CancellationTokenRegistration stopping;
    private volatile bool disposed;
    public string HelperPath { get; } = Path.Combine(Path.GetDirectoryName(typeof(DvdSessionManager).Assembly.Location)!, "dvdnav",
        OperatingSystem.IsWindows() ? "Starfin.Dvd.NativeHost.exe" : "Starfin.Dvd.NativeHost");
    public bool Available => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64
        && File.Exists(HelperPath);

    public DvdSessionManager(IDvdDiscProvider provider, DvdPlaybackSource source, OperationLog log, IApplicationPaths paths, IHostApplicationLifetime lifetime, DvdFilterCapabilities filterCapabilities, DvdBookmarkStore? bookmarks = null, DvdEncodingSettings? encodingSettings = null)
    {
        this.provider = provider; this.source = source; this.log = log;
        this.encodingSettings = encodingSettings;
        this.filterCapabilities = filterCapabilities;
        this.bookmarks = bookmarks ?? new DvdBookmarkStore(new ImportPaths(paths), log);
        root = Path.Combine(paths.TempDirectory, "starfin-dvd-sessions"); Directory.CreateDirectory(root);
        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            try { using (new FileStream(Path.Combine(directory, ".owner"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { } ImportPaths.DeleteOwnedDirectory(directory, root); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        timer = new Timer(_ => SafeSweep(), null, 10000, 10000);
        stopping = lifetime.ApplicationStopping.Register(Dispose);
    }
    public object Start(string owner, string discId, Guid requestId, Guid userId = default, string startMode = "normal", string? filterId = null)
    {
        filterId ??= "none";
        if (!Starfin.Dvd.DvdFilterCatalog.Contains(filterId)) throw Error(400, "invalid-filter", "Select a filter from the DVD filter catalog.");
        if (startMode is not ("normal" or "startOver" or "resume")) throw Error(400, "invalid-start-mode", "Use normal, startOver or resume.");
        if (startMode == "resume" && userId == Guid.Empty) throw Error(401, "user-required", "DVD resume requires an authenticated Jellyfin user.");
        if (requestId == Guid.Empty) throw Error(400, "request-id-required", "A new requestId is required.");
        Session session;
        bool created;
        lock (gate)
        {
            if (disposed) throw Error(503, "server-stopping", "Server is stopping.");
            // Terminal snapshots are short-lived and cannot grow without bound.
            foreach (var ended in sessions.Values.Where(x => x.ResourcesReleased).OrderByDescending(x => x.TerminalSince).Skip(16)) Retire(ended);
            if (retired.ContainsKey(requestId)) throw Error(410, "session-expired", "Use a new requestId to open a DVD.");
            created = !sessions.TryGetValue(requestId, out session!);
            if (created)
            {
                RequireFilterAvailable(filterId);
                if (!Available) throw Error(503, "native-unavailable", "Native DVD helper is unavailable.");
                if (sessions.Values.Count(x => !x.ResourcesReleased) >= 2) throw Error(429, "session-limit", "At most two DVD sessions may be open.");
                session = new(requestId, owner, discId, Path.Combine(root, requestId.ToString("N")));
                session.SelectedFilter = session.InitialFilter = filterId;
                session.UserId = userId; session.StartMode = startMode; session.ResumeInitial = startMode == "resume";
                // Reserve capacity without doing disk/process work under the registry lock.
                Monitor.Enter(session.Sync);
                sessions[requestId] = session;
            }
        }
        if (!created) { lock (session.Sync) { ValidateOwner(session, owner, discId); if (session.StartMode != startMode || session.UserId != userId || session.InitialFilter != filterId) throw Error(409, "request-id-conflict", "Session request identity was reused."); Touch(session); return Snapshot(session); } }
        try
        {
            lock (DvdGenerationPins.Gate)
            {
                session.Disc = provider.Find(discId) ?? throw Missing();
                var selected = source.RequireAvailable(session.Disc);
                session.Ffmpeg = selected.FfmpegPath;
                DvdGenerationPins.Add(session.Disc); session.Pinned = true;
            }
            Directory.CreateDirectory(session.Directory);
            JsonElement? resume = null;
            log.Write("INFO", $"DVD session {session.Id}: start requested; mode={startMode}", disc: Guid.Parse(discId), name: session.Disc.Name);
            if (startMode == "resume") resume = this.bookmarks.Load(userId, session.Disc) ?? throw Error(409, "resume-unavailable", "Saved DVD progress is missing or incompatible. Open the DVD normally.");
            if (resume is JsonElement bookmark)
                log.Write("INFO", $"DVD session {session.Id}: bookmark resume requested; DVD title={bookmark.GetProperty("TitleNumber")}; program-chain positionSeconds={bookmark.GetProperty("PgcPositionSeconds")}", disc: Guid.Parse(discId), name: session.Disc.Name);
            if (startMode == "startOver") this.bookmarks.Clear(userId, Guid.Parse(discId));
            session.Lease = new FileStream(Path.Combine(session.Directory, ".owner"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            string configuration = Path.Combine(session.Directory, "host.json");
            var scanned = session.Disc.Manifest.GetProperty("disc");
            // Only authored command evidence is needed; do not send menu assets
            // or metadata to the helper. Missing evidence preserves countdowns.
            object? menuTiming = scanned.TryGetProperty("videoManagerMenus", out var vmg) &&
                scanned.TryGetProperty("titleSets", out var sets) ? new
                {
                    videoManagerMenus = vmg,
                    titleSets = sets.EnumerateArray().Select(s => new { number = s.GetProperty("number"), menus = s.GetProperty("menus") }).ToArray()
                } : null;
            File.WriteAllText(configuration, JsonSerializer.Serialize(new { iso = session.Disc.SourcePath, ffmpeg = session.Ffmpeg,
                encoding = encodingSettings?.Snapshot() ?? new(), filterId = session.SelectedFilter, output = session.Directory, menuTiming, checkpointEnabled = userId != Guid.Empty, resume }));
            var start = new ProcessStartInfo(HelperPath) { WorkingDirectory = Path.GetDirectoryName(HelperPath)!, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(configuration);
            session.Process = Process.Start(start) ?? throw new IOException("Native helper did not start.");
            session.Observers = Task.WhenAll(Observe(session), DrainErrors(session));
            Send(session, new { action = "start", generation = session.NativeGeneration });
            log.Write("INFO", $"DVD session {session.Id} started", disc: Guid.Parse(discId), name: session.Disc.Name);
            return Snapshot(session);
        }
        catch
        {
            if (startMode == "resume") log.Write("ERROR", $"DVD session {session.Id}: bookmark resume could not start", disc: Guid.Parse(discId), name: session.Disc?.Name);
            Retire(session); throw;
        }
        finally { Monitor.Exit(session.Sync); }
    }
    public object Status(string owner, string discId, Guid id)
    { var s = Lookup(owner, discId, id); lock (s.Sync) { Touch(s); return Snapshot(s); } }
    public void Heartbeat(string owner, string discId, Guid id)
    { var s = Lookup(owner, discId, id); lock (s.Sync) Touch(s); }
    public void Stop(string owner, string discId, Guid id)
    {
        if (!sessions.TryGetValue(id, out var s)) return;
        lock (s.Sync) { ValidateOwner(s, owner, discId); Retire(s); }
    }

    public object Command(string owner, string discId, Guid id, DvdSessionCommand command)
    {
        var s = Lookup(owner, discId, id);
        lock (s.Sync)
        {
            Touch(s);
            if (s.ResourcesReleased) throw Error(410, "session-ended", "Open a new DVD session.");
            if (command.RequestId == Guid.Empty) throw Error(400, "request-id-required", "A command requestId is required.");
            string fingerprint = JsonSerializer.Serialize(command);
            if (s.Commands.TryGetValue(command.RequestId, out var prior))
            { if (prior != fingerprint) throw Error(409, "request-id-conflict", "Command identity was reused."); return Snapshot(s); }
            if (command.Action is not ("button" or "menu" or "returnToLastMenu" or "stillComplete" or "started" or "progress" or "pause" or "resume" or "complete" or "playbackFailed" or "stop"))
                throw Error(400, "unsupported-command", "Unsupported core DVD session command.");
            bool playbackEvent = command.Action is "started" or "progress" or "pause" or "resume" or "complete" or "playbackFailed" || command.Action == "stop" && command.PlaybackId.HasValue;
            // Revisions protect decisions about the displayed menu; playback IDs
            // protect delayed player callbacks across navigation. A harmless state
            // revision must not invalidate callbacks for the same active video.
            if (playbackEvent && (command.PlaybackId == null || command.PlaybackId != s.Playback)) throw Error(409, "stale-playback", "Playback identity is no longer current.");
            if (!playbackEvent && command.Action != "stop" && command.Revision != s.Revision) throw Error(409, "stale-revision", "Refresh session state before acting.");
            if ((command.Action is "pause" or "resume") && s.State is not ("playing" or "awaitingCompletion"))
                throw Error(409, "playback-not-ready", "Pause/resume requires playable media.");
            if ((command.Action is "menu" or "returnToLastMenu") && s.State is not ("menu" or "playing" or "awaitingCompletion" or "still"))
                throw Error(409, "navigation-not-ready", "Wait for the current transition before requesting the DVD menu.");
            if (s.FilterRequest is not null && command.Action is ("button" or "menu" or "returnToLastMenu" or "stillComplete" or "complete" or "pause" or "resume"))
                throw Error(409, "filter-change-pending", "Wait for the filter selection acknowledgment before navigating.");
            string? native = null;
            switch (command.Action)
            {
                case "button":
                    if (s.State != "menu" || s.Menu?["buttons"] is not JsonArray buttons || !buttons.Any(b => b?["id"]?.GetValue<int>() == command.Button))
                        throw Error(409, "invalid-button", "Button is not on the current menu.");
                    s.NaturalCompletion = false; native = "button"; break;
                case "menu": s.NaturalCompletion = false; native = "menu"; break;
                case "returnToLastMenu": s.NaturalCompletion = false; native = "returnToLastMenu"; break;
                case "stop":
                    if (command.PlaybackId is not null && command.PlaybackId != s.Playback) throw Error(409, "stale-playback", "Playback identity is no longer current.");
                    s.State = "stopped"; s.Revision++; ReleaseResources(s); break;
                case "complete":
                    if (s.State != "awaitingCompletion") throw Error(409, "encoding-not-complete", "Retry completion after the finite stream is ready.");
                    s.NaturalCompletion = true; native = "complete"; break;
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
                // This internal generation rejects queued output from interrupted
                // native work. It is separate from the public revision and menu
                // instance, which also guard a button racing with timer expiry.
                if (native is not ("pause" or "resume")) s.NativeGeneration++;
                Send(s, new { action = native, button = command.Button, playbackId = command.PlaybackId, generation = s.NativeGeneration,
                    positionSeconds = command.PositionSeconds, menuInstance = native == "button" ? s.MenuInstance : null });
                if (native is "pause" or "resume")
                {
                    bool paused = native == "pause";
                    if (s.Paused != paused) { s.Paused = paused; s.Revision++; }
                }
                else { s.State = "starting"; s.Menu = null; s.AutomaticContinuation = null; s.Playback = null; s.DurationSeconds = null; s.Paused = false; s.Revision++; s.Changed = DateTimeOffset.UtcNow; }
            }
            s.Commands.Add(command.RequestId, fingerprint);
            // Bounded replay storage; old requests still carry revisions/playback identities.
            if (s.Commands.Count > 256) s.Commands.Remove(s.Commands.Keys.First());
            if (command.Action != "progress") log.Write("INFO", $"DVD session {id}: {(command.Action == "resume" ? "unpaused" : command.Action)}; playbackId={command.PlaybackId}", disc: Guid.Parse(discId), name: s.Disc?.Name);
            return Snapshot(s);
        }
    }
    private void Send(Session s, object command)
    {
        try
        {
            s.Process!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(command)).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            s.Process.StandardInput.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException) { Fail(s, "Native helper connection closed."); throw Error(503, "helper-failed", "Native DVD helper stopped."); }
    }
    private async Task Observe(Session s)
    {
        try
        {
            while (await s.Process!.StandardOutput.ReadLineAsync() is string line)
            {
                using var json = JsonDocument.Parse(line);
                ApplyNativeEvent(s, json.RootElement);
            }
            lock (s.Sync) if (sessions.ContainsKey(s.Id) && s.State is not ("stopped" or "failed")) Fail(s, "Native DVD helper exited.");
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { lock (s.Sync) if (sessions.ContainsKey(s.Id)) Fail(s, "Native DVD session failed: " + e.Message); }
    }
    // Shared event boundary for helper output and deterministic lifecycle checks.
    private void ApplyNativeEvent(Session s, JsonElement value)
    {
        lock (s.Sync)
        {
            if (!sessions.ContainsKey(s.Id) || s.ResourcesReleased) return;
            if (value.TryGetProperty("signal", out var signal) && signal.GetString() == "checkpoint")
            {
                if (value.TryGetProperty("requestId", out var request) && s.CheckpointRequests.TryGetValue(request.GetGuid(), out var completion) &&
                    value.TryGetProperty("playbackId", out var reportPlayback) && reportPlayback.GetGuid() == s.Playback)
                    completion.TrySetResult(value.TryGetProperty("checkpoint", out var saved) && saved.ValueKind == JsonValueKind.Object ? saved.Clone() : null);
                return;
            }
            if (ApplyFilterEvent(s, value)) return;
            if (!value.TryGetProperty("state", out var state)) return;
            // Queued events from the interrupted encoder must never restore
            // its playback ID or overwrite the replacement menu/state.
            if (!value.TryGetProperty("generation", out var generation))
                throw new InvalidOperationException("Native helper protocol is outdated. Replace the complete dvdnav folder.");
            if (generation.GetInt64() != s.NativeGeneration) return;
            s.State = state.GetString()!; s.Revision++; s.Changed = DateTimeOffset.UtcNow;
            Guid? nextPlayback = value.TryGetProperty("playbackId", out var playback) ? playback.GetGuid() : null;
            if (nextPlayback != s.Playback || nextPlayback is null) { s.DurationSeconds = null; s.AppliedFilter = null; s.FilterPosition = null; }
            s.Playback = nextPlayback;
            if (s.State == "preparingPlayback" && s.Playback is not null)
            {
                s.DurationSeconds = ReadTitleDuration(s.Disc.Manifest, value);
                s.CheckpointEligible = value.TryGetProperty("domain", out var domain) && domain.GetInt32() == 2;
                if (s.BookmarkPlayback != s.Playback)
                {
                    s.BookmarkPlayback = s.Playback;
                    s.BookmarkStarted = false; s.LastSavedPosition = -15; s.LastReportedPosition = -1;
                    s.BookmarkStatus = s.CheckpointEligible ? "pending" : "unavailable";
                }
            }
            s.HasMenuCheckpoint = value.TryGetProperty("hasMenuCheckpoint", out var checkpoint) && checkpoint.GetBoolean();
            if (value.TryGetProperty("paused", out var paused)) s.Paused = paused.GetBoolean();
            if (s.State == "playing" && s.SelectedFilter == "none") { s.AppliedFilter = "none"; s.FilterPosition = 0; }
            if (s.State is not ("starting" or "playing" or "awaitingCompletion" or "preparingPlayback")) s.Paused = false;
            if (value.TryGetProperty("error", out var error)) s.Error = error.GetString();
            if (value.TryGetProperty("errorCode", out var errorCode)) s.ErrorCode = errorCode.GetString();
            if (value.TryGetProperty("menu", out var menu)) s.Menu = BuildMenu(s, menu);
            s.MenuInstance = value.TryGetProperty("menuInstance", out var menuInstance) ? menuInstance.GetGuid() : null;
            s.AutomaticContinuation = s.State == "menu" &&
                value.TryGetProperty("automaticContinuation", out var continuation) && continuation.ValueKind == JsonValueKind.Object
                ? new(continuation.GetProperty("timerId").GetGuid(), continuation.GetProperty("expiresUtc").GetDateTimeOffset())
                : null;
            if (s.State == "still")
            { s.StillSeconds = value.GetProperty("seconds").GetInt32(); s.StillUntil = value.GetProperty("expiresUtc").ValueKind == JsonValueKind.Null ? null : value.GetProperty("expiresUtc").GetDateTimeOffset(); }
            if (s.NaturalCompletion && s.State is "menu" or "stopped")
            {
                TryBookmark(s, () => bookmarks.Clear(s.UserId, Guid.Parse(s.DiscId), s.Id));
                s.NaturalCompletion = false;
            }
            if (s.State is "failed" or "stopped") ReleaseResources(s);
            log.Write("INFO", $"DVD session {s.Id}: {s.State}", disc: Guid.Parse(s.Disc.DiscId), name: s.Disc.Name);
        }
    }
    private async Task DrainErrors(Session s)
    {
        try
        {
            while (await s.Process!.StandardError.ReadLineAsync() is string line)
            {
                lock (s.Sync)
                {
                    string tail = s.LastDiagnostic + line + "\n";
                    s.LastDiagnostic = tail.Length > 1024 ? tail[^1024..] : tail;
                }
                if (line.StartsWith("DVD buffer diagnostic:", StringComparison.Ordinal))
                {
                    LogBufferDiagnostic(s, line);
                    continue;
                }
                if (line.StartsWith("DVD playback encoder:", StringComparison.Ordinal) || line.StartsWith("DVD bookmark resume:", StringComparison.Ordinal) || DvdEncodingLog.IsDiagnostic(line))
                    log.Write(line == "DVD bookmark resume: restoration failed" || line.Contains("; filtered playback failed:", StringComparison.Ordinal) ? "ERROR" : "INFO",
                        line.StartsWith("DVD bookmark resume:", StringComparison.Ordinal) ? $"DVD session {s.Id}: {line}" : line,
                        disc: Guid.Parse(s.Disc.DiscId), name: s.Disc.Name);
            }
        }
        catch (IOException) { }
    }
    // Use only the scanner's linear-title estimate and exact native coordinates.
    // Missing or malformed optional timing data must not prevent DVD playback.
    // This is full-title duration, including when entry was through a chapter.
    // It is not this HLS unit's length or an elapsed/seek timeline; branched or
    // ambiguous mappings must stay unknown instead of presenting a misleading total.
    private static double? ReadTitleDuration(JsonElement manifest, JsonElement playback)
    {
        static bool Integer(JsonElement value, string key, out int number)
        {
            number = 0;
            return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field)
                && field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out number);
        }
        if (!Integer(playback, "domain", out int domain) || domain != 2
            || !Integer(playback, "title", out int title) || title <= 0
            || !Integer(playback, "titleSet", out int titleSet) || titleSet <= 0
            || !Integer(playback, "pgc", out int pgc) || pgc <= 0
            || manifest.ValueKind != JsonValueKind.Object || !manifest.TryGetProperty("disc", out var disc)
            || disc.ValueKind != JsonValueKind.Object || !disc.TryGetProperty("titles", out var titles)
            || titles.ValueKind != JsonValueKind.Array) return null;
        double? duration = null;
        bool matched = false;
        foreach (var candidate in titles.EnumerateArray())
        {
            if (!Integer(candidate, "number", out int number) || number != title
                || !Integer(candidate, "titleSet", out int set) || set != titleSet) continue;
            if (matched) return null; // Ambiguous title identity.
            matched = true;
            if (!candidate.TryGetProperty("pgcs", out var pgcs) || pgcs.ValueKind != JsonValueKind.Array
                || pgcs.GetArrayLength() != 1 || pgcs[0].ValueKind != JsonValueKind.Number
                || !pgcs[0].TryGetInt32(out int chain) || chain != pgc
                || !candidate.TryGetProperty("linearDurationSeconds", out var seconds)
                || seconds.ValueKind != JsonValueKind.Number || !seconds.TryGetDouble(out double value)
                || !double.IsFinite(value) || value <= 0) return null;
            duration = value;
        }
        return duration;
    }
    private static JsonObject BuildMenu(Session s, JsonElement menu)
    {
        int vts = menu.GetProperty("Vts").GetInt32(); uint sector = menu.GetProperty("Sector").GetUInt32();
        var matches = s.Disc.Manifest.GetProperty("disc").GetProperty("menuAssets").EnumerateArray().Where(a =>
            a.GetProperty("titleSet").GetInt32() == vts && a.GetProperty("firstSector").GetUInt32() <= sector && a.GetProperty("lastSector").GetUInt32() >= sector).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"Menu asset is absent or ambiguous. Rescan this disc. " +
                $"Asset title set={vts}, reported title set={menu.GetProperty("ReportedVts")}, " +
                $"domain={menu.GetProperty("Domain")}, PGC={menu.GetProperty("Pgc")}, " +
                $"cell={menu.GetProperty("Cell")}, sector={sector}, matches={matches.Length}.");
        var asset = matches[0];
        var discInfo = s.Disc.Manifest.GetProperty("disc");
        var video = vts == 0 ? discInfo.GetProperty("videoManagerMenuVideo") : discInfo.GetProperty("titleSets").EnumerateArray().Single(x => x.GetProperty("number").GetInt32() == vts).GetProperty("menuVideo");
        // Tiny auto-action buttons can be authored routing steps (The Aristocats),
        // not broken hitboxes. Preserve autoAction for client focus handling rather
        // than filtering by size or requiring OK. See docs/menu-auto-action.md.
        var buttons = new JsonArray();
        foreach (var b in menu.GetProperty("navigation").GetProperty("Buttons").EnumerateArray().Where(b => b.GetProperty("Group").GetInt32() == 1))
            buttons.Add(new JsonObject { ["id"] = b.GetProperty("Number").GetInt32(), ["x"] = b.GetProperty("X").GetInt32(), ["y"] = b.GetProperty("Y").GetInt32(),
                ["width"] = b.GetProperty("Width").GetInt32(), ["height"] = b.GetProperty("Height").GetInt32(), ["up"] = b.GetProperty("Up").GetInt32(),
                ["down"] = b.GetProperty("Down").GetInt32(), ["left"] = b.GetProperty("Left").GetInt32(), ["right"] = b.GetProperty("Right").GetInt32(),
                ["autoAction"] = b.GetProperty("AutoAction").GetBoolean() });
        string? Field(string key) => asset.TryGetProperty(key, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
        if (Field("image") == null) throw new InvalidOperationException("Menu image was not extracted. Rescan the disc.");
        return new JsonObject { ["assetId"] = Field("id"), ["imagePath"] = Field("image"), ["videoPath"] = Field("previewVideo"), ["loopPath"] = Field("previewLoop"),
            ["highlightSheet"] = DvdMenuHighlights.Select(asset, menu),
            ["sourceWidth"] = video.GetProperty("width").GetInt32(), ["sourceHeight"] = video.GetProperty("height").GetInt32(), ["aspectRatio"] = video.GetProperty("aspectRatio").GetString(),
            ["selectedButton"] = menu.GetProperty("selectedButton").GetInt32(), ["buttons"] = buttons };
    }
    private object Snapshot(Session s)
    {
        string route = $"{s.Disc.Route}/Sessions/{s.Id:D}";
        return new { schemaVersion = "starfin-dvd-session/1", sessionId = s.Id, revision = s.Revision, state = s.State, error = s.Error, errorCode = s.ErrorCode,
            serverTimeUtc = DateTimeOffset.UtcNow,
            filter = new { selectedId = s.SelectedFilter, appliedId = s.AppliedFilter, pending = s.SelectedFilter != (s.AppliedFilter ?? "none"), playbackId = s.Playback, appliesFromSeconds = s.FilterPosition },
            filterChange = JsonSerializer.SerializeToElement(s.LastFilterChange is { } change
                ? new { requestId = change.RequestId, state = change.State, errorCode = change.ErrorCode, message = change.Message } : null),
            // JsonElement preserves explicit JSON null even with IgnoreNull serialization.
            automaticContinuation = JsonSerializer.SerializeToElement(s.State == "menu" ? s.AutomaticContinuation : null),
            statusPath = route, commandPath = route + "/Commands", heartbeatPath = route + "/Heartbeat", stopPath = route,
            heartbeatIntervalSeconds = 30, idleTimeoutSeconds = 120, paused = s.Paused,
            capabilities = new { canPause = true, canSeek = false, canResume = s.UserId != Guid.Empty, subtitles = true, angleSwitching = false, dvdMenu = true,
                transportVersion = 1, filterSelection = true, returnToLastMenu = true, previous = false, next = false, chapterSelection = false, titleTimeline = false },
            transport = new { canPause = s.Playback != null && s.State is ("playing" or "awaitingCompletion"),
                canRequestMenu = s.State is "menu" or "playing" or "awaitingCompletion" or "still",
                canReturnToLastMenu = s.State is "menu" or "playing" or "awaitingCompletion" or "still",
                hasMenuCheckpoint = s.HasMenuCheckpoint },
            resume = new { saveIntervalSeconds = 15, status = s.BookmarkStatus },
            menu = s.State == "menu" ? s.Menu?.DeepClone() : null,
            playback = s.Playback is Guid playback ? new PlaybackView(playback, route + $"/Media/{playback:D}/index.m3u8",
                "hls", false, s.State == "awaitingCompletion", false, true, s.DurationSeconds) : null,
            still = s.State == "still" ? new { seconds = s.StillSeconds, expiresUtc = s.StillUntil } : null };
    }
    public (byte[] Data, string Mime) Media(string owner, string discId, Guid id, Guid playbackId, string file)
    {
        var s = Lookup(owner, discId, id);
        string directory;
        lock (s.Sync)
        {
            Touch(s);
            if (s.ResourcesReleased || s.Playback != playbackId) throw Missing();
            directory = Path.Combine(s.Directory, playbackId.ToString("N"));
        }
        return DvdSessionMedia.Read(directory, file);
    }
    private Session Lookup(string owner, string discId, Guid id)
    {
        if (disposed || !sessions.TryGetValue(id, out var s)) throw Missing();
        ValidateOwner(s, owner, discId);
        if (!provider.IsAvailable(discId)) { lock (s.Sync) Retire(s); throw Missing(); }
        return s;
    }
    private static void ValidateOwner(Session s, string owner, string discId)
    { if (s.Owner != owner || s.DiscId != discId) throw Missing(); }
    private void Touch(Session s)
    {
        if (!sessions.ContainsKey(s.Id)) throw Missing();
        if (!s.ResourcesReleased) s.LastAccess = DateTimeOffset.UtcNow;
    }
    private void Fail(Session s, string error)
    {
        if (s.ResourcesReleased) return;
        s.State = "failed"; s.Error = error; s.Revision++;
        ReleaseResources(s);
        log.Write("ERROR", $"DVD session {s.Id}: " + error + (s.LastDiagnostic is null ? "" : " | " + s.LastDiagnostic), disc: Guid.Parse(s.DiscId), name: s.Disc?.Name);
    }
    private int sweeping;
    private void SafeSweep()
    {
        if (Interlocked.Exchange(ref sweeping, 1) != 0) return;
        try { Sweep(); }
        catch (Exception e) { log.Write("ERROR", "Session maintenance failed; will retry: " + e.Message); }
        finally { Volatile.Write(ref sweeping, 0); }
    }
    private void Sweep()
    {
        foreach (var id in retired.Where(x => x.Value < DateTimeOffset.UtcNow.AddHours(-1)).Select(x => x.Key)) retired.TryRemove(id, out _);
        foreach (var s in sessions.Values)
        {
            Guid? playback;
            // A slow helper must not prevent maintenance of other sessions.
            if (!Monitor.TryEnter(s.Sync)) continue;
            try
            {
                if (s.ResourcesReleased)
                { if (DateTimeOffset.UtcNow - s.TerminalSince > TimeSpan.FromMinutes(2)) Retire(s); }
                else if (DateTimeOffset.UtcNow - s.LastAccess > TimeSpan.FromSeconds(120) || !provider.IsAvailable(s.DiscId)) Retire(s);
                else if (s.State is "starting" or "preparingPlayback" && DateTimeOffset.UtcNow - s.Changed > TimeSpan.FromSeconds(45)) Fail(s, "DVD session startup timed out.");
            }
            catch (Exception e) { log.Write("ERROR", $"Session {s.Id} maintenance failed: {e.Message}", disc: Guid.Parse(s.DiscId), name: s.Disc?.Name); }
            finally { playback = s.Playback; Monitor.Exit(s.Sync); }
            if (!s.ResourcesReleased) DvdSessionMedia.Prune(s.Directory, playback, s.ObsoleteMedia, message => log.Write("WARN", $"Session {s.Id}: {message}", disc: Guid.Parse(s.DiscId), name: s.Disc?.Name));
        }
        foreach (var cleanup in cleanups.Where(x => x.Value.IsCompleted)) cleanups.TryRemove(cleanup.Key, out _);
    }
    private void Retire(Session s)
    {
        sessions.TryRemove(s.Id, out _);
        retired[s.Id] = DateTimeOffset.UtcNow;
        if (retired.Count > 4096) retired.TryRemove(retired.Keys.First(), out _);
        ReleaseResources(s);
    }
    private void ReleaseResources(Session s)
    {
        if (s.ResourcesReleased) return;
        bookmarks.Release(s.UserId, Guid.Parse(s.DiscId), s.Id);
        foreach (var pending in s.CheckpointRequests.Values) pending.TrySetResult(null);
        s.CheckpointRequests.Clear();
        if (s.FilterRequest is { } filterRequest)
        {
            SetFilterChange(s, filterRequest.Command, "rejected", "session-ended", "The DVD session ended before the filter change was acknowledged.");
            filterRequest.Completion.TrySetResult(JsonSerializer.SerializeToElement(new { accepted = false, reason = "session-ended" }));
        }
        s.FilterRequest = null;
        s.ResourcesReleased = true; s.TerminalSince = DateTimeOffset.UtcNow;
        s.Playback = null; s.DurationSeconds = null; s.Menu = null; s.AutomaticContinuation = null; s.Paused = false;
        if (s.Pinned) { DvdGenerationPins.Release(s.Disc); s.Pinned = false; }
        // Termination, pipe drains and directory deletion never hold a registry/session lock.
        cleanups[s.Id] = Task.Run(async () =>
        {
            bool exited = s.Process is null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (s.Process is not null)
                    {
                        if (!s.Process.HasExited) s.Process.Kill(true);
                        await s.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        exited = true;
                    }
                    break;
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
                { log.Write("WARN", $"Session {s.Id} process cleanup deferred: {e.Message}", disc: Guid.Parse(s.DiscId), name: s.Disc?.Name); await Task.Delay(1000); }
            }
            if (!exited) { log.Write("ERROR", $"Session {s.Id} helper could not be stopped; cleanup retained for server restart.", disc: Guid.Parse(s.DiscId), name: s.Disc?.Name); return; }
            try { if (s.Observers is not null) await s.Observers.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception e) { log.Write("WARN", $"Session {s.Id} output drain: {e.Message}", disc: Guid.Parse(s.DiscId), name: s.Disc?.Name); }
            s.Process?.Dispose(); s.Lease?.Dispose();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try { ImportPaths.DeleteOwnedDirectory(s.Directory, root); break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { log.Write("WARN", $"Session {s.Id} file cleanup deferred: {e.Message}", disc: Guid.Parse(s.DiscId), name: s.Disc?.Name); await Task.Delay(1000); }
            }
        });
    }
    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; timer.Dispose(); }
        foreach (var s in sessions.Values) lock (s.Sync) Retire(s);
        stopping.Unregister();
        try { Task.WhenAll(cleanups.Values).Wait(TimeSpan.FromSeconds(20)); }
        catch (Exception e) { log.Write("WARN", "Session shutdown cleanup: " + e.Message); }
    }
    private static PlaybackException Error(int status, string code, string message) => new(status, code, message);
    private static PlaybackException Missing() => Error(404, "session-not-found", "DVD session not found.");
    private sealed record PlaybackView(Guid playbackId, string playlistPath, string streamFormat, bool loop,
        bool encodingComplete, bool canSeek, bool canPause,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] double? durationSeconds);

    private sealed record AutomaticContinuationView(Guid timerId, DateTimeOffset expiresUtc);

    private sealed class Session(Guid id, string owner, string discId, string directory)
    {
        public string SelectedFilter = "none", InitialFilter = "none";
        public string? AppliedFilter;
        public double? FilterPosition;
        public (DvdSessionCommand Command, TaskCompletionSource<JsonElement> Completion)? FilterRequest;
        public FilterChangeResult? LastFilterChange;
        public readonly object Sync = new();
        public readonly SemaphoreSlim CommandGate = new(1, 1);
        public Dictionary<string, DateTimeOffset> ObsoleteMedia = [];
        public volatile bool ResourcesReleased;
        public bool Pinned;
        public DateTimeOffset TerminalSince;
        public string DiscId = discId, Ffmpeg = "";
        public Task? Observers;
        public Guid Id = id;
        public Guid UserId;
        public string StartMode = "normal", BookmarkStatus = "unavailable";
        public bool BookmarkStarted, ResumeInitial, NaturalCompletion, CheckpointEligible;
        public Guid? BookmarkPlayback;
        public double LastReportedPosition = -1, LastSavedPosition = -15;
        public Dictionary<Guid, TaskCompletionSource<JsonElement?>> CheckpointRequests = [];
        public string Owner = owner, Directory = directory, State = "starting";
        public DvdDisc Disc = null!;
        public FileStream? Lease;
        public Process? Process;
        public long Revision = 1;
        public long NativeGeneration = 1;
        public DateTimeOffset LastAccess = DateTimeOffset.UtcNow, Changed = DateTimeOffset.UtcNow;
        public string? Error, ErrorCode, LastDiagnostic;
        public Guid? Playback;
        public Guid? MenuInstance;
        public double? DurationSeconds;
        public JsonObject? Menu;
        public AutomaticContinuationView? AutomaticContinuation;
        public bool Paused;
        public bool HasMenuCheckpoint;
        public int StillSeconds;
        public DateTimeOffset? StillUntil;
        public Dictionary<Guid, string> Commands = [];
    }
}
