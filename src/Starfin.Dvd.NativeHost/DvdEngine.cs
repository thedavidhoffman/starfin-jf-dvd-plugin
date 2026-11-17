using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Starfin.Dvd;

/// <summary>One isolated native DVD VM. Protocol is JSON lines; media uses FFmpeg stdin.</summary>
sealed class DvdEngine : IDisposable
{
    private readonly string iso, ffmpeg, root;
    private readonly object outputGate = new();
    private readonly Native.Logger logger;
    private nint handle;
    // Duplicates share the owner's disc reader; close the owner last.
    private nint owner, menuCheckpoint;
    private Point? displayedMenu, savedMenu;
    private long generation;
    private int vts, domain, cell;
    private Point? pending;
    private Task? worker;
    private CancellationTokenSource? cancellation;
    private volatile bool paused;
    private Process? encoder;
    private Guid playback;
    private string state = "starting";
    private DateTimeOffset? stillDeadline;
    private int eventCount;
    private bool opening = true;
    private Stopwatch eventWatch = Stopwatch.StartNew();

    public DvdEngine(JsonElement config)
    {
        iso = config.GetProperty("iso").GetString()!;
        ffmpeg = config.GetProperty("ffmpeg").GetString()!;
        root = config.GetProperty("output").GetString()!;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("Windows x64 is required.");
        Native.SetDllDirectory(AppContext.BaseDirectory);
        // Do not format native va_list in managed code or mix native printf with the JSON channel.
        logger = (_, level, format, _) => Console.Error.WriteLine($"libdvdnav[{level}]: {Marshal.PtrToStringUTF8(format)}");
        OpenDisc();
    }

    private void OpenDisc()
    {
        CloseDisc();
        vts = domain = cell = 0; pending = null;
        var callbacks = new Native.LogCallbacks { Log = Marshal.GetFunctionPointerForDelegate(logger) };
        Check(Native.dvdnav_open2(out handle, 0, ref callbacks, iso));
        owner = handle;
        Check(Native.dvdnav_set_readahead_flag(handle, 0));
        Check(Native.dvdnav_set_region_mask(handle, 1));
        Check(Native.dvdnav_menu_language_select(handle, "en"));
        Check(Native.dvdnav_audio_language_select(handle, "en"));
        Check(Native.dvdnav_spu_language_select(handle, "en"));
    }

    private void Check(int result)
    {
        if (result != 1) throw new IOException(Marshal.PtrToStringUTF8(Native.dvdnav_err_to_string(handle)) ?? "DVD operation failed.");
    }
    private void Emit(object value)
    {
        lock (outputGate)
        {
            var message = JsonSerializer.SerializeToNode(value)!.AsObject();
            message["generation"] = generation;
            message["hasMenuCheckpoint"] = menuCheckpoint != 0;
            Console.Out.WriteLine(message.ToJsonString()); Console.Out.Flush();
        }
    }
    public void Failure(string message) { state = "failed"; Emit(new { state, error = message }); }

