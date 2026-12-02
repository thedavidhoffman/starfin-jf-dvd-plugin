using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

if (args.Length == 2 && args[0] == "--vmgm-checkpoint")
{
    using var config = JsonDocument.Parse(File.ReadAllText(args[1]));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckVideoManagerMenuCheckpoint();
    return;
}

if (args.Length == 2 && args[0] == "--menu-lead-in-native")
{
    using var config = JsonDocument.Parse(File.ReadAllText(args[1]));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckMenuLeadInNative();
    return;
}

if (args.Length == 2 && args[0] == "--menu-selection-native")
{
    using var config = JsonDocument.Parse(File.ReadAllText(args[1]));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckMenuSelectionNative(config.RootElement.TryGetProperty("menuButtons", out var route) ? route.Deserialize<int[]>()! : []);
    return;
}

if (args.Length == 2 && args[0] == "--generated-subtitle-check")
{
    await DvdSubtitleDecoderChecks.Generated(Path.GetFullPath(args[1]));
    return;
}

if (args.Length == 4 && args[0] == "--subtitle-decoder-check")
{
    await DvdSubtitleDecoderChecks.Run(args[1], args[2], args[3]);
    return;
}

if (args.Length == 2 && args[0] == "--completion-native")
{
    using var config = JsonDocument.Parse(File.ReadAllText(args[1]));
    using var engine = new DvdEngine(config.RootElement);
    var data = config.RootElement;
    double remaining = data.TryGetProperty("title", out var title)
        ? engine.PrepareCompletionTitle(title.GetInt32(), data.GetProperty("startSeconds").GetDouble(), data.GetProperty("titleDurationSeconds").GetDouble())
        : data.GetProperty("expectedRemainingSeconds").GetDouble();
    if (data.TryGetProperty("expectedRemainingSeconds", out var measuredRemaining)) remaining = measuredRemaining.GetDouble();
    await engine.CheckNaturalCompletion(remaining,
        data.TryGetProperty("continuationSeconds", out var continuation) ? continuation.Deserialize<double[]>() : null);
    return;
}

if (args.Length == 4 && args[0] == "--output-map-transport")
{
    await OutputCheckpointChecks.Transport(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]), Path.GetFullPath(args[3]));
    return;
}

if (args.Length == 2 && args[0] == "--output-map-native")
{
    using var config = JsonDocument.Parse(File.ReadAllText(args[1]));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckOutputMappingNative(config.RootElement.GetProperty("title").GetInt32());
    return;
}

if (args.Length == 2 && args[0] == "--checkpoint-map-experiment")
{
    CheckpointMapExperiment.Run(args[1]);
    return;
}

if (args.Length == 2 && args[0] is "--filter-benchmark" or "--capture-benchmark" or "--buffer-pacing" or "--buffer-native" or "--title-origin-native" or "--timeline-disc-probe" or "--title-wait-native" or "--unfiltered-native" or "--title-wait-stream")
{
    using var config = JsonDocument.Parse(File.ReadAllText(args[1]));
    if (args[0] is "--title-wait-native" or "--unfiltered-native" or "--title-wait-stream")
    {
        using var engine = new DvdEngine(config.RootElement);
        if (args[0] == "--title-wait-native") engine.CheckNativeTitleWait();
        else if (args[0] == "--title-wait-stream") await engine.CheckTitleWaitStream();
        else await engine.CheckUnfilteredNative();
    }
    else if (args[0] == "--timeline-disc-probe")
    {
        using var engine = new DvdEngine(config.RootElement);
        await engine.CheckDiscTimeline(config.RootElement.GetProperty("title").GetInt32());
    }
    else if (args[0] == "--buffer-pacing") await BufferPacingExperiment.Run(config.RootElement);
    else if (args[0] == "--title-origin-native")
    {
        using var engine = new DvdEngine(config.RootElement);
        await engine.CheckTitleOrigin();
    }
    else if (args[0] == "--buffer-native")
    {
        using var engine = new DvdEngine(config.RootElement);
        await engine.CheckBufferedNative();
        Console.WriteLine("PASS buffered native replacement, pause/resume, stale reports and menu return");
    }
    else if (args[0] == "--filter-benchmark") await FilterBenchmark.Run(config.RootElement);
    else
    {
        using var engine = new DvdEngine(config.RootElement);
        engine.CaptureBenchmark(config.RootElement.GetProperty("startSeconds").GetDouble(), config.RootElement.GetProperty("durationSeconds").GetDouble());
    }
    return;
}

if (args.Length == 1 && args[0] == "--clean-child") return;
if (args.Length == 1 && args[0] == "--diagnostic-child")
{
    Console.Error.Write(new string('x', 20000));
    Console.Error.Write("\nVulkan initialization failed\nmissing driver sentinel");
    Environment.Exit(23);
}
await PlaybackDiagnosticChecks.Run();
await MediaBridgeChecks.Protocol();
await MediaBridgeTransportChecks.Run();
AudioStartupChecks.Run();
DvdEngine.CheckPlaybackUnitBoundaries();
await PlaybackBufferChecks.Run();
TitleTimelineChecks.Run();
OutputCheckpointIndexChecks.Run();
OutputCheckpointChecks.Run();
MeasuredTitleTimelineChecks.Run();
HlsPublicationWindowChecks.Run();
NativeChecks.Run();
if (args.Length == 3 && args[0] == "--title-timeline")
    await TitleTimelineChecks.Encode(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
if (args.Length == 3 && args[0] == "--filters")
    await SlangFilterChecks.Selectable(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
DvdEngine.CheckResumeTimeline();
DvdEngine.CheckMenuCoordinates();
DvdEngine.CheckMenuTiming();
DvdEngine.CheckTitleContinuation();
DvdEngine.CheckMenuLoopIdentity();
DvdEngine.CheckMenuActivation();
DvdEngine.CheckMenuLoopCommands();
await DvdEngine.CheckMenuLifetime();
if (args.Length == 4 && args[0] is "--filter-menu" or "--filter-menu-output")
{
    string folder = Path.GetFullPath(args[3]); Directory.CreateDirectory(folder);
    using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { iso = Path.GetFullPath(args[1]), ffmpeg = Path.GetFullPath(args[2]), output = folder, checkpointEnabled = true }));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckFilterMenu();
}
if (args.Length == 3 && args[0] == "--ffmpeg")
    await EncodingChecks.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
if (args.Length == 3 && args[0] == "--slang-transport")
    await SlangTransportChecks.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
if (args.Length == 3 && args[0] == "--media-bridge")
    await MediaBridgeChecks.UnequalTracks(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
if (args.Length == 4 && args[0] is not ("--filter-menu" or "--filter-menu-output"))
{
    // Explicit fixture inputs only; never discovers or touches installed data.
    string folder = Path.GetFullPath(args[3]); Directory.CreateDirectory(folder);
    using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { iso = Path.GetFullPath(args[0]), ffmpeg = Path.GetFullPath(args[1]), output = folder }));
    using var engine = new DvdEngine(config.RootElement);
    await engine.CheckRobotsOverlay(args[2], folder);
}
await DvdSubtitleDecoderChecks.Generated();
Console.WriteLine($"Native overlay checks passed: {NativeChecks.Count}");
