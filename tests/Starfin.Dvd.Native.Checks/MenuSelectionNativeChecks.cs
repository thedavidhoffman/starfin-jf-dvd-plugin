using System.Diagnostics;
using System.Text.Json;

sealed partial class DvdEngine
{
    // An optional real-disc check: use a disc with a forced-default menu and
    // multiple buttons. No encoder is started and the source disc is read-only.
    internal async Task CheckMenuSelectionNative(int[] route)
    {
        Point first = FindForcedSelectionMenu(route);
        int defaultButton = first.Navigation!.ForcedSelect;
        int chosen = first.Navigation.Buttons.First(b => b.Group == 1 && b.Number != defaultButton).Number;
        Check(Native.dvdnav_button_select(handle, Native.dvdnav_get_current_nav_pci(handle), defaultButton));
        CaptureMenu(first);
        Check(Native.dvdnav_button_select(handle, Native.dvdnav_get_current_nav_pci(handle), chosen));

        // First demonstrate the upstream behavior that caused the regression.
        using (var raw = BeginProbe() ?? throw new Exception("Could not duplicate menu VM."))
        {
            var watch = Stopwatch.StartNew();
            Point reopened;
            do
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(2)) throw new Exception("Duplicate did not replay its NAV.");
                reopened = Read();
            } while (reopened.Event != DvdNavigationEvent.NavPacket);
            Check(Native.dvdnav_get_current_highlight(handle, out int reset));
            NativeChecks.Expect(reset == defaultButton, "Raw native duplicate reapplies forced default selection");
        }
        using (var prepared = BeginProbe() ?? throw new Exception("Could not duplicate menu VM."))
        {
            PrepareMenuReader(handle, first, chosen);
            Check(Native.dvdnav_get_current_highlight(handle, out int restored));
            NativeChecks.Expect(restored == chosen, "Prepared native duplicate retains the viewer selection after initialization");
        }
        Check(Native.dvdnav_get_current_highlight(handle, out int active));
        NativeChecks.Expect(active == chosen, "Lookahead does not mutate the active menu VM");

        await CheckTimedReturnCheckpoint(first, chosen);
        Console.WriteLine("PASS real native forced-selection duplication and timed return checkpoint");
    }

    private Point FindForcedSelectionMenu(int[] route)
    {
        var watch = Stopwatch.StartNew();
        int step = 0;
        eventCount = 0; eventWatch.Restart();
        while (watch.Elapsed < TimeSpan.FromSeconds(20))
        {
            var point = Read();
            if (point.Event == DvdNavigationEvent.Wait) Check(Native.dvdnav_wait_skip(handle));
            if (point.Event == DvdNavigationEvent.Still) Check(Native.dvdnav_still_skip(handle));
            if (point.Event == DvdNavigationEvent.Stop) break;
            if (point.Event != DvdNavigationEvent.NavPacket || point.Domain == 2 || point.Navigation is not {} nav || nav.Buttons.Count == 0) continue;
            if (step < route.Length)
            {
                Check(Native.dvdnav_button_select_and_activate(handle, Native.dvdnav_get_current_nav_pci(handle), route[step++]));
                continue;
            }
            if (nav.ForcedSelect > 0 && nav.Buttons.Any(b => b.Group == 1 && b.Number != nav.ForcedSelect)) return point;
            throw new Exception($"Fixture route reached sector {point.Sector}, forcedSelect={nav.ForcedSelect}; choose a forced-default menu.");
        }
        throw new Exception("This fixture did not reach a menu with a forced default and an alternative button.");
    }

    private async Task CheckTimedReturnCheckpoint(Point first, int chosen)
    {
        displayedMenu = first; state = "menu"; menuInstance = Guid.NewGuid();
        Check(Native.dvdnav_dup(out nint next, handle));
        // Supply a terminal still after the handoff to exercise production timer
        // ownership/checkpoint handling without starting an encoder or waiting
        // for a disc-specific countdown. Reader and checkpoints are real libdvdnav.
        var still = first with { Event = DvdNavigationEvent.Still, Data = BitConverter.GetBytes(255) };
        var scheduled = new PendingMenuContinuation(new(next, still, TimeSpan.Zero, false), DateTimeOffset.UtcNow, h => Native.dvdnav_free_dup(h));
        pendingMenu = scheduled;
        await ContinueMenuAfterDelay(scheduled, TimeSpan.Zero, default);
        if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(5));
        NativeChecks.Expect(state == "still", "Timed handoff reaches its next unit");
        Check(Native.dvdnav_get_current_highlight(menuCheckpoint, out int checkpointSelection));
        NativeChecks.Expect(checkpointSelection == chosen && savedMenuBytes != null,
            "Timed handoff refreshes both the live return checkpoint and serialized bookmark");

        // Checkpoint ABI v1 stores SPRM8 (highlight, shifted by ten bits) after
        // its 24-byte header. A fresh reader's highlight cache is not populated
        // by checkpoint restore, so querying that cache would not test the bytes.
        int serializedSelection = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(savedMenuBytes!.AsSpan(24 + 8 * 4, 4)) >> 10;
        NativeChecks.Expect(serializedSelection == chosen, "Serialized return checkpoint retains the viewer selection");
        await Command(JsonSerializer.SerializeToElement(new { action = "returnToLastMenu" }));
        Check(Native.dvdnav_get_current_highlight(handle, out int returned));
        NativeChecks.Expect(state == "menu" && returned == chosen, "Actual menu return restores the latest highlighted button");
        await Command(JsonSerializer.SerializeToElement(new { action = "stop" }));
    }

}
