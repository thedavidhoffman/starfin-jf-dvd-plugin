using System.Diagnostics;

namespace Starfin.Dvd;

public static class AssetExporter
{
    public static async Task Export(DiscInspector inspector, DiscManifest manifest, string output, string ffmpeg)
    {
        Directory.CreateDirectory(Path.Combine(output, "assets"));
        // Include interactive cells and long menu backgrounds; skip tiny command-only/dummy cells.
        foreach (var asset in manifest.MenuAssets.Where(a => a.Navigation.Count > 0 || a.Seconds >= 3))
        {
            Console.WriteLine($"Extracting {asset.Id} ({asset.Seconds:F2}s, {asset.Navigation.Count} button states)");
            string relative = $"assets/{asset.Id}";
            string vob = Path.Combine(output, relative + ".vob");
            inspector.Extract(asset, vob); asset.Vob = relative + ".vob";
            try
            {
                // Inspect a frame after any fade-in, but keep very short/still menu cells usable.
                string seek = asset.Seconds > 3 ? "2" : "0";
                string image = Path.Combine(output, relative + ".jpg");
                // FFmpeg can exit successfully without emitting a frame after a seek.
                // Remove this generated output so an earlier run cannot masquerade as success.
                File.Delete(image);
                async Task Frame(string time) => await Run(ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", "-i", vob, "-ss", time,
                    "-map", "0:v:0", "-frames:v", "1", "-vf", "bwdif=mode=send_frame,scale=w='trunc(576*dar/2)*2':h=576:out_range=full,setsar=1,format=yuvj420p", image]);
                await Frame(seek);
                bool sparse = !File.Exists(image) || new FileInfo(image).Length == 0;
                if (sparse && seek != "0") await Frame("0");
                if (!File.Exists(image) || new FileInfo(image).Length == 0) throw new IOException("No image decoded.");
                asset.Image = relative + ".jpg";
                if (sparse) asset.Warnings.Add("Sparse/still menu: exported the first frame; declared duration is not a continuous video clip. MP4 preview omitted.");
                if (asset.Seconds >= 3 && !sparse)
                {
                    string mp4 = Path.Combine(output, relative + ".mp4");
                    await Run(ffmpeg, ["-hide_banner", "-loglevel", "error", "-y", "-i", vob, "-map", "0:v:0", "-map", "0:a:0?",
                        "-vf", "bwdif=mode=send_frame,scale=w='trunc(576*dar/2)*2':h=576,setsar=1", "-c:v", "libx264", "-preset", "fast",
                        "-crf", "22", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", mp4]);
                    if (!File.Exists(mp4) || new FileInfo(mp4).Length == 0) throw new IOException("No preview video decoded.");
                    asset.PreviewVideo = relative + ".mp4";
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            { asset.Warnings.Add($"Asset conversion failed: {e.Message}"); }
        }
    }
    private static async Task Run(string executable, string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not start FFmpeg.");
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(true); await process.WaitForExitAsync(); throw new IOException("FFmpeg timed out."); }
        var text = await errors;
        if (process.ExitCode != 0) throw new IOException($"FFmpeg exit {process.ExitCode}: {text[..Math.Min(text.Length, 1200)]}");
    }
}
