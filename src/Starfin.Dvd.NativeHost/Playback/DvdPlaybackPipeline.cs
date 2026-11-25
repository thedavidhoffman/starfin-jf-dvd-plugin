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
            string? audioOutput = null, audioInput = null;
            if (hasAudio && filtered)
            {
                var fromDecoder = Listen(); var toEncoder = Listen();
                audioOutput = Address(fromDecoder); audioInput = Address(toEncoder);
                transfers.Add(RelayAudio(fromDecoder, toEncoder, lifetime.Token));
            }

            var encode = EncoderArguments(encoding, width, height, filtered, hasAudio, audioInput, telemetry);
            var encoder = Launch(ffmpeg, encode, "DVD encode/HLS", false);
            if (filtered) renderer = new SlangRenderer(executable, runtime, directory, width, filterId, applied: applied, height: height);
            // Raw frames carry no PTS: CFR video and PCM audio must share the decoder's
            // rebased timeline. Subtitle composition precedes the selected effect.
            var decode = DecoderArguments(audio, format, subpicture, width, height, filtered, hasAudio, audioOutput,
                paceInput, readRate, catchupRate, telemetry);
            string decoder = telemetry is null ? ffmpeg : Path.Combine(AppContext.BaseDirectory, "decoder", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            Input = Launch(decoder, decode, "DVD decode/subtitles/audio", true);
            transfers.Add(renderer is not null ? renderer.RunAsync(Input.StandardOutput.BaseStream, encoder.StandardInput.BaseStream, lifetime.Token)
                : RelayVideo(Input, encoder, lifetime.Token));
            monitor = Monitor();
            Console.Error.WriteLine($"DVD encoding: filter={filterId}; transport={(filtered ? "RGBA/PCM" : "NUT")}; encoder={encoding.Encoder}; processes={string.Join(',', ProcessIds)}.");
        }
        catch { Dispose(); throw; }
    }

    private static List<string> EncoderArguments(DvdEncodingPlan encoding, int width, int height,
        bool filtered, bool hasAudio, string? audioInput, CheckpointTelemetry? telemetry)
    {
        var encode = DvdFfmpegArguments.Global();
        encode.AddRange(encoding.DeviceArguments);
        if (filtered) encode.AddRange(["-thread_queue_size", "8", "-f", "rawvideo", "-pixel_format", "rgba", "-video_size", $"{width}x{height}",
            "-framerate", "30000/1001", "-probesize", "32", "-i", "pipe:0"]);
        else encode.AddRange(["-f", "nut", "-i", "pipe:0"]);
        if (hasAudio && filtered) encode.AddRange(["-thread_queue_size", "64", "-f", "s16le", "-ar", "48000", "-ac", "2", "-probesize", "32", "-i", audioInput!]);
        encode.AddRange(["-map", "0:v:0"]);
        if (hasAudio) encode.AddRange(["-map", filtered ? "1:a:0" : "0:a:0?"]); else encode.Add("-an");
        encode.AddRange(["-vf", (filtered ? "setsar=1," : "") + "format=yuv420p" + encoding.FilterSuffix]);
        if (telemetry is not null) encode.AddRange(["-stats_mux_pre:v:0", telemetry.Output, "-stats_mux_pre_fmt:v:0", "{n} {ni} {tb} {pts}"]);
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

    private static async Task RelayVideo(Process decoder, Process encoder, CancellationToken token)
    {
        await decoder.StandardOutput.BaseStream.CopyToAsync(encoder.StandardInput.BaseStream, token);
        encoder.StandardInput.Close();
    }

    private TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(1); listeners.Add(listener); return listener;
    }
    private static string Address(TcpListener listener) => $"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    private static async Task RelayAudio(TcpListener source, TcpListener destination, CancellationToken token)
    {
        using var input = await source.AcceptTcpClientAsync(token);
        using var output = await destination.AcceptTcpClientAsync(token);
        source.Stop(); destination.Stop();
        await input.GetStream().CopyToAsync(output.GetStream(), token);
        output.Client.Shutdown(SocketShutdown.Send);
    }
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
