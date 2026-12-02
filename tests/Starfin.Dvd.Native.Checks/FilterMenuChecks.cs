using System.Diagnostics;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;

sealed partial class DvdEngine
{
    // Jungle Book's opening VIDEO_TS menu precedes loading any title set.
    internal async Task CheckVideoManagerMenuCheckpoint()
    {
        await Command(JsonSerializer.SerializeToElement(new { action = "start" }));
        if (worker != null) await worker.WaitAsync(TimeSpan.FromSeconds(10));
        var menu = displayedMenu ?? throw new Exception("Expected the opening video-manager menu.");
        NativeChecks.Expect(menu.Domain == 4 && menu.Vts == -1 && menu.Pgc == 0,
            "Fixture exposes a video-manager NAV before title-set initialization");
        var bytes = savedMenuBytes ?? throw new Exception("Missing serialized opening menu checkpoint.");
        Check(Native.dvdnav_get_current_highlight(menuCheckpoint, out int selected));
        var callbacks = new Native.LogCallbacks { Log = Marshal.GetFunctionPointerForDelegate(logger) };

        void WithReader(Action<nint> check)
        {
            Check(Native.dvdnav_open2(out nint reader, 0, ref callbacks, iso));
            try { check(reader); }
            finally { Native.dvdnav_close(reader); }
        }

        WithReader(reader =>
        {
            NativeChecks.Expect(Native.starfin_checkpoint_restore(reader, bytes, bytes.Length) == 1,
                "Video-manager checkpoint accepts the original VTS sentinel");
            PrepareMenuReader(reader, menu, selected, allowUnidentifiedVideoManagerMenu: true);
            Check(Native.dvdnav_get_current_highlight(reader, out int restored));
            NativeChecks.Expect(restored == selected, "Exact NAV alignment preserves the menu selection");
        });

        void ExpectAlignmentRejected(Point expected, bool allowUnidentifiedVideoManagerMenu, string failure)
        {
            WithReader(reader =>
            {
                Check(Native.starfin_checkpoint_restore(reader, bytes, bytes.Length));
                try { PrepareMenuReader(reader, expected, selected, allowUnidentifiedVideoManagerMenu); }
                catch (IOException) { return; }
                throw new Exception(failure);
            });
        }

        // Timed lookahead requires a known program chain even at the exact NAV.
        ExpectAlignmentRejected(menu, allowUnidentifiedVideoManagerMenu: false,
            "Strict alignment accepted a video-manager menu with no known program chain.");

        // Without a known PGC, even the adjacent sector must not be probed.
        foreach (var invalid in new[] { menu with { Sector = menu.Sector + 1 }, menu with { Cell = menu.Cell + 1 } })
            ExpectAlignmentRejected(invalid, allowUnidentifiedVideoManagerMenu: true,
                "Filter restoration accepted mismatched video-manager menu coordinates.");

        // Recalculate the checksum so validation reaches the coordinate guard.
        foreach (var (offset, value) in new[] { (380, -2), (376, 2), (376, 8) })
        {
            var invalid = (byte[])bytes.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(invalid.AsSpan(offset), value);
            uint hash = 2166136261;
            foreach (byte b in invalid.AsSpan(0, invalid.Length - 4)) hash = unchecked((hash ^ b) * 16777619);
            BinaryPrimitives.WriteUInt32LittleEndian(invalid.AsSpan(invalid.Length - 4), hash);
            WithReader(reader => NativeChecks.Expect(Native.starfin_checkpoint_restore(reader, invalid, invalid.Length) == 0,
                "Out-of-range VTS or VTS sentinel outside the video-manager domain is rejected"));
        }
        Console.WriteLine("PASS real-disc video-manager menu checkpoint");
    }

