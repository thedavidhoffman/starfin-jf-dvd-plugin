using System.Diagnostics;
using System.Text.Json;

sealed partial class DvdEngine
{
    internal static void CheckMenuActivation()
    {
        var nav = new Starfin.Dvd.NavigationSnapshot(0, 1, 9731, uint.MaxValue, 1, "1000", 0, 1, 63, [], []);
        ValidateMenuActivation(nav);
        NativeChecks.Expect(true, "Open-ended Blade Runner highlight remains interactive despite forced activation 63");
        ValidateMenuActivation(nav with { ForcedActivate = 1 });
        ValidateMenuActivation(nav with { ForcedActivate = 0, EndPts90k = 90000 });
        foreach (int button in new[] { 1, 63 })
        foreach (uint deadline in new uint[] { 0, 90000, uint.MaxValue - 1 })
        {
            bool rejected = false;
            try { ValidateMenuActivation(nav with { ForcedActivate = button, EndPts90k = deadline }); }
            catch (IOException) { rejected = true; }
            NativeChecks.Expect(rejected, $"Forced activation {button} with deadline {deadline} retains timing protection");
        }
    }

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
        var engine = (DvdEngine)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DvdEngine));
        engine.state = "menu"; engine.menuInstance = Guid.NewGuid(); engine.generation = 4;
        engine.menuContinuationState = "pending";
        var instance = engine.menuInstance;
        NativeChecks.Expect(engine.menuContinuation?.state == "pending" && engine.CanCompleteMenuEvaluation(instance, 4), "Menu publishes pending before evaluation");
        NativeChecks.Expect(!engine.CanCompleteMenuEvaluation(Guid.NewGuid(), 4) && !engine.CanCompleteMenuEvaluation(instance, 3), "Obsolete menu/generation cannot complete evaluation");
        NativeChecks.Expect(!engine.CanCompleteMenuEvaluation(instance, 4, new CancellationToken(true)), "Cancelled evaluation cannot schedule navigation");
        typeof(DvdEngine).GetField("outputGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(engine, new object());
        var originalOutput = Console.Out;
        using var emitted = new StringWriter();
        try
        {
            Console.SetOut(emitted);
            // Unsupported probe domain returns no continuation, just like exhausted or inconclusive lookahead.
            engine.ScheduleMenuContinuation(new Point(7, [], 0, 1, 2, 1), 1);
        }
        finally { Console.SetOut(originalOutput); }
        NativeChecks.Expect(engine.lastEvent != null && !engine.lastEvent.ContainsKey("menuContinuationEvaluated") &&
            engine.lastEvent["menuContinuation"]?["state"]?.GetValue<string>() == "waitingForInput",
            "Command acknowledgment republication preserves status without obsolete completion marker");
        using var completed = JsonDocument.Parse(emitted.ToString());
        NativeChecks.Expect(completed.RootElement.GetProperty("menuContinuation").GetProperty("state").GetString() == "waitingForInput" &&
            completed.RootElement.GetProperty("menuInstance").GetGuid() == instance &&
            completed.RootElement.GetProperty("automaticContinuation").ValueKind == JsonValueKind.Null,
            "No-timer probe actually republishes same menu with waiting status and no timer");
        NativeChecks.Expect(engine.menuContinuation?.state == "waitingForInput" && engine.pendingMenu == null && !engine.CanCompleteMenuEvaluation(instance, 4), "Waiting menu has no timer or background reevaluation");
        await engine.CancelMenuTimer();
        NativeChecks.Expect(engine.menuContinuation == null, "Navigation clears evaluation status");
        engine.menuContinuationState = "waitingForInput"; engine.state = "failed";
        NativeChecks.Expect(engine.menuContinuation == null, "Failure does not expose stale menu evaluation");
        await CheckMenuTimerOwnership();
        await CheckPresentationGatedMenuTimer();
        await CheckObsoleteMenuReports();
        await CheckFailedMenuInterruptAdoptsGeneration();
    }

    private static async Task CheckFailedMenuInterruptAdoptsGeneration()
    {
        var engine = (DvdEngine)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DvdEngine));
        using var gate = new SemaphoreSlim(1);
        typeof(DvdEngine).GetField("commandGate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(engine, gate);
        engine.generation = 7;
        engine.worker = Task.FromException(new IOException("Simulated worker cancellation failure"));
        try
        {
            await engine.Command(JsonSerializer.SerializeToElement(new { action = "returnToLastMenu", generation = 8 }));
        }
        catch (IOException)
        {
            NativeChecks.Expect(engine.generation == 8, "Interrupt failure belongs to the incoming generation");
            return;
        }
        throw new Exception("Failed worker cancellation did not propagate");
    }

    private static async Task CheckPresentationGatedMenuTimer()
    {
        var engine = (DvdEngine)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DvdEngine));
        engine.menuPresentation = new(true);
        var point = new Point(7, [], 0, 0, 4, 1);
        int released = 0;
        var initial = new PendingMenuContinuation(new((nint)123, point, TimeSpan.FromMinutes(2), true), null, _ => released++);
        engine.pendingMenu = initial;
        engine.StartPresentedMenuTimer(initial);
        NativeChecks.Expect(initial.Descriptor == null && initial.Completion.IsCompleted && engine.menuContinuationState == "awaitingPresentation",
            "Publication does not start a timed menu before the client sees it");
        engine.menuPresentation.Present(5);
        var origin = engine.menuPresentation.StartedUtc;
        engine.StartPresentedMenuTimer(initial);
        var deadline = initial.Descriptor!.expiresUtc;
        NativeChecks.Expect(deadline == origin + TimeSpan.FromMinutes(2) && engine.menuContinuationState == "scheduled",
            "Presentation acknowledgment accounts for time already visible");
        engine.menuPresentation.Present(0);
        NativeChecks.Expect(engine.menuPresentation.StartedUtc == origin && engine.menuPresentation.Elapsed >= TimeSpan.FromSeconds(5),
            "Repeated presentation acknowledgment cannot restart the clock");
        await engine.CancelMenuTimer();
        var replacement = new PendingMenuContinuation(new((nint)124, point, TimeSpan.FromMinutes(2), true), null, _ => released++);
        engine.pendingMenu = replacement;
        engine.StartPresentedMenuTimer(replacement);
        NativeChecks.Expect(replacement.Descriptor!.expiresUtc == deadline && engine.menuPresentation.Startup,
            "Refreshing lookahead after selection preserves both deadline and startup navigation");
        await engine.CancelMenuTimer();
        NativeChecks.Expect(released == 2, "Both obsolete lookahead copies are released once");
    }

    private static async Task CheckObsoleteMenuReports()
    {
        var engine = (DvdEngine)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DvdEngine));
        engine.state = "menu"; engine.menuInstance = Guid.NewGuid(); engine.generation = 8;
        engine.displayedMenu = new Point(7, [], 0, 0, 4, 1);
        engine.menuPresentation = new(false) { Sequence = 3 };
        foreach (var report in new[]
        {
            new { menuInstance = Guid.NewGuid(), generation = 8, menuSequence = 4 },
            new { menuInstance = engine.menuInstance.Value, generation = 7, menuSequence = 4 },
            new { menuInstance = engine.menuInstance.Value, generation = 8, menuSequence = 3 },
            new { menuInstance = engine.menuInstance.Value, generation = 8, menuSequence = 2 }
        })
        {
            // No native handle: stale reports must return before touching the VM.
            await engine.SynchronizeMenu(JsonSerializer.SerializeToElement(report));
            NativeChecks.Expect(engine.menuPresentation.Sequence == 3 && engine.menuPresentation.Clock == null,
                "Obsolete instance, generation and sequence cannot select or start presentation");
        }
        using var gate = new SemaphoreSlim(1, 1);
        typeof(DvdEngine).GetField("commandGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(engine, gate);
        engine.state = "playing";
        engine.worker = new TaskCompletionSource().Task;
        await engine.Command(JsonSerializer.SerializeToElement(new { action = "menuState" })).WaitAsync(TimeSpan.FromSeconds(1));
        NativeChecks.Expect(engine.state == "playing" && !engine.worker.IsCompleted,
            "A menu report overtaken by timer expiry does not wait on or interrupt the content encoder");
    }

    // Cancellation frees the saved VM; expiry transfers it to playback exactly once.
    private static async Task CheckMenuTimerOwnership()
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
        var identity = stopped.Descriptor!;
        NativeChecks.Expect(identity == stopped.Descriptor && identity.expiresUtc == deadline, "Timer identity/deadline stable");
        stopped.Dispose(); stopped.Dispose(); tick.TrySetResult(); await stopped.Completion;
        NativeChecks.Expect(released == 1 && advanced == 0, "Stop cancels work and frees snapshot exactly once");
        var replacement = new PendingMenuContinuation(continuation, deadline, _ => released++);
        NativeChecks.Expect(replacement.Descriptor!.timerId != identity.timerId, "Replacement gets a fresh timer ID");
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
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Domain = 8 }), "Terminal menu NAV is excluded from title unit");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Title = 7 }), "Next authored title starts another unit");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Pgc = 6 }), "Postcommand PGC transition ends unit");
        NativeChecks.Expect(EndsPlaybackUnit(first, first with { Event = 2 }), "Still boundary ends title unit");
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
