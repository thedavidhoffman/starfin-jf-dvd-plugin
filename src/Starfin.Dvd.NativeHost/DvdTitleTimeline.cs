using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>One transport unit's authored origin, independent of bookmarks and VM read-ahead.</summary>
sealed class DvdTitleTimeline(double pgcOrigin, uint navOrigin, bool filtered, Action<string>? diagnostic = null)
{
    private readonly object gate = new();
    private readonly double authoredOrigin = pgcOrigin;
    private readonly uint sourceOrigin = navOrigin;
    private double? inputStart, firstFrame;
    private uint previousNav = navOrigin;
    private uint? navEnd;
    private double previousPgc = pgcOrigin;
    private int navCount;
    private int encoderGeneration;
    private string? rejected;
    // A first-frame-only side branch: no image copies, frame dumps, or per-frame logging.
    internal const string Probe = "[0:v:0]split=2[timelineVideo][timelineProbe];[timelineProbe]select=eq(n\\,0),showinfo@dvdTimeline=checksum=0,nullsink;";

    internal void ResetEncoder() => BeginEncoder();
    internal Action<string> BeginEncoder()
    {
        lock (gate)
        {
            int generation = ++encoderGeneration;
            inputStart = firstFrame = null;
            return line => { lock (gate) { if (generation == encoderGeneration) ObserveDiagnostic(line); } };
        }
    }
    private void Reject(string reason, string detail)
    {
        if (rejected is not null) return;
        rejected = reason;
        diagnostic?.Invoke(FormattableString.Invariant($"reason={reason}; detail={detail}; authoredOrigin={authoredOrigin}; navOrigin={sourceOrigin}; previousNav={previousNav}; previousPgc={previousPgc}; navEnd={navEnd}; inputStart={inputStart}; firstFrame={firstFrame}"));
    }
    internal void Complete()
    {
        lock (gate)
            if (rejected is null && (inputStart is null || firstFrame is null || navCount < 2)) Reject("origin-unverified", "end-before-origin-established");
    }
    internal void ObserveDiagnostic(string line)
    {
        lock (gate)
        {
            if (line.Contains("Duration:", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"start: (?<n>-?\d+(?:\.\d+)?),");
                if (match.Success && double.TryParse(match.Groups["n"].Value, CultureInfo.InvariantCulture, out double value)) inputStart = value;
            }
            if (line.Contains("showinfo@dvdTimeline", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"\bpts_time:(?<n>-?\d+(?:\.\d+)?(?:e[+-]?\d+)?)");
                if (match.Success && double.TryParse(match.Groups["n"].Value, CultureInfo.InvariantCulture, out double value)) firstFrame ??= value;
            }
            if (line.Contains("timestamp discontinuity", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("non-monoton", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("corrupt", StringComparison.OrdinalIgnoreCase)) Reject("timestamp-discontinuity", "ffmpeg:" + line[..Math.Min(line.Length, 512)]);
        }
    }
    internal void ObserveNav(uint timestamp, double pgcTime, uint? end = null)
    {
        lock (gate)
        {
            double delta = unchecked((int)(timestamp - previousNav)) / 90000d;
            // Authored elapsed time is frame-quantized. Never infer viewer time from this live value.
            if (!double.IsFinite(pgcTime) || delta < 0 || delta > 2 || Math.Abs(pgcTime - previousPgc - delta) > .045)
                Reject("timestamp-discontinuity", FormattableString.Invariant($"nav-clock; nav={timestamp}; pgc={pgcTime}; delta={delta}"));
            previousNav = timestamp; previousPgc = pgcTime; navEnd = end; navCount++;
        }
    }
    internal void ObservePacket(ReadOnlySpan<byte> data)
    {
        lock (gate)
        {
            if (rejected is not null || navEnd is not uint end) return;
            // Same structural parser as bookmarks, but this policy checks every
            // video PTS against its NAV. Never scan compressed payload signatures.
            var packets = new DvdMpegPackets(data);
            while (packets.MoveNext())
            {
                if (packets.Stream is < 0xe0 or > 0xef || packets.Timestamp is not uint pts) continue;
                if (unchecked((int)(pts - previousNav)) < -9000 || unchecked((int)(pts - end)) > 9000)
                { Reject("timestamp-discontinuity", $"video-pts-outside-nav; pts={pts}; navEnd={end}"); return; }
            }
            if (packets.Error is string error) Reject("timestamp-discontinuity", error);
        }
    }
    internal (double? Offset, string? Reason) Snapshot()
    {
        lock (gate)
        {
            if (rejected is not null) return (null, rejected);
            if (inputStart is not double start || firstFrame is not double frame || navCount < 2) return (null, "origin-pending");
            // FFmpeg's input start is measured, not estimated from packet order or read-ahead.
            double relativeStart = start - sourceOrigin / 90000d;
            double firstPresented = relativeStart + frame;
            // An open GOP can discard leading B frames after a restored NAV. Use the first
            // decoded frame's measured origin, rather than pretending that NAV was displayed.
            if (!double.IsFinite(authoredOrigin) || authoredOrigin < 0 || firstPresented < -.045 || firstPresented > 2 ||
                (filtered && Math.Abs(frame) > 1001d / 30000))
            { Reject("origin-unverified", "first-frame-alignment"); return (null, rejected); }
            double offset = authoredOrigin + (filtered ? relativeStart : firstPresented);
            // FFmpeg prints input start to six decimal places; tolerate only that rounding at zero.
            if (offset is < 0 and >= -.000001) offset = 0;
            if (!double.IsFinite(offset) || offset < 0)
            { Reject("origin-unverified", "invalid-title-offset"); return (null, rejected); }
            return (offset, null);
        }
    }
}
