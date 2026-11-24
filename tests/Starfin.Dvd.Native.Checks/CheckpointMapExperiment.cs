using System.Globalization;
using System.Text.Json;

// Explicit, offline reference data only. Never enables the mapper in a live session.
static class CheckpointMapExperiment
{
    internal sealed record Nav(long Offset, double NavSeconds, double PgcSeconds);
    private sealed record Stats(long Frame, long InputFrame, double Seconds);
    private sealed record Mode(string Name, string MuxStats, string? NormalizedStats);

    internal static void Run(string configPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(configPath));
        var config = document.RootElement;
        string baseDirectory = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        string PathOf(string value) => Path.GetFullPath(value, baseDirectory);
        using var navDocument = JsonDocument.Parse(File.ReadAllText(PathOf(config.GetProperty("nav").GetString()!)));
        var nav = navDocument.RootElement.EnumerateArray().Select(r => new Nav(
            r.GetProperty("offset").GetInt64(), r.GetProperty("nav").GetDouble(), r.GetProperty("pgc").GetDouble())).ToArray();
        using var source = JsonDocument.Parse(File.ReadAllText(PathOf(config.GetProperty("sourceFrames").GetString()!)));
        var positions = source.RootElement.GetProperty("frames").EnumerateArray().Select(frame =>
            frame.TryGetProperty("pkt_pos", out var pos) && long.TryParse(pos.GetString(), out long value) && value >= 0 ? (long?)value : null).ToArray();
        double[] targets = config.GetProperty("positions").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        var modes = config.GetProperty("modes").EnumerateArray().Select(m => new Mode(m.GetProperty("name").GetString()!,
            PathOf(m.GetProperty("muxStats").GetString()!), m.TryGetProperty("normalizedStats", out var n) ? PathOf(n.GetString()!) : null)).ToArray();
        var report = new List<object>();
        int comparisons = 0;
        foreach (var mode in modes)
        {
            var mux = ReadStats(mode.MuxStats);
            var normalized = mode.NormalizedStats is string file ? ReadStats(file) : null;
            if (normalized is not null && normalized.Length != mux.Length)
                throw new IOException("Raw-frame transport count mismatch: " + mode.Name);
            var id = Guid.NewGuid(); const int generation = 1;
            var map = new OutputCheckpointIndex<int>(id, generation);
            for (int i = 0; i < nav.Length; i++) map.AddCheckpoint(nav[i].Offset, i);
            int unknown = 0;
            foreach (var frame in mux)
            {
                long inputFrame = frame.InputFrame;
                if (normalized is not null)
                {
                    // Shader transports ordered raw frames; do not silently bridge a lost frame.
                    if (frame.InputFrame != frame.Frame || frame.Frame >= normalized.Length)
                        throw new IOException("Raw-frame transport identity mismatch: " + mode.Name);
                    inputFrame = normalized[frame.Frame].InputFrame;
                }
                if (inputFrame < -1 || inputFrame >= positions.Length)
                    throw new IOException("Source-frame identity is outside the reference capture: " + mode.Name);
                long? offset = inputFrame >= 0 ? positions[inputFrame] : null;
                if (offset is null) unknown++;
                map.Observe(generation, frame.Frame, frame.Seconds, offset);
            }
            if (map.Failure is not null) throw new IOException(map.Failure);
            double published = mux[^1].Seconds;
            var selections = new List<object>();
            for (int i = 0; i < targets.Length; i++)
            {
                var chosen = map.Select(id, generation, targets[i], published);
                selections.Add(new { viewerSeconds = targets[i], experimentalAvailable = chosen is not null,
                    checkpointIndex = chosen?.Checkpoint, sourceOffset = chosen?.SourceOffset,
                    checkpointOutputSeconds = chosen?.OutputSeconds, replaySeconds = chosen?.ReplaySeconds });
                Console.WriteLine($"CHECKPOINT MAP {mode.Name} position={targets[i]:F3} experimental={chosen is not null} replay={chosen?.ReplaySeconds:F3}");
                if (chosen is not null) comparisons++;
            }
            report.Add(new { mode = mode.Name, outputFrames = mux.Length, unknownSourceFrames = unknown, selections });
        }
        string output = PathOf(config.GetProperty("report").GetString()!);
        // Never overwrite experiment evidence or any of the caller's inputs.
        using (var stream = new FileStream(output, FileMode.CreateNew))
            JsonSerializer.Serialize(stream, new { schema = "starfin-checkpoint-map-experiment/1", referenceDecodeRequired = true, modes = report }, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine($"Checkpoint map experiment: {comparisons} selections; report={output}");
    }

    private static Stats[] ReadStats(string path)
    {
        var rows = new List<Stats>();
        foreach (string line in File.ReadLines(path))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 6) throw new IOException("Expected explicit FFmpeg stats format: {n} {ni} {tb} {pts} {tbi} {ptsi}");
            long frame = long.Parse(fields[0], CultureInfo.InvariantCulture);
            long input = long.Parse(fields[1], CultureInfo.InvariantCulture);
            string[] rational = fields[2].Split('/');
            long ticks = long.Parse(fields[3], CultureInfo.InvariantCulture);
            if (rational.Length != 2 || ticks is long.MinValue or long.MaxValue) throw new IOException("Missing output timestamp");
            double numerator = double.Parse(rational[0], CultureInfo.InvariantCulture), denominator = double.Parse(rational[1], CultureInfo.InvariantCulture);
            double seconds = ticks * numerator / denominator;
            if (frame != rows.Count || numerator <= 0 || denominator <= 0 || !double.IsFinite(seconds) || seconds < 0)
                throw new IOException("Invalid output sequence/timebase");
            rows.Add(new(frame, input, seconds));
        }
        if (rows.Count == 0) throw new IOException("Empty output telemetry");
        return rows.ToArray();
    }
}
