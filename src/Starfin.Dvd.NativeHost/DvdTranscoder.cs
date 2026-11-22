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
    private readonly DvdSubpicture? subpicture;
    private readonly Action<Process>? processChanged;
    private readonly CancellationToken token;
    private DvdEncodingPlan encoding;
    private Task<string> errors = Task.FromResult("");
    private readonly MemoryStream replay = new();
    private bool published;
    private SlangPlaybackPipeline? slang;
    private bool slangFallback;
    private readonly int outputWidth;
    private readonly bool useSlang;
    internal const bool UseNewPixiePoc = false;
    internal const bool UsePresetCyclePoc = false;
    private readonly bool cyclePresets;
    private string? filterId;
    private readonly Action<string, double>? filterApplied;
    private readonly bool bufferedPlayback;
    internal void SelectFilter(string id)
    {
        DvdFilterCatalog.Get(id);
        Volatile.Write(ref filterId, id);
        slang?.SelectFilter(id);
    }
    private bool CanRetry => !published && (slang is not null ? filterId is null || encoding.Hardware : encoding.Hardware);
    internal int[] PipelineProcessIds => slang?.ProcessIds ?? [Process.Id];
    internal bool UsingSlang => slang is not null;
    public bool UsedSoftwareFallback { get; private set; }
    internal const int ReplayLimit = 16 * 1024 * 1024;
    private long nextProbe;
    public DvdTranscoder(string ffmpeg, string directory, int audio, int format, CancellationToken token, DvdSubpicture? subpicture = null,
        DvdEncodingPlan? encoding = null, Action<Process>? processChanged = null, int outputWidth = 1440, bool useSlang = UseNewPixiePoc, bool cyclePresets = UsePresetCyclePoc, string? filterId = null, Action<string, double>? filterApplied = null, bool bufferedPlayback = false)
    {
        this.directory = directory; this.ffmpeg = ffmpeg; this.audio = audio; this.format = format;
        this.token = token; this.subpicture = subpicture; this.processChanged = processChanged;
        this.encoding = encoding ?? DvdEncodingPlan.Software();
        this.filterId = filterId; this.filterApplied = filterApplied;
        this.bufferedPlayback = bufferedPlayback;
        this.outputWidth = outputWidth; this.useSlang = filterId is not null ? filterId != "none" : useSlang; this.cyclePresets = cyclePresets;
        Start();
    }
    private void Start()
    {
        token.ThrowIfCancellationRequested();
        if (useSlang && !slangFallback)
        {
            try
            {
                slang = new SlangPlaybackPipeline(ffmpeg, directory, audio, format, subpicture, encoding, outputWidth, token, cyclePresets,
                    paceInput: !bufferedPlayback, filterId: filterId is "none" ? null : filterId, applied: filterApplied, height: bufferedPlayback ? 720 : 1080);
                Process = slang.Input;
                processChanged?.Invoke(Process);
                return;
            }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
            {
                if (filterId is not null) throw;
                slangFallback = true;
                Console.Error.WriteLine("DVD encoding: Slang POC unavailable; using unfiltered experimental fallback. " + e.Message);
            }
        }
        var start = new ProcessStartInfo(ffmpeg) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true };
        if (UseCrtShaderPoc)
        {
            using var shader = typeof(DvdTranscoder).Assembly.GetManifestResourceStream(ShaderResource)
                ?? throw new IOException(ShaderName + " shader resource is missing.");
            using var file = File.Create(Path.Combine(directory, ShaderFile));
            shader.CopyTo(file);
        }
        foreach (string arg in EncoderArguments(audio, format, subpicture, encoding)) start.ArgumentList.Add(arg);
        Console.Error.WriteLine(UseCrtShaderPoc
            ? $"DVD encoding: {ShaderName} POC enabled; libplacebo Vulkan rendering; 1080-line title playback, preserving DVD aspect ratio."
            : "DVD encoding: no filter; DVD-resolution playback.");
        DvdEncodingLog.Command(Console.Error.WriteLine, UsedSoftwareFallback ? "playback software retry" : "playback", start);
        Process = Process.Start(start) ?? throw new IOException("FFmpeg did not start.");
        errors = PlaybackProcessDiagnostics.Capture(Process, UsedSoftwareFallback ? "FFmpeg fallback" : "FFmpeg playback");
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
            if (slang is not null && Volatile.Read(ref filterId) is string selected && selected != "none") slang.SelectFilter(selected);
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
        string diagnostic = await errors;
        if (wasSlang) { slang!.Dispose(); slang = null; slangFallback = filterId is null; }
        else Process.Dispose();
        File.WriteAllText(Path.Combine(directory, "hardware-ffmpeg.log"), reason + "\n" + diagnostic);
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (name is "index.m3u8" or "index.m3u8.tmp" || name.StartsWith("segment-", StringComparison.Ordinal)
                && (name.EndsWith(".ts", StringComparison.Ordinal) || name.EndsWith(".ts.tmp", StringComparison.Ordinal))) File.Delete(path);
        }
        Console.Error.WriteLine("DVD encoding: " + (wasSlang ? filterId is null ? "Experimental Slang startup failed; retrying unfiltered software encoding. " : "Playback startup failed; retrying selected filter with software encoding. " : "Hardware startup failed. ") + reason);
        encoding = DvdEncodingPlan.Software("Playback startup failed; replaying buffered DVD input. " + reason);
        UsedSoftwareFallback = true;
        Start();
        if (slang is not null && Volatile.Read(ref filterId) is string selected && selected != "none") slang.SelectFilter(selected);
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
    internal void CheckPipeline() => slang?.ThrowIfFailed();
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
        if (slang is not null) { await slang.CompleteAsync(token); return; }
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
    public void Dispose() { StopProcess(); if (slang is null) Process.Dispose(); replay.Dispose(); }
    // Temporary, hardwired experiment. Keep the effect before subtitles and GPU upload.
    internal const string CrtPocGraph = "[0:v:0]bwdif=mode=send_frame,split=2[crtSharp][crtBlur];"
        + "[crtBlur]gblur=sigma=2:steps=1[crtGlow];"
        + "[crtSharp][crtGlow]blend=all_mode=screen:all_opacity=0.12,"
        + "eq=contrast=1.03:saturation=1.04,drawgrid=w=iw+1:h=3:x=-1:y=0:t=1:c=black@0.07[dvdBase];";

    internal const string CrtCurvature = ",lenscorrection=k1=0.12:k2=0:i=bilinear:fc=black";

    internal static string BuildLegacyCrtFilter(DvdSubpicture? subpicture, DvdEncodingPlan encoding)
        => CrtPocGraph + (subpicture is null
            ? "[dvdBase]null"
            : $"[dvdBase][0:i:0x{0x20 + subpicture.Stream:x}]overlay=eof_action=pass:repeatlast=0")
            + CrtCurvature + encoding.FilterSuffix + "[dvdVideo]";

    // Temporary selector: retain the previous POC intact for easy A/B testing.
    internal static readonly bool UseCrtShaderPoc = false;
    internal const string ShaderName = "CRT-Royale FB Intel";
    internal const string ShaderFile = "crt-royale-fb-intel.glsl";
    private const string ShaderResource = "Starfin.CrtRoyale.glsl";
    internal const string ShaderFilter = ",libplacebo=w='trunc(1080*dar/2)*2':h=1080:custom_shader_path=" + ShaderFile + ",setsar=1";
    internal static string PlaybackFilter(DvdSubpicture? subpicture, DvdEncodingPlan encoding)
        => !UseCrtShaderPoc ? "[0:v:0]bwdif=mode=send_frame[dvdBase];[dvdBase]"
            + (subpicture is null ? "null" : $"[0:i:0x{0x20 + subpicture.Stream:x}]overlay=eof_action=pass:repeatlast=0")
            + encoding.FilterSuffix + "[dvdVideo]"
            : "[0:v:0]bwdif=mode=send_frame[dvdBase];[dvdBase]"
                + (subpicture is null ? "null" : $"[0:i:0x{0x20 + subpicture.Stream:x}]overlay=eof_action=pass:repeatlast=0")
                + ShaderFilter
                + encoding.FilterSuffix + "[dvdVideo]";

    internal static IEnumerable<string> EncoderArguments(int audio, int format, DvdSubpicture? subpicture = null, DvdEncodingPlan? encoding = null)
    {
        encoding ??= DvdEncodingPlan.Software();
        string[] arguments = ["-hide_banner", "-loglevel", "warning", "-nostdin", "-y",
        .. encoding.DeviceArguments,
        "-readrate", "1", "-readrate_initial_burst", "8", "-readrate_catchup", "1", "-f", "mpeg", "-i", "pipe:0",
        "-map", "[dvdVideo]", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
        "-filter_complex", PlaybackFilter(subpicture, encoding), .. encoding.VideoArguments(true), "-maxrate", "8000k",
        "-bufsize", "16000k", "-fps_mode", "passthrough", "-g", "60", "-keyint_min", "1", "-force_key_frames", "expr:gte(t,n_forced*2)",
        "-bf", "0", "-sc_threshold", "0", "-flags", "+cgop", "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-ar", "48000",
        "-f", "hls", "-hls_time", "2", "-hls_list_size", "90", "-hls_delete_threshold", "30", "-hls_start_number_source", "generic",
        "-start_number", "0", "-hls_segment_type", "mpegts", "-hls_flags", "independent_segments+temp_file+delete_segments", "-hls_segment_filename", "segment-%d.ts", "index.m3u8"];
        int index = Array.IndexOf(arguments, "-sn");
        var list = arguments.ToList();
        if (subpicture is not null)
        {
            // Burn the DVD-selected bitmap onto the original raster. Do not keep
            // the last subtitle frame after it expires or stretch it separately
            // from the video; info text uses the same path as ordinary subtitles.
            list.InsertRange(list.IndexOf("-f"), ["-palette", subpicture.Palette,
                "-forced_subs_only", subpicture.ForcedOnly ? "1" : "0"]);
            index = list.IndexOf("-sn");
        }
        if (audio < 0 || format == 65535) list.Insert(index, "-an");
        else
        {
            int baseId = format switch { 0 => 0x80, 2 or 3 => 0xc0, 4 => 0xa0, 6 => 0x88, _ => throw new IOException("Selected DVD audio format is not supported.") };
            // DVD attributes may declare a stream absent from a short transition cell.
            // Preserve the selected physical stream when present; otherwise remain silent.
            // Map the codec-specific PES ID, not FFmpeg's audio ordinal: stream
            // discovery order need not match the DVD's selected commentary track.
            list.InsertRange(index, ["-map", $"0:i:0x{baseId + audio:x}?"]);
        }
        return list;
    }
    private static bool PlaylistReady(string path)
    {
        try { using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var reader = new StreamReader(file); return reader.ReadToEnd().Split("#EXTINF:").Length >= 4; }
        catch (IOException) { return false; }
    }

}
