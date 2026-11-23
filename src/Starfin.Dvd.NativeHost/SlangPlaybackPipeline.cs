using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Starfin.Dvd;

/// <summary>Slang transport. Owns all three processes and bounded pipe relays.</summary>
sealed class SlangPlaybackPipeline : IDisposable
{
    private readonly CancellationTokenSource lifetime;
    private readonly List<Process> children = [];
    private readonly List<Task<string>> diagnostics = [];
    private readonly List<Task> transfers = [];
    private readonly List<TcpListener> listeners = [];
    private readonly string directory;
    private SlangRenderer? renderer;
    private Task monitor = Task.CompletedTask;
    private string? failure;
    private int disposed;
    internal long RenderedFrames => renderer?.RenderedFrames ?? 0;
    public Process Input { get; private set; } = null!;
    public bool Healthy => failure is null && (renderer?.Healthy ?? true) && children.All(p => !p.HasExited || p.ExitCode == 0);
    internal int[] ProcessIds => children.Select(p => p.Id).Concat(renderer?.ProcessIds ?? []).ToArray();

    public SlangPlaybackPipeline(string ffmpeg, string directory, int audio, int format,
        DvdSubpicture? subpicture, DvdEncodingPlan encoding, int width, CancellationToken token, bool paceInput = true, string filterId = "newpixie", Action<string, double>? applied = null,
        int height = 720, double readRate = 1, double catchupRate = 1, DvdTitleTimeline? titleTimeline = null)
    {
        this.directory = directory;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            string runtime = Path.Combine(AppContext.BaseDirectory, "slangfx");
            string executable = Path.Combine(runtime, OperatingSystem.IsWindows() ? "slangfx.exe" : "slangfx");
            if (!File.Exists(executable)) throw new IOException("Slang runtime is missing from dvdnav/slangfx.");
            bool hasAudio = audio >= 0 && format != 65535;
            string? audioOutput = null, audioInput = null;
            if (hasAudio)
            {
                var fromDecoder = Listen(); var toEncoder = Listen();
                audioOutput = Address(fromDecoder); audioInput = Address(toEncoder);
                transfers.Add(RelayAudio(fromDecoder, toEncoder, lifetime.Token));
            }

            var encode = DvdFfmpegArguments.Global();
            encode.AddRange(encoding.DeviceArguments);
            encode.AddRange(["-thread_queue_size", "8", "-f", "rawvideo", "-pixel_format", "rgba", "-video_size", $"{width}x{height}",
                "-framerate", "30000/1001", "-probesize", "32", "-i", "pipe:0"]);
            if (hasAudio) encode.AddRange(["-thread_queue_size", "64", "-f", "s16le", "-ar", "48000", "-ac", "2", "-probesize", "32", "-i", audioInput!]);
            encode.AddRange(["-map", "0:v:0"]);
            if (hasAudio) encode.AddRange(["-map", "1:a:0"]); else encode.Add("-an");
            encode.AddRange(["-vf", "setsar=1,format=yuv420p" + encoding.FilterSuffix]);
            encode.AddRange(DvdFfmpegArguments.EncodeHls(encoding));
            var encoder = Launch(ffmpeg, encode, "Slang encode/HLS", false);
            renderer = new SlangRenderer(executable, runtime, directory, width, filterId, applied: applied, height: height);
            // Raw frames carry no PTS: CFR video and PCM audio must share the decoder's
            // rebased timeline. Subtitle composition precedes the selected effect.
            var decode = DvdFfmpegArguments.Global(titleTimeline is not null);
            decode.AddRange(DvdFfmpegArguments.Input(subpicture, paceInput, readRate, catchupRate));
            string graph = DvdFfmpegArguments.VideoGraph(subpicture,
                $",scale={width}:{height}:flags=lanczos,setsar=1,fps=30000/1001:start_time=0,format=rgba", titleTimeline is null ? "frames" : "timelineNormalized", titleTimeline is not null);
            if (titleTimeline is not null) graph += DvdTitleTimeline.NormalizedProbe;
            decode.AddRange(["-filter_complex", graph, "-map", "[frames]", "-an", "-sn", "-dn", "-c:v", "rawvideo", "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"]);
            if (hasAudio)
            {
                decode.AddRange(["-map", DvdFfmpegArguments.AudioMap(audio, format)!, "-vn", "-sn", "-dn", "-af", "aresample=async=1000:first_pts=0",
                    "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2", "-f", "s16le", audioOutput!]);
            }
            Input = Launch(ffmpeg, decode, "Slang decode/subtitles/audio", true, titleTimeline?.BeginEncoder());
            transfers.Add(renderer.RunAsync(Input.StandardOutput.BaseStream, encoder.StandardInput.BaseStream, lifetime.Token));
            monitor = Monitor();
            Console.Error.WriteLine($"DVD encoding: {filterId} Slang enabled; {width}x{height} at 30000/1001 fps; encoder={encoding.Encoder}; processes={string.Join(',', ProcessIds)}.");
        }
        catch { Dispose(); throw; }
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
    private Process Launch(string executable, IEnumerable<string> arguments, string purpose, bool stdout, Action<string>? observe = null)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = stdout };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        DvdEncodingLog.Command(Console.Error.WriteLine, purpose, start);
        var process = Process.Start(start) ?? throw new IOException(purpose + " did not start.");
        children.Add(process); diagnostics.Add(PlaybackProcessDiagnostics.Capture(process, purpose, observe)); return process;
    }
    private async Task Monitor()
    {
        try
        {
            var pending = children.Select(async child =>
            {
                await child.WaitForExitAsync(lifetime.Token);
                if (child.ExitCode != 0) throw new IOException($"{Path.GetFileName(child.StartInfo.FileName)} exited {child.ExitCode}.");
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
            if (!lifetime.IsCancellationRequested) { failure = e.Message; Console.Error.WriteLine("DVD encoding: Slang pipeline failed: " + failure); }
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
            throw new IOException("Slang playback failed: " + failure + "\n" + string.Join("\n", logs));
    }
    public void ThrowIfFailed()
    {
        if (!Healthy) throw new IOException("Slang pipeline stopped: " + failure);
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