    public async Task Command(JsonElement command)
    {
        string action = command.GetProperty("action").GetString()!;
        if (action == "pause") { paused = true; Emit(new { signal = "paused" }); return; }
        if (action == "resume") { paused = false; Emit(new { signal = "resumed" }); return; }
        if (action is "menu" or "returnToLastMenu" or "stop")
        {
            // Old worker output retains its old generation until it has stopped.
            // Even cancellation failure belongs to the new command and must surface.
            try { await CancelWorker(); }
            finally { SetGeneration(command); }
            pending = null; playback = Guid.Empty; paused = false; stillDeadline = null;
            if (action == "stop") { state = "stopped"; Emit(new { state }); return; }
            if (action == "returnToLastMenu" && menuCheckpoint != 0 && savedMenu is Point menu)
            {
                Check(Native.dvdnav_dup(out nint restored, menuCheckpoint));
                if (handle != owner) Native.dvdnav_free_dup(handle);
                handle = restored;
                vts = menu.Vts; domain = menu.Domain; cell = menu.Cell;
                opening = false; eventCount = 0; eventWatch.Restart();
                // Publish the saved NAV directly; reading ahead could leave this menu.
                ShowMenu(menu, capture: false);
                return;
            }
            // Root is title-local; during first-play it may not exist yet.
            // A generic DVD Menu request falls back to the authored title menu.
            if (Native.dvdnav_menu_call(handle, 3) != 1) Check(Native.dvdnav_menu_call(handle, 2));
            Begin(); return;
        }
        if (worker is { IsCompleted: false })
        {
            if (state is "menu" or "still" or "awaitingCompletion") await worker.WaitAsync(TimeSpan.FromSeconds(5));
            else throw new InvalidOperationException("DVD operation already running.");
        }
        SetGeneration(command);
        if (action == "start") { if (state != "starting") throw new InvalidOperationException("Session already started."); Begin(); }
        else if (action == "button")
        {
            if (state != "menu") throw new InvalidOperationException("No interactive menu is displayed.");
            int button = command.GetProperty("button").GetInt32();
            Check(Native.dvdnav_button_select(handle, Native.dvdnav_get_current_nav_pci(handle), button));
            CaptureMenu(displayedMenu ?? throw new InvalidOperationException("Menu checkpoint is unavailable."));
            Check(Native.dvdnav_button_select_and_activate(handle, Native.dvdnav_get_current_nav_pci(handle), button));
            pending = null; Begin();
        }
        else if (action == "complete")
        {
            if (state != "awaitingCompletion" || command.GetProperty("playbackId").GetGuid() != playback)
                throw new InvalidOperationException("Playback completion does not match the current unit.");
            Begin();
        }
        else if (action == "stillComplete")
        {
            if (state != "still" || stillDeadline == null || DateTimeOffset.UtcNow < stillDeadline)
                throw new InvalidOperationException("Still has not expired.");
            Check(Native.dvdnav_still_skip(handle)); pending = null; Begin();
        }
        else throw new InvalidOperationException("Unsupported native session command.");
    }
    private void Begin()
    {
        cancellation?.Dispose(); cancellation = new(); paused = false;
        state = "starting"; Emit(new { state });
        eventCount = 0; eventWatch.Restart();
        var token = cancellation.Token;
        worker = Task.Run(async () =>
        {
            try { await Advance(token); }
            catch (Exception) when (token.IsCancellationRequested) { }
            catch (Exception e) { Failure(e.Message); }
        });
    }

    private void SetGeneration(JsonElement command)
    {
        // Standalone helper experiments may omit the internal protocol field.
        generation = command.TryGetProperty("generation", out var value) ? value.GetInt64() : generation + 1;
    }

    private void CaptureMenu(Point point)
    {
        Check(Native.dvdnav_dup(out nint copy, handle));
        if (menuCheckpoint != 0) Native.dvdnav_free_dup(menuCheckpoint);
        menuCheckpoint = copy; savedMenu = point;
    }

    private void ShowMenu(Point point, bool capture = true)
    {
        if (capture) CaptureMenu(point);
        displayedMenu = point;
        Check(Native.dvdnav_get_current_highlight(handle, out int selected));
        state = "menu";
        Emit(new { state, menu = new { point.Vts, point.Pgc, point.Cell, point.Sector, selectedButton = selected, navigation = point.Navigation } });
    }

    private void CloseDisc()
    {
        if (menuCheckpoint != 0) { Native.dvdnav_free_dup(menuCheckpoint); menuCheckpoint = 0; }
        if (handle != 0 && handle != owner) Native.dvdnav_free_dup(handle);
        handle = 0;
        if (owner != 0) { Native.dvdnav_close(owner); owner = 0; }
        displayedMenu = savedMenu = null;
    }

    private Point Read()
    {
        if (++eventCount > 100000 || eventWatch.Elapsed > TimeSpan.FromSeconds(45)) throw new IOException("DVD navigation exceeded its event/time budget.");
        byte[] block = new byte[2048];
        Check(Native.dvdnav_get_next_block(handle, block, out int ev, out int length));
        if (ev == 5) { vts = BitConverter.ToInt32(block, 8); domain = BitConverter.ToInt32(block, 12); }
        if (ev == 6) cell = BitConverter.ToInt32(block, 0);
        if (ev == 7)
        {
            int programStatus = Native.dvdnav_current_title_program(handle, out int title, out int pgc, out int program);
            int chapterStatus = Native.dvdnav_current_title_info(handle, out _, out int chapter);
            // First-play and some menu PGCs have no global title/chapter identity.
            if (Native.dvdnav_is_domain_vts(handle) != 0) { Check(programStatus); Check(chapterStatus); }
            else { title = 0; if (programStatus != 1) { pgc = 0; program = 0; } if (chapterStatus != 1) chapter = 0; }
            uint sector = unchecked((uint)Marshal.ReadInt32(Native.dvdnav_get_current_nav_pci(handle)));
            var nav = NavReader.ParseSector(block, sector);
            return new(ev, block, length, vts, domain, cell, title, pgc, program, chapter, sector,
                Native.dvdnav_get_active_audio_stream(handle), Native.dvdnav_get_active_spu_stream(handle), nav,
                Native.dvdnav_audio_stream_format(handle, unchecked((byte)Native.dvdnav_get_active_audio_stream(handle))));
        }
        return new(ev, block, length, vts, domain, cell);
    }

