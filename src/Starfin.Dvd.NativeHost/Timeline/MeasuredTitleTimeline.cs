/// <summary>Measured output intervals. Unknown frames break coverage; DVD timestamp resets do not.</summary>
sealed class MeasuredTitleTimeline
{
    internal sealed record Range(double outputStartSeconds, double outputEndSeconds, double titleStartSeconds, double titleEndSeconds);
    private sealed record Navigation(long Offset, uint Start, uint End, double Title);
    private readonly List<Navigation> navigation = [];
    private readonly List<Range> ranges = [];
    private (double Output, double Title)? previous;

    internal void Add(long offset, uint start, uint end, double title)
    {
        navigation.Add(new(offset, start, end, title));
        if (navigation.Count > 4096) navigation.RemoveAt(0);
    }
    internal void Reset() { ranges.Clear(); previous = null; }
    internal void Observe(long offset, long pts, double timeBase, double output)
    {
        var nav = navigation.LastOrDefault(n => n.Offset <= offset);
        double? title = null;
        if (nav is not null && offset >= 0 && pts != long.MinValue)
        {
            double ticks = pts * timeBase * 90000;
            if (double.IsFinite(ticks) && ticks >= 0 && ticks <= long.MaxValue)
            {
                double local = unchecked((int)((uint)(long)Math.Round(ticks) - nav.Start)) / 90000d;
                double duration = unchecked((int)(nav.End - nav.Start)) / 90000d;
                if (duration > 0 && local >= -.001 && local <= duration + .001 && double.IsFinite(nav.Title)) title = nav.Title + Math.Max(0, local);
            }
        }
        if (title is double t && previous is { } p && output > p.Output && output - p.Output <= .1 && t >= p.Title && t - p.Title <= .1)
        {
            // Coalesce only the same affine relationship, preventing accumulated
            // drift and preserving holds when fps duplicates a decoded frame.
            var last = ranges.LastOrDefault();
            double slope = (t - p.Title) / (output - p.Output);
            if (last is not null && last.outputEndSeconds == p.Output && last.titleEndSeconds == p.Title &&
                Math.Abs((last.titleEndSeconds - last.titleStartSeconds) / (last.outputEndSeconds - last.outputStartSeconds) - slope) < .00001)
                ranges[^1] = last with { outputEndSeconds = output, titleEndSeconds = t };
            else ranges.Add(new(p.Output, output, p.Title, t));
            if (ranges.Count > 4096) ranges.RemoveAt(0);
        }
        previous = title is double value ? (output, value) : null;
    }
    internal Range[] Published(double earliest, double latest)
    {
        ranges.RemoveAll(r => r.outputEndSeconds < earliest);
        return ranges.Where(r => r.outputStartSeconds < latest && r.outputEndSeconds >= earliest).Select(r =>
        {
            double start = Math.Max(earliest, r.outputStartSeconds), end = Math.Min(latest, r.outputEndSeconds);
            double rate = (r.titleEndSeconds - r.titleStartSeconds) / (r.outputEndSeconds - r.outputStartSeconds);
            return new Range(start, end, r.titleStartSeconds + (start - r.outputStartSeconds) * rate, r.titleStartSeconds + (end - r.outputStartSeconds) * rate);
        }).Where(r => r.outputEndSeconds > r.outputStartSeconds).ToArray();
    }
}
