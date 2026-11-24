// Historical timeline comparison harness; not compiled into the native host.
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>One transport unit's authored origin, independent of bookmarks and VM read-ahead.</summary>
sealed class DvdTitleTimeline(double pgcOrigin, uint navOrigin, bool filtered, Action<string>? diagnostic = null)
{
    private readonly object gate = new();
    private readonly double authoredOrigin = pgcOrigin;
    private readonly uint sourceOrigin = navOrigin;
    private double? inputStart, firstFrame, normalizedFrame;
    private bool normalizedRateVerified, originLogged, audioRepairLogged;
    private uint previousNav = navOrigin;
    private uint? navEnd;
    private double previousPgc = pgcOrigin;
    private int navCount;
    private int encoderGeneration;
    private string? rejected;
    private readonly Dictionary<string, (long Count, decimal MaximumTicks)> outputRepairs = [];
    // A first-frame-only side branch: no image copies, frame dumps, or per-frame logging.
    internal const string Probe = "[0:v:0]split=2[timelineVideo][timelineProbe];[timelineProbe]select=eq(n\\,0),showinfo@dvdTimeline=checksum=0,nullsink;";
    internal const string NormalizedProbe = ";[timelineNormalized]split=2[frames][timelineNormalizedProbe];[timelineNormalizedProbe]select=eq(n\\,0),showinfo@dvdNormalized=checksum=0,nullsink";

