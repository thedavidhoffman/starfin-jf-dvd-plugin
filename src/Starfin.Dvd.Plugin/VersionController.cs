using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin;

/// <summary>Lightweight discovery independent of library and playback services.</summary>
[ApiController]
[Authorize]
[Route("Starfin/Dvd/Version")]
public sealed class VersionController : ControllerBase
{
    [HttpGet]
    public IActionResult GetVersion()
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new { version = typeof(Plugin).Assembly.GetName().Version!.ToString(3) });
    }
}
