using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Nodes;

namespace Starfin.Dvd.Plugin.Import;

[ApiController]
[Authorize]
[Route("Starfin/Dvd")]
public sealed class LibraryController(ScannedDiscProvider provider, DvdPlaybackSource playback) : ControllerBase
{
    [HttpGet("Libraries")]
    public IActionResult Libraries() => new JsonResult(new
    {
        schemaVersion = "starfin-dvd-library-catalog/1",
        libraries = provider.Catalog().Libraries.Where(l => l.Enabled).Select(l => new
        {
            id = l.Id, name = l.Name,
            libraryPath = $"Starfin/Dvd/Libraries/{l.Id:D}",
            titleCount = l.Discs.Count(d => d.ManifestPath is not null)
        }).ToArray()
    }, LibraryStore.Json);

    [HttpGet("Libraries/{libraryId:guid}")]
    public IActionResult Library(Guid libraryId)
    {
        var library = provider.Catalog().Libraries.FirstOrDefault(l => l.Enabled && l.Id == libraryId);
        if (library is null) return NotFound();
        return new JsonResult(new
        {
            schemaVersion = "starfin-dvd-library/1", id = library.Id, name = library.Name,
            titles = library.Discs.Where(d => d.ManifestPath is not null).Select(d => new
            {
                id = d.Id, name = d.Name, year = d.Year, posterPath = (string?)null,
                manifestPath = $"Starfin/Dvd/Discs/{d.Id:D}/Manifest",
                navigationStatus = d.NavigationStatus, state = d.State,
                playbackAvailable = playback.IsAvailable(d.Id.ToString("D"))
            }).ToArray()
        }, LibraryStore.Json);
    }

    [HttpGet("Discs/{discId:guid}/Manifest")]
    public IActionResult Manifest(Guid discId)
    {
        var disc = provider.Find(discId.ToString("D"));
        if (disc is null) return NotFound();
        var manifest = JsonNode.Parse(disc.Manifest.GetRawText())!;
        manifest["playbackAvailable"] = playback.IsAvailable(disc.DiscId);
        manifest["playback"] = new JsonObject
        {
            ["schemaVersion"] = "starfin-dvd-playback/0.1", ["startPath"] = $"{disc.Route}/Playback",
            ["supportsChapterStart"] = true, ["supportsAudioSelection"] = true,
            ["supportsSeeking"] = false, ["supportsSubtitles"] = false,
            ["supportsInfoText"] = false, ["requiresHeartbeat"] = true
        };
        return new JsonResult(manifest, LibraryStore.Json);
    }

    [HttpGet("Discs/{discId:guid}/Assets/{generation}/{fileName}")]
    [HttpHead("Discs/{discId:guid}/Assets/{generation}/{fileName}")]
    public IActionResult Asset(Guid discId, string generation, string fileName)
    {
        var disc = provider.Find(discId.ToString("D"));
        if (disc is null || disc.Generation != generation) return NotFound();
        var stream = disc.OpenAsset(fileName);
        if (stream is null) return NotFound();
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(stream, fileName.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "image/jpeg", enableRangeProcessing: true);
    }
}