    internal async Task CheckBufferedNative()
    {
        async Task Send(string action, Guid? id = null, double seconds = 2, string? filter = null, bool started = false) => await Command(JsonSerializer.SerializeToElement(new
        { action, generation, requestId = Guid.NewGuid(), playbackId = id ?? playback, positionSeconds = seconds, filterId = filter, started }));
        async Task Wait(Func<bool> ready)
        {
            var watch = Stopwatch.StartNew();
            while (!ready())
            {
                if (state == "failed" || watch.Elapsed > TimeSpan.FromSeconds(40)) throw new Exception("Buffered native playback failed: " + lastEvent);
                await Task.Delay(50);
            }
        }
        await Send("start");
        await Wait(() => state == "playing" && playbackBuffer?.CanFeed() == false);
        await Send("bufferPosition", seconds: 0, started: true);
        await Wait(() => playbackBuffer?.CanFeed() == false);
        Guid previous = playback;
        await Send("pause");
        await Send("setFilter", filter: "mono");
        await Wait(() => state == "playing" && playbackBuffer?.CanFeed() == false);
        NativeChecks.Expect(playback != previous && paused && selectedFilter == "mono", "Held filter replacement preserves pause and replaces playback");
        await Send("bufferPosition", previous, 20, started: true);
        NativeChecks.Expect(playbackBuffer?.CanFeed() == false, "Old playback reports cannot release the replacement buffer");
        await Send("bufferPosition", seconds: 0, started: true);
        await Wait(() => playbackBuffer?.CanFeed() == false);
        await Send("resume", seconds: 0);
        await Send("bufferPosition", seconds: 20);
        NativeChecks.Expect(playbackBuffer?.CanFeed() == true, "Current playback reports release production after resume");
        await Wait(() => playbackBuffer?.CanFeed() == false);
        await Send("returnToLastMenu");
        NativeChecks.Expect(state == "menu" && playbackBuffer is null && worker!.IsCompleted, "Menu return cancels held production");
        await Send("stop");
    }

    internal async Task CheckFilterMenu()
    {
        async Task Send(string action, string? filter = null) => await Command(JsonSerializer.SerializeToElement(new
        { action, generation, requestId = Guid.NewGuid(), filterId = filter, playbackId = playback, positionSeconds = 2d, button = 1 }));
        async Task Wait(Func<bool> ready)
        {
            var watch = Stopwatch.StartNew();
            while (!ready())
            {
                if (state == "failed" || watch.Elapsed > TimeSpan.FromSeconds(40)) throw new Exception("Menu filter test failed: " + lastEvent);
                await Task.Delay(25);
            }
        }
        await Send("start");
        await Wait(() => state == "menu");
        foreach (string filter in new[] { "grain", "mono", "none" })
        {
            await Send("button");
            await Wait(() => state is "playing" or "awaitingCompletion");
            await Wait(() => SelectBookmark(playback, 2) is not null);
            bool keepPaused = filter != "mono";
            if (keepPaused) await Send("pause");
            var oldPlayback = playback;
            var oldFilter = selectedFilter;
            var originalMenu = savedMenu!;
            // A mismatched restored NAV must reject before touching the live VM.
            savedMenu = originalMenu with { Sector = originalMenu.Sector + 1 };
            await Send("setFilter", filter);
            NativeChecks.Expect(playback == oldPlayback && selectedFilter == oldFilter && paused == keepPaused && state != "failed",
                "Rejected menu restoration retains stream, filter and pause");
            savedMenu = originalMenu;
            await Send("setFilter", filter);
            await Wait(() => state is "playing" or "awaitingCompletion");
            NativeChecks.Expect(playback != oldPlayback && selectedFilter == filter && paused == keepPaused,
                "Filter replacement preserves pause and creates playback");
            await Send("returnToLastMenu");
            await Wait(() => state == "menu");
            NativeChecks.Expect(Native.dvdnav_get_current_highlight(handle, out int selected) == 1 && selected == 1,
                "Return preserves selected menu button");
            // Next iteration activates the returned menu; also exercise the final return.
        }
        await Send("button");
        await Wait(() => state is "playing" or "awaitingCompletion");
        NativeChecks.Expect(state != "failed", "Returned menu button activates after None replacement");
        await Send("stop");
    }
}
