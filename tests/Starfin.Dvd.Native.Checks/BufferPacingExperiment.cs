using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Starfin.Dvd;

// Test-only controller. No live session or production pacing behavior is changed.
static class BufferPacingExperiment
{
    internal static async Task Run(JsonElement config)
    {
        string directory = Path.GetFullPath(config.GetProperty("output").GetString()!);
        Directory.CreateDirectory(directory);
        if (Directory.EnumerateFiles(directory, "segment-*.ts").Any()) throw new IOException("Use a fresh output directory.");
        string source = Path.GetFullPath(config.GetProperty("source").GetString()!);
        string ffmpeg = Path.GetFullPath(config.GetProperty("ffmpeg").GetString()!);
        string filter = config.GetProperty("filter").GetString()!;
        double reportInterval = config.TryGetProperty("reportInterval", out var interval) ? interval.GetDouble() : 5;
        double reportGapDuration = config.TryGetProperty("reportGapDuration", out var gap) ? gap.GetDouble() : 20;
        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "source.json")));
        var data = metadata.RootElement;
        var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        if (!plan.Hardware) throw new IOException("Expected NVENC for this comparison.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        var watch = Stopwatch.StartNew();
        using var trace = new StreamWriter(Path.Combine(directory, "trace.jsonl"));
        double completed = 0, position = 0, reported = 0, ready = -1, lastReport = -100, maxLead = 0, minLead = double.MaxValue;
        double pauseStart = -1, interruptionStart = -1, interruptionEnd = -1, producerWaitSeconds = 0, underrunSeconds = 0;
        double nextTrace = 0, lastTick = 0, reportGapStart = -1, reportGapEnd = -1;
        bool held = false, feedAllowed = true, wasPaused = false;
        Guid playbackId = Guid.NewGuid();
        var controller = new DvdPlaybackBuffer(playbackId, directory, message => Console.Error.WriteLine("DVD buffer diagnostic: " + message));
        int holds = 0, resumes = 0;
        using var pipeline = new SlangPlaybackPipeline(ffmpeg, directory, data.GetProperty("Audio").GetInt32(), data.GetProperty("Format").GetInt32(),
            data.GetProperty("Subpicture").Deserialize<DvdSubpicture>(), plan, data.GetProperty("Wide").GetBoolean() ? 1280 : 960,
            token, paceInput: false, filterId: filter, height: 720);
        long bytesRead = 0;
        var producer = Task.Run(async () =>
        {
            await using var input = File.OpenRead(source);
            byte[] buffer = new byte[32768];
            while (true)
            {
                while (!Volatile.Read(ref feedAllowed)) { await Task.Delay(20, token); producerWaitSeconds += .02; }
                int count = await input.ReadAsync(buffer, token);
                if (count == 0) break;
                Interlocked.Add(ref bytesRead, count);
                await pipeline.Input.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, count), token);
            }
            await pipeline.CompleteAsync(token);
        });
        int segments = 0;
        bool endList = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            double now = watch.Elapsed.TotalSeconds, dt = now - lastTick; lastTick = now;
            string playlist = Path.Combine(directory, "index.m3u8");
            if (File.Exists(playlist))
            {
                // FFmpeg replaces the playlist atomically; the old or new complete snapshot is valid.
                using var file = new FileStream(playlist, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file);
                string playlistText = reader.ReadToEnd();
                endList = playlistText.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal);
                var durations = playlistText.Split('\n').Where(l => l.StartsWith("#EXTINF:"))
                    .Select(l => double.Parse(l[8..].Trim().TrimEnd(','), CultureInfo.InvariantCulture)).ToArray();
                completed = durations.Sum(); segments = durations.Length;
            }
            if (ready < 0 && segments >= 3) { ready = now; controller.Started(playbackId); }
            bool paused = false, stale = false, interrupted = false;
            if (ready >= 0)
            {
                if (pauseStart < 0 && position >= 20) pauseStart = now;
                paused = pauseStart >= 0 && now < pauseStart + 15;
                if (!paused)
                {
                    double available = Math.Max(0, completed - position);
                    if (!producer.IsCompleted) underrunSeconds += Math.Max(0, dt - available);
                    position += Math.Min(dt, available);
                }
                if (interruptionStart < 0 && position >= 55 && !held) { interruptionStart = now; interruptionEnd = now + 5; }
                interrupted = interruptionStart >= 0 && now < interruptionEnd;
                if (reportGapDuration > 0 && reportGapStart < 0 && position >= 75) { reportGapStart = now; reportGapEnd = now + reportGapDuration; }
                stale = reportGapStart >= 0 && now < reportGapEnd;
                // Simulated periodic reports; pausing publishes the frozen position immediately.
                if (wasPaused && !paused) controller.SetPaused(false);
                if (!stale && (now - lastReport >= reportInterval || paused && reported != position))
                { reported = position; lastReport = now; controller.Report(playbackId, reported); }
                if (!wasPaused && paused) controller.SetPaused(true);
                wasPaused = paused;
                double lead = completed - position;
                maxLead = Math.Max(maxLead, lead);
                if (!producer.IsCompleted) minLead = Math.Min(minLead, lead);
            }
            bool previousHeld = held;
            held = !controller.CanFeed();
            if (held && !previousHeld) holds++;
            if (!held && previousHeld) resumes++;
            Volatile.Write(ref feedAllowed, !held && !interrupted);
            if (now >= nextTrace)
            {
                trace.WriteLine(JsonSerializer.Serialize(new { seconds = now, completed, position, reported, lead = completed - position,
                    held, paused, stale, interrupted, bytesRead = Interlocked.Read(ref bytesRead), frames = pipeline.RenderedFrames }));
                trace.Flush(); nextTrace = now + .25;
            }
            if (producer.IsFaulted || producer.IsCanceled) await producer;
            if (producer.IsCompleted && endList && position >= completed - .05) break;
            await Task.Delay(25, token);
        }
        await producer;
        var result = new { filter, height = 720, reportInterval, reportGapDuration, ready, media = completed, frames = pipeline.RenderedFrames, maxLead, minLead,
            underrunSeconds, holds, resumes, producerWaitSeconds, pauseStart, interruptionStart, interruptionEnd, reportGapStart, reportGapEnd,
            elapsed = watch.Elapsed.TotalSeconds, bounded = maxLead <= 34, noUnderrun = underrunSeconds < .1 };
        File.WriteAllText(Path.Combine(directory, "result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(result));
    }
}
