using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Starfin.Dvd;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;

static class MenuLoopChecks
{
    public static async Task Run(string ffmpeg)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows menu executable lookup regression.");
        string root = Path.Combine(Path.GetTempPath(), "dvd menu checks " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string name = "menu-ffmpeg-check-" + Guid.NewGuid().ToString("N");
        string sibling = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, name + ".exe");
        try
        {
            // Match Jellyfin's bare 'ffmpeg' configuration: binary beside the host,
            // media in a different working directory, no reliance on PATH lookup.
            File.Copy(ffmpeg, sibling);
            string source = Path.Combine(root, "source.mp4");
            await Generate(ffmpeg, source);
            var disc = new DvdDisc(Guid.NewGuid().ToString(), "Menu regression", "", default, true, "fixture",
                JsonSerializer.SerializeToElement(new { disc = new { menuAssets = new[] { new { id = "menu", previewRemuxVideo = "source.mp4" } } } }),
                _ => File.OpenRead(source));
            var paths = DispatchProxy.Create<IApplicationPaths, TestPaths>();
            ((TestPaths)(object)paths).Root = root;
            var encoder = DispatchProxy.Create<IMediaEncoder, TestEncoder>();
            ((TestEncoder)(object)encoder).EncoderPath = name;
            using var cleanup = new WorkspaceCleanupCoordinator();
            using var menus = new MenuLoopManager(new Provider(disc), encoder, paths, new Lifetime(), NullLogger<MenuLoopManager>.Instance, cleanup);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var watch = Stopwatch.StartNew();
            string key = disc.DiscId + "/fixture~menu";
            string? playlist = await menus.GetPlaylistAsync(key, timeout.Token);
            if (playlist is null) throw new Exception("Bare-name FFmpeg failed to publish menu HLS.");
            double readyMs = watch.Elapsed.TotalMilliseconds;
            string segment = playlist.Split('\n').First(line => line.Length > 0 && line[0] != '#');
            string[] parts = segment.Split('/');
            if (menus.GetSegment(key, parts[0], parts[1]) is not { Length: > 0 }) throw new Exception("Menu playlist segment was not readable.");
            if (await menus.GetPlaylistAsync(key, timeout.Token) is null) throw new Exception("Warm menu request failed.");
            menus.Dispose();
            do
            {
                await cleanup.SweepAsync().WaitAsync(timeout.Token);
                if (Directory.GetFileSystemEntries(Path.Combine(root, "starfin-dvd-loops")).Length == 0) break;
                await Task.Delay(50, timeout.Token);
            } while (true);
            Console.WriteLine($"PASS menu loop: bare executable, HLS ready in {readyMs:F0} ms, readable segment, warm request and cleanup.");
        }
        finally
        {
            File.Delete(sibling);
            Directory.Delete(root, true);
        }
    }

    private static async Task Generate(string ffmpeg, string output)
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30", "-t", "3", "-an", "-c:v", "libx264", "-preset", "ultrafast", "-g", "60", "-sc_threshold", "0", output }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (process.ExitCode != 0) throw new Exception("Menu fixture generation failed: " + await errors);
        }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
    }

    private sealed class Provider(DvdDisc disc) : IDvdDiscProvider { public DvdDisc? Find(string id) => id == disc.DiscId ? disc : null; }
    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
