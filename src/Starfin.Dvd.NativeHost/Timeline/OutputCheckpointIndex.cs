/// <summary>
/// Associate native checkpoints with observed output frames using measured output time.
/// This does not infer time from DVD timestamps.
/// Source offsets identify bytes delivered to one decoder generation, not ISO sectors.
/// </summary>
sealed class OutputCheckpointIndex<T>(Guid playbackId, int generation, int capacity = 4096)
{
    internal sealed record Selection(T Checkpoint, long SourceOffset, double OutputSeconds, double ReplaySeconds);
    private sealed class Entry(long offset, T checkpoint)
    {
        internal readonly long Offset = offset;
        internal readonly T Checkpoint = checkpoint;
        internal double? FirstOutput;
    }
    private readonly List<Entry> entries = [];
    private long lastSourceOffset = -1, lastOutputFrame = -1;
    private double lastOutputSeconds = -1;
    private bool invalid;
    internal int Count => entries.Count;
    internal string? Failure { get; private set; }

    internal void AddCheckpoint(long sourceOffset, T checkpoint)
    {
        if (sourceOffset < 0 || sourceOffset <= lastSourceOffset)
            throw new ArgumentOutOfRangeException(nameof(sourceOffset), "Checkpoint source offsets must increase within a generation.");
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        lastSourceOffset = sourceOffset;
        entries.Add(new(sourceOffset, checkpoint));
        if (entries.Count > capacity) entries.RemoveAt(0);
    }

    internal void Observe(int encoderGeneration, long outputFrame, double outputSeconds, long? sourceOffset)
    {
        if (encoderGeneration != generation || invalid) return;
        if (outputFrame != lastOutputFrame + 1 || !double.IsFinite(outputSeconds) || outputSeconds < 0 || outputSeconds < lastOutputSeconds)
        { invalid = true; Failure = "inconsistent-output-sequence"; return; }
        lastOutputFrame = outputFrame; lastOutputSeconds = outputSeconds;
        // Missing source identity is explicitly unmapped, never inferred from a neighbor.
        if (sourceOffset is not long offset || offset < 0) return;
        int lo = 0, hi = entries.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (entries[mid].Offset <= offset) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (found >= 0) entries[found].FirstOutput ??= outputSeconds;
    }

    internal Selection? Select(Guid expectedPlayback, int expectedGeneration, double viewerSeconds, double publishedSeconds)
    {
        if (invalid || expectedPlayback != playbackId || expectedGeneration != generation ||
            !double.IsFinite(viewerSeconds) || !double.IsFinite(publishedSeconds) || viewerSeconds < 0 ||
            viewerSeconds > publishedSeconds || publishedSeconds < 0) return null;
        double target = Math.Max(0, viewerSeconds - 1);
        Entry? best = null;
        foreach (var entry in entries)
            if (entry.FirstOutput is double seconds && seconds <= target && seconds <= publishedSeconds &&
                (best?.FirstOutput is not double previous || seconds > previous)) best = entry;
        return best?.FirstOutput is double time && viewerSeconds - time <= 2.5
            ? new(best.Checkpoint, best.Offset, time, viewerSeconds - time) : null;
    }
}
