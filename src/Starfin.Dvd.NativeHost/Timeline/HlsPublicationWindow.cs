using System.Globalization;

/// <summary>The completed and retained HLS window, shared by pacing and playback measurements.</summary>
sealed class HlsPublicationWindow(string directory, TimeProvider? timeProvider = null)
{
    private readonly object gate = new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private long? lastProbe;
    private double published, earliest;
    private int nextSegment;
    private string? failure;
    internal sealed record View(double Completed, double Earliest, int SegmentCount, string? Failure);
    internal View Snapshot { get { lock (gate) return new(published, earliest, nextSegment, failure); } }
    internal void Reset()
    { lock (gate) { published = earliest = 0; nextSegment = 0; failure = null; lastProbe = null; } }
    internal void Refresh(bool force = false)
    {
        lock (gate)
        {
            if (!force && lastProbe is long sampled && clock.GetElapsedTime(sampled, clock.GetTimestamp()) < TimeSpan.FromMilliseconds(100)) return;
            lastProbe = clock.GetTimestamp();
            try
            {
                using var stream = new FileStream(Path.Combine(directory, "index.m3u8"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                Observe(reader.ReadToEnd());
            }
            catch (IOException) { } // Atomic playlist replacement may briefly race a reader.
        }
    }
    internal void Observe(string text)
    {
        lock (gate)
        {
            double? duration = null; double retained = 0;
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                {
                    if (!double.TryParse(line[8..].TrimEnd(','), CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds) || seconds <= 0)
                    { failure ??= "invalid-published-timeline"; return; }
                    duration = seconds;
                }
                else if (duration is double seconds && line.StartsWith("segment-", StringComparison.Ordinal) && line.EndsWith(".ts", StringComparison.Ordinal))
                {
                    if (!int.TryParse(line[8..^3], out int number)) { failure ??= "invalid-published-segment"; return; }
                    if (number >= nextSegment)
                    {
                        if (number != nextSegment) { failure ??= "published-segment-gap"; return; }
                        published += seconds; nextSegment++;
                    }
                    retained += seconds; duration = null;
                }
            }
            earliest = Math.Max(earliest, published - retained);
        }
    }
}
