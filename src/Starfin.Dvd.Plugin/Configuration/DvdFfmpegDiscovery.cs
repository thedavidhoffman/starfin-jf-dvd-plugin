using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;

namespace Starfin.Dvd.Plugin.Configuration;

public sealed record DvdReaderStatus(string State, string? Path, string Message);

/// <summary>Bounded, cached capability discovery; never downloads or installs software.</summary>
public sealed class DvdFfmpegDiscovery(IMediaEncoder encoder, IHostApplicationLifetime lifetime)
{
    private readonly object _gate = new();
    private Task<DvdReaderStatus>? _pending;
    private DateTimeOffset _expires;
    private DvdReaderStatus? _lastReady;
    private DvdReaderStatus WhileChecking() => _lastReady is { Path: not null } ready && File.Exists(ready.Path) ? ready : Checking();

    public void Invalidate()
    {
        lock (_gate) _expires = DateTimeOffset.MinValue;
    }

    public DvdReaderStatus GetStatus()
    {
        lock (_gate)
        {
            // Preserve a successful completed probe even if nobody read it before expiry.
            if (_pending is { IsCompletedSuccessfully: true } && _pending.Result.State == "ready"
                && File.Exists(_pending.Result.Path)) _lastReady = _pending.Result;
            else if (_pending is { IsCompleted: true }) _lastReady = null;
            // Only one detection job at a time.
            if (_pending is { IsCompleted: false }) return WhileChecking();
            if (_pending is { IsCompletedSuccessfully: true } && DateTimeOffset.UtcNow < _expires
                && (_pending.Result.Path is null || File.Exists(_pending.Result.Path)))
            {
                if (_pending.Result.State == "ready") _lastReady = _pending.Result;
                else _lastReady = null;
                return _pending.Result;
            }
            if (lifetime.ApplicationStopping.IsCancellationRequested)
                return new("unavailable", null, "Jellyfin is stopping.");
            _expires = DateTimeOffset.UtcNow.AddMinutes(5);
            _pending = Task.Run(DetectAsync);
            return WhileChecking();
        }
    }

    public async Task<DvdReaderStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var status = GetStatus();
            if (status.State != "checking") return status;
            Task<DvdReaderStatus>? task;
            lock (_gate) task = _pending;
            if (task is not null) await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static DvdReaderStatus Checking() => new("checking", null, "Checking for a DVD-capable video processor…");

    private IEnumerable<string> Candidates()
    {
        if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) && RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            string? directory = Path.GetDirectoryName(typeof(DvdFfmpegDiscovery).Assembly.Location);
            if (!string.IsNullOrEmpty(directory))
                yield return Path.Combine(directory, "ffmpeg", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        }
        if (!string.IsNullOrWhiteSpace(encoder.EncoderPath)) yield return encoder.EncoderPath;
        string file = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            string path = folder.Trim().Trim('"');
            if (Path.IsPathFullyQualified(path)) yield return Path.Combine(path, file);
        }
    }

    private async Task<DvdReaderStatus> DetectAsync()
    {
        try
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (string candidate in Candidates().Where(File.Exists).Distinct(comparer).Take(8))
            {
                lifetime.ApplicationStopping.ThrowIfCancellationRequested();
                if (await SupportsDvdAsync(candidate).ConfigureAwait(false))
                    return new("ready", Path.GetFullPath(candidate), "DVD reader available.");
            }
            return new("unavailable", null,
                "No DVD-capable video processor was found. Check that the complete plugin package is installed and its bundled reader can run. Menu previews still work.");
        }
        catch (OperationCanceledException) { return new("unavailable", null, "DVD reader detection was cancelled."); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return new("unavailable", null, "DVD reader detection failed. Check the server's FFmpeg installation and permissions."); }
    }

    private async Task<bool> SupportsDvdAsync(string path)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-hide_banner", "-demuxers" }) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return false;
            var stdout = ReadBoundedAsync(process.StandardOutput, timeout.Token);
            var stderr = ReadBoundedAsync(process.StandardError, timeout.Token);
            // Await both drains even on cancellation, avoiding orphaned read tasks.
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            string output = await stdout + "\n" + await stderr;
            return process.ExitCode == 0 && Regex.IsMatch(output, @"(?m)^\s*D\s+dvdvideo(?:\s|$)", RegexOptions.CultureInvariant);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            if (text.Length < 65536) text.Append(buffer, 0, Math.Min(count, 65536 - text.Length));
        return text.ToString();
    }
}

public sealed class DvdReaderWarmup(DvdFfmpegDiscovery discovery) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        discovery.GetStatus();
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
