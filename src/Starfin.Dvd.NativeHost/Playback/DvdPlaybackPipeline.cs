using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Starfin.Dvd;

/// <summary>DVD decode/encode transport with an optional Slang renderer and bounded relays.</summary>
sealed class DvdPlaybackPipeline : IDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly List<Process> children = [];
    private readonly Dictionary<Process, string> stages = [];
    private readonly List<Task<string>> diagnostics = [];
    private readonly List<Task> transfers = [];
    private readonly List<TcpListener> listeners = [];
    private readonly string directory;
    private SlangRenderer? renderer;
    private Task monitor = Task.CompletedTask;
    private string? failure;
    private int disposed;
    internal bool UsesRenderer => renderer is not null;
    internal long RenderedFrames => renderer?.RenderedFrames ?? 0;
    public Process Input { get; private set; } = null!;
    public bool Healthy => failure is null && (renderer?.Healthy ?? true) && children.All(p => !p.HasExited || p.ExitCode == 0);
    internal int[] ProcessIds => children.Select(p => p.Id).Concat(renderer?.ProcessIds ?? []).ToArray();
    internal IReadOnlyDictionary<string, int> WorkerProcessIds => stages.Select(p => new KeyValuePair<string, int>(p.Value, p.Key.Id))
        .Concat((renderer?.ProcessIds ?? []).Select(id => new KeyValuePair<string, int>("Slang renderer", id)))
        .ToDictionary(p => p.Key, p => p.Value);

    public DvdPlaybackPipeline(string ffmpeg, string directory, int audio, int format,
        DvdSubpicture? subpicture, DvdEncodingPlan encoding, int width, CancellationToken token, bool paceInput = true, string filterId = "newpixie", Action<string, double>? applied = null,
        int height = 720, double readRate = 1, double catchupRate = 1, CheckpointTelemetry? telemetry = null)
    {
        this.directory = directory;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            string runtime = Path.Combine(AppContext.BaseDirectory, "slangfx");
            string executable = Path.Combine(runtime, OperatingSystem.IsWindows() ? "slangfx.exe" : "slangfx");
            bool filtered = filterId != "none";
            if (filtered && !File.Exists(executable)) throw new IOException("Slang runtime is missing from dvdnav/slangfx.");
            bool hasAudio = audio >= 0 && format != 65535;
            string? audioOutput = null;
            TcpListener? audioSource = null;
            if (hasAudio && filtered)
            {
                audioSource = Listen();
                audioOutput = Address(audioSource);
            }

            var encode = EncoderArguments(encoding, filtered, hasAudio, telemetry);
            var encoder = Launch(ffmpeg, encode, "DVD encode/HLS", false);
            DvdMediaBridge? bridge = null;
            if (filtered)
            {
                renderer = new SlangRenderer(executable, runtime, directory, width, filterId, applied: applied, height: height);
                string helper = Path.Combine(AppContext.BaseDirectory, "decoder", OperatingSystem.IsWindows() ? "dvd-media-bridge.exe" : "dvd-media-bridge");
                var muxer = Launch(helper, [width.ToString(System.Globalization.CultureInfo.InvariantCulture), height.ToString(System.Globalization.CultureInfo.InvariantCulture), hasAudio ? "1" : "0"], "DVD media bridge", true);
                bridge = new DvdMediaBridge(width, height, hasAudio);
                transfers.Add(bridge.WriteAsync(muxer.StandardInput.BaseStream, lifetime.Token));
                transfers.Add(RelayMedia(muxer, encoder, lifetime.Token));
                if (audioSource is not null) transfers.Add(RelayAudio(audioSource, bridge, lifetime.Token));
            }
            // Raw frames carry no PTS: CFR video and PCM audio must share the decoder's
            // rebased timeline. Subtitle composition precedes the selected effect.
            var decode = DecoderArguments(audio, format, subpicture, width, height, filtered, hasAudio, audioOutput,
                paceInput, readRate, catchupRate, telemetry);
            string decoder = telemetry is null ? ffmpeg : Path.Combine(AppContext.BaseDirectory, "decoder", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            Input = Launch(decoder, decode, "DVD decode/subtitles/audio", true);
            transfers.Add(renderer is not null ? RenderVideo(renderer, Input.StandardOutput.BaseStream, bridge!, lifetime.Token)
                : RelayMedia(Input, encoder, lifetime.Token));
            monitor = Monitor();
            Console.Error.WriteLine($"DVD encoding: filter={filterId}; transport={(filtered ? "bounded RGBA/PCM to NUT" : "NUT")}; encoder={encoding.Encoder}; processes={string.Join(',', ProcessIds)}.");
        }
        catch { Dispose(); throw; }
    }

    private static List<string> EncoderArguments(DvdEncodingPlan encoding,
        bool filtered, bool hasAudio, CheckpointTelemetry? telemetry)
    {
        var encode = DvdFfmpegArguments.Global();
        encode.AddRange(encoding.DeviceArguments);
        encode.AddRange(["-f", "nut"]);
        if (filtered) encode.AddRange(["-probesize", "32"]); // Bridge headers fully describe both raw streams.
        encode.AddRange(["-i", "pipe:0"]);
        encode.AddRange(["-map", "0:v:0"]);
        if (hasAudio) encode.AddRange(["-map", filtered ? "0:a:0" : "0:a:0?"]); else encode.Add("-an");
        encode.AddRange(["-vf", (filtered ? "setsar=1," : "") + "format=yuv420p" + encoding.FilterSuffix]);
        // Preserve NUT timestamp precision: the default frame-rate time base can
        // collapse distinct frames at a DVD cell boundary onto the same PTS.
        if (telemetry is not null) encode.AddRange([
            "-enc_time_base:v:0", "demux",
            "-stats_enc_pre:v:0", telemetry.Encoding, "-stats_enc_pre_fmt:v:0", "{n} {ni} {tb} {pts}",
            "-stats_mux_pre:v:0", telemetry.Output, "-stats_mux_pre_fmt:v:0", "{n} {ni} {tb} {pts}"]);
        encode.AddRange(DvdFfmpegArguments.EncodeHls(encoding));
        return encode;
    }

    private static List<string> DecoderArguments(int audio, int format, DvdSubpicture? subpicture, int width, int height,
        bool filtered, bool hasAudio, string? audioOutput, bool paceInput, double readRate, double catchupRate, CheckpointTelemetry? telemetry)
    {
        var decode = DvdFfmpegArguments.Global();
        decode.AddRange(DvdFfmpegArguments.Input(subpicture, paceInput, readRate, catchupRate));
        string graph = DvdFfmpegArguments.VideoGraph(subpicture,
            filtered ? $",scale={width}:{height}:flags=lanczos,setsar=1,fps=30000/1001:start_time=0,format=rgba" : "",
            "frames");
        decode.AddRange(["-filter_complex", graph, "-map", "[frames]", "-sn", "-dn", "-c:v", "rawvideo"]);
        if (telemetry is not null) decode.AddRange(["-fps_mode", "passthrough", "-stats_enc_pre:v:0", telemetry.Source, "-stats_enc_pre_fmt:v:0", "{n} {source_pos} {source_pts} {source_tb}"]);
        if (filtered) decode.AddRange(["-an", "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"]);
        else
        {
            if (hasAudio) decode.AddRange(["-map", DvdFfmpegArguments.AudioMap(audio, format)!, "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2"]);
            else decode.Add("-an");
            decode.AddRange(["-f", "nut", "pipe:1"]);
        }
        if (hasAudio && filtered)
        {
            decode.AddRange(["-map", DvdFfmpegArguments.AudioMap(audio, format)!, "-vn", "-sn", "-dn", "-af", "aresample=async=1000:first_pts=0",
                "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2", "-f", "s16le", audioOutput!]);
        }
        return decode;
    }

    private static async Task RelayMedia(Process source, Process encoder, CancellationToken token)
    {
        await source.StandardOutput.BaseStream.CopyToAsync(encoder.StandardInput.BaseStream, token);
        encoder.StandardInput.Close();
    }

    private static async Task RenderVideo(SlangRenderer renderer, Stream source, DvdMediaBridge bridge, CancellationToken token)
    {
        await renderer.RunAsync(source, bridge.Video, token);
        await bridge.CompleteVideoAsync(token);
    }

    private static async Task RelayAudio(TcpListener listener, DvdMediaBridge bridge, CancellationToken token)
    {
        using var connection = await listener.AcceptTcpClientAsync(token);
        listener.Stop();
        await bridge.ReadAudioAsync(connection.GetStream(), token);
    }

    private TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(1); listeners.Add(listener); return listener;
    }
    private static string Address(TcpListener listener) => $"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    private Process Launch(string executable, IEnumerable<string> arguments, string purpose, bool stdout)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = stdout };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        DvdEncodingLog.Command(Console.Error.WriteLine, purpose, start);
        var process = OwnedProcess.Start(start);
        children.Add(process); stages.Add(process, purpose);
        diagnostics.Add(PlaybackProcessDiagnostics.Capture(process, purpose)); return process;
    }
    private async Task Monitor()
    {
        try
        {
            var pending = children.Select(async child =>
            {
                await child.WaitForExitAsync(lifetime.Token);
                if (child.ExitCode != 0) throw new IOException($"{stages[child]} exited {child.ExitCode}.");
            }).Concat(transfers).ToList();
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                await finished;
                pending.Remove(finished);
            }
        }
        catch (Exception e)
        {
            if (!lifetime.IsCancellationRequested) { failure = e.Message; Console.Error.WriteLine("DVD encoding: DVD pipeline failed: " + failure); }
            Stop();
        }
    }
    public async Task CompleteAsync(CancellationToken token)
    {
        Input.StandardInput.Close();
        await monitor.WaitAsync(TimeSpan.FromSeconds(45), token);
        var logs = await Task.WhenAll(diagnostics);
        File.WriteAllText(Path.Combine(directory, "slangfx.log"), string.Join("\n--- stage ---\n", logs));
        if (!Healthy || !File.Exists(Path.Combine(directory, "index.m3u8")))
            throw new IOException("DVD playback failed: " + failure + "\n" + string.Join("\n", logs));
    }
    public void ThrowIfFailed()
    {
        if (!Healthy) throw new IOException("DVD pipeline stopped: " + failure);
    }
    private void Stop()
    {
        lifetime.Cancel();
        renderer?.Stop();
        foreach (var listener in listeners) listener.Stop();
        foreach (var child in children)
            try { if (!child.HasExited) child.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Stop();
        foreach (var child in children) { try { child.WaitForExit(1000); } catch (InvalidOperationException) { } }
        try { Task.WhenAll(transfers).Wait(TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
        try { Task.WhenAll(diagnostics).Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        try { File.WriteAllText(Path.Combine(directory, "slangfx.log"), string.Join("\n--- stage ---\n", diagnostics.Select(t => t.IsCompletedSuccessfully ? t.Result : "Diagnostic drain unfinished."))); } catch (IOException) { }
        renderer?.Dispose();
        foreach (var child in children) child.Dispose();
        if (monitor.IsCompleted) lifetime.Dispose();
        else _ = monitor.ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
    }
}
