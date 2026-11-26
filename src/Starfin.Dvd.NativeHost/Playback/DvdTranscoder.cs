using System.Diagnostics;
using System.Text;
using Starfin.Dvd;

/// <summary>FFmpeg transport and bounded HLS storage, independent of DVD VM state.</summary>
sealed class DvdTranscoder : IDisposable
{
    public Process Process { get; private set; } = null!;
    private readonly string directory;
    private readonly string ffmpeg;
    private readonly int audio, format;
    private DvdAudioStartup? audioStartup;
    private bool omitAbsentAudio;
    private readonly DvdSubpicture? subpicture;
    private readonly Action<Process>? processChanged;
    private readonly CancellationToken token;
    private DvdEncodingPlan encoding;
    private Task<string> errors = Task.FromResult("");
    private readonly MemoryStream replay = new();
    private bool published;
    private bool completing;
    private DvdPlaybackPipeline? pipeline;
    private readonly int outputWidth;
    private readonly string filterId;
    private readonly Action<string, double>? filterApplied;
    private readonly bool bufferedPlayback;
    private readonly HlsPublicationWindow publication;
    private readonly Func<CheckpointTelemetry>? beginTelemetry;
    private readonly Action? completeTelemetry;
    private CheckpointTelemetry? telemetry;
    private bool CanRetry => !published && encoding.Hardware;
    internal int[] PipelineProcessIds => pipeline?.ProcessIds ?? (Process is null ? [] : [Process.Id]);
    internal IReadOnlyDictionary<string, int> PipelineWorkers => pipeline?.WorkerProcessIds ?? new Dictionary<string, int>();
    internal bool UsesRenderer => pipeline?.UsesRenderer == true;
    public bool UsedSoftwareFallback { get; private set; }
    internal const int ReplayLimit = 16 * 1024 * 1024;
    private long nextProbe;
    public DvdTranscoder(string ffmpeg, string directory, int audio, int format, CancellationToken token, DvdSubpicture? subpicture = null,
        DvdEncodingPlan? encoding = null, Action<Process>? processChanged = null, int outputWidth = 960, string filterId = "none", Action<string, double>? filterApplied = null, bool bufferedPlayback = false, HlsPublicationWindow? publication = null,
        Func<CheckpointTelemetry>? beginTelemetry = null, Action? completeTelemetry = null)
    {
        this.directory = directory; this.ffmpeg = ffmpeg; this.audio = audio; this.format = format;
        this.token = token; this.subpicture = subpicture; this.processChanged = processChanged;
        this.encoding = encoding ?? DvdEncodingPlan.Software();
        this.filterId = filterId; this.filterApplied = filterApplied;
        this.bufferedPlayback = bufferedPlayback;
        this.publication = publication ?? new(directory);
        this.beginTelemetry = beginTelemetry; this.completeTelemetry = completeTelemetry;
        this.outputWidth = outputWidth;
        if (!DvdFilterCatalog.Contains(filterId)) throw new ArgumentException("Unknown DVD filter.", nameof(filterId));
        // Establish the attempt before the native reader indexes any buffered
        // NAV packets; starting workers later must not reset those measurements.
        telemetry = beginTelemetry?.Invoke();
        if (filterId != "none" && DvdFfmpegArguments.AudioStreamId(audio, format) is int selectedAudio)
            audioStartup = new(selectedAudio);
        else Start();
    }
    private void Start()
    {
        token.ThrowIfCancellationRequested();
        completing = false;
        telemetry ??= beginTelemetry?.Invoke();
        if (filterId != "none" || telemetry is not null)
        {
            try { pipeline = new DvdPlaybackPipeline(ffmpeg, directory, omitAbsentAudio ? -1 : audio, format, subpicture, encoding, outputWidth, token,
                paceInput: !bufferedPlayback, filterId: filterId, applied: filterApplied, height: 720, telemetry: telemetry); }
            catch { telemetry?.Dispose(); throw; }
            Process = pipeline.Input;
            processChanged?.Invoke(Process);
            return;
        }
        var start = new ProcessStartInfo(ffmpeg) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true };
        var arguments = DvdFfmpegArguments.Playback(audio, format, subpicture, encoding, !bufferedPlayback);
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        Console.Error.WriteLine("DVD encoding: no filter; DVD-resolution playback.");
        DvdEncodingLog.Command(Console.Error.WriteLine, UsedSoftwareFallback ? "playback software retry" : "playback", start);
        Process = OwnedProcess.Start(start);
        errors = PlaybackProcessDiagnostics.Capture(Process, UsedSoftwareFallback ? "FFmpeg fallback" : "FFmpeg playback");
        processChanged?.Invoke(Process);
        Console.Error.WriteLine($"DVD playback encoder: {encoding.Encoder}. {encoding.Reason}");
    }
    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (audioStartup is not null)
        {
            int consumed = audioStartup.Append(bytes.Span);
            if (!audioStartup.Decided) return;
            await StartBufferedAudioAsync(false, cancellationToken);
            bytes = bytes[consumed..];
            if (bytes.IsEmpty) return;
        }
        if (CanRetry)
        {
            if (replay.Length + bytes.Length > ReplayLimit)
                await RetrySoftwareAsync("Playback startup exceeded the 16 MiB replay budget.", cancellationToken);
            else replay.Write(bytes.Span);
        }
        try
        {
            pipeline?.ThrowIfFailed();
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
    private async Task StartBufferedAudioAsync(bool completeUnit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var startup = audioStartup!;
        audioStartup = null;
        omitAbsentAudio = completeUnit && !startup.Found;
        Console.Error.WriteLine($"DVD encoding: selected audio startup={(omitAbsentAudio ? "absent-in-complete-unit" : startup.Found ? "present" : "probe-limit-inconclusive")}; bufferedBytes={startup.Bytes.Length}.");
        Start();
        // Use the ordinary write path so hardware retry and checkpoint offsets
        // see exactly the same bytes as a pipeline that started immediately.
        await WriteAsync(startup.Bytes, cancellationToken);
    }
    private async Task RetrySoftwareAsync(string reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool wasPipeline = pipeline is not null;
        StopProcess();
        telemetry?.Dispose(); telemetry = null;
        string diagnostic = await errors;
        if (wasPipeline) { pipeline!.Dispose(); pipeline = null; }
        else Process.Dispose();
        File.WriteAllText(Path.Combine(directory, "hardware-ffmpeg.log"), reason + "\n" + diagnostic);
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (name is "index.m3u8" or "index.m3u8.tmp" || name.StartsWith("segment-", StringComparison.Ordinal)
                && (name.EndsWith(".ts", StringComparison.Ordinal) || name.EndsWith(".ts.tmp", StringComparison.Ordinal))) File.Delete(path);
        }
        Console.Error.WriteLine("DVD encoding: " + (wasPipeline ? "Playback startup failed; retrying selected filter with software encoding. " : "Hardware startup failed. ") + reason);
        encoding = DvdEncodingPlan.Software("Playback startup failed; replaying buffered DVD input. " + reason);
        UsedSoftwareFallback = true;
        publication.Reset();
        Start();
        await Process.StandardInput.BaseStream.WriteAsync(replay.GetBuffer().AsMemory(0, checked((int)replay.Length)), cancellationToken);
        replay.SetLength(0);
    }
    public bool Ready()
    {
        if (audioStartup is not null) return false;
        if (Environment.TickCount64 < nextProbe) return false;
        nextProbe = Environment.TickCount64 + 100;
        bool ready = (pipeline?.Healthy ?? true) && (!Process.HasExited || Process.ExitCode == 0) && PublishedReady();
        if (ready) { published = true; replay.SetLength(0); }
        return ready;
    }
    internal void CheckPipeline()
    {
        token.ThrowIfCancellationRequested();
        if (audioStartup is not null) return;
        if (pipeline is not null) pipeline.ThrowIfFailed();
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
        if (audioStartup is not null) await StartBufferedAudioAsync(true, token);
        try { await FinishAsync(token); }
        catch (Exception e) when ((e is IOException or TimeoutException) && CanRetry && !token.IsCancellationRequested)
        {
            await RetrySoftwareAsync(e.Message, token);
            await FinishAsync(token);
        }
        publication.Refresh(force: true);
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
        if (pipeline is not null)
        {
            await pipeline.CompleteAsync(token);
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
        if (Process is null) return;
        if (pipeline is not null) { pipeline.Dispose(); return; }
        try { if (!Process.HasExited) Process.Kill(true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { Process.WaitForExit(5000); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { errors.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException e) { Console.Error.WriteLine(e.GetBaseException().Message); }
    }
    public void Dispose() { audioStartup?.Dispose(); StopProcess(); telemetry?.Dispose(); if (pipeline is null) Process?.Dispose(); replay.Dispose(); }
    internal static IEnumerable<string> EncoderArguments(int audio, int format, DvdSubpicture? subpicture = null, DvdEncodingPlan? encoding = null)
        => DvdFfmpegArguments.Playback(audio, format, subpicture, encoding ?? DvdEncodingPlan.Software(), true);
    private bool PublishedReady()
    {
        publication.Refresh();
        var window = publication.Snapshot;
        return window.Failure is null && window.SegmentCount >= 3;
    }
}
