using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Nodes;

namespace Starfin.Dvd.Plugin;

[ApiController]
[Authorize]
[Route("Starfin/Dvd/Demos")]
public sealed class DemoController(IDvdDemoProvider provider, DvdPlaybackSource playbackSource) : ControllerBase
{
    [HttpGet]
    public IActionResult List() => new JsonResult(new
    {
        schemaVersion = "starfin-dvd-demo-catalog/0.1",
        demos = provider.Discs.Select(disc => new {
            id = disc.DiscId, name = disc.Name,
            manifestPath = $"Starfin/Dvd/Demos/{disc.DiscId}/Manifest",
            playbackAvailable = playbackSource.IsAvailable(disc.DiscId)
        }).ToArray()
    });

    [HttpGet("{discId}/Manifest")]
    public IActionResult Manifest(string discId)
    {
        var disc = provider.Find(discId);
        if (disc is null) return NotFound();
        var manifest = JsonNode.Parse(disc.Manifest.GetRawText())!;
        manifest["mode"] = "fixture-with-iso-playback";
        manifest["playbackAvailable"] = playbackSource.IsAvailable(discId);
        manifest["playback"] = new JsonObject
        {
            ["schemaVersion"] = "starfin-dvd-playback/0.1",
            ["startPath"] = $"Starfin/Dvd/Demos/{discId}/Playback",
            ["supportsChapterStart"] = true, ["supportsAudioSelection"] = true,
            ["supportsSeeking"] = false, ["supportsSubtitles"] = false,
            ["supportsInfoText"] = false, ["requiresHeartbeat"] = true
        };
        manifest["limitations"] = new JsonArray(
            "Reviewed mappings for this disc only; no general DVD virtual machine.",
            "ISO playback requires the prepared disc's original ISO and a DVD-capable reader. Locations can be configured in Starfin DVD settings.",
            "Subtitles, Info Text, seeking and watched-state integration are not implemented.",
            "Motion menus contain full extracted cells; DVD virtual-machine transitions are not emulated.");
        if (manifest["disc"]?["reviewedInterpretation"]?["limitations"] is JsonArray notes)
            foreach (var note in notes) manifest["limitations"]!.AsArray().Add(note?.DeepClone());
        return new JsonResult(manifest);
    }

    [HttpGet("{discId}/Assets/{fileName}")]
    [HttpHead("{discId}/Assets/{fileName}")]
    public IActionResult Asset(string discId, string fileName)
    {
        var disc = provider.Find(discId);
        if (disc is null) return NotFound();
        var stream = disc.OpenAsset(fileName);
        if (stream is null) return NotFound();
        // Only exact names in the embedded manifest are accessible; no filesystem paths.
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(stream, fileName.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "image/jpeg",
            enableRangeProcessing: true);
    }
}