    private async Task Advance(CancellationToken token)
    {
        if (opening)
        {
            opening = false;
            PrepareOpeningMenu(token);
        }
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var point = pending ?? Read(); pending = null;
            if (point.Event == 8) { state = "stopped"; Emit(new { state }); return; }
            if (point.Event == 13) { Check(Native.dvdnav_wait_skip(handle)); continue; } // Only after previous media completion.
            if (point.Event == 2)
            {
                int seconds = BitConverter.ToInt32(point.Data);
                stillDeadline = seconds == 255 ? null : DateTimeOffset.UtcNow.AddSeconds(seconds);
                state = "still"; Emit(new { state, seconds, expiresUtc = stillDeadline }); return;
            }
            if (point.Event != 7) continue;
            if (point.Domain != 2 && point.Navigation is not null)
            {
                if (point.Navigation.ForcedActivate != 0) throw new IOException("Automatically activated menu buttons require timing support not included in core sessions.");
                ShowMenu(point);
                return;
            }
            await Stream(point, token); return;
        }
    }

    private void PrepareOpeningMenu(CancellationToken token)
    {
        // Walk authored startup first: a language/setup choice must not be bypassed
        // by an unconditional Root Menu call. Discard only unpresented startup media;
        // libdvdnav still executes the commands and retains all register changes.
        try
        {
            if (FindOpeningMenu(token)) return;
            // Discs that autoplay content or loop their opening may not reach a menu.
            // Ask the current VM for Root, then Title; never choose a title/button.
            if ((Native.dvdnav_menu_call(handle, 3) == 1 || Native.dvdnav_menu_call(handle, 2) == 1)
                && FindOpeningMenu(token)) return;
        }
        catch (IOException e) { Console.Error.WriteLine("Opening menu probe: " + e.Message); }

        // A failed/limited probe must not leave the viewer halfway through startup.
        // Reopen and present original first-play without attempting another shortcut.
        Console.Error.WriteLine("Opening menu unavailable within budget; using authored startup.");
        OpenDisc(); eventCount = 0; eventWatch.Restart();
    }

    private bool FindOpeningMenu(CancellationToken token)
    {
        eventCount = 0; eventWatch.Restart();
        var watch = Stopwatch.StartNew();
        var visits = new Dictionary<(int Vts, int Domain, int Pgc, uint Sector), int>();
        for (int i = 0; i < 99000 && watch.Elapsed < TimeSpan.FromSeconds(8); i++)
        {
            token.ThrowIfCancellationRequested();
            var point = Read();
            if (point.Event == 8) return false;
            if (point.Event == 13) { Check(Native.dvdnav_wait_skip(handle)); continue; }
            if (point.Event == 2) { Check(Native.dvdnav_still_skip(handle)); continue; }
            if (point.Event != 7) continue;
            if (point.Domain != 2 && point.Navigation is not null)
            {
                pending = point;
                eventCount = 0; eventWatch.Restart();
                return true;
            }
            var key = (point.Vts, point.Domain, point.Pgc, point.Sector);
            visits.TryGetValue(key, out int count);
            if (count >= 2) return false;
            visits[key] = count + 1;
        }
        return false;
    }

    private async Task Stream(Point first, CancellationToken token)
    {
        playback = Guid.NewGuid();
        string directory = Path.Combine(root, playback.ToString("N")); Directory.CreateDirectory(directory);
        var start = new ProcessStartInfo(ffmpeg) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true };
        foreach (string arg in EncoderArguments(first.Audio, first.AudioFormat)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("FFmpeg did not start."); encoder = process;
        var errors = process.StandardError.ReadToEndAsync(token);
        state = "preparingPlayback";
        Emit(new { state, playbackId = playback, title = first.Title, chapter = first.Chapter, audio = first.Audio });
        var point = first;
        bool ready = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                while (paused) await Task.Delay(100, token);
                if (point.Event is 0 or 7)
                {
                    await process.StandardInput.BaseStream.WriteAsync(point.Data.AsMemory(0, point.Length), token);
                    eventCount = 0; eventWatch.Restart();
                }
                string playlist = Path.Combine(directory, "index.m3u8");
                if (!ready && PlaylistReady(playlist))
                { ready = true; state = "playing"; Emit(new { state, playbackId = playback }); }
                point = Read();
                // Title video may contain timed button overlays (e.g. Fast Play).
                // Only menu-domain buttons end playback for our menu presenter.
                if (point.Event is 2 or 8 or 12 or 13 || point.Event == 7 &&
                    (point.Vts != first.Vts || point.Domain != first.Domain || point.Title != first.Title || point.Pgc != first.Pgc ||
                     point.Audio != first.Audio || point.Domain != 2 && point.Navigation is not null))
                { pending = point; break; }
            }
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);
            string diagnostic = await errors;
            File.WriteAllText(Path.Combine(directory, "ffmpeg.log"), diagnostic);
            if (process.ExitCode != 0 || !File.Exists(Path.Combine(directory, "index.m3u8"))) throw new IOException("DVD encoding failed.");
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
            state = "awaitingCompletion";
            Emit(new { state, playbackId = playback, encodingComplete = true });
        }
        finally { if (!process.HasExited) process.Kill(true); encoder = null; }
    }

    private static IEnumerable<string> EncoderArguments(int audio, int format)
    {
        string[] arguments = ["-hide_banner", "-loglevel", "warning", "-nostdin", "-y",
        "-readrate", "1", "-readrate_initial_burst", "8", "-readrate_catchup", "1", "-f", "mpeg", "-i", "pipe:0",
        "-map", "0:v:0", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
        "-vf", "bwdif=mode=send_frame", "-c:v", "libx264", "-preset", "fast", "-crf", "16", "-pix_fmt", "yuv420p", "-maxrate", "8000k",
        "-bufsize", "16000k", "-fps_mode", "passthrough", "-g", "60", "-keyint_min", "1", "-force_key_frames", "expr:gte(t,n_forced*2)",
        "-bf", "0", "-sc_threshold", "0", "-flags", "+cgop", "-c:a", "aac", "-ac", "2", "-b:a", "192k", "-ar", "48000",
        "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "event", "-hls_list_size", "0", "-hls_start_number_source", "generic",
        "-start_number", "0", "-hls_segment_type", "mpegts", "-hls_flags", "independent_segments+temp_file", "-hls_segment_filename", "segment-%d.ts", "index.m3u8"];
        int index = Array.IndexOf(arguments, "-sn");
        var list = arguments.ToList();
        if (audio < 0 || format == 65535) list.Insert(index, "-an");
        else
        {
            int baseId = format switch { 0 => 0x80, 2 or 3 => 0xc0, 4 => 0xa0, 6 => 0x88, _ => throw new IOException("Selected DVD audio format is not supported.") };
            // DVD attributes may declare a stream absent from a short transition cell.
            // Preserve the selected physical stream when present; otherwise remain silent.
            list.InsertRange(index, ["-map", $"0:i:0x{baseId + audio:x}?"]);
        }
        return list;
    }
    private static bool PlaylistReady(string path)
    {
        try { using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var reader = new StreamReader(file); return reader.ReadToEnd().Split("#EXTINF:").Length >= 4; }
        catch (IOException) { return false; }
    }

    private async Task CancelWorker()
    {
        cancellation?.Cancel();
        try { if (encoder is { HasExited: false }) encoder.Kill(true); } catch (InvalidOperationException) { }
        if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
    }
    public void Dispose()
    {
        CancelWorker().GetAwaiter().GetResult(); cancellation?.Dispose();
        CloseDisc();
        GC.KeepAlive(logger);
    }
    private sealed record Point(int Event, byte[] Data, int Length, int Vts, int Domain, int Cell,
        int Title = 0, int Pgc = 0, int Program = 0, int Chapter = 0, uint Sector = 0, int Audio = 0, int Subtitle = 0, NavigationSnapshot? Navigation = null, int AudioFormat = 65535);
}
