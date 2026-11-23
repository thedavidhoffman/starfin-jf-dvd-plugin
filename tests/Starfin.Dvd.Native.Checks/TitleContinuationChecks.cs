using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

sealed partial class DvdEngine
{
    internal static void CheckTitleContinuation()
    {
        var last = new Point(7, [], 0, 1, 2, 4, Title: 1, Pgc: 1, Sector: 100,
            Audio: 0, Subtitle: -128, Palette: string.Join(",", Enumerable.Repeat("000000", 16)), AudioFormat: 0, NavStart: 90000, NavEnd: 135000, PgcTime: 1);
        var next = last with { Cell = 5, Sector = 101, NavStart = 135000, NavEnd = 180000, PgcTime = 1.5 };
        NativeChecks.Expect(CanContinueTitleWait(last, last, next), "Continuous title WAIT can retain encoder");
        foreach (var invalid in new[] {
            next with { Event = 2 }, next with { Event = 8 }, next with { Event = 12 }, next with { Event = 13 },
            next with { Domain = 8 }, next with { Vts = 2 }, next with { Title = 2 }, next with { Pgc = 2 },
            next with { Cell = 4 }, next with { Cell = 6 }, next with { Sector = 99 },
            next with { Audio = 1 }, next with { AudioFormat = 2 }, next with { Subtitle = 1 },
            next with { Palette = string.Join(",", Enumerable.Repeat("ffffff", 16)) }, next with { NavStart = 135001 }, next with { PgcTime = 10 }, next with { PgcTime = double.NaN }
        }) NativeChecks.Expect(!CanContinueTitleWait(last, last, invalid), "Ambiguous/changed WAIT retains viewer completion boundary");
        NativeChecks.Expect(!CanContinueTitleWait(last with { Domain = 8 }, last, next), "Menu wait never bypasses presentation");
        NativeChecks.Expect(!CanContinueTitleWait(last, last with { NavStart = 135000 }, next), "Zero duration cannot prove continuity");
    }

    // Optional real-disc check: Holy Grail title 1 has three overlay WAITs before 750 seconds.
    internal void CheckNativeTitleWait()
    {
        while (Read().Event != 7) { }
        CheckProbeOwnership();
        Check(ProbeTitle(handle, 1));
        Point first; do { first = Read(); } while (first.Event != 7);
        var last = first; int continued = 0;
        for (int i = 0; i < 2000000; i++)
        {
            eventCount = 0; eventWatch.Restart();
            var next = Read();
            if (next.Event == 13)
            {
                nint original = handle;
                NativeChecks.Expect(TryContinueTitleWait(first, last with { NavEnd = last.NavEnd + 1 }, default) == null && handle == original,
                    "Rejected probe retains original WAIT and handle");
                try { TryContinueTitleWait(first, last, new CancellationToken(true)); throw new Exception("Expected cancellation"); }
                catch (OperationCanceledException) { NativeChecks.Expect(handle == original, "Cancelled probe retains original VM"); }
                next = TryContinueTitleWait(first, last, default) ?? throw new Exception("Expected continuous title WAIT");
                continued++;
            }
            if (next.Event == 7)
            {
                NativeChecks.Expect(!EndsPlaybackUnit(first, next), "Continued NAV retains title selection");
                last = next;
                if (next.PgcTime >= 750) break;
            }
            else if (next.Event is 2 or 8 or 12) throw new Exception("Unexpected title boundary");
        }
        NativeChecks.Expect(continued == 3, "All three Holy Grail waits continued without replacing playback");
        Console.WriteLine("PASS real-disc title waits, rejection rollback and cancellation rollback");
    }

    private void CheckProbeOwnership()
    {
        nint original = handle;
        var coordinates = (vts, domain, cell, subpicturePalette);
        using (var outer = BeginProbe() ?? throw new Exception("Could not duplicate VM"))
        {
            nint parent = handle;
            using (var inner = BeginProbe() ?? throw new Exception("Could not duplicate nested VM"))
            {
                NativeChecks.Expect(handle != parent, "Nested probe owns a separate VM");
                bool rejected = false;
                try { inner.Commit(); } catch (InvalidOperationException) { rejected = true; }
                NativeChecks.Expect(rejected, "Nested probe cannot replace parent reader");
                vts = -1; domain = -1; cell = -1; subpicturePalette = null;
            }
            NativeChecks.Expect(handle == parent && (vts, domain, cell, subpicturePalette) == coordinates,
                "Nested rollback restores parent reader and coordinates");
        }
        NativeChecks.Expect(handle == original && activeProbe is null, "Outer rollback restores original reader");
        nint detached;
        using (var probe = BeginProbe() ?? throw new Exception("Could not duplicate timed VM")) detached = probe.Detach();
        try
        {
            NativeChecks.Expect(handle == original && detached != original, "Detached timer snapshot does not replace active reader");
            Check(ProbeTitle(detached, 1)); // The snapshot remains valid after the probe is disposed.
        }
        finally { Native.dvdnav_free_dup(detached); }
    }

