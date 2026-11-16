using System.Diagnostics;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Starfin.Dvd.Plugin;

/// <summary>Finite, owner-bound content streams. Deliberately separate from shared menu loops.</summary>
public sealed class DvdPlaybackManager : IDisposable
{
    private readonly object _gate = new();
    private readonly DvdPlaybackSource _source;
    private readonly ILogger<DvdPlaybackManager> _logger;
    private readonly string _root;
    private readonly Dictionary<Guid, Session> _sessions = [];
    private readonly Dictionary<Guid, DateTimeOffset> _retired = [];
    private readonly HashSet<string> _pendingDeletes = [];
    private readonly Timer _timer;
    private readonly CancellationTokenRegistration _stopping;
    private bool _disposed;

    public DvdPlaybackManager(DvdPlaybackSource source, IApplicationPaths paths,
        IHostApplicationLifetime lifetime, ILogger<DvdPlaybackManager> logger)
    {
        _source = source;
        _logger = logger;
        _root = Path.GetFullPath(Path.Combine(paths.TempDirectory, "starfin-dvd-playback"));
        Directory.CreateDirectory(_root);
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            try
            {
                using (new FileStream(Path.Combine(directory, ".owner"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                DeleteDirectory(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _timer = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        _stopping = lifetime.ApplicationStopping.Register(StopAll);
    }

    public Guid Start(string owner, string discId, StartDvdPlaybackRequest request)
    {
        var selection = _source.Resolve(discId, request);
        var input = _source.RequireAvailable(discId);
        lock (_gate)
        {
            if (_disposed) throw Error(503, "server-stopping", "The server is stopping.");
            if (_retired.ContainsKey(request.RequestId)) throw Error(410, "session-expired", "Use a new requestId to start another playback.");
            if (_sessions.TryGetValue(request.RequestId, out var existing))
            {
                if (existing.Owner != owner) throw Missing();
                if (existing.Selection != selection) throw Error(409, "request-id-conflict", "A requestId cannot be reused for a different selection.");
                existing.LastAccess = DateTimeOffset.UtcNow;
                return existing.Id;
            }
            if (_sessions.Values.Count(s => s.Owner != owner) >= 2)
                throw Error(429, "playback-limit", "The POC supports at most two concurrent content sessions.");
            var id = request.RequestId;
            var directory = Path.Combine(_root, id.ToString("N"));
            Directory.CreateDirectory(directory);
            FileStream? lease = null;
            Process? process = null;
            try
            {
                lease = new FileStream(Path.Combine(directory, ".owner"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                var start = new ProcessStartInfo(input.FfmpegPath)
                {
                    WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true
                };
                foreach (var argument in _source.CreateArguments(selection, input.IsoPath)) start.ArgumentList.Add(argument);
                process = new Process { StartInfo = start };
                var session = new Session(id, owner, selection, directory, lease, process);
                process.ErrorDataReceived += (_, e) => { if (e.Data is not null) session.AddDiagnostic(e.Data); };
                if (!process.Start()) throw new IOException("FFmpeg did not start.");
                process.BeginErrorReadLine();
                // A new selection supersedes this authenticated session's old content only.
                foreach (var previous in _sessions.Values.Where(s => s.Owner == owner).ToArray()) Retire(previous);
                _sessions.Add(id, session);
                _logger.LogInformation("Started DVD playback {SessionId}: title {Title}, chapter {Chapter}, audio {Audio}", id, selection.TitleNumber, selection.ChapterNumber, selection.AudioTrackNumber);
                return id;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (process is not null) StopProcess(process);
                if (lease is not null)
                {
                    lease.Dispose();
                    DeleteDirectory(directory);
                }
                _logger.LogWarning(e, "Could not start DVD playback {SessionId}", id);
                throw Error(503, "start-failed", "Could not start DVD playback. Check the server log and DVD-capable FFmpeg installation.");
            }
        }
    }

    public object GetStatus(string owner, Guid id, string discId, bool touch = true)
    {
        lock (_gate)
        {
            var session = Find(owner, id, discId);
            if (touch) session.LastAccess = DateTimeOffset.UtcNow;
            Refresh(session);
            string route = $"{_source.Route(discId)}/Playback/{id:D}";
            return new
            {
                schemaVersion = "starfin-dvd-playback/0.1", sessionId = id,
                state = session.State, error = session.Error,
                playlistPath = route + "/index.m3u8", statusPath = route,
                heartbeatPath = route + "/Heartbeat", stopPath = route,
                streamFormat = "hls", isLive = false, loop = false, canSeek = false, canPause = true,
                heartbeatIntervalSeconds = 30, idleTimeoutSeconds = 120,
                titleNumber = session.Selection.TitleNumber, chapterNumber = session.Selection.ChapterNumber,
                audioTrackNumber = session.Selection.AudioTrackNumber,
                subtitlesEnabled = false, infoTextEnabled = false,
                playbackPositionBasis = "relative-to-selected-chapter"
            };
        }
    }

    public async Task<string> GetPlaylistAsync(string owner, Guid id, string discId, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var session = Find(owner, id, discId);
                session.LastAccess = DateTimeOffset.UtcNow;
                Refresh(session);
                if (session.State == "failed") throw Error(503, "playback-failed", session.Error!);
                var text = ReadPlaylist(session);
                if (text is not null && (CountSegments(text) >= 3 || (session.State == "completed" && CountSegments(text) > 0)))
                    return text;
                if (DateTimeOffset.UtcNow > deadline)
                    throw Error(503, "playlist-not-ready", "Playback is not ready. Check session status or retry the playlist shortly.");
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    public byte[] GetSegment(string owner, Guid id, string discId, string name)
    {
        if (!Regex.IsMatch(name, @"\Asegment-[0-9]+\.ts\z", RegexOptions.CultureInvariant)) throw Missing();
        lock (_gate)
        {
            var session = Find(owner, id, discId);
            Refresh(session);
            if (session.State == "failed") throw Error(503, "playback-failed", session.Error!);
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(session.Directory, name));
                session.LastAccess = DateTimeOffset.UtcNow;
                return bytes;
            }
            catch (IOException) { throw Missing(); }
        }
    }

    public void Heartbeat(string owner, Guid id, string discId)
    {
        lock (_gate) Find(owner, id, discId).LastAccess = DateTimeOffset.UtcNow;
    }

    public void Stop(string owner, Guid id, string discId)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var session)) return; // Idempotent stop, no existence disclosure.
            if (session.Owner != owner || session.Selection.DiscId != discId) throw Missing();
            Retire(session);
        }
    }

    private Session Find(string owner, Guid id, string discId)
    {
        if (_disposed || !_sessions.TryGetValue(id, out var session) || session.Owner != owner || session.Selection.DiscId != discId) throw Missing();
        return session;
    }

    private void Refresh(Session session)
    {
        if (session.State is "failed" or "completed") return;
        var playlist = ReadPlaylist(session);
        if (session.Process.HasExited)
        {
            if (session.Process.ExitCode == 0 && playlist is not null && CountSegments(playlist) > 0
                && playlist.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                session.State = "completed"; // Encoding finished; client may still be playing buffered segments.
                _logger.LogInformation("DVD playback encoding completed for {SessionId}", session.Id);
            }
            else Fail(session, "DVD processing failed. Check the server log.");
            return;
        }
        if (playlist is not null && CountSegments(playlist) >= 3) session.State = "streaming";
        var now = DateTimeOffset.UtcNow;
        if (session.State == "starting" && now - session.Started > TimeSpan.FromSeconds(45))
            Fail(session, "DVD processing did not produce playable output within 45 seconds.");
        else if (session.State == "streaming" && DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(session.Directory, "index.m3u8")) > TimeSpan.FromSeconds(45))
            Fail(session, "DVD processing stopped producing segments.");
    }

    private void Fail(Session session, string error)
    {
        session.State = "failed";
        session.Error = error;
        // Keep the process wrapper until retirement so status requests remain safe.
        try { if (!session.Process.HasExited) session.Process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception e) { _logger.LogWarning(e, "Failed to stop DVD playback {SessionId}", session.Id); }
        _logger.LogWarning("DVD playback {SessionId} failed: {Reason}. FFmpeg: {Diagnostic}", session.Id, error, session.Diagnostic);
    }

    private static int CountSegments(string text) => text.Split('\n').Count(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal));
    private static string? ReadPlaylist(Session session)
    {
        try { return File.ReadAllText(Path.Combine(session.Directory, "index.m3u8")); }
        catch (IOException) { return null; }
    }

