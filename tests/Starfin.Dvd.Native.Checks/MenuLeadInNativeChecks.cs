using System.Text.Json;

sealed partial class DvdEngine
{
    // Explicit Willy Wonka fixture: reads the ISO only, without starting media
    // encoding. Its interactive NAV follows the VOBU restored by dvdnav_dup.
    internal async Task CheckMenuLeadInNative()
    {
        await Command(JsonSerializer.SerializeToElement(new { action = "start" }));
        if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(10));
        var first = displayedMenu ?? throw new Exception("Opening menu was not published.");
        NativeChecks.Expect(first.Vts == 1 && first.Pgc == 1 && first.Cell == 1 && first.Sector == 2584,
            "Willy Wonka reaches the interactive NAV at the end of the opening animation");
        int chosen = first.Navigation!.Buttons.First(b => b.Group == 1).Number;
        Check(Native.dvdnav_button_select(handle, Native.dvdnav_get_current_nav_pci(handle), chosen));
        using (var probe = BeginProbe() ?? throw new Exception("Could not duplicate menu VM."))
        {
            PrepareMenuReader(handle, first, chosen);
            NativeChecks.Expect(unchecked((uint)System.Runtime.InteropServices.Marshal.ReadInt32(Native.dvdnav_get_current_nav_pci(handle))) == first.Sector,
                "Reopened reader advances from the earlier VOBU to the exact interactive NAV");
            Check(Native.dvdnav_get_current_highlight(handle, out int selected));
            NativeChecks.Expect(selected == chosen, "Aligned reader preserves the selected button");
        }
        foreach (var wrong in new[] { first with { Cell = 2 }, first with { Pgc = 2 }, first with { Sector = 2481 } })
        {
            using var probe = BeginProbe() ?? throw new Exception("Could not duplicate menu VM.");
            bool rejected = false;
            try { PrepareMenuReader(handle, wrong, chosen); }
            catch (IOException) { rejected = true; }
            NativeChecks.Expect(rejected, "Alignment rejects wrong cell/PGC or an overshot target NAV");
        }
        // Re-evaluate from the viewer's new selection, as the client does.
        await CancelMenuTimer();
        menuContinuationState = "pending";
        ScheduleMenuContinuation(first, chosen);
        var scheduled = pendingMenu ?? throw new Exception("Opening animation has no continuation.");
        NativeChecks.Expect(scheduled.Continuation.Next.Cell == 2 && scheduled.Continuation.Next.Pgc == 1 &&
            Math.Abs(scheduled.Continuation.Delay.TotalSeconds - 9.834167) < 0.05,
            "Opening deadline includes the full animation before the interactive NAV");
        NativeChecks.Expect(scheduled.Descriptor == null, "Opening timer waits for presentation acknowledgment");
        await Command(JsonSerializer.SerializeToElement(new { action = "menuState", menuInstance, generation,
            menuSequence = 1, button = chosen, positionSeconds = 0 }));
        NativeChecks.Expect(scheduled.Descriptor != null &&
            scheduled.Descriptor.expiresUtc > DateTimeOffset.UtcNow.AddSeconds(8),
            "Presentation acknowledgment schedules the full opening clip instead of a one-second countdown");
        await Task.Delay(TimeSpan.FromSeconds(2));
        NativeChecks.Expect(state == "menu" && displayedMenu?.Cell == 1,
            "Opening animation is not cut off after its final NAV duration");
        await scheduled.Completion.WaitAsync(TimeSpan.FromSeconds(12));
        if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(10));
        NativeChecks.Expect(state == "menu" && displayedMenu?.Cell == 2,
            "Timed handoff presents main-menu cell 2 instead of replaying the opening clip");
        NativeChecks.Expect(pendingMenu == null && menuContinuationState == "waitingForInput",
            "Main-menu background remains available for input without returning to the opening animation");
        Check(Native.dvdnav_get_current_highlight(handle, out int active));
        NativeChecks.Expect(active == chosen, "Main-menu handoff retains the viewer selection");
        await Command(JsonSerializer.SerializeToElement(new { action = "stop" }));
        Console.WriteLine("PASS real-disc opening animation to main-menu handoff");
    }
}
