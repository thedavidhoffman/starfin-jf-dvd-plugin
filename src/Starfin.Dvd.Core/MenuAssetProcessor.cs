using System.Diagnostics;
using System.Text;

namespace Starfin.Dvd;

/// <summary>Full-cell media for imports. Raw VOBs are temporary; one prepared MP4 serves both direct and remux playback.</summary>
public static class MenuAssetProcessor
{
    public const string Profile = "dvd-menu-h264-30fps-gop60-no-bframes-aac128-highlights/3";

    public static async Task<int> ExportAsync(DiscInspector inspector, DiscManifest manifest, string output,
        string scratch, string ffmpeg, Action<string> progress, CancellationToken cancellationToken,
        Func<MenuAsset, string, CancellationToken, Task>? extract = null, bool inspectionLayout = false,
        DvdEncodingPlan? encoding = null)
    {
        string imageFolder = inspectionLayout ? "assets" : "images";
        string videoFolder = inspectionLayout ? "assets" : "menus";
        Directory.CreateDirectory(Path.Combine(output, imageFolder));
        Directory.CreateDirectory(Path.Combine(output, videoFolder));
        Directory.CreateDirectory(scratch);
        int failures = 0;
        encoding ??= DvdEncodingPlan.Software();
        progress($"DVD scan encoder: {encoding.Encoder}. {encoding.Reason}");
        var selected = MenuAssetSelection.Select(manifest);
        progress($"Preparing {selected.Count} menu assets; {manifest.MenuAssets.Count - selected.Count} cells left for native DVD navigation/playback");
        int index = 0;
        foreach (var asset in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress($"Extracting menu asset {asset.Id} ({++index}/{selected.Count})");
            string vob = Path.Combine(inspectionLayout ? Path.Combine(output, "assets") : scratch, asset.Id + ".vob");
            string image = Path.Combine(output, imageFolder, asset.Id + ".jpg");
            string video = Path.Combine(output, videoFolder, asset.Id + ".mp4");
            try
            {
                asset.Image = asset.PreviewVideo = null;
                File.Delete(image); File.Delete(video);
                if (extract is null) inspector.Extract(asset, vob, cancellationToken);
                else await extract(asset, vob, cancellationToken).ConfigureAwait(false);
                async Task Frame(string time) => await RunAsync(ffmpeg,
                    ["-i", vob, "-ss", time, "-map", "0:v:0", "-frames:v", "1", "-vf",
                     "bwdif=mode=send_frame,scale=w='trunc(576*dar/2)*2':h=576:out_range=full,setsar=1,format=yuvj420p", image], cancellationToken, progress, "menu frame");
                string seek = asset.Seconds > 3 ? "2" : "0";
                await Frame(seek).ConfigureAwait(false);
                bool sparse = !HasData(image);
                if (sparse && seek != "0") await Frame("0").ConfigureAwait(false);
                if (!HasData(image)) throw new IOException("No menu image could be decoded.");
                asset.Image = imageFolder + "/" + asset.Id + ".jpg";
                progress($"Extracting menu highlights {asset.Id}");
                MenuHighlightExtractor.Export(manifest, asset, vob, output, imageFolder, progress, cancellationToken);
                if (sparse)
                    asset.Warnings.Add("Sparse/still cell: first frame retained; no continuous menu video generated.");
                else if (asset.Seconds >= 3)
                {
                    progress($"Encoding full menu video {asset.Id} ({index}/{selected.Count}, {asset.Seconds:F1}s source)");
                    encoding = await EncodeVideoAsync(ffmpeg, vob, video, encoding, progress, cancellationToken,
                        fallback => encoding = fallback).ConfigureAwait(false);
                    asset.PreviewVideo = videoFolder + "/" + asset.Id + ".mp4";
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                failures++;
                asset.Warnings.Add("Asset conversion failed: " + e.Message);
                progress($"Asset failed {asset.Id}: {e.Message}");
                if (File.Exists(video)) File.Delete(video);
                if (asset.Image is null && File.Exists(image)) File.Delete(image);
            }
            finally
            {
                asset.Vob = inspectionLayout && File.Exists(vob) ? "assets/" + asset.Id + ".vob" : null;
                if (!inspectionLayout && File.Exists(vob)) File.Delete(vob);
            }
        }
        return failures;
    }

    internal static async Task<DvdEncodingPlan> EncodeVideoAsync(string ffmpeg, string vob, string video,
        DvdEncodingPlan encoding, Action<string> progress, CancellationToken cancellationToken,
        Action<DvdEncodingPlan>? onFallback = null)
    {
        async Task Encode() => await RunAsync(ffmpeg, [.. encoding.DeviceArguments, "-i", vob, "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn",
            "-vf", "bwdif=mode=send_frame,scale=w='trunc(576*dar/2)*2':h=576,setsar=1" + encoding.FilterSuffix,
            .. encoding.VideoArguments(false),
            "-r", "30", "-fps_mode", "cfr", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0",
            "-bf", "0", "-flags", "+cgop", "-force_key_frames", "expr:gte(t,n_forced*2)",
            .. (encoding.Hardware ? Array.Empty<string>() : new[] { "-x264-params", "open-gop=0" }),
            "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", video], cancellationToken, progress, "menu video " + encoding.Encoder).ConfigureAwait(false);
        try
        {
            await Encode().ConfigureAwait(false);
            if (!HasData(video)) throw new IOException("No menu video could be decoded.");
        }
        catch (IOException e) when (encoding.Hardware && !cancellationToken.IsCancellationRequested)
        {
            progress($"DVD scan encoder {encoding.Encoder} failed; retrying with libx264: {e.Message}");
            encoding = DvdEncodingPlan.Software("Hardware encode failed for this disc.");
            // Persist the disc-wide choice even if cleanup or the software retry fails.
            onFallback?.Invoke(encoding);
            File.Delete(video);
            await Encode().ConfigureAwait(false);
        }
        if (!HasData(video)) throw new IOException("No menu video could be decoded.");
        return encoding;
    }

    private static bool HasData(string path) => File.Exists(path) && new FileInfo(path).Length > 0;

    private static async Task RunAsync(string executable, string[] arguments, CancellationToken cancellationToken, Action<string> log, string purpose)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        var start = new ProcessStartInfo(executable)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" }.Concat(arguments))
            start.ArgumentList.Add(argument);
        DvdEncodingLog.Command(log, purpose, start);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("Could not start the DVD reader.");
        Task<string> errors = DrainAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string message = await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException($"FFmpeg exited {process.ExitCode}: {message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new IOException("Menu conversion exceeded the 30-minute limit."); }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            await errors.ConfigureAwait(false);
        }
    }

    private static async Task<string> DrainAsync(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            if (text.Length < 4096) text.Append(buffer, 0, Math.Min(count, 4096 - text.Length));
        return text.ToString();
    }
}
