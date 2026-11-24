using System.Diagnostics;

sealed partial class DvdEngine
{
    private readonly SemaphoreSlim commandGate = new(1, 1);
    private PendingMenuContinuation? pendingMenu;
    private AutomaticContinuation? automaticContinuation => pendingMenu?.Descriptor;
    private sealed record AutomaticContinuation(Guid timerId, DateTimeOffset expiresUtc);
    private string? menuContinuationState;
    private sealed record MenuContinuationStatus(Guid menuInstance, string state);
    private MenuContinuationStatus? menuContinuation => state == "menu" && menuInstance is Guid id && menuContinuationState is string status
        ? new(id, status) : null;
    private bool openingMenuPresentation;
    private sealed record MenuContinuation(nint Handle, Point Next, TimeSpan Delay, bool Startup);

    // One owner couples the timeout with its duplicated VM. Cancellation frees
    // that VM once; expiry transfers it to active playback instead. Keeping the
    // task here also lets shutdown join cancelled work instead of abandoning it.
    private sealed class PendingMenuContinuation(MenuContinuation continuation, DateTimeOffset deadline,
        Action<nint> release) : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private nint snapshot = continuation.Handle;
        private int disposed;
        internal MenuContinuation Continuation { get; } = continuation;
        internal AutomaticContinuation Descriptor { get; } = new(Guid.NewGuid(), deadline);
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

    private void ScheduleMenuContinuation(Point first, int selected, DateTimeOffset shownUtc, Stopwatch shown, CancellationToken token = default)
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
        var scheduled = new PendingMenuContinuation(continuation, shownUtc + continuation.Delay, h => Native.dvdnav_free_dup(h));
        pendingMenu = scheduled;
        menuContinuationState = "scheduled";
        // Scheduling finishes after the initial menu publication. Republish the
        // same menu instance so the server exposes timing with a new revision.
        Emit(new { state, menuInstance, menuContinuationEvaluated = true, menu = MenuEvent(first, selected) });
        Console.Error.WriteLine($"Timed menu continuation scheduled in {continuation.Delay.TotalSeconds:F3} seconds.");
        scheduled.Start(token => ContinueMenuAfterDelay(scheduled, continuation.Delay - shown.Elapsed, token));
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
        using var probe = BeginProbe();
        if (probe is null) return null;
        var watch = Stopwatch.StartNew();
        double seconds = 0;
        var seen = new HashSet<uint> { first.Sector };
        bool replayedFirst = false;
        try
        {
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
                    Check(Native.dvdnav_still_skip(handle));
                }
                if (next.Event == DvdNavigationEvent.Wait) Check(Native.dvdnav_wait_skip(handle));
                if (next.Event != DvdNavigationEvent.NavPacket) continue;
                bool sameCell = next.Domain == first.Domain && next.Vts == first.Vts &&
                    next.Pgc == first.Pgc && next.Cell == first.Cell;
                if (!sameCell)
                {
                    if (!double.IsFinite(seconds) || seconds <= 0 || seconds > 600) return null;
                    if (RepeatsInteractiveMenu(first, next, watch)) return null;
                    return new(probe.Detach(), next, TimeSpan.FromSeconds(seconds), openingMenuPresentation);
                }
                if (!seen.Add(next.Sector))
                {
                    // A duplicate can replay its starting NAV once on reopening.
                    if (next.Sector == first.Sector && seen.Count == 1 && !replayedFirst)
                    { replayedFirst = true; continue; }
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
