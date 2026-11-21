using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Starfin.Dvd;

/// <summary>One native reader per scan disc; raw cells remain temporary and are processed one at a time.</summary>
public sealed class NativeMenuExtraction : IAsyncDisposable
{
    private readonly Process process;
    private readonly Task<string> errors;
    public NativeMenuExtraction(string helper, string iso, string scratch)
    {
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64
            || !File.Exists(helper))
            throw new IOException("Native DVD extraction helper is unavailable. Supply a compatible helper with its complete dvdnav dependencies.");
        Directory.CreateDirectory(scratch);
        var start = new ProcessStartInfo(helper) { WorkingDirectory = Path.GetDirectoryName(helper)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "--extract-menus", iso, scratch }) start.ArgumentList.Add(arg);
        start.Environment["DVDCSS_CACHE"] = "off";
        process = Process.Start(start) ?? throw new IOException("Native DVD extraction helper did not start.");
        errors = Drain(process.StandardError);
    }

    public async Task ExtractAsync(MenuAsset asset, string destination, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            if (process.HasExited) throw new IOException("Native DVD extraction helper exited: " + await errors.ConfigureAwait(false));
            string request = JsonSerializer.Serialize(new { titleSet = asset.TitleSet, firstSector = asset.FirstSector, lastSector = asset.LastSector, fileName = Path.GetFileName(destination) });
            await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            string? line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null) throw new IOException("Native DVD extraction helper closed without a result.");
            using var response = JsonDocument.Parse(line);
            if (!response.RootElement.GetProperty("ok").GetBoolean())
                throw new IOException("Native menu extraction failed: " + response.RootElement.GetProperty("error").GetString());
            long expected = checked(((long)asset.LastSector - asset.FirstSector + 1) * 2048);
            if (!File.Exists(destination) || new FileInfo(destination).Length != expected)
                throw new IOException("Native menu extraction returned incomplete output.");
        }
        catch (OperationCanceledException)
        {
            await Stop().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new IOException("Native menu extraction exceeded the five-minute limit.");
        }
        catch (JsonException e) { throw new IOException("Native DVD extraction protocol failed. Replace the complete dvdnav folder.", e); }
    }

    private async Task Stop()
    {
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }
    public async ValueTask DisposeAsync()
    {
        try { await Stop().ConfigureAwait(false); await errors.ConfigureAwait(false); }
        finally { process.Dispose(); }
    }
    private static async Task<string> Drain(StreamReader reader)
    {
        var text = new StringBuilder(); var buffer = new char[2048]; int n;
        while ((n = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            if (text.Length < 4096) text.Append(buffer, 0, Math.Min(n, 4096 - text.Length));
        return text.ToString();
    }
}
