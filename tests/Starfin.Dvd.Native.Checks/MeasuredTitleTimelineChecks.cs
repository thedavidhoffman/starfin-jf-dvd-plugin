static class MeasuredTitleTimelineChecks
{
    internal static void Run()
    {
        TimestampResetKeepsAuthoredProgress();
        UnknownFramesBreakCoverage();
        DuplicatesHoldAndPublicationClips();
        RetryDiscardsOutputMeasurements();
    }
    private static void TimestampResetKeepsAuthoredProgress()
    {
        var map = new MeasuredTitleTimeline();
        map.Add(0, 900000, 945000, 100);
        map.Add(2048, 0, 45000, 100.5);
        map.Observe(100, 941400, 1d / 90000, 0);
        map.Observe(2100, 0, 1d / 90000, .04);
        map.Observe(2200, 3600, 1d / 90000, .08);
        var ranges = map.Published(0, 1);
        NativeChecks.Expect(ranges.Length == 1 && Math.Abs(ranges[0].titleStartSeconds - 100.46) < .00001 &&
            Math.Abs(ranges[0].titleEndSeconds - 100.54) < .00001, "NAV reset keeps measured authored progression");
    }
    private static void UnknownFramesBreakCoverage()
    {
        var map = new MeasuredTitleTimeline(); map.Add(0, 0, 90000, 0);
        map.Observe(10, 0, 1d / 90000, 0); map.Observe(20, 3600, 1d / 90000, .04);
        map.Observe(-1, long.MinValue, 1d / 90000, .08);
        map.Observe(30, 10800, 1d / 90000, .12); map.Observe(40, 14400, 1d / 90000, .16);
        var ranges = map.Published(0, 1);
        NativeChecks.Expect(ranges.Length == 2 && ranges[0].outputEndSeconds == .04 && ranges[1].outputStartSeconds == .12,
            "Missing source identity creates a gap without interpolation");
    }
    private static void DuplicatesHoldAndPublicationClips()
    {
        var map = new MeasuredTitleTimeline(); map.Add(0, 0, 90000, 10);
        map.Observe(10, 0, 1d / 90000, 0); map.Observe(10, 0, 1d / 90000, .04);
        map.Observe(20, 3600, 1d / 90000, .08);
        var ranges = map.Published(.02, .06);
        NativeChecks.Expect(ranges.Length == 2 && ranges[0].outputStartSeconds == .02 && ranges[0].titleStartSeconds == 10 &&
            ranges[0].titleEndSeconds == 10 && ranges[1].outputEndSeconds == .06 && Math.Abs(ranges[1].titleEndSeconds - 10.02) < .00001,
            "Holds remain explicit and publication clips both output and authored endpoints");
    }
    private static void RetryDiscardsOutputMeasurements()
    {
        var map = new MeasuredTitleTimeline(); map.Add(0, 0, 90000, 10);
        map.Observe(10, 0, 1d / 90000, 0); map.Observe(20, 3600, 1d / 90000, .04);
        map.Reset();
        NativeChecks.Expect(map.Published(0, 1).Length == 0, "Retry clears previous output coverage");
        map.Observe(10, 0, 1d / 90000, 0); map.Observe(20, 3600, 1d / 90000, .04);
        NativeChecks.Expect(map.Published(0, 1).Single().titleStartSeconds == 10, "Exact byte replay retains source NAV identity");
    }
}
