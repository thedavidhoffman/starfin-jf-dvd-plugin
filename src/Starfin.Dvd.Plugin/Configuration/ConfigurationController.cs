using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Configuration;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Starfin/Dvd/Configuration")]
public sealed class ConfigurationController(DvdFfmpegDiscovery discovery) : ControllerBase
{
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
