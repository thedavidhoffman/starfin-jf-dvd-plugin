using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Starfin.Dvd;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Configuration;

public sealed record DvdVideoFilterCapability(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("checkedAtUtc"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? CheckedAtUtc);

/// <summary>One background render probe, shared by discovery and playback admission.</summary>
public sealed class DvdFilterCapabilities : IHostedService, IDisposable
{
    private readonly object gate = new();
    private readonly Func<CancellationToken, Task<FilterProbeResult>> probe;
    private readonly Action<string> log;
    private readonly TimeProvider clock;
    private readonly CancellationTokenSource stopping;
    private Task? pending;
    private int disposed;
    private DvdVideoFilterCapability status = Checking();

    public DvdFilterCapabilities(OperationLog log, IHostApplicationLifetime lifetime)
        : this(FilterRenderProbe.RunAsync, message => log.Write("INFO", message), TimeProvider.System, lifetime.ApplicationStopping) { }

    internal DvdFilterCapabilities(Func<CancellationToken, Task<FilterProbeResult>> probe, Action<string> log,
        TimeProvider clock, CancellationToken cancellation = default)
    {
        this.probe = probe; this.log = log; this.clock = clock;
        stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    }

    private static DvdVideoFilterCapability Checking() => new("checking", "Checking video filter support.", null);

    public DvdVideoFilterCapability GetStatus()
    {
        lock (gate)
        {
            if (stopping.IsCancellationRequested) return new("unavailable", "Jellyfin is stopping.", status.CheckedAtUtc);
            if (pending is { IsCompleted: false } || status.State == "available") return status;
            if (status.CheckedAtUtc is { } checkedAt && clock.GetUtcNow() - checkedAt < TimeSpan.FromMinutes(5)) return status;
            status = Checking();
            pending = Task.Run(CheckAsync);
            return status;
        }
    }

    private async Task CheckAsync()
    {
        var watch = Stopwatch.StartNew();
        FilterProbeResult result;
        try { result = await probe(stopping.Token); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
        catch (Exception e) { result = new(false, "Video filter detection failed. Check the server log.", e.ToString()); }
        if (stopping.IsCancellationRequested) return;
        lock (gate) status = new(result.Available ? "available" : "unavailable", result.Message, clock.GetUtcNow());
        log($"DVD filter capability: {(result.Available ? "available" : "unavailable")}; elapsedMs={watch.ElapsedMilliseconds}; {result.Diagnostic}");
    }

    public Task StartAsync(CancellationToken cancellationToken) { GetStatus(); return Task.CompletedTask; }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        stopping.Cancel();
        Task? task; lock (gate) task = pending;
        if (task is not null) await task.WaitAsync(cancellationToken);
    }
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) { stopping.Cancel(); stopping.Dispose(); } }
}

internal sealed record FilterProbeResult(bool Available, string Message, string Diagnostic);

internal static class FilterRenderProbe
{
    internal const int FrameBytes = 320 * 240 * 4;
    public static Task<FilterProbeResult> RunAsync(CancellationToken token)
    {
        string runtime = Path.Combine(Path.GetDirectoryName(typeof(FilterRenderProbe).Assembly.Location)!, "dvdnav", "slangfx");
        return RunRuntimeAsync(runtime, token);
    }

    internal static Task<FilterProbeResult> RunRuntimeAsync(string runtime, CancellationToken token)
    {
        return RunAsync(Path.Combine(runtime, OperatingSystem.IsWindows() ? "slangfx.exe" : "slangfx"),
            Path.Combine(runtime, DvdFilterCatalog.Get("grain").Path), token);
    }

    internal static Task<FilterProbeResult> RunAsync(string executable, string preset, CancellationToken token)
    {
        if (!File.Exists(executable) || !File.Exists(preset))
            return Task.FromResult(new FilterProbeResult(false, "Video filter runtime is missing. Install the complete plugin package.", $"Missing runtime or preset: {executable}; {preset}"));
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (string argument in new[] { "--preset", preset, "--width", "320", "--height", "240" }) start.ArgumentList.Add(argument);
        return RunProcessAsync(start, token, TimeSpan.FromSeconds(10));
    }

    internal static async Task<FilterProbeResult> RunProcessAsync(ProcessStartInfo start, CancellationToken token, TimeSpan timeout)
    {
        start.UseShellExecute = false; start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        using var process = new Process { StartInfo = start };
        Task<long>? output = null; Task<string>? errors = null; Task? input = null;
        var stderr = new StringBuilder();
        string? failure = null;
        bool started = false;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new IOException("Renderer did not start.");
            output = ReadOutput(); errors = ReadErrors(); input = WriteInput();
            await Task.WhenAll(input, output, errors, process.WaitForExitAsync(deadline.Token)).WaitAsync(deadline.Token);
            if (process.ExitCode != 0 || output.Result != 2 * FrameBytes)
                failure = $"exitCode={process.ExitCode}; outputBytes={output.Result}; expectedBytes={2 * FrameBytes}";
        }
        catch (OperationCanceledException) { failure = token.IsCancellationRequested ? "Server shutdown cancelled probe." : "Probe timed out."; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { failure = e.Message; }
        finally
        {
            deadline.Cancel();
            if (started)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { failure ??= e.Message; }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (TimeoutException) { failure ??= "Renderer did not exit after termination."; }
                // All pipe operations observe the deadline, including inherited child handles.
                try { await Task.WhenAll(new Task?[] { input, output, errors }.OfType<Task>()); }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { failure ??= e.Message; }
            }
        }
        token.ThrowIfCancellationRequested();
        string diagnostic = errors is { IsCompletedSuccessfully: true } ? errors.Result : stderr.ToString();
        string message = failure is null ? "Video filters are available."
            : failure == "Probe timed out." ? "Video filter detection timed out. Check the server log."
            : diagnostic.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ? "Video filters are unavailable because the renderer could not initialize Vulkan."
            : "The video filter renderer could not complete its rendering test. Check the server log.";
        return new(failure is null, message, $"executable={start.FileName}; {failure ?? "Rendered two 320x240 frames successfully."}; stderr={diagnostic}");

        async Task WriteInput()
        {
            var frame = new byte[FrameBytes];
            for (int i = 0; i < frame.Length; i += 4) { frame[i] = (byte)(i / 4 % 256); frame[i + 1] = 96; frame[i + 2] = 160; frame[i + 3] = 255; }
            await process.StandardInput.BaseStream.WriteAsync(frame, deadline.Token);
            await process.StandardInput.BaseStream.WriteAsync(frame, deadline.Token);
            process.StandardInput.Close();
        }
        async Task<long> ReadOutput()
        {
            byte[] buffer = new byte[8192]; long length = 0; int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer, deadline.Token)) > 0) length += count;
            return length;
        }
        async Task<string> ReadErrors()
        {
            char[] buffer = new char[1024]; int count;
            while ((count = await process.StandardError.ReadAsync(buffer, deadline.Token)) > 0)
            {
                stderr.Append(buffer, 0, count);
                if (stderr.Length > 3000) stderr.Remove(0, stderr.Length - 3000);
            }
            return stderr.ToString();
        }
    }
}
