using System.Globalization;

/// <summary>Generation-scoped join of decoder source identity and encoded output time.</summary>
sealed class PlaybackMeasurements<T>(Guid playback, string directory, HlsPublicationWindow? window = null)
{
    private readonly object gate = new();
    private readonly HlsPublicationWindow publication = window ?? new(directory);
    private readonly List<(long Offset, T Value)> checkpoints = [];
    private readonly Dictionary<long, (long Position, long Pts, double TimeBase)> sources = [];
    private readonly Dictionary<long, FrameTimestamp> encoding = [];
    private readonly Dictionary<long, FrameTimestamp> outputs = [];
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
    private long sourceCount, encodingCount, outputCount, joined;
    private FrameTimestamp? lastEncoding, lastOutput;
    private double? origin;
    private string? failure;
    private string? rejectedRecord;
    internal sealed record DiagnosticSnapshot(int Attempt, string? Failure, long SourceFrames, long EncodingFrames, long OutputFrames, long JoinedFrames, string? RejectedRecord);
    internal DiagnosticSnapshot Diagnostics()
    {
        lock (gate) return new(generation, failure ?? map.Failure ?? publication.Snapshot.Failure,
            sourceCount, encodingCount, outputCount, joined, rejectedRecord);
    }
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
        return new(line => Source(attempt, line), line => Encoding(attempt, line), line => Output(attempt, line), reason => Reject(attempt, reason));
    }
    internal int ResetAttempt()
    {
        lock (gate)
        {
            generation++; sourceCount = encodingCount = outputCount = joined = 0; origin = null; failure = null; rejectedRecord = null;
            lastEncoding = lastOutput = null;
            timeline.Reset(); sources.Clear(); encoding.Clear(); outputs.Clear(); publication.Reset();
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
            { failure = "invalid-source-sequence"; rejectedRecord = line[..Math.Min(line.Length, 512)]; return; }
            sources.Add(sourceCount++, (position, sourcePts, sourceTimeBase)); Join();
        }
    }
    internal void Encoding(int attempt, string line)
    {
        lock (gate)
        {
            if (attempt != generation || failure is not null) return;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4 || !Integer(fields[0], out long ordinal) || ordinal != encodingCount ||
                !Integer(fields[1], out long input) || input != ordinal ||
                !FrameTimestamp.TryParse(fields[3], fields[2], out var timestamp) ||
                lastEncoding is { } previous && !timestamp.IsAfter(previous))
            { failure = "invalid-encoding-sequence"; rejectedRecord = line[..Math.Min(line.Length, 512)]; return; }
            lastEncoding = timestamp;
            encoding.Add(encodingCount++, timestamp); Join();
        }
    }
    internal void Output(int attempt, string line)
    {
        lock (gate)
        {
            if (attempt != generation || failure is not null) return;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4 || !Integer(fields[0], out long ordinal) || ordinal != outputCount ||
                !ulong.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong input) ||
                input != (ulong)ordinal && input != ulong.MaxValue ||
                !FrameTimestamp.TryParse(fields[3], fields[2], out var timestamp) ||
                lastOutput is { } previous && !timestamp.IsAfter(previous))
            { failure = "invalid-output-sequence"; rejectedRecord = line[..Math.Min(line.Length, 512)]; return; }
            lastOutput = timestamp;
            origin ??= timestamp.Seconds;
            outputs.Add(outputCount++, timestamp); Join();
        }
    }
    private void Join()
    {
        // With bf=0/passthrough, frame order must remain one-to-one. Verify the
        // encoder-input identity AND its rescaled PTS against each muxed packet;
        // QSV need not carry opaque input identity through the encoder itself.
        while (sources.TryGetValue(joined, out var source) && encoding.TryGetValue(joined, out var input) &&
            outputs.TryGetValue(joined, out var output))
        {
            if (!input.Matches(output))
            {
                failure = "encoder-timestamp-mismatch";
                rejectedRecord = $"frame={joined}; encoding={input}; output={output}";
                return;
            }
            double seconds = output.Seconds - origin!.Value;
            sources.Remove(joined); encoding.Remove(joined); outputs.Remove(joined);
            map.Observe(generation, joined++, seconds, source.Position >= 0 ? source.Position : null);
            timeline.Observe(source.Position, source.Pts, source.TimeBase, seconds);
        }
        if (sources.Count > 4096 || encoding.Count > 4096 || outputs.Count > 4096)
        { failure = "telemetry-backlog"; sources.Clear(); encoding.Clear(); outputs.Clear(); }
    }
    internal void CompleteAttempt()
    { lock (gate) { if (sourceCount == 0 || sourceCount != encodingCount || sourceCount != outputCount || joined != sourceCount) failure ??= "incomplete-frame-association"; } }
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
