using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Configuration;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Starfin.Dvd.Plugin.Import;
using System.Text.Json;

namespace Starfin.Dvd.Plugin.Controllers;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Starfin/Dvd/Configuration")]
public sealed class ConfigurationController(DvdFfmpegDiscovery discovery) : ControllerBase
{
    public sealed record DiagnosticsSettings(bool Enabled);

    [HttpGet("ActiveSessions")]
    public IActionResult ActiveSessions([FromServices] Starfin.Dvd.Plugin.Playback.DvdSessionManager sessions,
        [FromServices] MediaBrowser.Controller.Library.IUserManager users)
    {
        Response.Headers.CacheControl = "no-store";
        var activity = sessions.ActiveSessions().Select(s => s with
        {
            UserName = s.UserId == Guid.Empty ? null : users.GetUserById(s.UserId)?.Username
        }).ToArray();
        return new JsonResult(new { sessions = activity }, LibraryStore.Json);
    }

    [HttpGet("PlaybackDiagnostics")]
    public IActionResult PlaybackDiagnostics()
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new DiagnosticsSettings(Plugin.Instance?.Configuration.EnablePlaybackDiagnostics == true), LibraryStore.Json);
    }

    [HttpPut("PlaybackDiagnostics")]
    public IActionResult SetPlaybackDiagnostics([FromBody] DiagnosticsSettings settings)
    {
        var plugin = Plugin.Instance ?? throw new InvalidOperationException("Plugin is unavailable.");
        lock (plugin)
        {
            bool previous = plugin.Configuration.EnablePlaybackDiagnostics;
            plugin.Configuration.EnablePlaybackDiagnostics = settings.Enabled;
            try { plugin.SaveConfiguration(); }
            catch { plugin.Configuration.EnablePlaybackDiagnostics = previous; throw; }
        }
        return PlaybackDiagnostics();
    }
    [HttpGet("About")]
    public IActionResult About([FromServices] ImportPaths paths)
    {
        Response.Headers.CacheControl = "no-store";
        var assembly = typeof(Plugin).Assembly;
        using var ffmpegStream = assembly.GetManifestResourceStream("Starfin.Dvd.Plugin.ffmpeg-packages.json")
            ?? throw new InvalidOperationException("FFmpeg acquisition record is missing.");
        using var nativeStream = assembly.GetManifestResourceStream("Starfin.Dvd.Plugin.native-packages.json")
            ?? throw new InvalidOperationException("Native package record is missing.");
        using var ffmpeg = JsonDocument.Parse(ffmpegStream);
        using var native = JsonDocument.Parse(nativeStream);
        string runtime = OperatingSystem.IsLinux() ? "linux-x64" : "win-x64";
        var ffmpegPackage = ffmpeg.RootElement.EnumerateArray().Single(p => p.GetProperty("rid").GetString() == runtime);
        var archive = ffmpegPackage.GetProperty("archive").GetString()!;
        var platformIndex = archive.IndexOf(OperatingSystem.IsLinux() ? "-linux64-" : "-win64-", StringComparison.Ordinal);
        var ffmpegVersion = archive.StartsWith("ffmpeg-", StringComparison.Ordinal) && platformIndex > 7
            ? archive[7..platformIndex] : ffmpegPackage.GetProperty("release").GetString() ?? "Unknown";
        string NativeVersion(string name)
        {
            var prefix = "mingw-w64-ucrt-x86_64-" + name + "-";
            var file = native.RootElement.EnumerateArray().Select(p => p.GetProperty("file").GetString()!)
                .Single(f => f.StartsWith(prefix, StringComparison.Ordinal));
            return file[prefix.Length..].Split('-')[0];
        }
        return new JsonResult(new
        {
            version = assembly.GetName().Version?.ToString(3),
            pluginDirectory = Path.GetDirectoryName(assembly.Location),
            dataDirectory = paths.Root,
            components = new[]
            {
                new { name = "FFmpeg", version = ffmpegVersion, purpose = "Video processing and streaming", url = "https://ffmpeg.org/" },
                new { name = "libdvdnav", version = NativeVersion("libdvdnav"), purpose = "DVD menu navigation", url = "https://www.videolan.org/developers/libdvdnav.html" },
                new { name = "libdvdread", version = NativeVersion("libdvdread"), purpose = "DVD structure reading", url = "https://www.videolan.org/developers/libdvdnav.html" }
            }
        }, LibraryStore.Json);
    }

    [HttpGet("Status")]
    public Task<IActionResult> Status(CancellationToken cancellationToken) => ReadStatus(cancellationToken);
    [HttpPost("Refresh")]
    public Task<IActionResult> Refresh(CancellationToken cancellationToken)
    {
        discovery.Invalidate();
        return ReadStatus(cancellationToken);
    }
    private async Task<IActionResult> ReadStatus(CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        var reader = await discovery.GetStatusAsync(token).ConfigureAwait(false);
        return new JsonResult(new { reader = new { state = reader.State, path = reader.Path, message = reader.Message } }, LibraryStore.Json);
    }
}
