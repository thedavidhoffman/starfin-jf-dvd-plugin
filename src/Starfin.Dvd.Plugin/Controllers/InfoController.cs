using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin.Controllers;

/// <summary>Lightweight discovery independent of library and playback services.</summary>
[ApiController]
[Authorize]
[Route("Starfin/Dvd/Info")]
[TypeFilter(typeof(Starfin.Dvd.Plugin.Playback.DvdRequestDiagnostics))]
public sealed class InfoController(ArtworkStore artwork, DvdFilterCapabilities filters) : ControllerBase
{
    [HttpGet]
    public IActionResult GetInfo()
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new { version = typeof(Plugin).Assembly.GetName().Version!.ToString(3), homeImageTag = artwork.HomeImageTag, capabilities = new { videoFilters = filters.GetStatus() } });
    }
}
