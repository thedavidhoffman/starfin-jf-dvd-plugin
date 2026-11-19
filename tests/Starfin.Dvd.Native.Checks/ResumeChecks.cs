sealed partial class DvdEngine
{
    private DvdEngine(bool fixture)
    {
        iso = ffmpeg = root = "";
        logger = (_, _, _, _) => { };
        checkpointEnabled = fixture;
    }
    internal static void CheckResumeTimeline()
    {
        using var engine = new DvdEngine(true);
        engine.playback = Guid.NewGuid();
        Point PointAt(double seconds) => new(7, [], 0, 1, 2, 1, Title: 5,
            NavStart: (uint)(90000 * (seconds + 100)), Checkpoint: new byte[480], PgcTime: seconds + 300);
        engine.BeginCheckpointTimeline(PointAt(0));
        for (int i = 0; i <= 30; i++) engine.IndexCheckpoint(PointAt(i));
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 5) == null, "Unconfirmed presentation time never saves a bookmark");
        engine.originConfirmed = true;
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 5)?.PgcPositionSeconds == 304, "Report maps behind viewer, not reader at 330 seconds");
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 0)?.PgcPositionSeconds == 300, "Initial bookmark preserves chapter-entry title position");
        NativeChecks.Expect(engine.SelectBookmark(Guid.NewGuid(), 5) == null, "Stale playback cannot capture replacement state");
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 50) == null, "Future positions do not use latest reader state");
        engine.IndexCheckpoint(PointAt(0));
        NativeChecks.Expect(engine.SelectBookmark(engine.playback, 5) == null, "Timestamp reset disables ambiguous mapping");
        engine.BeginCheckpointTimeline(PointAt(0)); engine.originConfirmed = true;
        for (int i = 0; i <= 400; i++) engine.IndexCheckpoint(PointAt(i));
        NativeChecks.Expect(engine.checkpoints.Count <= 301 && engine.SelectBookmark(engine.playback, 5) == null, "Bounded history rejects evicted positions");
        engine.IndexCheckpoint(PointAt(405));
        NativeChecks.Expect(!engine.mappingValid, "Unexpected timestamp jump cannot silently move resume ahead");
    }
}
