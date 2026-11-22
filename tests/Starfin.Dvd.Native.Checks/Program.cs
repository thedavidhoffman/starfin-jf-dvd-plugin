using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

if (args.Length == 2 && args[0] is "--filter-benchmark" or "--capture-benchmark" or "--buffer-pacing" or "--buffer-native")
{
    using var config = JsonDocument.Parse(File.ReadAllText(args[1]));
    if (args[0] == "--buffer-pacing") await BufferPacingExperiment.Run(config.RootElement);
    else if (args[0] == "--buffer-native")
    {
        using var engine = new DvdEngine(config.RootElement);
        await engine.CheckBufferedNative();
        Console.WriteLine("PASS buffered native replacement, pause/resume, stale reports and menu return");
    }
    else if (args[0] == "--filter-benchmark") await FilterBenchmark.Run(config.RootElement);
    else
    {
        using var engine = new DvdEngine(config.RootElement);
        engine.CaptureBenchmark(config.RootElement.GetProperty("startSeconds").GetDouble(), config.RootElement.GetProperty("durationSeconds").GetDouble());
    }
    return;
}

if (args.Length == 1 && args[0] == "--diagnostic-child")
{
    Console.Error.Write(new string('x', 20000));
    Console.Error.Write("\nVulkan initialization failed\nmissing driver sentinel");
    Environment.Exit(23);
}
await PlaybackDiagnosticChecks.Run();
await PlaybackBufferChecks.Run();
NativeChecks.Run();
if (args.Length == 3 && args[0] == "--filters")
    await SlangCycleChecks.Selectable(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
DvdEngine.CheckResumeTimeline();
DvdEngine.CheckMenuCoordinates();
DvdEngine.CheckMenuTiming();
DvdEngine.CheckMenuLoopIdentity();
DvdEngine.CheckMenuLoopCommands();
await DvdEngine.CheckMenuLifetime();
if (args.Length == 4 && args[0] == "--filter-menu")
{
    string folder = Path.GetFullPath(args[3]); Directory.CreateDirectory(folder);
    using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { iso = Path.GetFullPath(args[1]), ffmpeg = Path.GetFullPath(args[2]), output = folder, checkpointEnabled = true }));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckFilterMenu();
}
if (args.Length == 3 && args[0] == "--ffmpeg")
    await EncodingChecks.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
if (args.Length == 3 && args[0] == "--newpixie")
    await NewPixieChecks.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
if (args.Length == 5 && args[0] == "--slang-cycle-fixture")
    await NewPixieChecks.Fixture(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]), Path.GetFullPath(args[4]), cyclePresets: true);
if (args.Length == 5 && args[0] == "--newpixie-fixture")
    await NewPixieChecks.Fixture(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]), Path.GetFullPath(args[4]));
if (args.Length == 4 && args[0] == "--slang-cycle")
    await SlangCycleChecks.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), int.Parse(args[3]));
if (args.Length == 4 && args[0] == "--slang-cycle-life")
    await SlangCycleChecks.Lifecycle(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]));
if (args.Length == 4 && args[0] != "--slang-cycle" && args[0] != "--slang-cycle-life" && args[0] != "--filter-menu")
{
    // Explicit fixture inputs only; never discovers or touches installed data.
    string folder = Path.GetFullPath(args[3]); Directory.CreateDirectory(folder);
    using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { iso = Path.GetFullPath(args[0]), ffmpeg = Path.GetFullPath(args[1]), output = folder }));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckRobotsOverlay(args[2], folder);
}
Console.WriteLine($"Native overlay checks passed: {NativeChecks.Count}");

