using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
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
    private SlangPresetCycle? cycle;
    private Task monitor = Task.CompletedTask;
    private string? failure;
    private int disposed;
    internal long RenderedFrames => cycle?.RenderedFrames ?? 0;
    public Process Input { get; private set; } = null!;
    public bool Healthy => failure is null && (cycle?.Healthy ?? true) && children.All(p => !p.HasExited || p.ExitCode == 0);
    internal int[] ProcessIds => children.Select(p => p.Id).Concat(cycle?.ProcessIds ?? []).ToArray();

    public SlangPlaybackPipeline(string ffmpeg, string directory, int audio, int format,
        DvdSubpicture? subpicture, DvdEncodingPlan encoding, int width, CancellationToken token, bool cyclePresets = false, bool paceInput = true, string? filterId = null, Action<string, double>? applied = null,
        int height = 1080, double readRate = 1, double catchupRate = 1)
    {
        this.directory = directory;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            string runtime = Path.Combine(AppContext.BaseDirectory, "slangfx");
            string executable = Path.Combine(runtime, OperatingSystem.IsWindows() ? "slangfx.exe" : "slangfx");
            string preset = Path.Combine(runtime, "newpixie", "newpixie-crt.slangp");
            if (!File.Exists(executable) || !File.Exists(preset))
                throw new IOException("NewPixie POC runtime or preset is missing from dvdnav/slangfx.");
            bool hasAudio = audio >= 0 && format != 65535;
            string? audioOutput = null, audioInput = null;
            if (hasAudio)
            {
                var fromDecoder = Listen(); var toEncoder = Listen();
                audioOutput = Address(fromDecoder); audioInput = Address(toEncoder);
                transfers.Add(RelayAudio(fromDecoder, toEncoder, lifetime.Token));
            }

            // Reuse the established HLS/encoder options, but keep hardware upload at the final encoder.
            var standard = DvdTranscoder.EncoderArguments(audio, format, subpicture, encoding).ToList();
            int codec = standard.IndexOf("-c:v");
            var encode = new List<string> { "-hide_banner", "-loglevel", "warning", "-nostdin", "-y" };
            encode.AddRange(encoding.DeviceArguments);
            encode.AddRange(["-thread_queue_size", "8", "-f", "rawvideo", "-pixel_format", "rgba", "-video_size", $"{width}x{height}",
                "-framerate", "30000/1001", "-probesize", "32", "-i", "pipe:0"]);
            if (hasAudio) encode.AddRange(["-thread_queue_size", "64", "-f", "s16le", "-ar", "48000", "-ac", "2", "-probesize", "32", "-i", audioInput!]);
            encode.AddRange(["-map", "0:v:0"]);
            if (hasAudio) encode.AddRange(["-map", "1:a:0"]); else encode.Add("-an");
            encode.AddRange(["-vf", "setsar=1,format=yuv420p" + encoding.FilterSuffix]);
            encode.AddRange(standard.Skip(codec));
            var encoder = Launch(ffmpeg, encode, "Slang encode/HLS", false);
            Process? shader = null;
            if (cyclePresets || filterId is not null) cycle = new SlangPresetCycle(executable, runtime, directory, width, filterId ?? "newpixie", timedCycle: filterId is null, applied: applied, height: height);
            else shader = Launch(executable, ["--preset", preset, "--width", width.ToString(), "--height", height.ToString()], "NewPixie shader", true);

            // Decode once; subtitles are composited before the effect. CFR and PCM share FFmpeg's
            // rebased input timeline. The raw frame transport cannot carry source PTS itself.
            var decodeStandard = DvdTranscoder.EncoderArguments(audio, format, subpicture, DvdEncodingPlan.Software()).ToList();
            var decode = decodeStandard.Take(decodeStandard.IndexOf("-map")).ToList();
            decode[decode.IndexOf("-readrate") + 1] = readRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            decode[decode.IndexOf("-readrate_catchup") + 1] = catchupRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!paceInput) // Offline integration checks only; normal playback retains read-rate pacing.
                foreach (string option in new[] { "-readrate", "-readrate_initial_burst", "-readrate_catchup" })
                { int position = decode.IndexOf(option); decode.RemoveRange(position, 2); }
            string graph = "[0:v:0]bwdif=mode=send_frame[dvdBase];[dvdBase]"
                + (subpicture is null ? "null" : $"[0:i:0x{0x20 + subpicture.Stream:x}]overlay=eof_action=pass:repeatlast=0")
                + $",scale={width}:{height}:flags=lanczos,setsar=1,fps=30000/1001:start_time=0,format=rgba[frames]";
            decode.AddRange(["-filter_complex", graph, "-map", "[frames]", "-an", "-sn", "-dn", "-c:v", "rawvideo", "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"]);
            if (hasAudio)
            {
                int id = format switch { 0 => 0x80, 2 or 3 => 0xc0, 4 => 0xa0, 6 => 0x88, _ => throw new IOException("Unsupported DVD audio format.") };
                decode.AddRange(["-map", $"0:i:0x{id + audio:x}?", "-vn", "-sn", "-dn", "-af", "aresample=async=1000:first_pts=0",
                    "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2", "-f", "s16le", audioOutput!]);
            }
            Input = Launch(ffmpeg, decode, "Slang decode/subtitles/audio", true);
            if (cycle is not null) transfers.Add(cycle.RunAsync(Input.StandardOutput.BaseStream, encoder.StandardInput.BaseStream, lifetime.Token));
            else
            {
                transfers.Add(RelayFrames(Input.StandardOutput.BaseStream, shader!.StandardInput.BaseStream, lifetime.Token));
                transfers.Add(RelayFrames(shader.StandardOutput.BaseStream, encoder.StandardInput.BaseStream, lifetime.Token));
            }
            monitor = Monitor();
            Console.Error.WriteLine($"DVD encoding: {(filterId ?? (cyclePresets ? "15-second experimental preset cycle" : "NewPixie"))} Slang enabled; {width}x{height} at 30000/1001 fps; encoder={encoding.Encoder}; processes={string.Join(',', ProcessIds)}.");
        }
        catch { Dispose(); throw; }
    }

    internal void SelectFilter(string id) => (cycle ?? throw new InvalidOperationException("Selectable renderer unavailable.")).Select(id);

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
    private static async Task RelayFrames(Stream source, Stream destination, CancellationToken token)
    {
        // Two frames of lookahead prevent audio probing from deadlocking the video pipes.
        // Bounded buffers retain backpressure; never spool a title into RAM or onto disk.
        var queue = Channel.CreateBounded<(byte[] Buffer, int Count)>(new BoundedChannelOptions(16) { SingleReader = true, SingleWriter = true });
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(token);
        var producer = Produce();
        try
        {
            await foreach (var bytes in queue.Reader.ReadAllAsync(relay.Token))
                try { await destination.WriteAsync(bytes.Buffer.AsMemory(0, bytes.Count), relay.Token); }
                finally { ArrayPool<byte>.Shared.Return(bytes.Buffer); }
            destination.Close();
        }
        finally
        {
            relay.Cancel(); await producer;
            while (queue.Reader.TryRead(out var pending)) ArrayPool<byte>.Shared.Return(pending.Buffer);
        }
        async Task Produce()
        {
            try
            {
                while (true)
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
                    bool queued = false;
                    try
                    {
                        int count = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: relay.Token);
                        if (count == 0) break;
                        await queue.Writer.WriteAsync((buffer, count), relay.Token); queued = true;
                    }
                    finally { if (!queued) ArrayPool<byte>.Shared.Return(buffer); }
                }
                queue.Writer.TryComplete();
            }
            catch (Exception e) { queue.Writer.TryComplete(e); }
        }
    }
    private Process Launch(string executable, IEnumerable<string> arguments, string purpose, bool stdout)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = stdout };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        DvdEncodingLog.Command(Console.Error.WriteLine, purpose, start);
        var process = Process.Start(start) ?? throw new IOException(purpose + " did not start.");
        children.Add(process); diagnostics.Add(PlaybackProcessDiagnostics.Capture(process, purpose)); return process;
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
        cycle?.Stop();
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
        cycle?.Dispose();
        foreach (var child in children) child.Dispose();
        if (monitor.IsCompleted) lifetime.Dispose();
        else _ = monitor.ContinueWith(_ => lifetime.Dispose(), TaskScheduler.Default);
    }
}
