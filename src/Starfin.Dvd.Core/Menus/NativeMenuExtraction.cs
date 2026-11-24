using System.Diagnostics;
using System.Text.Json;

namespace Starfin.Dvd;

/// <summary>One native reader per scan disc; raw cells remain temporary and are processed one at a time.</summary>
public sealed class NativeMenuExtraction : IAsyncDisposable
{
    private readonly ScanProcess child;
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
        child = new ScanProcess(start);
    }

    public async Task ExtractAsync(MenuAsset asset, string destination, CancellationToken token)
    {
        try
        {
            await child.ExecuteAsync(async (process, timeoutToken) =>
            {
                if (process.HasExited) throw new IOException("Native DVD extraction helper exited: " + await child.Errors.ConfigureAwait(false));
                string request = JsonSerializer.Serialize(new { titleSet = asset.TitleSet, firstSector = asset.FirstSector, lastSector = asset.LastSector, fileName = Path.GetFileName(destination) });
                await process.StandardInput.WriteLineAsync(request.AsMemory(), timeoutToken).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeoutToken).ConfigureAwait(false);
                string? line = await process.StandardOutput.ReadLineAsync(timeoutToken).ConfigureAwait(false);
                if (line is null) throw new IOException("Native DVD extraction helper closed without a result.");
                using var response = JsonDocument.Parse(line);
                if (!response.RootElement.GetProperty("ok").GetBoolean())
                    throw new IOException("Native menu extraction failed: " + response.RootElement.GetProperty("error").GetString());
                long expected = checked(((long)asset.LastSector - asset.FirstSector + 1) * 2048);
                if (!File.Exists(destination) || new FileInfo(destination).Length != expected)
                    throw new IOException("Native menu extraction returned incomplete output.");
            }, TimeSpan.FromMinutes(5), "Native menu extraction exceeded the five-minute limit.", token).ConfigureAwait(false);
        }
        catch (JsonException e) { throw new IOException("Native DVD extraction protocol failed. Replace the complete dvdnav folder.", e); }
    }

    public ValueTask DisposeAsync() => child.DisposeAsync();
}
