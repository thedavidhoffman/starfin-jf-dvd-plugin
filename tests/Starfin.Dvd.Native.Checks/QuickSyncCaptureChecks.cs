using System.Text.Json;

static class QuickSyncCaptureChecks
{
    internal static void Run()
    {
        // Captured on the DS918+ on 2026-11-26. Both inputs cross a source PTS
        // reset; every QSV mux packet loses its opaque input identity.
        using var capture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "synology-qsv-telemetry.json")));
        foreach (var standard in capture.RootElement.EnumerateObject())
        {
            var id = Guid.NewGuid();
            var measurements = new PlaybackMeasurements<string>(id, "unused");
            measurements.Add(0, "origin"); int attempt = measurements.ResetAttempt();
            // Reverse the cross-channel delivery order: sockets are independent.
            foreach (var row in standard.Value.GetProperty("output").EnumerateArray()) measurements.Output(attempt, row.GetString()!);
            foreach (var row in standard.Value.GetProperty("encoding").EnumerateArray()) measurements.Encoding(attempt, row.GetString()!);
            foreach (var row in standard.Value.GetProperty("source").EnumerateArray()) measurements.Source(attempt, row.GetString()!);
            measurements.CompleteAttempt();
            var diagnostic = measurements.Diagnostics();
            NativeChecks.Expect(diagnostic.Failure is null && diagnostic.JoinedFrames == standard.Value.GetProperty("source").GetArrayLength(),
                $"Captured Synology {standard.Name} QSV frames all match after integer timestamp rescaling: {diagnostic}");
            measurements.ObservePlaylist("#EXTM3U\n#EXTINF:2,\nsegment-0.ts\n");
            NativeChecks.Expect(measurements.Select(id, 1) == "origin", $"Captured Synology {standard.Name} QSV yields a published checkpoint");
        }
    }
}
