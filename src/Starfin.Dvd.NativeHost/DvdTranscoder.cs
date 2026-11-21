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
    public bool UsedSoftwareFallback { get; private set; }
    internal const int ReplayLimit = 16 * 1024 * 1024;
    private long nextProbe;
    public DvdTranscoder(string ffmpeg, string directory, int audio, int format, CancellationToken token, DvdSubpicture? subpicture = null,
        DvdEncodingPlan? encoding = null, Action<Process>? processChanged = null)
    {
        this.directory = directory; this.ffmpeg = ffmpeg; this.audio = audio; this.format = format;
        this.token = token; this.subpicture = subpicture; this.processChanged = processChanged;
        this.encoding = encoding ?? DvdEncodingPlan.Software();
        Start();
    }
    private void Start()
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(ffmpeg) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true };
        foreach (string arg in EncoderArguments(audio, format, subpicture, encoding)) start.ArgumentList.Add(arg);
        DvdEncodingLog.Command(Console.Error.WriteLine, UsedSoftwareFallback ? "playback software retry" : "playback", start);
        Process = Process.Start(start) ?? throw new IOException("FFmpeg did not start.");
        errors = DrainAsync(Process.StandardError, token);
        processChanged?.Invoke(Process);
        Console.Error.WriteLine($"DVD playback encoder: {encoding.Encoder}. {encoding.Reason}");
    }
    public async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (encoding.Hardware && !published)
        {
            if (replay.Length + bytes.Length > ReplayLimit)
                await RetrySoftwareAsync("Hardware startup exceeded the 16 MiB replay budget.", cancellationToken);
            else replay.Write(bytes.Span);
        }
        try
        {
            if (Process.HasExited) throw new IOException("FFmpeg exited while receiving DVD data.");
            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (encoding.Hardware && !published) startupTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            await Process.StandardInput.BaseStream.WriteAsync(bytes, startupTimeout.Token);
        }
        catch (Exception e) when ((e is IOException or OperationCanceledException) && encoding.Hardware && !published && !cancellationToken.IsCancellationRequested)
        {
            // Replay already includes this write. Never read or execute the DVD VM again.
            await RetrySoftwareAsync(e.Message, cancellationToken);
        }
    }
    private async Task RetrySoftwareAsync(string reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StopProcess();
        string diagnostic = await errors;
        Process.Dispose();
        File.WriteAllText(Path.Combine(directory, "hardware-ffmpeg.log"), reason + "\n" + diagnostic);
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            if (name is "index.m3u8" or "index.m3u8.tmp" || name.StartsWith("segment-", StringComparison.Ordinal)
                && (name.EndsWith(".ts", StringComparison.Ordinal) || name.EndsWith(".ts.tmp", StringComparison.Ordinal))) File.Delete(path);
        }
        encoding = DvdEncodingPlan.Software("Hardware startup failed; replaying buffered DVD input. " + reason);
        UsedSoftwareFallback = true;
        Start();
        await Process.StandardInput.BaseStream.WriteAsync(replay.GetBuffer().AsMemory(0, checked((int)replay.Length)), cancellationToken);
        replay.SetLength(0);
    }
    public bool Ready()
    {
        if (Environment.TickCount64 < nextProbe) return false;
        nextProbe = Environment.TickCount64 + 100;
        bool ready = (!Process.HasExited || Process.ExitCode == 0) && PlaylistReady(Path.Combine(directory, "index.m3u8"));
        if (ready) { published = true; replay.SetLength(0); }
        return ready;
    }
    public async Task CompleteAsync(CancellationToken token)
    {
        try { await FinishAsync(token); }
        catch (Exception e) when ((e is IOException or TimeoutException) && encoding.Hardware && !published && !token.IsCancellationRequested)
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
        Process.StandardInput.Close();
        await Process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);
        string diagnostic = await errors;
        File.WriteAllText(Path.Combine(directory, "ffmpeg.log"), diagnostic);
        if (Process.ExitCode != 0 || !File.Exists(Path.Combine(directory, "index.m3u8"))) throw new IOException("DVD encoding failed: " + diagnostic);
    }
    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token)
    {
        var tail = new StringBuilder(); var buffer = new char[4096];
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > 16384) tail.Remove(0, tail.Length - 16384);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (IOException e) { tail.Append("\nDiagnostic pipe closed: " + e.Message); }
        return tail.ToString();
    }
    private void StopProcess()
    {
        try { if (!Process.HasExited) Process.Kill(true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { Process.WaitForExit(5000); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { errors.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException e) { Console.Error.WriteLine(e.GetBaseException().Message); }
    }
    public void Dispose() { StopProcess(); Process.Dispose(); replay.Dispose(); }
    internal static IEnumerable<string> EncoderArguments(int audio, int format, DvdSubpicture? subpicture = null, DvdEncodingPlan? encoding = null)
    {
        encoding ??= DvdEncodingPlan.Software();
        string[] arguments = ["-hide_banner", "-loglevel", "warning", "-nostdin", "-y",
        .. encoding.DeviceArguments,
        "-readrate", "1", "-readrate_initial_burst", "8", "-readrate_catchup", "1", "-f", "mpeg", "-i", "pipe:0",
        "-map", "0:v:0", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
        "-vf", "bwdif=mode=send_frame" + encoding.FilterSuffix, .. encoding.VideoArguments(true), "-maxrate", "8000k",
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
            int filter = list.IndexOf("-vf");
            list.RemoveRange(filter, 2);
            list[list.IndexOf("0:v:0")] = "[dvdVideo]";
            list.InsertRange(list.IndexOf("-map"), ["-filter_complex",
                $"[0:v:0]bwdif=mode=send_frame[dvdBase];[dvdBase][0:i:0x{0x20 + subpicture.Stream:x}]overlay=eof_action=pass:repeatlast=0" + encoding.FilterSuffix + "[dvdVideo]"]);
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
