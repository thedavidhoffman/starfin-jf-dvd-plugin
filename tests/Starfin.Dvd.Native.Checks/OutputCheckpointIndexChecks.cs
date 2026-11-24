static class OutputCheckpointIndexChecks
{
    internal static void Run()
    {
        ReadAheadAcrossResetPreservesEarlierCheckpoints();
        UnknownIdentityAndUnpublishedMediaAreNotGuessed();
        EncoderGenerationsAndBrokenSequencesFailClosed();
        BackwardOutputTimeCannotMasqueradeAsSourceReset();
        SourceReorderingAndBoundedHistory();
    }

    private static void ReadAheadAcrossResetPreservesEarlierCheckpoints()
    {
        var id = Guid.NewGuid();
        var map = new OutputCheckpointIndex<string>(id, 1);
        map.AddCheckpoint(0, "before reset"); map.AddCheckpoint(2048, "after reset");
        map.Observe(1, 0, 4, 10); map.Observe(1, 1, 27.12, 2062);
        NativeChecks.Expect(map.Select(id, 1, 5, 30)?.Checkpoint == "before reset", "Encoder crossing reset cannot discard viewer's earlier checkpoint");
        NativeChecks.Expect(map.Select(id, 1, 28.2, 30)?.Checkpoint == "after reset", "New source clock maps through observed output instead of raw NAV delta");
    }

    private static void UnknownIdentityAndUnpublishedMediaAreNotGuessed()
    {
        var id = Guid.NewGuid(); var map = new OutputCheckpointIndex<string>(id, 1);
        map.AddCheckpoint(0, "unobserved"); map.Observe(1, 0, 0, null);
        NativeChecks.Expect(map.Select(id, 1, 1, 4) is null, "Missing source identity cannot publish a checkpoint");
        map.Observe(1, 1, 4, 10);
        NativeChecks.Expect(map.Select(id, 1, 5, 4) is null, "Viewer cannot select beyond published output");
        NativeChecks.Expect(map.Select(id, 1, 7, 8) is null, "Sparse telemetry cannot exceed replay allowance");
        NativeChecks.Expect(map.Select(id, 1, double.NaN, 8) is null, "Non-finite viewer time rejected");
    }

    private static void EncoderGenerationsAndBrokenSequencesFailClosed()
    {
        var id = Guid.NewGuid(); var map = new OutputCheckpointIndex<string>(id, 2);
        map.AddCheckpoint(0, "current"); map.Observe(1, 0, 400, 1); map.Observe(2, 0, 0, 1);
        NativeChecks.Expect(map.Select(id, 2, 1, 3)?.Checkpoint == "current", "Late previous-encoder telemetry cannot change new mapping");
        NativeChecks.Expect(map.Select(id, 1, 1, 3) is null && map.Select(Guid.NewGuid(), 2, 1, 3) is null, "Playback and generation identity are both required");
        map.Observe(2, 2, 1, 1);
        NativeChecks.Expect(map.Select(id, 2, 1, 3) is null && map.Failure is not null, "Missing raw frame invalidates ordinal association without old-map fallback");
    }

    private static void SourceReorderingAndBoundedHistory()
    {
        var id = Guid.NewGuid(); var map = new OutputCheckpointIndex<int>(id, 0, 2);
        map.AddCheckpoint(0, 0); map.AddCheckpoint(100, 1); map.AddCheckpoint(200, 2);
        map.Observe(0, 0, 0, 1); map.Observe(0, 1, 1, 210); map.Observe(0, 2, 2, 110);
        NativeChecks.Expect(map.Count == 2 && map.Select(id, 0, 0, 4) is null, "Evicted source identity cannot be attributed to a retained checkpoint");
        NativeChecks.Expect(map.Select(id, 0, 3, 4)?.Checkpoint == 1, "Selection follows observed output time despite source packet reordering");
    }

    private static void BackwardOutputTimeCannotMasqueradeAsSourceReset()
    {
        var id = Guid.NewGuid(); var map = new OutputCheckpointIndex<int>(id, 0);
        map.AddCheckpoint(0, 0); map.AddCheckpoint(2048, 1);
        map.Observe(0, 0, 27, 10); map.Observe(0, 1, 0, 2062);
        NativeChecks.Expect(map.Select(id, 0, 28, 30) is null && map.Failure is not null,
            "Source resets are supported only with continuous measured output, never backward output timestamps");
    }
}
