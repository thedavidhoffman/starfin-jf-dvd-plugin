using System.Diagnostics;
using System.Text.Json;

sealed partial class DvdEngine
{
    // Explicit real-disc checkpoint near the end of a title that returns to a
    // menu. Keep output isolated; never alter the installed user's bookmark.
    internal async Task CheckNaturalCompletion(double expectedRemainingSeconds)
    {
        if (!double.IsFinite(expectedRemainingSeconds) || expectedRemainingSeconds <= 0 || expectedRemainingSeconds > 30)
            throw new ArgumentOutOfRangeException(nameof(expectedRemainingSeconds), "Use an independently calculated remaining title duration of at most 30 seconds.");
        async Task WaitFor(string expected)
        {
            var watch = Stopwatch.StartNew();
            bool viewerStarted = false;
            while (state != expected)
            {
                if (state == "failed" || watch.Elapsed > TimeSpan.FromSeconds(60))
                    throw new Exception($"Expected {expected}, received {lastEvent}");
                if (expected == "awaitingCompletion" && state == "playing" && !viewerStarted)
                {
                    await Command(JsonSerializer.SerializeToElement(new
                        { action = "bufferPosition", generation, playbackId = playback, positionSeconds = 0, started = true }));
                    viewerStarted = true;
                }
                await Task.Delay(50);
            }
        }
        await Command(JsonSerializer.SerializeToElement(new { action = "start", generation = 1 }));
        await WaitFor("awaitingCompletion");
        Guid completedPlayback = playback;
        string directory = Path.Combine(root, completedPlayback.ToString("N"));
        string playlist = Path.Combine(directory, "index.m3u8");
        if (!File.ReadAllText(playlist).Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
            throw new Exception("Completed title must publish a finite playlist.");
        double actualSeconds = File.ReadLines(playlist).Where(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            .Sum(line => double.Parse(line[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture));
        // Allow frame/seek alignment, but never an entire missing HLS segment.
        if (Math.Abs(actualSeconds - expectedRemainingSeconds) > 0.5)
            throw new Exception($"Final playback duration truncated or extended: expected {expectedRemainingSeconds:F3}s, received {actualSeconds:F3}s (tolerance 0.5s).");
        string lastSegment = File.ReadLines(playlist).Last(line => line.StartsWith("segment-", StringComparison.Ordinal));
        string finalPath = Path.Combine(directory, lastSegment);
        byte[] finalBytes = File.ReadAllBytes(finalPath);
        if (finalBytes.Length == 0)
            throw new Exception("Final buffered segment is empty.");
        await Task.Delay(500);
        if (state != "awaitingCompletion" || playback != completedPlayback || !File.Exists(playlist))
            throw new Exception("Encoding completion must retain buffered output until viewer completion.");
        if (!File.ReadAllBytes(finalPath).AsSpan().SequenceEqual(finalBytes))
            throw new Exception("Final buffered segment changed before viewer completion.");
        await Command(JsonSerializer.SerializeToElement(new { action = "complete", generation, playbackId = completedPlayback }));
        await WaitFor("menu");
        Console.WriteLine($"PASS {selectedFilter}: finite title EOF, final segment retained, viewer completion and authored menu return.");
    }
}
