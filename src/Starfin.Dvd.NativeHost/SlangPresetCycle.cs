using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Starfin.Dvd;

/// <summary>Frame-aligned shader replacement; the DVD decoder, audio, and HLS encoder stay alive.</summary>
sealed class SlangPresetCycle : IDisposable
{
    internal const int SecondsPerPreset = 15;
    internal static readonly DvdFilterPreset[] Presets = DvdFilterCatalog.Presets;
    internal static long Boundary(long slot) => checked((slot * SecondsPerPreset * 30000 + 1000) / 1001);
    internal static int Index(long frame) => (int)(frame * 1001 / (SecondsPerPreset * 30000L) % Presets.Length);
    private readonly object gate = new();
    private readonly string executable, runtime, directory;
    private readonly int width, height, frameBytes;
    private Process? active;
    private Task<string>? errors;
    private bool stopped;
    private bool completed;
    private long slotStarted;
    private readonly bool timedCycle;
    private string desired;
    private string current = "";
    private long outputFrames;
    internal long RenderedFrames => Interlocked.Read(ref outputFrames);
    private readonly Action<string, double>? applied;
    internal void Select(string id) { DvdFilterCatalog.Get(id); Volatile.Write(ref desired, id); }
    internal int[] ProcessIds { get { lock (gate) return active is null ? [] : [active.Id]; } }
    internal bool Healthy { get { lock (gate) return completed || !stopped && (active is null || !active.HasExited || active.ExitCode == 0); } }

    public SlangPresetCycle(string executable, string runtime, string directory, int width, string filterId = "newpixie", bool timedCycle = true, Action<string, double>? applied = null, int height = 1080)
    {
        this.timedCycle = timedCycle; this.desired = filterId; this.applied = applied;
        DvdFilterCatalog.Get(filterId);
        this.executable = executable; this.runtime = runtime; this.directory = directory; this.width = width;
        this.height = height;
        frameBytes = checked(width * height * 4);
        foreach (var preset in Presets)
            if (!File.Exists(Path.Combine(runtime, preset.Path))) throw new IOException("Missing Slang cycle preset: " + preset.Name);
        try { Start(0); } catch { Dispose(); throw; }
    }
    private void Start(long slot)
    {
        lock (gate)
        {
            if (stopped) throw new OperationCanceledException("Slang cycle stopped.");
            slotStarted = Stopwatch.GetTimestamp();
            var preset = timedCycle ? Presets[slot % Presets.Length] : DvdFilterCatalog.Get(Volatile.Read(ref desired));
            current = preset.Name;
            var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "--preset", Path.Combine(runtime, preset.Path), "--width", width.ToString(CultureInfo.InvariantCulture), "--height", height.ToString(CultureInfo.InvariantCulture) }) start.ArgumentList.Add(arg);
            if (preset.Parameters is not null) { start.ArgumentList.Add("--params"); start.ArgumentList.Add(preset.Parameters); }
            DvdEncodingLog.Command(Console.Error.WriteLine, "Slang preset " + preset.Name, start);
            active = Process.Start(start) ?? throw new IOException("Slang cycle renderer did not start.");
            errors = PlaybackProcessDiagnostics.Capture(active, "Slang preset " + preset.Name);
            Console.Error.WriteLine($"DVD encoding: Slang preset={preset.Name}; slot={slot}; frame={outputFrames}; videoSeconds={outputFrames * 1001d / 30000:0.000}; pid={active.Id}.");
            Record(new { state = "started", slot, preset = preset.Name, frame = outputFrames, pid = active.Id });
        }
    }
    private void Record(object value) => File.AppendAllText(Path.Combine(directory, "slang-cycle.jsonl"), JsonSerializer.Serialize(value) + "\n");

    public async Task RunAsync(Stream source, Stream destination, CancellationToken token)
    {
        // Read ahead by three complete frames so audio probing cannot block video startup.
        var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(3) { SingleReader = true, SingleWriter = true });
        using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
        var producer = Produce();
        long slot = 0;
        byte[]? carry = null;
        try
        {
            while (carry is not null || await queue.Reader.WaitToReadAsync(run.Token))
            {
                carry ??= await queue.Reader.ReadAsync(run.Token);
                if (slot > 0) Start(slot);
                Process shader;
                lock (gate) shader = active ?? throw new IOException("Slang renderer disappeared.");
                int sent = 0, received = 0;
                using var stage = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                using var stop = stage.Token.Register(() => Kill(shader));
                long limit = timedCycle ? Boundary(slot + 1) - Boundary(slot) : long.MaxValue;
                var writer = Write(); var reader = Read(); var watcher = Watch();
                try
                {
                    var pending = new List<Task> { writer, reader, watcher };
                    while (pending.Count > 0)
                    {
                        var completed = await Task.WhenAny(pending);
                        await completed; pending.Remove(completed);
                    }
                    if (received != sent) throw new IOException($"Slang cycle frame mismatch: sent={sent}, received={received}.");
                    double elapsedSeconds = Stopwatch.GetElapsedTime(slotStarted).TotalSeconds;
                    double videoSeconds = received * 1001d / 30000;
                    double fps = received / elapsedSeconds;
                    double speed = videoSeconds / elapsedSeconds;
                    Console.Error.WriteLine(FormattableString.Invariant($"DVD encoding: Slang completed preset={current}; frames={received}; elapsedSeconds={elapsedSeconds:0.000}; pipelineFps={fps:0.00}; realtimeRatio={speed:0.00}; includes startup, input pacing and encoder backpressure."));
                    Record(new { state = "completed", slot, preset = current, firstFrame = outputFrames - received, sent, received, elapsedSeconds, videoSeconds, pipelineFps = fps, realtimeRatio = speed });
                }
                finally
                {
                    stage.Cancel();
                    try { await Task.WhenAll(writer, reader, watcher); } catch (Exception) { /* Preserve the original failure. */ }
                    await Retire();
                }
                slot++;

                async Task Write()
                {
                    while (sent < limit)
                    {
                        if (!timedCycle && current != Volatile.Read(ref desired)) break;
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
            File.AppendAllText(Path.Combine(directory, "slang-cycle.log"), $"\n--- pid {process.Id} ---\n" + await diagnostic!);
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
