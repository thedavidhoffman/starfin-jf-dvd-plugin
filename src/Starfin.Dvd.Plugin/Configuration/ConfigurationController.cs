using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin.Configuration;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Starfin/Dvd/Configuration")]
public sealed class ConfigurationController(IDvdDemoProvider provider, DvdPlaybackSource source, DvdFfmpegDiscovery discovery) : ControllerBase
{
    [HttpGet("Status")]
    public Task<IActionResult> Status(CancellationToken cancellationToken) => ReadStatus(cancellationToken);

    [HttpPost("Refresh")]
    public Task<IActionResult> Refresh(CancellationToken cancellationToken)
    {
        discovery.Invalidate();
        return ReadStatus(cancellationToken);
    }

    private async Task<IActionResult> ReadStatus(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var reader = await discovery.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var discs = provider.Discs.Select(disc =>
        {
            string path = source.IsoPath(disc.DiscId);
            long expected = disc.Manifest.GetProperty("disc").GetProperty("sourceBytes").GetInt64();
            string state, message;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length != expected) { state = "wrong-file"; message = "The file size does not match this prepared DVD. Select the original test ISO."; }
                else if (reader.State != "ready") { state = "reader-unavailable"; message = "ISO found. DVD reader is not ready."; }
                else { state = "ready"; message = "Ready for playback."; }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            { state = "missing"; message = "ISO not found. Menus remain available."; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { state = "unreadable"; message = "Jellyfin cannot read this ISO. Check the path and server account permissions."; }
            var assets = disc.Manifest.GetProperty("assets").EnumerateArray().ToArray();
            return new { id = disc.DiscId, name = disc.Name, path, state, message,
                menuScreens = disc.Manifest.GetProperty("menuMap").GetProperty("screens").EnumerateObject().Count(),
                assetCount = assets.Length, assetBytes = assets.Sum(a => a.GetProperty("bytes").GetInt64()) };
        }).ToArray();
        return new JsonResult(new
        {
            reader = new { state = reader.State, path = reader.Path, message = reader.Message },
            defaultIsoDirectory = Path.GetDirectoryName(typeof(Plugin).Assembly.Location),
            discs,
            processing = new { supported = true, message = "Save library folders above, then scan to extract DVD structure and full menu assets. Menu-action results and unresolved commands are reported per disc." },
            storage = new { mode = "data-directory", message = "Scanned assets are saved in Jellyfin's data directory. The two prepared demo titles remain embedded and unchanged." }
        });
    }
}
