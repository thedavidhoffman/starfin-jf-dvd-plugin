using System.Diagnostics;
using System.Text;

/// <summary>FFmpeg transport and bounded HLS storage, independent of DVD VM state.</summary>
sealed class DvdTranscoder : IDisposable
{
    public Process Process { get; }
    private readonly string directory;
    private readonly Task<string> errors;
    private long nextProbe;
    public DvdTranscoder(string ffmpeg, string directory, int audio, int format, CancellationToken token, DvdSubpicture? subpicture = null)
    {
        this.directory = directory;
        var start = new ProcessStartInfo(ffmpeg) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true };
        foreach (string arg in EncoderArguments(audio, format, subpicture)) start.ArgumentList.Add(arg);
        Process = Process.Start(start) ?? throw new IOException("FFmpeg did not start.");
        errors = DrainAsync(Process.StandardError, token);
    }
    public bool Ready()
    {
        if (Environment.TickCount64 < nextProbe) return false;
        nextProbe = Environment.TickCount64 + 100;
        return PlaylistReady(Path.Combine(directory, "index.m3u8"));
    }
    public async Task CompleteAsync(CancellationToken token)
    {
        Process.StandardInput.Close();
        await Process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);
        string diagnostic = await errors;
        File.WriteAllText(Path.Combine(directory, "ffmpeg.log"), diagnostic);
        if (Process.ExitCode != 0 || !File.Exists(Path.Combine(directory, "index.m3u8"))) throw new IOException("DVD encoding failed.");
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
    public void Dispose()
    {
        try { if (!Process.HasExited) Process.Kill(true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { Process.WaitForExit(5000); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { Console.Error.WriteLine(e.Message); }
        try { errors.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException e) { Console.Error.WriteLine(e.GetBaseException().Message); }
        Process.Dispose();
    }
    internal static IEnumerable<string> EncoderArguments(int audio, int format, DvdSubpicture? subpicture = null)
    {
        string[] arguments = ["-hide_banner", "-loglevel", "warning", "-nostdin", "-y",
        "-readrate", "1", "-readrate_initial_burst", "8", "-readrate_catchup", "1", "-f", "mpeg", "-i", "pipe:0",
        "-map", "0:v:0", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
        "-vf", "bwdif=mode=send_frame", "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p", "-maxrate", "8000k",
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
                $"[0:v:0]bwdif=mode=send_frame[dvdBase];[dvdBase][0:i:0x{0x20 + subpicture.Stream:x}]overlay=eof_action=pass:repeatlast=0[dvdVideo]"]);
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