    internal void ResetEncoder() => BeginEncoder();
    internal Action<string> BeginEncoder()
    {
        lock (gate)
        {
            int generation = ++encoderGeneration;
            inputStart = firstFrame = normalizedFrame = null;
            normalizedRateVerified = originLogged = audioRepairLogged = false;
            outputRepairs.Clear();
            return line => { lock (gate) { if (generation == encoderGeneration) ObserveDiagnostic(line); } };
        }
    }
    private void Reject(string reason, string detail)
    {
        if (rejected is not null) return;
        rejected = reason;
        diagnostic?.Invoke(FormattableString.Invariant($"reason={reason}; detail={detail}; authoredOrigin={authoredOrigin}; navOrigin={sourceOrigin}; previousNav={previousNav}; previousPgc={previousPgc}; navEnd={navEnd}; inputStart={inputStart}; firstFrame={firstFrame}; normalizedFrame={normalizedFrame}; normalizedRateVerified={normalizedRateVerified}"));
    }
    internal void Complete()
    {
        lock (gate)
        {
            foreach (var (stream, repairs) in outputRepairs)
                diagnostic?.Invoke(FormattableString.Invariant($"output-timestamp-repair-summary; stream={stream}; count={repairs.Count}; maximumAbsoluteAdjustmentTicks={repairs.MaximumTicks}"));
            if (rejected is null && (inputStart is null || firstFrame is null || navCount < 2 ||
                (filtered && (normalizedFrame is null || !normalizedRateVerified)))) Reject("origin-unverified", "end-before-origin-established");
        }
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
            if (line.Contains("showinfo@dvdNormalized", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"\bpts_time:(?<n>-?\d+(?:\.\d+)?(?:e[+-]?\d+)?)");
                if (match.Success && double.TryParse(match.Groups["n"].Value, CultureInfo.InvariantCulture, out double value)) normalizedFrame ??= value;
                var rate = Regex.Match(line, @"\bframe_rate:\s*(?<n>\d+)/(?<d>\d+)");
                // showinfo also prints an unconfigured output link (0/0). Only
                // its input link describes the frames observed by this probe.
                if (rate.Success && line.Contains("config in", StringComparison.Ordinal))
                {
                    normalizedRateVerified = rate.Groups["n"].Value == "30000" && rate.Groups["d"].Value == "1001";
                    if (!normalizedRateVerified) Reject("origin-unverified", "normalized-frame-rate");
                }
            }
            if (line.Contains("timestamp discontinuity", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("non-monoton", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("corrupt", StringComparison.OrdinalIgnoreCase))
            {
                ObserveOutputRepair(line);
                if (SmallAudioOutputRepair(line))
                {
                    if (!audioRepairLogged)
                    {
                        audioRepairLogged = true;
                        diagnostic?.Invoke("audio-output-timestamp-repair; video/NAV validation remains active; " + line[..Math.Min(line.Length, 512)]);
                    }
                }
                else Reject("timestamp-discontinuity", "ffmpeg:" + line[..Math.Min(line.Length, 512)]);
            }
        }
    }

    private void ObserveOutputRepair(string line)
    {
        var match = Regex.Match(line, @"^\[(?<stream>[av]ost#\d+:\d+/[^ ]+) @ [^\]]+\] Non-monotonic DTS; previous: (?<p>-?\d+), current: (?<c>-?\d+); changing to (?<n>-?\d+)\.");
        if (!match.Success || !long.TryParse(match.Groups["p"].Value, out long previous) ||
            !long.TryParse(match.Groups["c"].Value, out long current) || !long.TryParse(match.Groups["n"].Value, out long next)) return;
        decimal adjustment = (decimal)next - current;
        string stream = match.Groups["stream"].Value;
        var previousRepair = outputRepairs.GetValueOrDefault(stream);
        long outputRepairCount = previousRepair.Count + 1;
        decimal maximumOutputRepairTicks = Math.Max(previousRepair.MaximumTicks, Math.Abs(adjustment));
        outputRepairs[stream] = (outputRepairCount, maximumOutputRepairTicks);
        // Continue observing after rejection, with logarithmic logging during warning storms.
        // These are stream ticks, not seconds: audio and video may have different time bases.
        if ((outputRepairCount & (outputRepairCount - 1)) == 0)
            diagnostic?.Invoke(FormattableString.Invariant($"output-timestamp-repair; count={outputRepairCount}; stream={match.Groups["stream"].Value}; previousTicks={previous}; currentTicks={current}; nextTicks={next}; adjustmentTicks={adjustment}; maximumAbsoluteAdjustmentTicks={maximumOutputRepairTicks}; timelineReason={rejected}; nav={previousNav}; pgcSeconds={previousPgc}"));
    }

    private static bool SmallAudioOutputRepair(string line)
    {
        // Both playback paths encode AAC at 48 kHz. Mysterious Island emits
        // 960-sample overlaps while its video/NAV clock remains continuous.
        // Accept only this explicit output-audio repair, within one AAC frame;
        // unknown stream warnings and source/video discontinuities still reject.
        var match = Regex.Match(line, @"^\[aost#\d+:\d+/aac @ [^\]]+\] Non-monotonic DTS; previous: (?<p>\d+), current: (?<c>\d+); changing to (?<n>\d+)\. This may result in incorrect timestamps in the output file\.$");
        return match.Success && long.TryParse(match.Groups["p"].Value, out long previous) &&
            long.TryParse(match.Groups["c"].Value, out long current) && long.TryParse(match.Groups["n"].Value, out long next) &&
            previous < long.MaxValue && next == previous + 1 && current <= previous && previous - current <= 1024;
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
            if (filtered && (normalizedFrame is null || !normalizedRateVerified)) return (null, "origin-pending");
            // FFmpeg's input start is measured, not estimated from packet order or read-ahead.
            double relativeStart = start - sourceOrigin / 90000d;
            double firstPresented = relativeStart + frame;
            // An open GOP can discard leading B frames after a restored NAV. Use the first
            // decoded frame's measured origin, rather than pretending that NAV was displayed.
            if (!double.IsFinite(authoredOrigin) || authoredOrigin < 0 || firstPresented < -.045 || firstPresented > 2)
            { Reject("origin-unverified", "first-frame-alignment"); return (null, rejected); }
            // fps:start_time=0 pads the opening gap with repeated frames. The raw
            // transport preserves this CFR clock, so its origin is input start,
            // not the first decoded image's later timestamp. Require measurements
            // from both sides of normalization before trusting that mapping.
            if (filtered && (normalizedFrame != 0 || frame < 0 || frame > 2))
            { Reject("origin-unverified", "normalized-frame-alignment"); return (null, rejected); }
            double offset = authoredOrigin + (filtered ? relativeStart : firstPresented);
            // FFmpeg prints input start to six decimal places; tolerate only that rounding at zero.
            if (offset is < 0 and >= -.000001) offset = 0;
            if (!double.IsFinite(offset) || offset < 0)
            { Reject("origin-unverified", "invalid-title-offset"); return (null, rejected); }
            if (!originLogged)
            {
                originLogged = true;
                diagnostic?.Invoke(FormattableString.Invariant($"origin-verified; inputStart={start}; firstFrame={frame}; normalizedFrame={normalizedFrame}; titleOffset={offset}; filtered={filtered}"));
            }
            return (offset, null);
        }
    }
}
