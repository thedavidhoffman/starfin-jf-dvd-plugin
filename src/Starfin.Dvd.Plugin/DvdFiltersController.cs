using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Starfin.Dvd;

namespace Starfin.Dvd.Plugin;

[ApiController, Authorize, Route("Starfin/Dvd/Filters")]
public sealed class DvdFiltersController(DvdFilterCapabilities capabilities) : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new
    {
        defaultFilterId = "none",
        capabilities = new { videoFilters = capabilities.GetStatus() },
        filters = new[] { new { id = "none", name = "None", description = DvdFilterCatalog.NoneDescription } }.Concat(DvdFilterCatalog.Presets.Select(p => new
        { id = p.Name, name = p.Name == "newpixie" ? "NewPixie CRT" : System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(p.Name.Replace('-', ' ')), description = p.Description }))
    });
    }
}