static class NativeChecks
{
    public static int Count;
    public static void Expect(bool condition, string reason) { if (!condition) throw new Exception(reason); Count++; }
    private static void Reject(Action action, string reason)
    { try { action(); } catch (IOException) { Count++; return; } throw new Exception(reason); }
    public static void Run()
    {
        byte[] palette = new byte[64];
        for (int i = 0; i < 16; i++) BinaryPrimitives.WriteUInt32LittleEndian(palette.AsSpan(i * 4), i == 0 ? 0x00108080u : 0x00eb8080u);
        string colors = DvdSubpicture.ReadPalette(palette);
        Expect(colors.Split(',')[0] == "000000" && colors.Split(',')[1] == "ffffff", "BT.601 black and white");
        BinaryPrimitives.WriteUInt32LittleEndian(palette, 0x00286df0u);
        Expect(DvdSubpicture.ReadPalette(palette).Split(',')[0] == "0000fe", "DVD Cr/Cb order produces blue");
        Reject(() => DvdSubpicture.ReadPalette(new byte[63]), "Reject truncated CLUT");
        Expect(DvdSubpicture.Select(-1, null, true) is null, "No stream sentinel");
        Expect(DvdSubpicture.Select(0, null, false) is null, "Menu overlays stay in menu renderer");
        Expect(DvdSubpicture.Select(-128, colors, true) is { Stream: 0, ForcedOnly: true }, "Signed hide flag must preserve forced displays");
        Expect(DvdSubpicture.Select(31, colors, true) is { Stream: 31, ForcedOnly: false }, "Highest physical stream");
        Reject(() => DvdSubpicture.Select(0, null, true), "Missing palette cannot be guessed");
        Reject(() => DvdSubpicture.Select(64, colors, true), "Invalid selection flags");
        byte[] nav = new byte[23]; nav[2] = 1; nav[3] = 0xbf; nav[5] = 17;
        BinaryPrimitives.WriteUInt32BigEndian(nav.AsSpan(19), 0xf1234567);
        var selected = new DvdSubpicture(31, false, colors);
        byte[] packet = selected.InitializationPacket(nav);
        Expect(packet.Length == 25 && packet[3] == 0xbd && packet[14] == 0x3f, "Private-stream PES and physical substream");
        Expect(BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4)) == packet.Length - 6, "PES length");
        ulong pts = (((ulong)packet[9] >> 1) & 7) << 30 | (ulong)packet[10] << 22 |
            ((ulong)packet[11] >> 1) << 15 | (ulong)packet[12] << 7 | ((ulong)packet[13] >> 1);
        Expect(pts == 0xf1234567 && (packet[9] & packet[11] & packet[13] & 1) == 1, "Unsigned NAV timestamp survives PES encoding");
        Expect(packet[^2] == 2 && packet[^1] == 255, "Initialization only stops display");
        Reject(() => selected.InitializationPacket(new byte[2048]), "Missing NAV fails explicitly");
        string[] a = DvdTranscoder.EncoderArguments(1, 0, selected).ToArray();
        Expect(a.Contains("0:i:0x81?"), "Commentary audio selection retained");
        Expect(a.Any(x => x.Contains("[0:i:0x3f]overlay")), "Physical subtitle mapping, not ordinal");
        Expect(!a.Contains("-vf") && a.Contains("[dvdVideo]"), "Single deinterlace/overlay video chain");
        string[] hidden = DvdTranscoder.EncoderArguments(0, 0, selected with { ForcedOnly = true }).ToArray();
        Expect(hidden[Array.IndexOf(hidden, "-forced_subs_only") + 1] == "1", "Decoder filters non-forced captions when off");
        string[] absent = DvdTranscoder.EncoderArguments(-1, 65535).ToArray();
        Expect(absent.Contains("-an") && !absent.Contains("-vf") && absent.Contains("-filter_complex"), "Silent CRT path without subtitles");
        foreach (string backend in new[] { "qsv", "nvenc", "amf", "vaapi" })
        {
            var plan = Starfin.Dvd.DvdEncodingPolicy.Candidate(new(backend, true), backend != "vaapi", backend == "vaapi");
            var hwArgs = DvdTranscoder.EncoderArguments(1, 0, selected, plan).ToArray();
            Expect(hwArgs.Contains(plan.Encoder) && !hwArgs.Contains("libx264") && !hwArgs.Contains("-crf") && !hwArgs.Contains("-hwaccel"), backend + " uses hardware encoding only");
            Expect(hwArgs.Contains("0:i:0x81?") && hwArgs.Any(a => a.Contains("repeatlast=0" + (DvdTranscoder.UseCrtShaderPoc ? DvdTranscoder.ShaderFilter : "") + plan.FilterSuffix + "[dvdVideo]")), backend + " preserves software overlay and audio selection");
            Expect(hwArgs[Array.IndexOf(hwArgs, "-bf") + 1] == "0" && hwArgs.Contains("expr:gte(t,n_forced*2)"), backend + " preserves no B frames and forced keyframe schedule");
        }
        DvdEngine.CheckOverlayBoundaries(colors);
    }
}

