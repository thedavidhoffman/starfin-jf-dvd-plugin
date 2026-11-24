using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Playback;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin.Controllers;

[ApiController]
[Authorize]
[Route("Starfin/Dvd/Discs/{discId}/Loops/{assetId}")]
public sealed class MenuLoopController(IDvdDiscProvider provider, MenuLoopManager loops) : ControllerBase
{
    [HttpGet("index.m3u8")]
    public async Task<IActionResult> Playlist(string discId, string assetId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (provider.Find(discId) is null || !loops.Contains(discId + "/" + assetId)) return NotFound();
        var playlist = await loops.GetPlaylistAsync(discId + "/" + assetId, cancellationToken).ConfigureAwait(false);
        if (playlist is not null) return Content(playlist, "application/vnd.apple.mpegurl");
        Response.Headers.RetryAfter = "30";
        return StatusCode(503, new { error = "Menu stream unavailable. Use the image or MP4 fallback." });
    }

    [HttpGet("{generation}/{fileName}")]
    public IActionResult Segment(string discId, string assetId, string generation, string fileName)
    {
        Response.Headers.CacheControl = "no-store";
        if (provider.Find(discId) is null) return NotFound();
        var bytes = loops.GetSegment(discId + "/" + assetId, generation, fileName);
        return bytes is null ? NotFound() : File(bytes, "video/mp2t");
    }
}
