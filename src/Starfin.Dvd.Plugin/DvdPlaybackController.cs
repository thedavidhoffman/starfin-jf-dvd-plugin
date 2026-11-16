using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin;

[ApiController]
[Authorize]
[Route("Starfin/Dvd/Demos/{discId}/Playback")]
[Route("Starfin/Dvd/Discs/{discId}/Playback")]
public sealed class DvdPlaybackController(IDvdDiscProvider provider, DvdPlaybackManager playback) : ControllerBase
{
    [HttpPost]
    public IActionResult Start(string discId, [FromBody] StartDvdPlaybackRequest request) => Execute(discId, owner =>
    {
        var id = playback.Start(owner, discId, request);
        return StatusCode(201, playback.GetStatus(owner, id, discId));
    });

    [HttpGet("{sessionId:guid}")]
    public IActionResult Status(string discId, Guid sessionId) => Execute(discId, owner => new JsonResult(playback.GetStatus(owner, sessionId, discId)));

    [HttpPost("{sessionId:guid}/Heartbeat")]
    public IActionResult Heartbeat(string discId, Guid sessionId) => Execute(discId, owner => { playback.Heartbeat(owner, sessionId, discId); return NoContent(); });

    [HttpDelete("{sessionId:guid}")]
    public IActionResult Stop(string discId, Guid sessionId) => Execute(discId, owner => { playback.Stop(owner, sessionId, discId); return NoContent(); });

    [HttpGet("{sessionId:guid}/index.m3u8")]
    public async Task<IActionResult> Playlist(string discId, Guid sessionId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (provider.Find(discId) is null) return NotFound();
        var owner = Owner();
        if (owner is null) return Unauthorized();
        try { return Content(await playback.GetPlaylistAsync(owner, sessionId, discId, cancellationToken).ConfigureAwait(false), "application/vnd.apple.mpegurl"); }
        catch (PlaybackException e) { return Failure(e); }
    }

    [HttpGet("{sessionId:guid}/{fileName}")]
    public IActionResult Segment(string discId, Guid sessionId, string fileName) => Execute(discId, owner => File(playback.GetSegment(owner, sessionId, discId, fileName), "video/mp2t"));

    private IActionResult Execute(string discId, Func<string, IActionResult> action)
    {
        Response.Headers.CacheControl = "no-store";
        if (provider.Find(discId) is null) return NotFound();
        var owner = Owner();
        if (owner is null) return Unauthorized();
        try { return action(owner); }
        catch (PlaybackException e) { return Failure(e); }
    }

    private IActionResult Failure(PlaybackException error)
    {
        if (error.StatusCode == 503) Response.Headers.RetryAfter = "2";
        return StatusCode(error.StatusCode, new { error = error.Code, message = error.Message });
    }

    private string? Owner()
    {
        // Supplied by Jellyfin's authentication handler, not a caller-controlled identity header.
        var token = User.FindFirst("Jellyfin-Token")?.Value;
        return string.IsNullOrEmpty(token) ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }
}
