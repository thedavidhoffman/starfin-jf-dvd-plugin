using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Starfin.Dvd;

/// <summary>One fixed shader per playback stream, with bounded frame transport and process ownership.</summary>
sealed class SlangRenderer : IDisposable
{
    private readonly object gate = new();
    private readonly string executable, runtime, directory;
    private readonly int width, height, frameBytes;
    private Process? active;
    private Task<string>? errors;
    private bool stopped;
    private bool completed;
    private long renderStarted;
    private readonly string filterId;
    private string current = "";
    private long outputFrames;
    internal long RenderedFrames => Interlocked.Read(ref outputFrames);
    private readonly Action<string, double>? applied;
    internal int[] ProcessIds { get { lock (gate) return active is null ? [] : [active.Id]; } }
    internal bool Healthy { get { lock (gate) return completed || !stopped && (active is null || !active.HasExited || active.ExitCode == 0); } }

    public SlangRenderer(string executable, string runtime, string directory, int width, string filterId, Action<string, double>? applied = null, int height = 720)
    {
        this.filterId = filterId; this.applied = applied;
        DvdFilterCatalog.Get(filterId);
        this.executable = executable; this.runtime = runtime; this.directory = directory; this.width = width;
        this.height = height;
        frameBytes = checked(width * height * 4);
        var preset = DvdFilterCatalog.Get(filterId);
        if (!File.Exists(Path.Combine(runtime, preset.Path))) throw new IOException("Missing Slang preset: " + preset.Name);
        try { Start(); } catch { Dispose(); throw; }
    }
    private void Start()
    {
        lock (gate)
        {
            if (stopped) throw new OperationCanceledException("Slang renderer stopped.");
            renderStarted = Stopwatch.GetTimestamp();
            var preset = DvdFilterCatalog.Get(filterId);
            current = preset.Name;
            var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "--preset", Path.Combine(runtime, preset.Path), "--width", width.ToString(CultureInfo.InvariantCulture), "--height", height.ToString(CultureInfo.InvariantCulture) }) start.ArgumentList.Add(arg);
            if (preset.Parameters is not null) { start.ArgumentList.Add("--params"); start.ArgumentList.Add(preset.Parameters); }
            DvdEncodingLog.Command(Console.Error.WriteLine, "Slang preset " + preset.Name, start);
            active = Process.Start(start) ?? throw new IOException("Slang renderer did not start.");
            errors = PlaybackProcessDiagnostics.Capture(active, "Slang preset " + preset.Name);
            Console.Error.WriteLine($"DVD encoding: Slang preset={preset.Name}; frame={outputFrames}; videoSeconds={outputFrames * 1001d / 30000:0.000}; pid={active.Id}.");
            Record(new { state = "started", preset = preset.Name, frame = outputFrames, pid = active.Id });
        }
    }
    private void Record(object value) => File.AppendAllText(Path.Combine(directory, "slang-renderer.jsonl"), JsonSerializer.Serialize(value) + "\n");

    public async Task RunAsync(Stream source, Stream destination, CancellationToken token)
    {
        // Read ahead by three complete frames so audio probing cannot block video startup.
        var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(3) { SingleReader = true, SingleWriter = true });
        using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
        var producer = Produce();
        byte[]? carry = null;
        try
        {
            if (await queue.Reader.WaitToReadAsync(run.Token))
            {
                carry ??= await queue.Reader.ReadAsync(run.Token);
                Process shader;
                lock (gate) shader = active ?? throw new IOException("Slang renderer disappeared.");
                int sent = 0, received = 0;
                using var stage = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                using var stop = stage.Token.Register(() => Kill(shader));
                var writer = Write(); var reader = Read(); var watcher = Watch();
                try
                {
                    var pending = new List<Task> { writer, reader, watcher };
                    while (pending.Count > 0)
                    {
                        var completed = await Task.WhenAny(pending);
                        await completed; pending.Remove(completed);
                    }
                    if (received != sent) throw new IOException($"Slang renderer frame mismatch: sent={sent}, received={received}.");
                    double elapsedSeconds = Stopwatch.GetElapsedTime(renderStarted).TotalSeconds;
                    double videoSeconds = received * 1001d / 30000;
                    double fps = received / elapsedSeconds;
                    double speed = videoSeconds / elapsedSeconds;
                    Console.Error.WriteLine(FormattableString.Invariant($"DVD encoding: Slang completed preset={current}; frames={received}; elapsedSeconds={elapsedSeconds:0.000}; pipelineFps={fps:0.00}; realtimeRatio={speed:0.00}; includes startup, input pacing and encoder backpressure."));
                    Record(new { state = "completed", preset = current, firstFrame = outputFrames - received, sent, received, elapsedSeconds, videoSeconds, pipelineFps = fps, realtimeRatio = speed });
                }
                finally
                {
                    stage.Cancel();
                    try { await Task.WhenAll(writer, reader, watcher); } catch (Exception) { /* Preserve the original failure. */ }
                    await Retire();
                }

                async Task Write()
                {
                    while (true)
                    {
                        if (carry is null)
                        {
                            if (!await queue.Reader.WaitToReadAsync(stage.Token)) break;
                            carry = await queue.Reader.ReadAsync(stage.Token);
                        }
                        await shader.StandardInput.BaseStream.WriteAsync(carry.AsMemory(0, frameBytes), stage.Token);
                        ArrayPool<byte>.Shared.Return(carry); carry = null; sent++;
                    }
                    shader.StandardInput.Close();
                }
                async Task Read()
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(frameBytes);
                    try
                    {
                        int count;
                        while ((count = await shader.StandardOutput.BaseStream.ReadAtLeastAsync(buffer.AsMemory(0, frameBytes), frameBytes, false, stage.Token)) > 0)
                        {
                            if (count != frameBytes) throw new IOException("Slang returned a truncated frame.");
                            await destination.WriteAsync(buffer.AsMemory(0, frameBytes), stage.Token);
                            if (received == 0) applied?.Invoke(current, outputFrames * 1001d / 30000);
                            received++; outputFrames++;
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }
                async Task Watch()
                {
                    await shader.WaitForExitAsync(stage.Token);
                    if (shader.ExitCode != 0) throw new IOException($"Slang preset {current} exited {shader.ExitCode}.");
                }
            }
            destination.Close();
            lock (gate) completed = true;
        }
        finally
        {
            run.Cancel(); Stop(); await producer;
            if (carry is not null) ArrayPool<byte>.Shared.Return(carry);
            while (queue.Reader.TryRead(out var bytes)) ArrayPool<byte>.Shared.Return(bytes);
            await Retire();
        }
        async Task Produce()
        {
            try
            {
                while (true)
                {
                    byte[] bytes = ArrayPool<byte>.Shared.Rent(frameBytes); bool queued = false;
                    try
                    {
                        int count = await source.ReadAtLeastAsync(bytes.AsMemory(0, frameBytes), frameBytes, false, run.Token);
                        if (count == 0) break;
                        if (count != frameBytes) throw new IOException("DVD decoder returned a truncated frame.");
                        await queue.Writer.WriteAsync(bytes, run.Token); queued = true;
                    }
                    finally { if (!queued) ArrayPool<byte>.Shared.Return(bytes); }
                }
                queue.Writer.TryComplete();
            }
            catch (Exception e) { queue.Writer.TryComplete(e); }
        }
    }
    private async Task Retire()
    {
        Process? process; Task<string>? diagnostic;
        lock (gate) { process = active; diagnostic = errors; active = null; errors = null; }
        if (process is null) return;
        Kill(process);
        try
        {
            await process.WaitForExitAsync();
            File.AppendAllText(Path.Combine(directory, "slang-renderer.log"), $"\n--- pid {process.Id} ---\n" + await diagnostic!);
        }
        finally { process.Dispose(); }
    }
    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    public void Stop() { lock (gate) { stopped = true; if (active is not null) Kill(active); } }
    public void Dispose() { Stop(); Retire().GetAwaiter().GetResult(); }
}
