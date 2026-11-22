using System.Diagnostics;
using System.Text.Json;

sealed partial class DvdEngine
{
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
