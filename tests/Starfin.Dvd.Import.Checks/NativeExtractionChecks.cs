using System.Diagnostics;
using System.Text.Json;
using Starfin.Dvd;

static class NativeExtractionChecks
{
    public static async Task Run(string iso, string directory, Action<bool, string> check)
    {
        Directory.CreateDirectory(directory);
        using var inspector = new DiscInspector(iso);
        var asset = inspector.Inspect().MenuAssets.First(a => a.Navigation.Count > 0);
        string helper = Path.Combine(AppContext.BaseDirectory, "dvdnav", "Starfin.Dvd.NativeHost.exe");
        var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "--extract-menus", iso, directory }) start.ArgumentList.Add(argument);
        start.Environment["DVDCSS_CACHE"] = "off";
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            async Task<bool> Request(int title, long first, long last, string file)
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { titleSet = title, firstSector = first, lastSector = last, fileName = file }));
                await process.StandardInput.FlushAsync();
                string? line = await process.StandardOutput.ReadLineAsync(timeout.Token);
                using var response = JsonDocument.Parse(line ?? throw new IOException("Extraction helper exited."));
                return response.RootElement.GetProperty("ok").GetBoolean();
            }
            check(!await Request(-1, 0, 1, "invalid.vob"), "Native extraction rejects invalid title set");
            check(!await Request(asset.TitleSet, 3, 2, "invalid.vob"), "Native extraction rejects reversed sectors");
            check(!await Request(asset.TitleSet, 0, 1, "../outside.vob"), "Native extraction rejects path traversal");
            check(!await Request(asset.TitleSet, int.MaxValue - 1, int.MaxValue - 1, "invalid.vob"), "Native extraction rejects sectors beyond VOB");
            check(await Request(asset.TitleSet, asset.FirstSector, asset.LastSector, "menu.vob"), "Native reader remains usable after invalid requests");
            check(new FileInfo(Path.Combine(directory, "menu.vob")).Length == ((long)asset.LastSector - asset.FirstSector + 1) * 2048, "Native extraction returns exact sector range");
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            check(process.ExitCode == 0, "Native reader closes on EOF");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await stderr;
        }
    }
}