    private void Sweep()
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var session in _sessions.Values.ToArray())
            {
                try
                {
                    Refresh(session);
                    // Event HLS retains segments for pause/resume; cap both disk and session lifetime.
                    if (now - session.LastAccess > TimeSpan.FromSeconds(120) || now - session.Started > TimeSpan.FromHours(3))
                    { Retire(session); continue; }
                    if (session.State is not "failed" && Directory.EnumerateFiles(session.Directory, "*.ts").Sum(p => new FileInfo(p).Length) > 8L * 1024 * 1024 * 1024)
                        Fail(session, "Playback reached the POC's 8 GiB temporary-storage limit.");
                }
                catch (IOException e) { _logger.LogWarning(e, "Playback output became unavailable"); Fail(session, "Playback storage is unavailable."); }
                catch (UnauthorizedAccessException e) { _logger.LogWarning(e, "Playback output access denied"); Fail(session, "Playback storage is unavailable."); }
            }
            foreach (var id in _retired.Where(p => p.Value < now).Select(p => p.Key).ToArray()) _retired.Remove(id);
            foreach (var directory in _pendingDeletes.ToArray()) DeleteDirectory(directory);
        }
    }

    private void Retire(Session session)
    {
        _sessions.Remove(session.Id);
        _retired[session.Id] = DateTimeOffset.UtcNow.AddMinutes(3);
        StopProcess(session.Process);
        session.Lease.Dispose();
        DeleteDirectory(session.Directory);
        _logger.LogInformation("Stopped DVD playback {SessionId}", session.Id);
    }

    private void StopProcess(Process process)
    {
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception e) { _logger.LogWarning(e, "Could not stop DVD FFmpeg process"); }
        finally { process.Dispose(); }
    }

    private void DeleteDirectory(string directory)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(directory)) != _root || !Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) return;
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); _pendingDeletes.Remove(directory); }
        catch (IOException) { _pendingDeletes.Add(directory); }
        catch (UnauthorizedAccessException) { _pendingDeletes.Add(directory); }
    }

    private void StopAll()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            foreach (var session in _sessions.Values.ToArray()) Retire(session);
        }
    }

    public void Dispose() { StopAll(); _stopping.Dispose(); }
    private static PlaybackException Missing() => Error(404, "session-not-found", "Playback session or segment not found.");
    private static PlaybackException Error(int status, string code, string message) => new(status, code, message);

    private sealed class Session(Guid id, string owner, PlaybackSelection selection, string directory, FileStream lease, Process process)
    {
        private readonly object _diagnosticGate = new();
        private string _diagnostic = "";
        public Guid Id { get; } = id;
        public string Owner { get; } = owner;
        public PlaybackSelection Selection { get; } = selection;
        public string Directory { get; } = directory;
        public FileStream Lease { get; } = lease;
        public Process Process { get; } = process;
        public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastAccess { get; set; } = DateTimeOffset.UtcNow;
        public string State { get; set; } = "starting";
        public string? Error { get; set; }
        public string Diagnostic { get { lock (_diagnosticGate) return _diagnostic; } }
        public void AddDiagnostic(string line)
        {
            lock (_diagnosticGate)
            {
                var text = _diagnostic + "\n" + line;
                _diagnostic = text.Length > 8192 ? text[^8192..] : text;
            }
        }
    }
}
