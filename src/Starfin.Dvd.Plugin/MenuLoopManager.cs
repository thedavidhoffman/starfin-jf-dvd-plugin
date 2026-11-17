using System.Diagnostics;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Starfin.Dvd.Plugin;

/// <summary>Small, bounded live-HLS producer for published scanned menus.</summary>
public sealed class MenuLoopManager : IDisposable
{
    private readonly object _gate = new();
    private readonly IMediaEncoder _encoder;
    private readonly ILogger<MenuLoopManager> _logger;
    private readonly string _root;
    private readonly IDvdDiscProvider _provider;
    private readonly Dictionary<string, Loop> _loops = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _retryAfter = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingDeletes = new(StringComparer.Ordinal);
    private readonly Timer _timer;
    private readonly CancellationTokenRegistration _stopping;
    private bool _disposed;

    public MenuLoopManager(IDvdDiscProvider provider, IMediaEncoder encoder,
        IApplicationPaths paths, IHostApplicationLifetime lifetime, ILogger<MenuLoopManager> logger)
    {
        _encoder = encoder;
        _logger = logger;
        _root = Path.GetFullPath(Path.Combine(paths.TempDirectory, "starfin-dvd-loops"));
        _provider = provider;
        Directory.CreateDirectory(_root);
        // Only GUID directories created by this service qualify. An exclusive owner file
        // keeps a concurrent server instance's active output out of stale cleanup.
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            try
            {
                using (new FileStream(Path.Combine(directory, ".owner"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None)) { }
                DeleteDirectory(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _timer = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        _stopping = lifetime.ApplicationStopping.Register(Stop);
    }

    private (DvdDisc Disc, string File)? Source(string key)
    {
        int separator = key.IndexOf('/');
        if (separator < 1) return null;
        var disc = _provider.Find(key[..separator]);
        if (disc is null) return null;
        string id = key[(separator + 1)..];
        int marker = id.IndexOf('~');
        if (marker > 0 && disc.Generation != id[..marker]) disc = DvdGenerationPins.Find(disc.DiscId, id[..marker]);
        if (disc is null) return null;
        if (disc.Generation is not null)
        {
            string prefix = disc.Generation + "~";
            if (!id.StartsWith(prefix, StringComparison.Ordinal)) return null;
            id = id[prefix.Length..];
        }
        var asset = disc.Manifest.GetProperty("disc").GetProperty("menuAssets").EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("id").GetString() == id);
        if (asset.ValueKind == System.Text.Json.JsonValueKind.Undefined || !asset.TryGetProperty("previewRemuxVideo", out var video)
            || video.ValueKind != System.Text.Json.JsonValueKind.String) return null;
        return (disc, video.GetString()!.Split('/')[^1]);
    }

    public bool Contains(string assetId) => Source(assetId) is not null;

    public async Task<string?> GetPlaylistAsync(string assetId, CancellationToken cancellationToken)
    {
        Loop loop;
        DateTimeOffset deadline;
        lock (_gate)
        {
            if (_disposed || !Contains(assetId)) return null;
            if (_loops.TryGetValue(assetId, out var existing) && existing.Process.HasExited)
                Retire(assetId, existing, failed: true);
            if (_loops.TryGetValue(assetId, out var active)) loop = active;
            else
            {
                if (_retryAfter.TryGetValue(assetId, out var retry) && retry > DateTimeOffset.UtcNow) return null;
                if (_loops.Count >= 4) { var oldest = _loops.MinBy(p => p.Value.LastAccess); Retire(oldest.Key, oldest.Value, failed: false); }
                try { loop = Start(assetId); _loops.Add(assetId, loop); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    _retryAfter[assetId] = DateTimeOffset.UtcNow.AddSeconds(30);
                    _logger.LogWarning(error, "Could not start DVD menu loop {AssetId}", assetId);
                    return null;
                }
            }
            loop.LastAccess = DateTimeOffset.UtcNow;
            deadline = (loop.Ready ? DateTimeOffset.UtcNow : loop.Started).AddSeconds(15);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed || !_loops.TryGetValue(assetId, out var current) || current != loop) return null;
                if (loop.Process.HasExited || IsStalled(loop)) { Retire(assetId, loop, failed: true); return null; }
                var playlist = ReadPlaylist(loop);
                if (playlist is not null) { loop.Ready = true; return playlist; }
                if (DateTimeOffset.UtcNow > deadline)
                { Retire(assetId, loop, failed: true); return null; }
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    public byte[]? GetSegment(string assetId, string generation, string fileName)
    {
        if (!Regex.IsMatch(fileName, @"\Asegment-[0-9]+\.ts\z", RegexOptions.CultureInvariant)) return null;
        lock (_gate)
        {
            if (_disposed || !_loops.TryGetValue(assetId, out var loop) || loop.Generation != generation
                || loop.Process.HasExited) return null;
            try
            {
                // Snapshot under the lifecycle lock: cleanup cannot remove an in-flight response.
                var bytes = File.ReadAllBytes(Path.Combine(loop.Directory, fileName));
                loop.LastAccess = DateTimeOffset.UtcNow;
                return bytes;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }

    private Loop Start(string assetId)
    {
        var generation = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(_root, generation);
        Directory.CreateDirectory(directory);
        FileStream? owner = null;
        Process? process = null;
        try
        {
            owner = new FileStream(Path.Combine(directory, ".owner"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var source = Source(assetId) ?? throw new IOException("Menu preview unavailable.");
            using (var input = source.Disc.OpenAsset(source.File) ?? throw new IOException("Menu preview missing."))
            using (var output = File.Create(Path.Combine(directory, "source.mp4"))) input.CopyTo(output);
            var start = new ProcessStartInfo(_encoder.EncoderPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                WorkingDirectory = directory
            };
            // Prepared closed-GOP H.264/AAC permits runtime stream-copy. Burst the
            // first eight seconds, then pace at 1x; never restart FFmpeg at a loop boundary.
            string[] args = ["-hide_banner", "-loglevel", "warning", "-nostdin", "-y",
                "-readrate", "1", "-readrate_initial_burst", "8", "-readrate_catchup", "1",
                "-stream_loop", "-1", "-i", "source.mp4",
                "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn",
                "-c:v", "copy", "-c:a", "copy",
                "-f", "hls", "-hls_time", "2", "-hls_list_size", "6", "-hls_delete_threshold", "6",
                "-hls_start_number_source", "generic", "-start_number", "0", "-hls_segment_type", "mpegts",
                "-hls_flags", "delete_segments+independent_segments+temp_file+omit_endlist",
                "-hls_segment_filename", "segment-%d.ts", "index.m3u8"];
            foreach (var argument in args) start.ArgumentList.Add(argument);
            process = new Process { StartInfo = start };
            var loop = new Loop(generation, directory, process, owner);
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) loop.AddDiagnostic(e.Data); };
            if (!process.Start()) throw new IOException("FFmpeg did not start.");
            process.BeginErrorReadLine();
            _logger.LogInformation("Started DVD menu loop {AssetId}, generation {Generation}", assetId, generation);
            return loop;
        }
        catch
        {
            if (process is not null) StopProcess(process);
            owner?.Dispose();
            DeleteDirectory(directory);
            throw;
        }
    }

    private static string? ReadPlaylist(Loop loop)
    {
        try
        {
            var lines = File.ReadAllLines(Path.Combine(loop.Directory, "index.m3u8"));
            if (lines.Count(l => l.StartsWith("#EXTINF:", StringComparison.Ordinal)) < 3) return null;
            if (lines.Any(l => l.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))) return null;
            return string.Join('\n', lines.Select(l => l.Length > 0 && l[0] != '#'
                ? loop.Generation + "/" + l : l)) + "\n";
        }
        catch (IOException) { return null; } // Atomic rename may briefly race a reader on Windows.
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool IsStalled(Loop loop)
    {
        if (!loop.Ready) return false;
        try { return DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(loop.Directory, "index.m3u8")) > TimeSpan.FromSeconds(15); }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private void Sweep()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var (id, loop) in _loops.ToArray())
            {
                var now = DateTimeOffset.UtcNow;
                var failed = loop.Process.HasExited || IsStalled(loop) || (!loop.Ready && now - loop.Started > TimeSpan.FromSeconds(15));
                if (failed || now - loop.LastAccess > TimeSpan.FromSeconds(60)) Retire(id, loop, failed);
            }
            foreach (var directory in _pendingDeletes.ToArray()) DeleteDirectory(directory);
        }
    }

    private void Retire(string assetId, Loop loop, bool failed)
    {
        _loops.Remove(assetId);
        StopProcess(loop.Process);
        loop.Owner.Dispose();
        DeleteDirectory(loop.Directory);
        if (failed)
        {
            _retryAfter[assetId] = DateTimeOffset.UtcNow.AddSeconds(30);
            _logger.LogWarning("DVD menu loop {AssetId} failed: {Diagnostic}", assetId, loop.Diagnostic);
        }
    }

    private void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(5000)) _logger.LogWarning("Menu FFmpeg process did not exit within the shutdown deadline");
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception e) { _logger.LogWarning(e, "Could not stop menu FFmpeg process"); }
        finally { process.Dispose(); }
    }

    private void DeleteDirectory(string directory)
    {
        // Never delete outside this component's single-level GUID output directories.
        if (Path.GetDirectoryName(Path.GetFullPath(directory)) != _root
            || !Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) return;
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); _pendingDeletes.Remove(directory); }
        catch (IOException) { _pendingDeletes.Add(directory); }
        catch (UnauthorizedAccessException) { _pendingDeletes.Add(directory); }
    }

    private void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            foreach (var (id, loop) in _loops.ToArray()) Retire(id, loop, failed: false);
        }
    }

    public void Dispose() { Stop(); _stopping.Dispose(); }

    private sealed class Loop(string generation, string directory, Process process, FileStream owner)
    {
        private readonly object _diagnosticGate = new();
        private string _diagnostic = "";
        public string Generation { get; } = generation;
        public string Directory { get; } = directory;
        public Process Process { get; } = process;
        public FileStream Owner { get; } = owner;
        public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset LastAccess { get; set; } = DateTimeOffset.UtcNow;
        public bool Ready { get; set; }
        public string Diagnostic { get { lock (_diagnosticGate) return _diagnostic; } }
        public void AddDiagnostic(string line)
        {
            lock (_diagnosticGate)
            {
                var text = _diagnostic + "\n" + line;
                _diagnostic = text.Length > 4096 ? text[^4096..] : text;
            }
        }
    }
}
