using Starfin.Dvd.Plugin.Playback;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin.Controllers;

[ApiController]
[Authorize]
[Route("Starfin/Dvd/Discs/{discId:guid}/Sessions")]
[TypeFilter(typeof(Starfin.Dvd.Plugin.Playback.DvdRequestDiagnostics))]
public sealed class DvdSessionController(DvdSessionManager sessions) : ControllerBase
{
    public sealed class StartRequest { public Guid RequestId { get; set; } public string StartMode { get; set; } = "normal"; public string? FilterId { get; set; } }
    [HttpPost] public async Task<IActionResult> Start(Guid discId, [FromBody] StartRequest request)
    {
        var client = await DvdClientIdentity.ReadAsync(HttpContext);
        return Execute(owner => StatusCode(201, sessions.Start(owner, discId.ToString("D"), request.RequestId,
            DvdBookmarkStore.UserId(User), request.StartMode, request.FilterId, client)));
    }
    [HttpGet("{sessionId:guid}")] public IActionResult Status(Guid discId, Guid sessionId) => Execute(owner => new JsonResult(sessions.Status(owner, discId.ToString("D"), sessionId)));
    [HttpPost("{sessionId:guid}/Commands")] public async Task<IActionResult> Command(Guid discId, Guid sessionId, [FromBody] DvdSessionCommand command)
    {
        Response.Headers.CacheControl = "no-store";
        var token = User.FindFirst("Jellyfin-Token")?.Value;
        if (string.IsNullOrEmpty(token)) return Unauthorized();
        try { return new JsonResult(await sessions.CommandAsync(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))), discId.ToString("D"), sessionId, command)); }
        catch (PlaybackException e)
        { if (e.StatusCode == 503) Response.Headers.RetryAfter = "2"; return StatusCode(e.StatusCode, new { error = e.Code, message = e.Message }); }
    }
    [HttpPost("{sessionId:guid}/Heartbeat")] public IActionResult Heartbeat(Guid discId, Guid sessionId) => Execute(owner => { sessions.Heartbeat(owner, discId.ToString("D"), sessionId); return NoContent(); });
    [HttpDelete("{sessionId:guid}")] public IActionResult Stop(Guid discId, Guid sessionId) => Execute(owner => { sessions.Stop(owner, discId.ToString("D"), sessionId); return NoContent(); });
    [HttpGet("{sessionId:guid}/Media/{playbackId:guid}/{file}")]
    public IActionResult Media(Guid discId, Guid sessionId, Guid playbackId, string file)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int status = 500, bytes = 0;
        try
        {
            var result = Execute(owner =>
            {
                var media = sessions.Media(owner, discId.ToString("D"), sessionId, playbackId, file);
                bytes = media.Data.Length;
                return File(media.Data, media.Mime);
            });
            status = result switch { ObjectResult value => value.StatusCode ?? 200, StatusCodeResult value => value.StatusCode, _ => 200 };
            return result;
        }
        finally { sessions.LogMediaRequest(discId, sessionId, playbackId, file, status, bytes, clock.Elapsed.TotalMilliseconds, HttpContext.TraceIdentifier); }
    }
    private IActionResult Execute(Func<string, IActionResult> action)
    {
        Response.Headers.CacheControl = "no-store";
        var token = User.FindFirst("Jellyfin-Token")?.Value;
        if (string.IsNullOrEmpty(token)) return Unauthorized();
        try { return action(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))); }
        catch (PlaybackException e)
        { if (e.StatusCode == 503) Response.Headers.RetryAfter = "2"; return StatusCode(e.StatusCode, new { error = e.Code, message = e.Message }); }
    }
}