sealed partial class DvdEngine
{
    internal static void CheckMenuLoopCommands()
    {
        Starfin.Dvd.Pgc Chain(string[] cells, string[] post) => new()
        {
            Number = 14, ProgramStartCells = [1, 2, 3],
            Cells = [new(1, 6, 0, 10, 1, 1, 0, 0, 0, 0), new(2, 20, 11, 20, 1, 2, 0, 0, 0, 0),
                new(3, 25, 21, 30, 2, 1, 0, 0, 0, cells.Length)],
            CellCommands = [.. cells], PostCommands = [.. post]
        };
        foreach (var link in new[] { "2007000000000003", "2006000000000003" })
            NativeChecks.Expect(HasUnconditionalLoopCommands(Chain([link], [link])), "Unconditional cell/program loop can suppress countdown");
        foreach (var command in new[] { "7100000000010000", "2027000000010003", "2007000000000403", "200400000000000E", "2006000000000004", "not-a-command" })
        {
            NativeChecks.Expect(!HasUnconditionalLoopCommands(Chain([command], ["2007000000000003"])), "State changes, conditions and unproven links retain timing");
            NativeChecks.Expect(!HasUnconditionalLoopCommands(Chain([], [command])), "Unsafe postcommand retains timing");
        }
        NativeChecks.Expect(!HasUnconditionalLoopCommands(Chain([], [])), "Implicit PGC reentry is not a proven state-preserving loop");
        NativeChecks.Expect(!HasUnconditionalLoopCommands(Chain([], ["0000000000000000"])), "NOP alone cannot prove terminal control flow");
        NativeChecks.Expect(HasUnconditionalLoopCommands(Chain(["0000000000000000"], ["0000000000000000", "2007000000000003"])), "NOP plus unconditional loop is safe");
        var engine = (DvdEngine)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DvdEngine));
        typeof(DvdEngine).GetField("menuTiming", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(engine, new Dictionary<(int, int, int), Starfin.Dvd.Pgc?>());
        var point = new Point(7, [], 0, 1, 8, 2, Pgc: 14);
        NativeChecks.Expect(!engine.HasUnconditionalLoopCommands(point), "Missing command evidence retains timing");
        var language = new Starfin.Dvd.MenuLanguage("en", 0, [Chain(["2007000000000003"], ["2007000000000003"])]);
        using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { menuTiming = new { titleSets = new[] { new { number = 1, menus = new[] { language } } } } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        engine.ReadMenuTiming(config.RootElement);
        NativeChecks.Expect(engine.HasUnconditionalLoopCommands(point), "Scanned command evidence reaches the helper");
        engine.ReadMenuTiming(config.RootElement);
        NativeChecks.Expect(!engine.HasUnconditionalLoopCommands(point), "Ambiguous language/PGC identity retains timing");
    }

    internal static void CheckMenuLoopIdentity()
    {
        var button = new Starfin.Dvd.Button(1, 1, 100, 200, 80, 30, 1, 1, 1, 1, false, 1, "200400000000000D");
        var nav = new Starfin.Dvd.NavigationSnapshot(100, 1, 0, 90000, 1, "01", 0, 1, 0, ["00000000"], [button]);
        var first = new Point(7, [], 0, 1, 8, 2, Pgc: 14, Sector: 100, Navigation: nav, Palette: "palette");
        var loop = first with { Cell = 3, Sector = 200, Navigation = nav with { Sector = 200, StartPts90k = 20, ForcedSelect = 0 } };
        NativeChecks.Expect(SameInteractiveMenu(first, loop), "Lead-in can enter another cell with identical controls and drop initial forced selection");
        foreach (var changed in new[]
        {
            loop with { Pgc = 15 }, loop with { Domain = 4 }, loop with { Vts = 2 },
            loop with { Audio = 1 }, loop with { Subtitle = 1 }, loop with { Palette = "different" },
            loop with { Navigation = null }, loop with { Navigation = nav with { ForcedActivate = 1 } },
            loop with { Navigation = nav with { ForcedSelect = 2 } },
            loop with { Navigation = nav with { Buttons = [button with { CommandHex = "200400000000000E" }] } },
            loop with { Navigation = nav with { Buttons = [button with { Right = 2 }] } },
            loop with { Navigation = nav with { Buttons = [button with { X = 101 }] } },
            loop with { Navigation = nav with { Buttons = [button with { AutoAction = true }] } }
        }) NativeChecks.Expect(!SameInteractiveMenu(first, changed), "Changed menu semantics retain timed transition despite similar appearance");
    }

    internal static async Task CheckMenuLifetime()
    {
        var point = new Point(7, [], 0, 0, 4, 1);
        var continuation = new MenuContinuation((nint)123, point, TimeSpan.FromSeconds(12), true);
        var deadline = DateTimeOffset.Parse("2026-01-01T00:00:12Z");
        int released = 0, advanced = 0;
        var stopped = new PendingMenuContinuation(continuation, deadline, _ => released++);
        var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stopped.Start(async token =>
        {
            try { await tick.Task.WaitAsync(token); advanced++; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
        var identity = stopped.Descriptor;
        NativeChecks.Expect(identity == stopped.Descriptor && identity.expiresUtc == deadline, "Timer identity/deadline stable");
        stopped.Dispose(); stopped.Dispose(); tick.TrySetResult(); await stopped.Completion;
        NativeChecks.Expect(released == 1 && advanced == 0, "Stop cancels work and frees snapshot exactly once");
        var replacement = new PendingMenuContinuation(continuation, deadline, _ => released++);
        NativeChecks.Expect(replacement.Descriptor.timerId != identity.timerId, "Replacement gets a fresh timer ID");
        var expire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        nint transferred = 0;
        replacement.Start(async token => { await expire.Task.WaitAsync(token); transferred = replacement.TakeSnapshot(); advanced++; });
        expire.SetResult(); await replacement.Completion; replacement.Dispose();
        NativeChecks.Expect(transferred == 123 && advanced == 1 && released == 1, "Expiry transfers native ownership without freeing active VM");
    }

    internal static void CheckMenuTiming()
    {
        NativeChecks.Expect(NavSeconds(30304, 1110304) == 12, "Authored twelve-second menu interval");
        NativeChecks.Expect(NavSeconds(uint.MaxValue - 44999, 45000) == 1, "NAV timestamp wrap");
        foreach (var (start, end) in new[] { (1u, 1u), (2u, 1u), (0u, 5400001u) })
        {
            bool rejected = false;
            try { NavSeconds(start, end); } catch (IOException) { rejected = true; }
            NativeChecks.Expect(rejected, "Invalid timing must not schedule a menu continuation");
        }
    }

    internal static void CheckMenuCoordinates()
    {
        foreach (var (domain, reportedVts, expectedVts) in new[]
        {
            (1, 1, 0), (4, 1, 0), (4, 7, 0), (4, 0, 0), (8, 1, 1), (8, 7, 7)
        })
        {
            var point = new Point(7, [], 0, reportedVts, domain, 1, Pgc: 11, Sector: 10947);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(MenuEvent(point, 3)));
            var menu = json.RootElement;
            NativeChecks.Expect(menu.GetProperty("Vts").GetInt32() == expectedVts, "Menu asset title set follows domain");
            NativeChecks.Expect(menu.GetProperty("ReportedVts").GetInt32() == reportedVts &&
                menu.GetProperty("Domain").GetInt32() == domain, "Original VM coordinates available for diagnostics");
            NativeChecks.Expect(menu.GetProperty("Sector").GetUInt32() == 10947 &&
                menu.GetProperty("Pgc").GetInt32() == 11 && menu.GetProperty("Cell").GetInt32() == 1 &&
                menu.GetProperty("selectedButton").GetInt32() == 3, "Menu identity and selection retained");
            NativeChecks.Expect(point.Vts == reportedVts && point.Domain == domain, "Checkpoint coordinates unchanged");
        }
    }

    internal static void CheckOverlayBoundaries(string palette)
    {
        var first = new Point(7, [], 0, 2, 2, 1, Title: 6, Pgc: 5, Subtitle: 0, AudioFormat: 0, Palette: palette);
        NativeChecks.Expect(!EndsPlaybackUnit(first, first with { Sector = 99 }), "Normal NAV continues");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Subtitle = 1 }), "Track change splits at NAV");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Subtitle = -128 }), "Visibility change splits at NAV");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Palette = palette.Replace("000000", "ff0000") }), "Palette change splits at NAV");
        NativeChecks.Expect(!EndsPlaybackUnit(first, first with { Event = 10 }), "CLUT events are not media and wait for NAV boundary");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Event = 12 }), "Native hop invalidates playback unit");
    }

    internal async Task CheckRobotsOverlay(string mode, string folder)
    {
        async Task Send(string action, int? button = null)
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { action, button }));
            await Command(json.RootElement);
        }
        async Task Menu()
        { if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(20)); NativeChecks.Expect(state == "menu", "Menu expected: " + state); }
        async Task Playing(int expectedStream, bool forced, int audio)
        {
            var watch = Stopwatch.StartNew();
            while (state is not ("playing" or "awaitingCompletion" or "failed") && watch.Elapsed < TimeSpan.FromSeconds(25)) await Task.Delay(50);
            NativeChecks.Expect(state is "playing" or "awaitingCompletion", "Playback readiness: " + state);
            NativeChecks.Expect(unchecked((byte)Native.dvdnav_get_active_spu_stream(handle)) == (expectedStream | (forced ? 128 : 0)), "Selected native subpicture");
            NativeChecks.Expect(Native.dvdnav_get_active_audio_stream(handle) == audio, "Selected audio preserved");
            string playlist = Path.Combine(folder, playback.ToString("N"), "index.m3u8");
            NativeChecks.Expect(File.ReadAllText(playlist).Contains("#EXTINF:"), "Published HLS");
            File.AppendAllText(Path.Combine(folder, "checks.log"), $"{mode} playback={playback:N} subtitle={expectedStream} forcedOnly={forced} audio={audio}\n");
        }
        await Send("start"); await Menu();
        int[] buttons = mode switch
        {
            "info" => [4, 8, 3, 6, 1], "subtitles" => [5, 1, 2],
            "commentary" => [4, 8, 2, 2, 4], "off" => [1],
            _ => throw new ArgumentException("Fixture mode must be info/subtitles/commentary/off")
        };
        for (int i = 0; i < buttons.Length; i++)
        { await Send("button", buttons[i]); if (i < buttons.Length - 1) await Menu(); }
        int stream = mode == "info" ? 1 : 0; bool forcedOnly = mode is "off" or "commentary"; int audio = mode == "commentary" ? 1 : 0;
        await Playing(stream, forcedOnly, audio);
        await Task.Delay(5000);
        string? savedPalette = savedMenu?.Palette;
        Guid oldPlayback = playback;
        await Send("returnToLastMenu"); await Menu();
        NativeChecks.Expect(subpicturePalette == savedPalette, "Return restores matching palette checkpoint");
        NativeChecks.Expect(playback == Guid.Empty, "Return invalidates old playback");
        // Activate the same authored start/resume button from the restored menu.
        await Send("button", buttons[^1]); await Playing(stream, forcedOnly, audio);
        NativeChecks.Expect(playback != oldPlayback, "New playback identity after return");
        await Send("stop");
        NativeChecks.Expect(encoder == null && worker!.IsCompleted, "Encoder/worker stopped");
    }
}
