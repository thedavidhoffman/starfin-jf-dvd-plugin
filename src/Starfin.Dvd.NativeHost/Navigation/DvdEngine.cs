using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Starfin.Dvd;

/// <summary>One isolated native DVD VM. Protocol is JSON lines; media uses FFmpeg stdin.</summary>
sealed partial class DvdEngine : IDisposable
{
    private readonly string iso, ffmpeg, root;
    private readonly Starfin.Dvd.DvdEncodingPreferences encodingPreferences = new();
    private bool softwareEncodingOnly;
    private readonly object outputGate = new();
    private JsonObject? lastEvent;
    private Guid? menuInstance;
    private readonly Native.Logger logger;
    private nint handle;
    // Duplicates share the owner's disc reader; close the owner last.
    private nint owner, menuCheckpoint;
    private Point? displayedMenu, savedMenu;
    private long generation;
    private int vts, domain, cell;
    private string? subpicturePalette;
    private Point? pending;
    private Task? worker;
    private CancellationTokenSource? cancellation;
    private volatile bool paused;
    private Process? encoder;
    private volatile DvdPlaybackBuffer? playbackBuffer;
    private Guid playback;
    private string state = "starting";
    private DateTimeOffset? stillDeadline;
    private int eventCount;
    private bool opening = true;
    private bool skipMenuTransition;
    private Stopwatch eventWatch = Stopwatch.StartNew();

    public DvdEngine(JsonElement config)
    {
        iso = config.GetProperty("iso").GetString()!;
        ffmpeg = config.GetProperty("ffmpeg").GetString()!;
        root = config.GetProperty("output").GetString()!;
        encodingPreferences = config.TryGetProperty("encoding", out var encodingConfig)
            ? encodingConfig.Deserialize<Starfin.Dvd.DvdEncodingPreferences>() ?? new() : new();
        selectedFilter = config.TryGetProperty("filterId", out var filter) && filter.ValueKind == JsonValueKind.String ? filter.GetString()! : "none";
        if (!DvdFilterCatalog.Contains(selectedFilter)) throw new IOException("Unknown DVD filter.");
        ReadMenuTiming(config);
        Native.Initialize();
        // Do not format native va_list in managed code or mix native printf with the JSON channel.
        logger = (_, level, format, _) => Console.Error.WriteLine($"libdvdnav[{level}]: {Marshal.PtrToStringUTF8(format)}");
        OpenDisc();
        try { ConfigureResume(config); RestoreCheckpoint(); }
        catch
        {
            if (config.TryGetProperty("resume", out var resume) && resume.ValueKind == JsonValueKind.Object)
                Console.Error.WriteLine("DVD bookmark resume: restoration failed");
            CloseDisc(); throw;
        }
    }

