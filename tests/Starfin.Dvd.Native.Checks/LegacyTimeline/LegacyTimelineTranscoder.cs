// Historical timeline comparison harness; not compiled into the native host.
using System.Diagnostics;
using System.Text;
using Starfin.Dvd;

/// <summary>FFmpeg transport and bounded HLS storage, independent of DVD VM state.</summary>
sealed class LegacyTimelineTranscoder : IDisposable
{
    public Process Process { get; private set; } = null!;
    private readonly string directory;
    private readonly string ffmpeg;
    private readonly int audio, format;
    private readonly DvdSubpicture? subpicture;
    private readonly Action<Process>? processChanged;
    private readonly CancellationToken token;
    private DvdEncodingPlan encoding;
    private Task<string> errors = Task.FromResult("");
    private readonly MemoryStream replay = new();
    private bool published;
    private bool completing;
    private LegacyTimelinePipeline? slang;
    private readonly int outputWidth;
    private readonly string filterId;
    private readonly Action<string, double>? filterApplied;
    private readonly bool bufferedPlayback;
    private readonly DvdTitleTimeline? titleTimeline;
    private readonly Func<CheckpointTelemetry>? beginTelemetry;
    private readonly Action? completeTelemetry;
    private CheckpointTelemetry? telemetry;
    private bool CanRetry => !published && encoding.Hardware;
    internal int[] PipelineProcessIds => slang?.ProcessIds ?? [Process.Id];
    internal bool UsesRenderer => slang is not null;
    public bool UsedSoftwareFallback { get; private set; }
    internal const int ReplayLimit = 16 * 1024 * 1024;
    private long nextProbe;
    public LegacyTimelineTranscoder(string ffmpeg, string directory, int audio, int format, CancellationToken token, DvdSubpicture? subpicture = null,
        DvdEncodingPlan? encoding = null, Action<Process>? processChanged = null, int outputWidth = 960, string filterId = "none", Action<string, double>? filterApplied = null, bool bufferedPlayback = false, DvdTitleTimeline? titleTimeline = null,
        Func<CheckpointTelemetry>? beginTelemetry = null, Action? completeTelemetry = null)
    {
        this.directory = directory; this.ffmpeg = ffmpeg; this.audio = audio; this.format = format;
        this.token = token; this.subpicture = subpicture; this.processChanged = processChanged;
        this.encoding = encoding ?? DvdEncodingPlan.Software();
        this.filterId = filterId; this.filterApplied = filterApplied;
        this.bufferedPlayback = bufferedPlayback;
        this.titleTimeline = titleTimeline;
        this.beginTelemetry = beginTelemetry; this.completeTelemetry = completeTelemetry;
        this.outputWidth = outputWidth;
        if (!DvdFilterCatalog.Contains(filterId)) throw new ArgumentException("Unknown DVD filter.", nameof(filterId));
        Start();
    }
    private void Start()
    {
        token.ThrowIfCancellationRequested();
        completing = false;
        telemetry = beginTelemetry?.Invoke();
        if (filterId != "none" || telemetry is not null)
        {
            try { slang = new LegacyTimelinePipeline(ffmpeg, directory, audio, format, subpicture, encoding, outputWidth, token,
                paceInput: !bufferedPlayback, filterId: filterId, applied: filterApplied, height: 720, titleTimeline: titleTimeline, telemetry: telemetry); }
            catch { telemetry?.Dispose(); throw; }
            Process = slang.Input;
            processChanged?.Invoke(Process);
            return;
        }
        var start = new ProcessStartInfo(ffmpeg) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true };
        var arguments = LegacyTimelineArguments.Playback(audio, format, subpicture, encoding, !bufferedPlayback, titleTimeline is not null);
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        Console.Error.WriteLine("DVD encoding: no filter; DVD-resolution playback.");
        DvdEncodingLog.Command(Console.Error.WriteLine, UsedSoftwareFallback ? "playback software retry" : "playback", start);
        var observe = titleTimeline?.BeginEncoder();
        Process = Process.Start(start) ?? throw new IOException("FFmpeg did not start.");
        errors = PlaybackProcessDiagnostics.Capture(Process, UsedSoftwareFallback ? "FFmpeg fallback" : "FFmpeg playback", observe);
        processChanged?.Invoke(Process);
        Console.Error.WriteLine($"DVD playback encoder: {encoding.Encoder}. {encoding.Reason}");
    }
    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CanRetry)
        {
            if (replay.Length + bytes.Length > ReplayLimit)
                await RetrySoftwareAsync("Playback startup exceeded the 16 MiB replay budget.", cancellationToken);
            else replay.Write(bytes.Span);
        }
        try
        {
            slang?.ThrowIfFailed();
            if (Process.HasExited) throw new IOException("FFmpeg exited while receiving DVD data.");
            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (CanRetry) startupTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            await Process.StandardInput.BaseStream.WriteAsync(bytes, startupTimeout.Token);
        }
        catch (Exception e) when ((e is IOException or OperationCanceledException) && CanRetry && !cancellationToken.IsCancellationRequested)
        {
            // Replay already includes this write. Never read or execute the DVD VM again.
            await RetrySoftwareAsync(e.Message, cancellationToken);
        }
    }
    private async Task RetrySoftwareAsync(string reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool wasSlang = slang is not null;
        StopProcess();
        telemetry?.Dispose(); telemetry = null;
        string diagnostic = await errors;
        if (wasSlang) { slang!.Dispose(); slang = null; }
        else Process.Dispose();
        File.WriteAllText(Path.Combine(directory, "hardware-ffmpeg.log"), reason + "\n" + diagnostic);
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (name is "index.m3u8" or "index.m3u8.tmp" || name.StartsWith("segment-", StringComparison.Ordinal)
                && (name.EndsWith(".ts", StringComparison.Ordinal) || name.EndsWith(".ts.tmp", StringComparison.Ordinal))) File.Delete(path);
        }
        Console.Error.WriteLine("DVD encoding: " + (wasSlang ? "Playback startup failed; retrying selected filter with software encoding. " : "Hardware startup failed. ") + reason);
        encoding = DvdEncodingPlan.Software("Playback startup failed; replaying buffered DVD input. " + reason);
        UsedSoftwareFallback = true;
        Start();
        await Process.StandardInput.BaseStream.WriteAsync(replay.GetBuffer().AsMemory(0, checked((int)replay.Length)), cancellationToken);
        replay.SetLength(0);
    }
    public bool Ready()
    {
        if (Environment.TickCount64 < nextProbe) return false;
        nextProbe = Environment.TickCount64 + 100;
        bool ready = (slang?.Healthy ?? true) && (!Process.HasExited || Process.ExitCode == 0) && PlaylistReady(Path.Combine(directory, "index.m3u8"));
        if (ready) { published = true; replay.SetLength(0); }
        return ready;
    }
    internal void CheckPipeline()
    {
        token.ThrowIfCancellationRequested();
        if (slang is not null) slang.ThrowIfFailed();
        else CheckProcess(Process, completing);
    }
    internal static void CheckProcess(Process process, bool completing)
    {
        // A held producer makes no writes: process death must be detected here,
        // not deferred until the next pipe write. EOF is expected only after input closes.
        if (process.HasExited && (!completing || process.ExitCode != 0))
            throw new IOException($"FFmpeg playback exited unexpectedly (exitCode={process.ExitCode}).");
    }
    public async Task CompleteAsync(CancellationToken token)
    {
        try { await FinishAsync(token); }
        catch (Exception e) when ((e is IOException or TimeoutException) && CanRetry && !token.IsCancellationRequested)
        {
            await RetrySoftwareAsync(e.Message, token);
            await FinishAsync(token);
        }
        // Single-frame DVD transition cells can produce a rounded target of zero.
        // Keep media/timestamps intact while giving HLS clients a positive target.
        string playlistPath = Path.Combine(directory, "index.m3u8");
        string playlistText = File.ReadAllText(playlistPath);
        string compatiblePlaylist = System.Text.RegularExpressions.Regex.Replace(playlistText,
            @"(?m)^#EXT-X-TARGETDURATION:0\r?$", "#EXT-X-TARGETDURATION:1");
        if (compatiblePlaylist != playlistText)
        {
            File.WriteAllText(playlistPath + ".tmp", compatiblePlaylist);
            File.Move(playlistPath + ".tmp", playlistPath, overwrite: true);
        }
    }
    private async Task FinishAsync(CancellationToken token)
    {
        completing = true;
        if (slang is not null)
        {
            await slang.CompleteAsync(token);
            if (telemetry is not null) { await telemetry.CompleteAsync(token); completeTelemetry?.Invoke(); }
            return;
        }
        Process.StandardInput.Close();
        await Process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);
        string diagnostic = await errors;
        File.WriteAllText(Path.Combine(directory, "ffmpeg.log"), diagnostic);
        if (Process.ExitCode != 0 || !File.Exists(Path.Combine(directory, "index.m3u8"))) throw new IOException("DVD encoding failed: " + diagnostic);
    }
    private void StopProcess()
    {
        if (slang is not null) { slang.Dispose(); return; }
        try { if (!Process.HasExited) Process.Kill(true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { Process.WaitForExit(5000); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { errors.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException e) { Console.Error.WriteLine(e.GetBaseException().Message); }
    }
    public void Dispose() { StopProcess(); telemetry?.Dispose(); if (slang is null) Process.Dispose(); replay.Dispose(); }
    internal static IEnumerable<string> EncoderArguments(int audio, int format, DvdSubpicture? subpicture = null, DvdEncodingPlan? encoding = null)
        => LegacyTimelineArguments.Playback(audio, format, subpicture, encoding ?? DvdEncodingPlan.Software(), true, false);
    private static bool PlaylistReady(string path)
    {
        try { using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var reader = new StreamReader(file); return reader.ReadToEnd().Split("#EXTINF:").Length >= 4; }
        catch (IOException) { return false; }
    }

}
