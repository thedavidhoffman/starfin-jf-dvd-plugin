using System.Globalization;

/// <summary>Generation-scoped join of decoder source identity and encoded output time.</summary>
sealed class PlaybackMeasurements<T>(Guid playback, string directory, HlsPublicationWindow? window = null)
{
    private readonly object gate = new();
    private readonly HlsPublicationWindow publication = window ?? new(directory);
    private readonly List<(long Offset, T Value)> checkpoints = [];
    private readonly Dictionary<long, (long Position, long Pts, double TimeBase)> sources = [];
    private readonly Dictionary<long, double> outputs = [];
    private OutputCheckpointIndex<T> map = new(playback, 0);
    private readonly MeasuredTitleTimeline timeline = new();
    internal void AddNavigation(long offset, uint start, uint end, double title)
    { lock (gate) timeline.Add(offset, start, end, title); }
    internal MeasuredTitleTimeline.Range[] Timeline()
    {
        lock (gate)
        {
            var window = publication.Snapshot;
            return failure is null && map.Failure is null && window.Failure is null ? timeline.Published(window.Earliest, window.Completed) : [];
        }
    }
    private int generation;
    private long sourceCount, outputCount, joined;
    private double? origin;
    private string? failure;
    internal string Reason { get { lock (gate) return failure ?? map.Failure ?? publication.Snapshot.Failure ?? "output-checkpoint-pending"; } }

    internal void Add(long offset, T value)
    {
        lock (gate)
        {
            checkpoints.Add((offset, value));
            if (checkpoints.Count > 4096) checkpoints.RemoveAt(0);
            map.AddCheckpoint(offset, value);
        }
    }
    internal CheckpointTelemetry BeginAttempt()
    {
        int attempt = ResetAttempt();
        return new(line => Source(attempt, line), line => Output(attempt, line), reason => Reject(attempt, reason));
    }
    internal int ResetAttempt()
    {
        lock (gate)
        {
            generation++; sourceCount = outputCount = joined = 0; origin = null; failure = null;
            timeline.Reset(); sources.Clear(); outputs.Clear(); publication.Reset();
            map = new(playback, generation);
            // Startup retry replays exactly the same bytes, not the DVD VM.
            foreach (var item in checkpoints) map.AddCheckpoint(item.Offset, item.Value);
            return generation;
        }
    }
    internal void Reject(int attempt, string reason)
    { lock (gate) { if (attempt == generation) failure ??= reason; } }
    internal void Source(int attempt, string line)
    {
        lock (gate)
        {
            if (attempt != generation || failure is not null) return;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4 || !Integer(fields[0], out long ordinal) || ordinal != sourceCount ||
                !Integer(fields[1], out long position) || position < -1 ||
                !Integer(fields[2], out long sourcePts) || !TimeBase(fields[3], out double sourceTimeBase))
            { failure = "invalid-source-sequence"; return; }
            sources.Add(sourceCount++, (position, sourcePts, sourceTimeBase)); Join();
        }
    }
    internal void Output(int attempt, string line)
    {
        lock (gate)
        {
            if (attempt != generation || failure is not null) return;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4 || !Integer(fields[0], out long ordinal) || ordinal != outputCount ||
                !Integer(fields[1], out long input) || input != ordinal || !Integer(fields[3], out long pts) ||
                !TimeBase(fields[2], out double timeBase))
            { failure = "invalid-output-sequence"; return; }
            double seconds = pts * timeBase;
            origin ??= seconds;
            outputs.Add(outputCount++, seconds - origin.Value); Join();
        }
    }
    private void Join()
    {
        while (sources.TryGetValue(joined, out var source) && outputs.TryGetValue(joined, out double seconds))
        {
            sources.Remove(joined); outputs.Remove(joined);
            map.Observe(generation, joined++, seconds, source.Position >= 0 ? source.Position : null);
            timeline.Observe(source.Position, source.Pts, source.TimeBase, seconds);
        }
        if (sources.Count > 4096 || outputs.Count > 4096) { failure = "telemetry-backlog"; sources.Clear(); outputs.Clear(); }
    }
    internal void CompleteAttempt()
    { lock (gate) { if (sourceCount == 0 || sourceCount != outputCount || joined != sourceCount) failure ??= "incomplete-frame-association"; } }
    internal void RefreshPublication(bool force = false) => publication.Refresh(force);
    internal void ObservePlaylist(string text) => publication.Observe(text);
    internal T? Select(Guid expected, double seconds)
    {
        RefreshPublication();
        lock (gate)
        {
            var window = publication.Snapshot;
            if (failure is not null || window.Failure is not null || seconds < window.Earliest) return default;
            var selected = map.Select(expected, generation, seconds, window.Completed);
            return selected is not null && selected.OutputSeconds >= window.Earliest ? selected.Checkpoint : default;
        }
    }
    private static bool Integer(string text, out long value) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    private static bool TimeBase(string text, out double value)
    {
        var parts = text.Split('/'); value = 0;
        if (parts.Length != 2 || !Integer(parts[0], out long n) || !Integer(parts[1], out long d) || n <= 0 || d <= 0) return false;
        value = (double)n / d; return true;
    }
}
