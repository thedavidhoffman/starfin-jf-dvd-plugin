using System.Diagnostics;

sealed partial class DvdEngine
{
    private readonly SemaphoreSlim commandGate = new(1, 1);
    private PendingMenuContinuation? pendingMenu;
    private AutomaticContinuation? automaticContinuation => pendingMenu?.Descriptor;
    private sealed record AutomaticContinuation(Guid timerId, DateTimeOffset expiresUtc);
    private string? menuContinuationState;
    private sealed record MenuContinuationStatus(Guid menuInstance, string state, long selectionSequence);
    private MenuContinuationStatus? menuContinuation => state == "menu" && menuInstance is Guid id && menuContinuationState is string status
        ? new(id, status, menuPresentation?.Sequence ?? 0) : null;
    private bool openingMenuPresentation;
    private MenuPresentation menuPresentation = new(false);

    // A menu instance owns one presentation clock. Selection changes replace
    // lookahead, never the clock; a retry must not extend the authored interval.
    private sealed class MenuPresentation(bool startup)
    {
        internal bool Startup { get; } = startup;
        internal long Sequence { get; set; }
        internal Stopwatch? Clock { get; private set; }
        private TimeSpan initialElapsed;
        internal DateTimeOffset? StartedUtc { get; private set; }
        internal TimeSpan Elapsed => initialElapsed + (Clock?.Elapsed ?? TimeSpan.Zero);
        internal void Present(double elapsedSeconds)
        {
            if (Clock != null) return;
            initialElapsed = TimeSpan.FromSeconds(elapsedSeconds);
            StartedUtc = DateTimeOffset.UtcNow - initialElapsed;
            Clock = Stopwatch.StartNew();
        }
    }
    private sealed record MenuContinuation(nint Handle, Point Next, TimeSpan Delay, bool Startup);

