using System.Diagnostics;
using System.Text;

namespace Starfin.Dvd;

/// <summary>Shared scan-child lifetime mechanics; callers retain their own FFmpeg or extraction protocol.</summary>
internal sealed class ScanProcess : IAsyncDisposable
{
    internal Process Process { get; }
    internal Task<string> Errors { get; }
    internal ScanProcess(ProcessStartInfo start)
    {
        Process = new() { StartInfo = start };
        try
        {
            if (!Process.Start()) throw new IOException("Could not start scan process: " + start.FileName);
            Errors = DrainTailAsync(Process.StandardError);
        }
        catch { Process.Dispose(); throw; }
    }
    internal async Task ExecuteAsync(Func<Process, CancellationToken, Task> operation, TimeSpan limit,
        string timeoutMessage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        try { await operation(Process, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            await StopAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new IOException(timeoutMessage);
        }
    }
    private async Task StopAsync()
    {
        if (!Process.HasExited)
        {
            try { Process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await Process.WaitForExitAsync().ConfigureAwait(false);
        }
    }
    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); await Errors.ConfigureAwait(false); }
        finally { Process.Dispose(); }
    }
    private static async Task<string> DrainTailAsync(StreamReader reader)
    {
        const int limit = 4096;
        var text = new StringBuilder(); var buffer = new char[2048]; int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
        {
            text.Append(buffer, 0, count);
            if (text.Length > limit) text.Remove(0, text.Length - limit);
        }
        return text.ToString();
    }
}
