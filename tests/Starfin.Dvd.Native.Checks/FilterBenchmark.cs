using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Starfin.Dvd;

sealed partial class DvdEngine
{
    [DllImport("libdvdnav-4.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "dvdnav_time_search")]
    private static extern int BenchmarkSeek(nint reader, ulong ticks);
    [DllImport("libdvdnav-4.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "dvdnav_set_PGC_positioning_flag")]
    private static extern int BenchmarkPgcPosition(nint reader, int flag);

    internal void CaptureBenchmark(double start, double duration)
    {
        while (Read().Event != 7) { }
        Check(BenchmarkPgcPosition(handle, 1));
        Check(BenchmarkSeek(handle, (ulong)(start * 90000)));
        Point first;
        do { first = Read(); } while (first.Event != 7);
        if (first.Domain != 2) throw new IOException("Benchmark requires title video.");
        var subpicture = DvdSubpicture.Select(first.Subtitle, first.Palette, true);
        Directory.CreateDirectory(root);
        using var file = File.Create(Path.Combine(root, "source.vob"));
        if (subpicture is not null) file.Write(subpicture.InitializationPacket(first.Data));
        var point = first;
        while (true)
        {
            if (point.Event == 7 && unchecked((int)(point.NavStart - first.NavStart)) / 90000d >= duration) break;
            if (point.Event is 0 or 7) file.Write(point.Data, 0, point.Length);
            point = Read();
            if (EndsPlaybackUnit(first, point)) throw new IOException("Benchmark crossed a playback unit boundary.");
            eventCount = 0; eventWatch.Restart();
        }
        File.WriteAllText(Path.Combine(root, "source.json"), JsonSerializer.Serialize(new
        { first.Audio, Format = first.AudioFormat, Subpicture = subpicture, Wide = Native.dvdnav_get_video_aspect(handle) == 3, first.Title, first.PgcTime, Duration = duration }));
    }
}

static class FilterBenchmark
{
    internal static async Task Run(JsonElement config)
    {
        string directory = Path.GetFullPath(config.GetProperty("output").GetString()!);
        Directory.CreateDirectory(directory);
        string source = Path.GetFullPath(config.GetProperty("source").GetString()!);
        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "source.json")));
        var data = metadata.RootElement;
        var subpicture = data.GetProperty("Subpicture").Deserialize<DvdSubpicture>();
        bool diagnosticNoSubpictures = config.TryGetProperty("diagnosticNoSubpictures", out var skip) && skip.GetBoolean();
        if (diagnosticNoSubpictures) subpicture = null;
        int height = config.GetProperty("height").GetInt32();
        int width = data.GetProperty("Wide").GetBoolean() ? height * 16 / 9 : height * 4 / 3;
        double rate = config.GetProperty("rate").GetDouble(), catchup = config.GetProperty("catchup").GetDouble();
        string filter = config.GetProperty("filter").GetString()!;
        string ffmpeg = Path.GetFullPath(config.GetProperty("ffmpeg").GetString()!);
        var plan = await DvdEncodingPolicy.Shared.SelectAsync(ffmpeg, new("nvenc", true), true, default);
        if (!plan.Hardware) throw new IOException("Benchmark expects the same NVENC encoder as installed playback.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var watch = Stopwatch.StartNew();
        var segments = new List<object>();
        var seen = new HashSet<string>();
        double? ready = null;
        using var pipeline = new SlangPlaybackPipeline(ffmpeg, directory, data.GetProperty("Audio").GetInt32(), data.GetProperty("Format").GetInt32(),
            subpicture, plan, width, timeout.Token, paceInput: rate != 0, filterId: filter, height: height, readRate: rate, catchupRate: catchup);
        var producer = Task.Run(async () =>
        {
            await using var input = File.OpenRead(source);
            await input.CopyToAsync(pipeline.Input.StandardInput.BaseStream, timeout.Token);
            await pipeline.CompleteAsync(timeout.Token);
        });
        void Sample()
        {
            foreach (string path in Directory.EnumerateFiles(directory, "segment-*.ts").OrderBy(p => int.Parse(Path.GetFileNameWithoutExtension(p)[8..])))
                if (seen.Add(path)) segments.Add(new { number = int.Parse(Path.GetFileNameWithoutExtension(path)[8..]), seconds = watch.Elapsed.TotalSeconds });
            if (ready is null && seen.Count >= 3) ready = watch.Elapsed.TotalSeconds;
        }
        while (!producer.IsCompleted) { Sample(); await Task.Delay(50, timeout.Token); }
        await producer; Sample(); watch.Stop();
        double media = File.ReadLines(Path.Combine(directory, "index.m3u8")).Where(l => l.StartsWith("#EXTINF:"))
            .Sum(l => double.Parse(l[8..].TrimEnd(','), CultureInfo.InvariantCulture));
        File.WriteAllText(Path.Combine(directory, "benchmark.json"), JsonSerializer.Serialize(new
        { filter, width, height, rate, catchup, diagnosticNoSubpictures, encoder = plan.Encoder, elapsed = watch.Elapsed.TotalSeconds, media,
            speed = media / watch.Elapsed.TotalSeconds, readySeconds = ready, frames = pipeline.RenderedFrames, segments }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"BENCHMARK {filter} {height} rate={rate}: {media / watch.Elapsed.TotalSeconds:F3}x; startup={ready:F3}s");
    }
}