    // One owner couples the timeout with its duplicated VM. Cancellation frees
    // that VM once; expiry transfers it to active playback instead. Keeping the
    // task here also lets shutdown join cancelled work instead of abandoning it.
    private sealed class PendingMenuContinuation(MenuContinuation continuation, DateTimeOffset? deadline,
        Action<nint> release) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private nint snapshot = continuation.Handle;
        private int disposed;
        internal MenuContinuation Continuation { get; } = continuation;
        internal AutomaticContinuation? Descriptor { get; private set; } = deadline is {} end ? new(Guid.NewGuid(), end) : null;
        internal void SetDeadline(DateTimeOffset deadline) => Descriptor ??= new(Guid.NewGuid(), deadline);
        internal Task Completion { get; private set; } = Task.CompletedTask;
        internal void Start(Func<CancellationToken, Task> run) => Completion = run(cancellation.Token);
        internal nint TakeSnapshot()
        {
            if (Volatile.Read(ref disposed) != 0) throw new InvalidOperationException("Menu snapshot is no longer owned.");
            nint result = Interlocked.Exchange(ref snapshot, 0);
            if (result == 0) throw new InvalidOperationException("Menu snapshot is no longer owned.");
            return result;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            cancellation.Cancel();
            nint owned = Interlocked.Exchange(ref snapshot, 0);
            if (owned != 0) release(owned);
            cancellation.Dispose();
        }
    }

    private Task CancelMenuTimer()
    {
        var previous = pendingMenu; pendingMenu = null; menuContinuationState = null;
        previous?.Dispose();
        return previous?.Completion ?? Task.CompletedTask;
    }

    private void ScheduleMenuContinuation(Point first, int selected, CancellationToken token = default)
    {
        // Probe only a duplicate. Buttons and checkpoints keep the original VM at
        // the displayed NAV until either a command or the authored deadline wins.
        var expectedInstance = menuInstance;
        var expectedGeneration = generation;
        var continuation = ProbeMenuContinuation(first);
        if (!CanCompleteMenuEvaluation(expectedInstance, expectedGeneration, token))
        {
            if (continuation != null) Native.dvdnav_free_dup(continuation.Handle);
            return;
        }
        if (continuation == null)
        {
            menuContinuationState = "waitingForInput";
            Emit(new { state, menuInstance, menuContinuationEvaluated = true, menu = MenuEvent(first, selected) });
            return;
        }
        var scheduled = new PendingMenuContinuation(continuation, null, h => Native.dvdnav_free_dup(h));
        pendingMenu = scheduled;
        StartPresentedMenuTimer(scheduled);
        // Scheduling finishes after the initial menu publication. Republish the
        // same menu instance so the server exposes timing with a new revision.
        Emit(new { state, menuInstance, menuContinuationEvaluated = true, menu = MenuEvent(first, selected) });
    }

    private void StartPresentedMenuTimer(PendingMenuContinuation scheduled)
    {
        if (menuPresentation.StartedUtc is not {} started)
        {
            menuContinuationState = "awaitingPresentation";
            return;
        }
        if (scheduled.Descriptor != null) return;
        scheduled.SetDeadline(started + scheduled.Continuation.Delay);
        menuContinuationState = "scheduled";
        var remaining = scheduled.Continuation.Delay - menuPresentation.Elapsed;
        scheduled.Start(token => ContinueMenuAfterDelay(scheduled, remaining, token));
    }

    private Task SynchronizeMenu(System.Text.Json.JsonElement command)
    {
        // Do not reinterpret a delayed report against a replacement menu, even
        // when the DVD reuses the same artwork and button numbers.
        if (state != "menu" || command.GetProperty("menuInstance").GetGuid() != menuInstance ||
            command.GetProperty("generation").GetInt64() != generation || displayedMenu is not {} first)
            return Task.CompletedTask;
        long sequence = command.GetProperty("menuSequence").GetInt64();
        if (sequence <= menuPresentation.Sequence) return Task.CompletedTask;
        int button = command.GetProperty("button").GetInt32();
        if (first.Navigation?.Buttons.Any(b => b.Group == 1 && b.Number == button) != true)
            return Task.CompletedTask;
        Check(Native.dvdnav_get_current_highlight(handle, out int selected));
        menuPresentation.Sequence = sequence;
        if (command.TryGetProperty("positionSeconds", out var elapsed) && elapsed.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            double seconds = elapsed.GetDouble();
            if (double.IsFinite(seconds) && seconds is >= 0 and <= 3600) menuPresentation.Present(seconds);
        }
        Task cancelled = Task.CompletedTask;
        if (selected != button)
        {
            cancelled = CancelMenuTimer();
            Check(Native.dvdnav_button_select(handle, Native.dvdnav_get_current_nav_pci(handle), button));
            // Postcommands may inspect the highlighted-button register. Re-run
            // lookahead from the current VM, not the previously advanced copy.
            menuContinuationState = "pending";
            ScheduleMenuContinuation(first, button);
        }
        else
        {
            if (pendingMenu != null) StartPresentedMenuTimer(pendingMenu);
            Emit(new { state, menuInstance, menu = MenuEvent(first, button) });
        }
        return cancelled;
    }

    private bool CanCompleteMenuEvaluation(Guid? expectedInstance, long expectedGeneration, CancellationToken token = default) =>
        state == "menu" && expectedInstance != null && menuInstance == expectedInstance &&
        generation == expectedGeneration && menuContinuationState == "pending" &&
        !token.IsCancellationRequested;

    private async Task ContinueMenuAfterDelay(PendingMenuContinuation scheduled,
        TimeSpan delay, CancellationToken token)
    {
        var continuation = scheduled.Continuation;
        try
        {
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, token);
            await commandGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (state != "menu" || pendingMenu != scheduled) return;
                if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(5), token);
                // Save the displayed VM, including the latest highlighted button,
                // before replacing it with lookahead that has executed postcommands.
                CaptureMenu(displayedMenu ?? throw new IOException("Displayed menu checkpoint is unavailable."));
                pendingMenu = null; // Ownership transfers to the active VM.
                menuInstance = null; menuContinuationState = null;
                if (handle != owner) Native.dvdnav_free_dup(handle);
                handle = scheduled.TakeSnapshot();
                var next = continuation.Next;
                vts = next.Vts; domain = next.Domain; cell = next.Cell;
                subpicturePalette = next.Palette;
                pending = next;
                // A startup prompt expiring resumes the existing opening-menu walk,
                // including authored setup commands and unpresented startup media.
                opening = continuation.Startup;
                skipMenuTransition = true;
                Console.Error.WriteLine("Timed menu completed; continuing authored DVD navigation.");
                Begin();
            }
            finally { commandGate.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            await commandGate.WaitAsync();
            try
            {
                if (!token.IsCancellationRequested)
                {
                    _ = CancelMenuTimer();
                    Failure("Timed menu continuation failed: " + e.Message);
                }
            }
            finally { commandGate.Release(); }
        }
        finally { scheduled.Dispose(); }
    }

    private MenuContinuation? ProbeMenuContinuation(Point first)
    {
        // Opening audio-navigation prompts can expire into the normal animated
        // menu. Measure authored NAV intervals, not extracted clip duration, so
        // opting into accessibility and waiting for the normal menu remain distinct.
        if (first.Domain is not (1 or 4 or 8)) return null;
        Check(Native.dvdnav_get_current_highlight(handle, out int selected));
        using var probe = BeginProbe();
        if (probe is null) return null;
        var watch = Stopwatch.StartNew();
        double seconds = 0;
        double stillSeconds = 0;
        var seen = new HashSet<uint> { first.Sector };
        try
        {
            PrepareMenuReader(handle, first, selected);
            seconds = NavSeconds(first.NavStart, first.NavEnd);
            for (int i = 0; i < 65536 && watch.Elapsed < TimeSpan.FromSeconds(2); i++)
            {
                var next = Read();
                if (next.Event == DvdNavigationEvent.Stop) return null;
                if (next.Event == DvdNavigationEvent.Still)
                {
                    int still = BitConverter.ToInt32(next.Data);
                    if (still == 255) return null; // Mandatory choice/indefinite still.
                    seconds += still;
                    stillSeconds += still;
                    Check(Native.dvdnav_still_skip(handle));
                }
                if (next.Event == DvdNavigationEvent.Wait) Check(Native.dvdnav_wait_skip(handle));
                if (next.Event != DvdNavigationEvent.NavPacket) continue;
                bool sameCell = next.Domain == first.Domain && next.Vts == first.Vts &&
                    next.Pgc == first.Pgc && next.Cell == first.Cell;
                if (!sameCell)
                {
                    // The client plays the extracted cell from its beginning,
                    // even when buttons first appear near its end. Anchor its
                    // deadline to that full cell, not just the remaining NAVs.
                    int assetVts = first.Domain is 1 or 4 ? 0 : first.Vts;
                    var presented = menuPresentationCells.Where(c => c.Vts == assetVts &&
                        first.Sector >= c.First && first.Sector <= c.Last).ToArray();
                    if (presented.Length == 1)
                        seconds = Math.Max(seconds, presented[0].Seconds + stillSeconds);
                    if (!double.IsFinite(seconds) || seconds <= 0 || seconds > 600) return null;
                    if (RepeatsInteractiveMenu(first, next, watch)) return null;
                    return new(probe.Detach(), next, TimeSpan.FromSeconds(seconds), menuPresentation.Startup);
                }
                if (!seen.Add(next.Sector))
                {
                    return null; // Authored loop: keep the existing looping presentation.
                }
                seconds += NavSeconds(next.NavStart, next.NavEnd);
            }
        }
        catch (IOException e) { Console.Error.WriteLine("Menu timing probe: " + e.Message); }
        return null;
    }

    private bool RepeatsInteractiveMenu(Point first, Point boundary, Stopwatch watch)
    {
        // Some DVDs author an interactive lead-in cell followed by a repeating
        // background cell (observed on Love Actually and Buck Rogers). The cell
        // boundary is not a new screen: advertising it produced a false countdown
        // and reloaded the same controls. Require matching button commands/layout
        // AND an observed authored cycle, never a title name or visual similarity.
        // Keep cross-PGC/domain transitions: their pre/post commands can change the
        // meaning of otherwise identical buttons. Unknown/bounded-out probes also
        // retain the original transition, as do finite/indefinite still events.
        if (!SameInteractiveMenu(first, boundary) || !HasUnconditionalLoopCommands(first)) return false;
        using var probe = BeginProbe();
        if (probe is null) return false;
        var seen = new HashSet<(int Cell, uint Sector)> { (boundary.Cell, boundary.Sector) };
        bool replayedFirst = false;
        try
        {
            for (int i = 0; i < 65536 && watch.Elapsed < TimeSpan.FromSeconds(2); i++)
            {
                var next = Read();
                if (next.Event is DvdNavigationEvent.Still or DvdNavigationEvent.Stop) return false;
                if (next.Event == DvdNavigationEvent.Wait) Check(Native.dvdnav_wait_skip(handle));
                if (next.Event != DvdNavigationEvent.NavPacket) continue;
                if (!SameInteractiveMenu(first, next)) return false;
                if (!seen.Add((next.Cell, next.Sector)))
                {
                    // A duplicated reader can replay its first NAV once. Only a
                    // subsequent revisit counts as evidence of authored looping.
                    if (next.Cell == boundary.Cell && next.Sector == boundary.Sector &&
                        seen.Count == 1 && !replayedFirst)
                    { replayedFirst = true; continue; }
                    return true;
                }
            }
        }
        catch (IOException e) { Console.Error.WriteLine("Menu loop probe: " + e.Message); }
        // The candidate VM still points at the original boundary; lookahead must
        // not consume its state or shift the deadline of a genuine transition.
        return false;
    }

    private static bool SameInteractiveMenu(Point first, Point next)
    {
        var a = first.Navigation; var b = next.Navigation;
        return first.Domain == next.Domain && first.Vts == next.Vts && first.Pgc == next.Pgc &&
            first.Audio == next.Audio && first.AudioFormat == next.AudioFormat &&
            first.Subtitle == next.Subtitle && first.Palette == next.Palette &&
            a is not null && b is not null && a.Buttons.Count > 0 &&
            a.ForcedActivate == 0 && b.ForcedActivate == 0 &&
            // Entering a loop commonly drops the initial forced selection. A new
            // forced selection is a behavioral change and must remain timed.
            (b.ForcedSelect == 0 || b.ForcedSelect == a.ForcedSelect) &&
            a.GroupCount == b.GroupCount && a.GroupDisplayTypesHex == b.GroupDisplayTypesHex &&
            a.ButtonOffset == b.ButtonOffset && a.HighlightColors.SequenceEqual(b.HighlightColors) &&
            a.Buttons.SequenceEqual(b.Buttons);
    }

    private static double NavSeconds(uint start, uint end)
    {
        double seconds = unchecked(end - start) / 90000d;
        if (seconds <= 0 || seconds > 60) throw new IOException("Invalid menu NAV duration.");
        return seconds;
    }
}
