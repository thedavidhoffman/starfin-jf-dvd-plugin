using System.Diagnostics;

sealed partial class DvdEngine
{
    // WAIT can mark the end of an in-title button overlay, without a media
    // discontinuity. Probe a duplicate; never consume an uncertain boundary in
    // the active VM. Menus, stills, hops and changes of selected streams retain
    // their existing viewer-completion boundary.
    private Point? TryContinueTitleWait(Point first, Point last, CancellationToken token)
    {
        if (first.Domain != 2 || last.Domain != 2) return null;
        using var probe = BeginProbe();
        if (probe is null) return null;
        var watch = Stopwatch.StartNew();
        eventCount = 0; eventWatch.Restart();
        try
        {
            Check(Native.dvdnav_wait_skip(handle));
            for (int i = 0; i < 256 && watch.Elapsed < TimeSpan.FromMilliseconds(250); i++)
            {
                token.ThrowIfCancellationRequested();
                var next = Read();
                if (next.Event == DvdNavigationEvent.NavPacket)
                {
                    if (!CanContinueTitleWait(first, last, next)) return null;
                    token.ThrowIfCancellationRequested();
                    probe.Commit();
                    Console.Error.WriteLine($"DVD encoding: title wait continued; playbackId={playback}; title={next.Title}; fromCell={last.Cell}; toCell={next.Cell}; continuousNavClock=True");
                    return next;
                }
                // Only metadata before the next NAV is safe to consume here.
                // A second WAIT, media block, hop, still or stop is inconclusive.
                if (next.Event == DvdNavigationEvent.DomainChanged && (next.Domain != first.Domain || next.Vts != first.Vts)) return null;
                if (next.Event is not (DvdNavigationEvent.Nop or DvdNavigationEvent.SubpictureChanged or DvdNavigationEvent.AudioChanged or DvdNavigationEvent.DomainChanged or DvdNavigationEvent.CellChanged or DvdNavigationEvent.Highlight or DvdNavigationEvent.PaletteChanged)) return null;
            }
        }
        catch (IOException e) { Console.Error.WriteLine("DVD encoding: title wait probe retained boundary: " + e.Message); }
        return null;
    }

    private static bool CanContinueTitleWait(Point first, Point last, Point next)
    {
        if (first.Domain != 2 || last.Domain != 2 || next.Domain != 2 || next.Event != DvdNavigationEvent.NavPacket ||
            EndsPlaybackUnit(first, next) || EndsPlaybackUnit(last, next) ||
            next.Cell != last.Cell + 1 || next.Sector <= last.Sector ||
            last.Navigation?.ForcedActivate is > 0 || next.Navigation?.ForcedActivate is > 0 ||
            next.NavStart != last.NavEnd || !double.IsFinite(last.PgcTime) || !double.IsFinite(next.PgcTime)) return false;
        double duration = unchecked((int)(last.NavEnd - last.NavStart)) / 90000d;
        return duration > 0 && duration <= 2 &&
            Math.Abs(next.PgcTime - last.PgcTime - duration) <= .045;
    }
}