    private void OpenDisc()
    {
        CloseDisc();
        vts = domain = cell = 0; pending = null;
        checkpointDiscId = null;
        subpicturePalette = null;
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
            if (message.ContainsKey("state")) message["paused"] = paused;
            message["hasMenuCheckpoint"] = menuCheckpoint != 0;
            if (message.ContainsKey("state"))
                message["automaticContinuation"] = JsonSerializer.SerializeToNode(
                    message["state"]?.GetValue<string>() == "menu" ? automaticContinuation : null);
            if (message.ContainsKey("state"))
                message["menuContinuation"] = JsonSerializer.SerializeToNode(
                    message["state"]?.GetValue<string>() == "menu" ? menuContinuation : null);
            if (message.ContainsKey("state"))
            {
                lastEvent = message.DeepClone().AsObject();
                // A later command may republish current state to acknowledge its
                // generation. That is a snapshot, not a late probe completion.
                lastEvent.Remove("menuContinuationEvaluated");
            }
            Console.Out.WriteLine(message.ToJsonString()); Console.Out.Flush();
        }
    }
    public void Failure(string message)
    {
        Console.Error.WriteLine("DVD session failure: " + message);
        state = "failed";
        Emit(new { state, error = "DVD playback could not continue. Please reopen the disc and try again. Technical details are in the server log." });
    }

    public async Task Command(JsonElement command)
    {
        Task cancelledTimer = Task.CompletedTask;
        await commandGate.WaitAsync();
        try
        {
            string action = command.GetProperty("action").GetString()!;
            if (action == "bufferPosition")
            {
                if (command.GetProperty("generation").GetInt64() == generation)
                {
                    if (command.TryGetProperty("started", out var started) && started.GetBoolean())
                        playbackBuffer?.Started(command.GetProperty("playbackId").GetGuid());
                    playbackBuffer?.Report(command.GetProperty("playbackId").GetGuid(), command.GetProperty("positionSeconds").GetDouble());
                }
                return;
            }
            if (action == "setFilter") { await SetFilter(command); return; }
            if (action == "checkpoint") { SaveProgress(command); return; }
            if (action == "menuState")
            {
                // A timer may already have started content after the server
                // accepted this report. Never wait on that long-running encoder.
                if (state != "menu") return;
                if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                cancelledTimer = SynchronizeMenu(command);
                return;
            }
            if (action == "button" && command.TryGetProperty("menuInstance", out var expectedMenu)
                && expectedMenu.ValueKind == JsonValueKind.String && expectedMenu.GetGuid() != menuInstance)
            {
                // A timeout may win after the server accepted the client's revision.
                // Acknowledge its generation with current state, never a different button.
                lock (outputGate)
                {
                    SetGeneration(command);
                    if (lastEvent != null) Emit(lastEvent.DeepClone());
                }
                return;
            }
            if (action is "menu" or "returnToLastMenu" or "stop")
            {
                // Retiring work still emits under the old generation. A failed
                // interrupt must be reported under the incoming command's generation.
                try { await CancelWorker(); }
                finally
                {
                    SetGeneration(command);
                    cancelledTimer = CancelMenuTimer();
                }
            }
            else if (action == "button" && state == "menu")
            {
                if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
                cancelledTimer = CancelMenuTimer();
            }
            await ExecuteCommand(command);
        }
        // A cancelled timer may be waiting for this gate. Release it before
        // joining the task, so stopping/navigation cannot deadlock with expiry.
        finally { commandGate.Release(); await cancelledTimer; }
    }

    private async Task ExecuteCommand(JsonElement command)
    {
        string action = command.GetProperty("action").GetString()!;
        if (action is "pause" or "resume")
        {
            if (action == "resume") playbackBuffer?.SetPaused(false);
            if (command.TryGetProperty("positionSeconds", out var position) && position.ValueKind == JsonValueKind.Number)
                playbackBuffer?.Report(command.GetProperty("playbackId").GetGuid(), position.GetDouble());
            paused = action == "pause";
            if (paused) playbackBuffer?.SetPaused(true);
            Emit(new { signal = paused ? "paused" : "resumed" }); return;
        }
        if (action is "menu" or "returnToLastMenu" or "stop")
        {
            pending = null; playback = Guid.Empty; paused = false; stillDeadline = null;
            skipMenuTransition = false;
            if (action == "stop") { state = "stopped"; Emit(new { state }); return; }
            if (action == "returnToLastMenu" && menuCheckpoint != 0 && savedMenu is Point menu)
            {
                // Restore the VM, not just a PGC address: registers carry the
                // submenu, highlighted button and choices as of the checkpoint.
                // Duplicate it so subsequent playback cannot mutate the saved VM.
                Check(Native.dvdnav_dup(out nint restored, menuCheckpoint));
                if (handle != owner) Native.dvdnav_free_dup(handle);
                handle = restored;
                vts = menu.Vts; domain = menu.Domain; cell = menu.Cell;
                subpicturePalette = menu.Palette;
                opening = false; eventCount = 0; eventWatch.Restart();
                // Publish the saved NAV directly; reading ahead could leave this menu.
                ShowMenu(menu, capture: false);
                return;
            }
            // Root is title-local; during first-play it may not exist yet.
            // A generic DVD Menu request falls back to the authored title menu.
            if (Native.dvdnav_menu_call(handle, 3) != 1) Check(Native.dvdnav_menu_call(handle, 2));
            skipMenuTransition = true;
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
            // Save after highlighting but before activation executes DVD commands.
            // Return-to-menu must land on the launching button, not the old focus
            // or the post-command playback state. See .docs/menu-return-experiment.md.
            CaptureMenu(displayedMenu ?? throw new InvalidOperationException("Menu checkpoint is unavailable."));
            Check(Native.dvdnav_button_select_and_activate(handle, Native.dvdnav_get_current_nav_pci(handle), button));
            skipMenuTransition = true;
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
            // Finite stills are client-completed after their authored deadline.
            // A null deadline means an indefinite still, never permission to skip.
            if (state != "still" || stillDeadline == null || DateTimeOffset.UtcNow < stillDeadline)
                throw new InvalidOperationException("Still has not expired.");
            Check(Native.dvdnav_still_skip(handle)); pending = null; Begin();
        }
        else throw new InvalidOperationException("Unsupported native session command.");
    }
    private void Begin(bool preservePaused = false)
    {
        cancellation?.Dispose(); cancellation = new(); if (!preservePaused) { paused = false; pauseAfterReady = false; }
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
        savedMenuBytes = CaptureCheckpoint();
    }

    private void ShowMenu(Point point, bool capture = true, CancellationToken token = default)
    {
        if (capture) CaptureMenu(point);
        displayedMenu = point;
        Check(Native.dvdnav_get_current_highlight(handle, out int selected));
        state = "menu";
        menuInstance = Guid.NewGuid();
        _ = CancelMenuTimer();
        menuPresentation = new(openingMenuPresentation);
        menuContinuationState = "pending";
        Emit(new { state, menuInstance, menu = MenuEvent(point, selected) });
        ScheduleMenuContinuation(point, selected, token);
        openingMenuPresentation = false;
    }

    private static object MenuEvent(Point point, int selected) => new
    {
        // libdvdnav retains the VM's VTS number in VMGM/first-play domains,
        // but reads those menus from VIDEO_TS.VOB (asset title set zero).
        // Keep the original Point intact for checkpoints and VM restoration.
        // Using the retained VTS for lookup caused absent/ambiguous menu assets
        // on the Doctor Who discs with opening audio-navigation prompts.
        Vts = point.Domain is 1 or 4 ? 0 : point.Vts,
        ReportedVts = point.Vts,
        point.Domain,
        point.Pgc,
        point.Cell,
        point.Sector,
        // Palette and physical SPU selection disambiguate cells reused by PGCs
        // or language choices. Never select artwork by cell/PGC alone.
        point.Palette,
        point.Subtitle,
        selectedButton = selected,
        navigation = point.Navigation
    };

    private void CloseDisc()
    {
        if (menuCheckpoint != 0) { Native.dvdnav_free_dup(menuCheckpoint); menuCheckpoint = 0; }
        if (handle != 0 && handle != owner) Native.dvdnav_free_dup(handle);
        handle = 0;
        if (owner != 0) { Native.dvdnav_close(owner); owner = 0; }
        if (restoredMenuOwner != 0) { Native.dvdnav_close(restoredMenuOwner); restoredMenuOwner = 0; }
        displayedMenu = savedMenu = null;
    }

    private Point Read()
    {
        if (++eventCount > 100000 || eventWatch.Elapsed > TimeSpan.FromSeconds(45)) throw new IOException("DVD navigation exceeded its event/time budget.");
        byte[] block = new byte[2048];
        Check(Native.dvdnav_get_next_block(handle, block, out int ev, out int length));
        if (ev == DvdNavigationEvent.PaletteChanged) subpicturePalette = DvdSubpicture.ReadPalette(block.AsSpan(0, length));
        if (ev == DvdNavigationEvent.DomainChanged) { vts = BitConverter.ToInt32(block, 8); domain = BitConverter.ToInt32(block, 12); }
        if (ev == DvdNavigationEvent.CellChanged) cell = BitConverter.ToInt32(block, 0);
        if (ev == DvdNavigationEvent.NavPacket)
        {
            int programStatus = Native.dvdnav_current_title_program(handle, out int title, out int pgc, out int program);
            int chapterStatus = Native.dvdnav_current_title_info(handle, out _, out int chapter);
            // First-play and some menu PGCs have no global title/chapter identity.
            if (Native.dvdnav_is_domain_vts(handle) != 0) { Check(programStatus); Check(chapterStatus); }
            else { title = 0; if (programStatus != 1) { pgc = 0; program = 0; } if (chapterStatus != 1) chapter = 0; }
            nint pci = Native.dvdnav_get_current_nav_pci(handle);
            uint sector = unchecked((uint)Marshal.ReadInt32(pci));
            var nav = NavReader.ParseSector(block, sector);
            return new(ev, block, length, vts, domain, cell, title, pgc, program, chapter, sector,
                Native.dvdnav_get_active_audio_stream(handle), Native.dvdnav_get_active_spu_stream(handle), nav,
                Native.dvdnav_audio_stream_format(handle, unchecked((byte)Native.dvdnav_get_active_audio_stream(handle))), subpicturePalette,
                unchecked((uint)Marshal.ReadInt32(pci, 12)), unchecked((uint)Marshal.ReadInt32(pci, 16)),
                CaptureCheckpoint(), Native.dvdnav_get_current_time(handle) / 90000d);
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
            if (point.Event == DvdNavigationEvent.NavPacket && skipMenuTransition)
            {
                skipMenuTransition = false;
                point = SkipMenuTransition(point, token);
            }
            if (point.Event == DvdNavigationEvent.Stop) { state = "stopped"; Emit(new { state }); return; }
            if (point.Event == DvdNavigationEvent.Wait) { Check(Native.dvdnav_wait_skip(handle)); continue; } // Only after previous media completion.
            if (point.Event == DvdNavigationEvent.Still)
            {
                skipMenuTransition = false;
                int seconds = BitConverter.ToInt32(point.Data);
                stillDeadline = seconds == 255 ? null : DateTimeOffset.UtcNow.AddSeconds(seconds);
                state = "still"; Emit(new { state, seconds, expiresUtc = stillDeadline }); return;
            }
            if (point.Event != DvdNavigationEvent.NavPacket) continue;
            if (point.Domain != 2 && point.Navigation is not null)
            {
                ValidateMenuActivation(point.Navigation);
                ShowMenu(point, token: token);
                return;
            }
            await Stream(point, token); return;
        }
    }

    private bool InMenuDomain() => Native.dvdnav_is_domain_vmgm(handle) != 0 || Native.dvdnav_is_domain_vtsm(handle) != 0;

    internal static void ValidateMenuActivation(NavigationSnapshot navigation)
    {
        // Forced activation is due at HLI_E_PTM, not when the NAV is read.
        // 0xffffffff leaves the highlight open-ended (including indefinite
        // still menus). Keep those menus interactive; finite deadlines still
        // require presentation-timed activation support.
        if (navigation.ForcedActivate != 0 && navigation.EndPts90k != uint.MaxValue)
            throw new IOException("Automatically activated menu buttons require timing support not included in core sessions.");
    }

    private Point SkipMenuTransition(Point first, CancellationToken token)
    {
        // Probe a copy of the post-button VM. Commit only on reaching an interactive
        // menu or the first NAV of title content; otherwise replay the original media.
        // No button/title guessing, sector seeking or title-specific mappings.
        // Short menu animations incur disproportionate HLS startup/buffering cost.
        // Execute their navigation without presenting them, but never skip selected
        // title content. See .docs/menu-transition-skipping.md for the boundaries.
        if (first.Navigation is not null || !InMenuDomain()) return first;
        using var probe = BeginProbe();
        if (probe is null) return first;
        var watch = Stopwatch.StartNew();
        var visits = new HashSet<(int Vts, int Domain, int Pgc, uint Sector)>();
        // A duplicated reader can re-emit the current NAV while reopening its VOB.
        // Count repetitions within the probe, not against the caller's first packet.
        try
        {
            for (int i = 0; i < 65536 && watch.Elapsed < TimeSpan.FromSeconds(2); i++)
            {
                token.ThrowIfCancellationRequested();
                var point = Read();
                if (point.Event == DvdNavigationEvent.Stop) break;
                if (point.Event == DvdNavigationEvent.NavPacket && Native.dvdnav_is_domain_vts(handle) != 0)
                {
                    probe.Commit();
                    Console.Error.WriteLine("Menu transition skipped; preserving title playback.");
                    return point;
                }
                // First-play/unknown domains and indefinite stills are ambiguous.
                if (!InMenuDomain())
                {
                    // Domain/cell/audio events can precede the first title NAV.
                    // Never consume title payload or acknowledge a title still/wait.
                    if (Native.dvdnav_is_domain_vts(handle) != 0 && point.Event is not (DvdNavigationEvent.Block or DvdNavigationEvent.Still or DvdNavigationEvent.Wait)) continue;
                    break;
                }
                if (point.Event == DvdNavigationEvent.Still)
                {
                    if (BitConverter.ToInt32(point.Data) == 255) break;
                    Check(Native.dvdnav_still_skip(handle));
                }
                if (point.Event == DvdNavigationEvent.Wait) Check(Native.dvdnav_wait_skip(handle));
                if (point.Event != DvdNavigationEvent.NavPacket) continue;
                if (point.Navigation is not null)
                {
                    if (point.Navigation.ForcedActivate != 0) break;
                    probe.Commit();
                    Console.Error.WriteLine("Menu transition skipped; interactive menu reached.");
                    return point;
                }
                if (!visits.Add((point.Vts, point.Domain, point.Pgc, point.Sector))) break;
            }
        }
        catch (IOException e) { Console.Error.WriteLine("Menu transition probe: " + e.Message); }
        Console.Error.WriteLine("Menu transition not safely resolved; preserving authored playback.");
        return first;
    }

    private void PrepareOpeningMenu(CancellationToken token)
    {
        // Walk authored startup first: a language/setup choice must not be bypassed
        // by an unconditional Root Menu call. Discard only unpresented startup media;
        // libdvdnav still executes the commands and retains all register changes.
        try
        {
            if (FindOpeningMenu(token)) { openingMenuPresentation = true; return; }
            // Discs that autoplay content or loop their opening may not reach a menu.
            // Ask the current VM for Root, then Title; never choose a title/button.
            if ((Native.dvdnav_menu_call(handle, 3) == 1 || Native.dvdnav_menu_call(handle, 2) == 1)
                && FindOpeningMenu(token)) { openingMenuPresentation = true; return; }
        }
        catch (IOException e) { Console.Error.WriteLine("Opening menu probe: " + e.Message); }

        // A failed/limited probe must not leave the viewer halfway through startup.
        // Reopen and present original first-play without attempting another shortcut.
        Console.Error.WriteLine("Opening menu unavailable within budget; using authored startup.");
        OpenDisc(); eventCount = 0; eventWatch.Restart();
    }

    private bool FindOpeningMenu(CancellationToken token)
    {
        // Stop at the first menu with buttons, not a guessed "main menu" identity:
        // required language choices (e.g. Pinocchio) must remain user decisions.
        // Only this unpresented startup walk skips stills/waits unconditionally.
        eventCount = 0; eventWatch.Restart();
        var watch = Stopwatch.StartNew();
        var visits = new Dictionary<(int Vts, int Domain, int Pgc, uint Sector), int>();
        for (int i = 0; i < 99000 && watch.Elapsed < TimeSpan.FromSeconds(8); i++)
        {
            token.ThrowIfCancellationRequested();
            var point = pending ?? Read(); pending = null;
            if (point.Event == DvdNavigationEvent.Stop) return false;
            if (point.Event == DvdNavigationEvent.Wait) { Check(Native.dvdnav_wait_skip(handle)); continue; }
            if (point.Event == DvdNavigationEvent.Still) { Check(Native.dvdnav_still_skip(handle)); continue; }
            if (point.Event != DvdNavigationEvent.NavPacket) continue;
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
        streamDomain = first.Domain;
        BeginCheckpointTimeline();
        string directory = Path.Combine(root, playback.ToString("N")); Directory.CreateDirectory(directory);
        var publication = new HlsPublicationWindow(directory);
        if (first.Domain == 2)
            outputCheckpoints = new(playback, directory, publication);
        var checkpointMap = outputCheckpoints;
        Console.Error.WriteLine($"DVD encoding: checkpoint mapping={(checkpointMap is null ? "not-title-playback" : "measured-output")}; playbackId={playback}");
        var subpicture = DvdSubpicture.Select(first.Subtitle, first.Palette, first.Domain == 2);
        // Navigation has committed to a stream. Publish before encoder discovery
        // or process startup so clients can acknowledge the selection promptly.
        lock (filterGate)
        {
            state = "preparingPlayback";
            Emit(new { state, playbackId = playback, title = first.Title, titleSet = first.Vts,
                pgc = first.Pgc, domain = first.Domain, chapter = first.Chapter, audio = first.Audio,
                subpictureStream = subpicture?.Stream, forcedSubpicturesOnly = subpicture?.ForcedOnly, filterId = first.Domain == 2 ? selectedFilter : "none" });
        }
        var encoding = softwareEncodingOnly ? Starfin.Dvd.DvdEncodingPlan.Software("Earlier hardware failure in this session.")
            : await Starfin.Dvd.DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, encodingPreferences, true, token, log: Console.Error.WriteLine);
        DvdTranscoder output;
        DvdPlaybackBuffer? buffer;
        string? lastTiming = null;
        (int Attempt, string Status, string? Reason)? lastTimelineDiagnostic = null;
        long nextTimelinePublication = 0;
        lock (filterGate)
        {
            bool filtered = first.Domain == 2 && selectedFilter != "none";
            buffer = playbackBuffer = first.Domain == 2 ? new DvdPlaybackBuffer(playback, directory,
                message => Console.Error.WriteLine($"DVD buffer diagnostic: session={Path.GetFileName(root)}; {message}"), publication: publication) : null;
            if (paused) buffer?.SetPaused(true);
            if (buffer is not null) Console.Error.WriteLine($"DVD encoding: session={Path.GetFileName(root)}; playbackId={playback}; filter={selectedFilter}; outputHeight={(filtered ? "720" : "DVD")}; bufferLowSeconds=20; bufferHighSeconds=30; inputReadrate=off.");
            output = new DvdTranscoder(ffmpeg, directory, first.Audio, first.AudioFormat, token, subpicture, encoding, p => encoder = p, Native.dvdnav_get_video_aspect(handle) == 3 ? 1280 : 960, filterId: first.Domain == 2 ? selectedFilter : "none", filterApplied: (id, seconds) => Emit(new { signal = "filterApplied", playbackId = playback, filterId = id, positionSeconds = seconds }), bufferedPlayback: buffer is not null, publication: publication,
                beginTelemetry: checkpointMap is null ? null : checkpointMap.BeginAttempt, completeTelemetry: checkpointMap is null ? null : checkpointMap.CompleteAttempt);
        }
        using var outputLifetime = output;
        var point = first;
        var lastNav = first;
        bool ready = false;
        void PublishTitleTimeline(bool force = false)
        {
            if (checkpointMap is null || !force && Environment.TickCount64 < nextTimelinePublication) return;
            nextTimelinePublication = Environment.TickCount64 + 1000;
            var ranges = checkpointMap.Timeline();
            var diagnostic = checkpointMap.Diagnostics();
            var reason = diagnostic.Failure is not null ? "measurement-failed" : ranges.Length == 0 ? "origin-pending" : null;
            var status = reason is null ? "available" : "unavailable";
            var diagnosticKey = (diagnostic.Attempt, status, reason);
            if (lastTimelineDiagnostic != diagnosticKey)
            {
                lastTimelineDiagnostic = diagnosticKey;
                Console.Error.WriteLine("DVD encoding: title timeline measurement: " + JsonSerializer.Serialize(new
                {
                    playbackId = playback, status, reason, rangeCount = ranges.Length, diagnostic
                }));
            }
            string timing = JsonSerializer.Serialize(new { ranges, reasonCode = reason });
            if (timing == lastTiming) return;
            lastTiming = timing;
            Emit(new { signal = "titleTimeline", playbackId = playback, ranges, reasonCode = reason });
        }
        void CheckPlayback()
        {
            checkpointMap?.RefreshPublication();
            if (ready) output.CheckPipeline(); // Startup failures still use the transcoder's replay/retry path.
            if (!ready && output.Ready())
            { ready = true; pauseAfterReady = false; state = "playing"; Emit(new { state, playbackId = playback }); }
            if (ready) PublishTitleTimeline();
        }
        try
        {
            while (true)
            {
                IndexCheckpoint(point);
                token.ThrowIfCancellationRequested();
                while (buffer is null && paused && !pauseAfterReady) await Task.Delay(100, token);
                if (buffer is not null && ready)
                {
                    long waitStarted = Stopwatch.GetTimestamp();
                    await buffer.WaitAsync(CheckPlayback, token);
                    if (Stopwatch.GetElapsedTime(waitStarted) > TimeSpan.FromMilliseconds(100)) eventWatch.Restart();
                }
                if (point.Event is DvdNavigationEvent.Block or DvdNavigationEvent.NavPacket)
                {
                    await output.WriteAsync(point.Data.AsMemory(0, point.Length), token);
                    checkpointInputBytes += point.Length;
                    if (ReferenceEquals(point, first) && subpicture is not null)
                    {
                        byte[] initialization = subpicture.InitializationPacket(point.Data.AsSpan(0, point.Length));
                        await output.WriteAsync(initialization, token);
                        checkpointInputBytes += initialization.Length;
                    }
                    eventCount = 0; eventWatch.Restart();
                }
                CheckPlayback();
                if (point.Event == DvdNavigationEvent.NavPacket) lastNav = point;
                point = Read();
                if (point.Event == DvdNavigationEvent.Wait && TryContinueTitleWait(first, lastNav, token) is Point continued)
                    point = continued;
                // Title video may contain timed button overlays (e.g. Fast Play).
                // Only menu-domain buttons end playback for our menu presenter.
                if (EndsPlaybackUnit(first, point))
                {
                    Console.Error.WriteLine($"DVD encoding: playback boundary; playbackId={playback}; event={point.Event}; title={lastNav.Title}; cell={lastNav.Cell}; nextTitle={point.Title}; nextCell={point.Cell}");
                    pending = point; break;
                }
            }
            await output.CompleteAsync(token);
            checkpointMap?.RefreshPublication(force: true);
            PublishTitleTimeline(true);
            // FFmpeg can finish ahead of the viewer. Do not execute the next DVD
            // commands until the client completes this playback ID; otherwise a
            // trailer/Fast Play sequence can jump screens while still being watched.
            state = "awaitingCompletion";
            Emit(new { state, playbackId = playback, encodingComplete = true });
        }
        catch (Exception e) when (!token.IsCancellationRequested && buffer is not null)
        { Console.Error.WriteLine($"DVD encoding: session={Path.GetFileName(root)}; playbackId={playback}; buffered playback failed: {e.Message}"); throw; }
        finally { softwareEncodingOnly |= output.UsedSoftwareFallback; encoder = null; if (ReferenceEquals(playbackBuffer, buffer)) playbackBuffer = null; }
    }

    // Each encoder has a fixed stream/palette selection. End the unit before a
    // change and preserve that NAV for the next unit, rather than continuing with
    // stale commentary/subtitle settings or consuming the next menu's first packet.
    private static bool EndsPlaybackUnit(Point first, Point next) =>
        next.Event is DvdNavigationEvent.Still or DvdNavigationEvent.Stop or DvdNavigationEvent.Hop or DvdNavigationEvent.Wait || next.Event == DvdNavigationEvent.NavPacket &&
        (next.Vts != first.Vts || next.Domain != first.Domain || next.Title != first.Title || next.Pgc != first.Pgc ||
         next.Audio != first.Audio || next.AudioFormat != first.AudioFormat ||
         DvdSubpicture.Select(next.Subtitle, next.Palette, next.Domain == 2) !=
             DvdSubpicture.Select(first.Subtitle, first.Palette, first.Domain == 2) ||
         next.Domain != 2 && next.Navigation is not null);

    private async Task CancelWorker()
    {
        // Cancellation can let the worker clear/dispose encoder immediately.
        // Capture it once instead of racing a second field read after HasExited.
        var running = encoder;
        cancellation?.Cancel();
        try { if (running is { HasExited: false }) running.Kill(true); } catch (InvalidOperationException) { }
        if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
    }
    public void Dispose()
    {
        Task timerCompletion = Task.CompletedTask;
        commandGate.Wait();
        try
        {
            CancelWorker().GetAwaiter().GetResult(); cancellation?.Dispose();
            timerCompletion = CancelMenuTimer(); CloseDisc();
        }
        finally { commandGate.Release(); }
        timerCompletion.GetAwaiter().GetResult();
        GC.KeepAlive(logger);
    }
    private sealed record Point(int Event, byte[] Data, int Length, int Vts, int Domain, int Cell,
        int Title = 0, int Pgc = 0, int Program = 0, int Chapter = 0, uint Sector = 0, int Audio = 0, int Subtitle = 0, NavigationSnapshot? Navigation = null, int AudioFormat = 65535, string? Palette = null,
        uint NavStart = 0, uint NavEnd = 0, byte[]? Checkpoint = null, double PgcTime = 0);
}