    [DllImport("libdvdnav-4.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "dvdnav_part_play")]
    private static extern int CheckPartPlay(nint h, int title, int chapter);

    internal async Task CheckTitleWaitStream()
    {
        while (Read().Event != 7) { }
        Check(CheckPartPlay(handle, 1, 2));
        Point first; do { first = Read(); } while (first.Event != 7);
        pending = first; opening = false; selectedFilter = "soft-crt";
        async Task Send(string action, double seconds = 0, bool started = false) => await Command(JsonSerializer.SerializeToElement(new
            { action, generation, playbackId = playback, positionSeconds = seconds, started }));
        async Task WaitHeld()
        {
            var watch = Stopwatch.StartNew();
            while (state != "playing" || playbackBuffer?.CanFeed() != false)
            {
                if (state == "failed" || state == "awaitingCompletion" || watch.Elapsed.TotalSeconds > 40)
                    throw new Exception("Title WAIT unexpectedly ended stream: " + lastEvent);
                await Task.Delay(50);
            }
        }
        await Send("start"); await WaitHeld();
        await Send("bufferPosition", started: true); await WaitHeld();
        Guid identity = playback;
        foreach (double seconds in new[] { 20d, 40d })
        {
            await Send("bufferPosition", seconds);
            NativeChecks.Expect(playbackBuffer?.CanFeed() == true, "Filtered stream resumes input");
            await WaitHeld();
        }
        NativeChecks.Expect(cell >= 5 && playback == identity && state == "playing", "Encoded Holy Grail crosses WAIT with one HLS playback ID");
        await Send("stop");
        Console.WriteLine("PASS real filtered HLS stream crossed Holy Grail WAIT without replacement");
    }

    // Optional real-disc check: Star Wars chapter 7 reproduces sparse-subtitle pacing failure.
    internal async Task CheckUnfilteredNative()
    {
        while (Read().Event != 7) { }
        Check(CheckPartPlay(handle, 1, 7));
        Point first; do { first = Read(); } while (first.Event != 7);
        pending = first; opening = false; selectedFilter = "none";
        async Task Send(string action, double seconds = 0, Guid? id = null, bool started = false) => await Command(JsonSerializer.SerializeToElement(new
            { action, generation, playbackId = id ?? playback, positionSeconds = seconds, started }));
        async Task Wait(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (state == "failed" || watch.Elapsed.TotalSeconds > 30) throw new Exception("Unfiltered buffer failed: " + lastEvent);
                await Task.Delay(50);
            }
        }
        await Send("start");
        await Wait(() => state == "playing" && playbackBuffer?.CanFeed() == false);
        await Send("bufferPosition", started: true);
        await Wait(() => playbackBuffer?.CanFeed() == false);
        Guid current = playback;
        await Send("bufferPosition", 20, Guid.NewGuid());
        NativeChecks.Expect(playbackBuffer?.CanFeed() == false, "Unfiltered stale playback report cannot release hold");
        await Send("pause"); await Send("bufferPosition", 20);
        NativeChecks.Expect(playbackBuffer?.CanFeed() == false && paused, "Paused unfiltered playback stays bounded");
        await Send("resume"); await Send("bufferPosition", 20);
        NativeChecks.Expect(playbackBuffer?.CanFeed() == true, "Unfiltered progress releases hold");
        await Wait(() => playbackBuffer?.CanFeed() == false);
        NativeChecks.Expect(playback == current, "Unfiltered replenishment keeps playback identity");
        await Send("stop");
        NativeChecks.Expect(worker!.IsCompleted && playbackBuffer == null, "Stop cancels held unfiltered worker");
        Console.WriteLine("PASS real-disc unfiltered buffering, progress, pause, stale reports and stop");
    }
}
