using System.Diagnostics;
using System.Text.Json;

sealed partial class DvdEngine
{
    // Explicit real-disc checkpoint near the end of a title that returns to a
    // menu. Keep output isolated; never alter the installed user's bookmark.
    internal double PrepareCompletionTitle(int title, double seconds, double titleDuration)
    {
        Check(dvdnav_title_play(handle, title)); opening = false;
        while (Read().Event != DvdNavigationEvent.NavPacket) { }
        Check(BenchmarkPgcPosition(handle, 1));
        Check(BenchmarkSeek(handle, (ulong)(seconds * 90000)));
        Point first;
        do { first = Read(); } while (first.Event != DvdNavigationEvent.NavPacket);
        if (first.Title != title || first.Domain != 2) throw new Exception("Completion fixture sought outside the requested title");
        // Keep an independent source capture for checking authored durations
        // against actual decodable video at a cell-aligned seek.
        nint live = handle;
        Check(Native.dvdnav_dup(out nint capture, live));
        try
        {
            handle = capture;
            Directory.CreateDirectory(root);
            using var file = File.Create(Path.Combine(root, "completion-source.vob"));
            file.Write(first.Data.AsSpan(0, first.Length));
            var subtitles = DvdSubpicture.Select(first.Subtitle, first.Palette, true);
            if (subtitles is not null) file.Write(subtitles.InitializationPacket(first.Data));
            Point point;
            while (!EndsPlaybackUnit(first, point = Read()))
                if (point.Event is DvdNavigationEvent.Block or DvdNavigationEvent.NavPacket)
                    file.Write(point.Data.AsSpan(0, point.Length));
        }
        finally
        {
            Native.dvdnav_free_dup(capture); handle = live;
            vts = first.Vts; domain = first.Domain; cell = first.Cell; subpicturePalette = first.Palette;
            eventCount = 0; eventWatch.Restart();
        }
        pending = first;
        Console.WriteLine($"Completion fixture: title={title}, requested={seconds}, actual={first.PgcTime}, end={titleDuration}");
        return titleDuration - first.PgcTime;
    }

    internal async Task CheckNaturalCompletion(double expectedRemainingSeconds, double[]? continuationSeconds = null)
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
        foreach (double expectedSeconds in new[] { expectedRemainingSeconds }.Concat(continuationSeconds ?? []))
        {
            await WaitFor("awaitingCompletion");
            Guid completedPlayback = playback;
            string directory = Path.Combine(root, completedPlayback.ToString("N"));
            string playlist = Path.Combine(directory, "index.m3u8");
            if (!File.ReadAllText(playlist).Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
                throw new Exception("Completed title must publish a finite playlist.");
            double actualSeconds = File.ReadLines(playlist).Where(line => line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                .Sum(line => double.Parse(line[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture));
            // Allow frame/seek alignment, but never an entire missing HLS segment.
            double tolerance = Math.Min(0.5, expectedSeconds * 0.2);
            if (Math.Abs(actualSeconds - expectedSeconds) > tolerance)
                throw new Exception($"Final playback duration truncated or extended: expected {expectedSeconds:F3}s, received {actualSeconds:F3}s (tolerance {tolerance:F3}s).");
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
            // A delayed duplicate must not advance the next authored title or menu.
            try
            {
                await Command(JsonSerializer.SerializeToElement(new { action = "complete", generation, playbackId = completedPlayback }));
                throw new Exception("Duplicate completion was accepted");
            }
            catch (InvalidOperationException) { }
        }
        await WaitFor("menu");
        Console.WriteLine($"PASS {selectedFilter}: finite title EOF, final segment retained, viewer completion and authored menu return.");
    }
}
