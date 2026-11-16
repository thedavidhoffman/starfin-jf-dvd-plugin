using Starfin.Dvd;
using System.Text.Json;
using System.Diagnostics;

if (args.Length < 2 || args.Contains("--help"))
{
    Console.WriteLine("Usage: Starfin.Dvd.Inspect <iso> <output-directory> [--ffmpeg <executable>] [--annotations <json>]\nWith --ffmpeg, also extract menu VOB cells, JPEGs, and full-cell MP4 menu videos.");
    return args.Contains("--help") ? 0 : 2;
}
try
{
    string? ffmpeg = null, annotations = null;
    for (int i = 2; i < args.Length; i += 2)
    {
        if (i + 1 == args.Length) throw new ArgumentException("Missing option value.");
        switch (args[i])
        {
            case "--ffmpeg": ffmpeg = args[i + 1]; break;
            case "--annotations": annotations = args[i + 1]; break;
            default: throw new ArgumentException("Invalid arguments; use --help.");
        }
    }
    string output = Path.GetFullPath(args[1]);
    Directory.CreateDirectory(output);
    var timings = new Dictionary<string, double>();
    var totalClock = Stopwatch.StartNew();
    var stageClock = Stopwatch.StartNew();
    Console.WriteLine("Reading DVD IFO tables and scanning menu NAV packets (ISO is read-only)...");
    using var inspector = new DiscInspector(args[0]);
    timings["openIsoAndUdfMs"] = stageClock.Elapsed.TotalMilliseconds;
    var manifest = inspector.Inspect((name, ms) => timings[name] = ms);
    if (annotations != null)
    {
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(annotations));
        if (document.RootElement.GetProperty("ifoSha256").GetString() != manifest.IfoSha256)
            throw new InvalidDataException("Annotations belong to a different disc fingerprint.");
        manifest.ReviewedInterpretation = document.RootElement.Clone();
    }
    var json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    string manifestPath = Path.Combine(output, "disc.json");
    await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, json));
    foreach (var title in manifest.Titles)
        Console.WriteLine($"Title {title.Number,2}: VTS {title.TitleSet}, title {title.TitleWithinSet}, {title.LinearDurationSeconds,8:F2}s, {title.Chapters.Count} chapters, {title.Classification}");
    Console.WriteLine($"{manifest.MenuAssets.Count} unique menu cells, {manifest.MenuAssets.Count(a => a.Navigation.Count > 0)} with buttons.");
    stageClock.Restart();
    if (ffmpeg != null) await AssetExporter.Export(inspector, manifest, output, ffmpeg);
    timings["assetExtractionAndConversionMs"] = stageClock.Elapsed.TotalMilliseconds;
    stageClock.Restart();
    await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, json));
    ReportWriter.Write(manifest, output);
    timings["finalJsonAndReportWriteMs"] = stageClock.Elapsed.TotalMilliseconds;
    timings["totalMs"] = totalClock.Elapsed.TotalMilliseconds;
    await File.WriteAllTextAsync(Path.Combine(output, "timings.json"), JsonSerializer.Serialize(timings, json));
    Console.WriteLine($"Wrote {manifestPath}");
    return 0;
}
catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or InvalidOperationException or OverflowException or KeyNotFoundException or JsonException)
{
    Console.Error.WriteLine($"Inspection failed: {e.Message}");
    return 1;
}
