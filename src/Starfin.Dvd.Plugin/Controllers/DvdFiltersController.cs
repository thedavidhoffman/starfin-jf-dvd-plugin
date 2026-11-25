using Starfin.Dvd.Plugin.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Starfin.Dvd;

namespace Starfin.Dvd.Plugin.Controllers;

[ApiController, Authorize, Route("Starfin/Dvd/Filters")]
[TypeFilter(typeof(Starfin.Dvd.Plugin.Playback.DvdRequestDiagnostics))]
public sealed class DvdFiltersController(DvdFilterCapabilities capabilities) : ControllerBase
{
    private sealed record Filter(string id, string name, string description);
    private sealed record Category(string name, Filter[] filters);

    // Presentation order belongs to discovery; rendering continues to use the shared catalog.
    private static readonly Category[] Categories =
    [
        Group("CRT Displays", ("crt-tv", "CRT TV"), ("soft-crt", "Soft CRT"),
            ("newpixie", "NewPixie CRT"), ("newpixie-mini", "NewPixie Mini"), ("pvm-grille", "PVM Grille")),
        Group("Picture Effects", ("grain", "Grain"), ("mono", "Mono"),
            ("saturation", "Saturation"), ("chroma-shift", "Chroma Shift")),
        Group("Stylized", ("eink", "Eink"), ("gameboy", "Game Boy"),
            ("amber-terminal", "Amber Terminal"), ("green-terminal", "Green Terminal"), ("paper-terminal", "Paper Terminal"))
    ];

    private static Category Group(string name, params (string Id, string Name)[] filters) =>
        new(name, filters.Select(f => new Filter(f.Id, f.Name, DvdFilterCatalog.Get(f.Id).Description)).ToArray());

    [HttpGet]
    public IActionResult Get()
    {
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new
        {
            noFilter = new Filter("none", "None", DvdFilterCatalog.NoneDescription),
            categories = Categories,
            capabilities = new { videoFilters = capabilities.GetStatus() }
        });
    }
}
