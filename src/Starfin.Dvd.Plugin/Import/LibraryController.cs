using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json.Nodes;
using System.ComponentModel.DataAnnotations;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Drawing;
using Microsoft.Extensions.DependencyInjection;

namespace Starfin.Dvd.Plugin.Import;

[ApiController]
[Authorize]
[Route("Starfin/Dvd")]
public sealed class LibraryController(ScannedDiscProvider provider, DvdPlaybackSource playback, MetadataStore metadata, DvdSessionManager? sessions = null) : ControllerBase
{
    [HttpGet("Libraries")]
    public IActionResult Libraries() => new JsonResult(new
    {
        schemaVersion = "starfin-dvd-library-catalog/1",
        libraries = provider.Catalog().Libraries.Where(l => l.Enabled).Select(l => new
        {
            id = l.Id, name = l.Name,
            libraryPath = $"Starfin/Dvd/Libraries/{l.Id:D}",
            titleCount = l.Discs.Count(ScannedDiscProvider.IsVisible)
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
            titles = library.Discs.Where(ScannedDiscProvider.IsVisible).Select(d => new { Disc = d, Metadata = metadata.View(d.MetadataId), Definition = provider.Find(d.Id.ToString("D")) }).Select(entry => new
            {
                id = entry.Disc.Id, name = entry.Disc.Name, year = entry.Metadata?.Year ?? entry.Disc.Year, posterPath = entry.Metadata?.PosterPath,
                metadataId = entry.Disc.MetadataId, metadata = entry.Metadata, discNumber = entry.Disc.DiscNumber, sideNumber = entry.Disc.SideNumber,
                manifestPath = $"Starfin/Dvd/Discs/{entry.Disc.Id:D}/Manifest",
                navigationStatus = entry.Definition?.Manifest.GetProperty("navigationStatus").GetString() ?? "unavailable", state = entry.Disc.State,
                playbackAvailable = sessions?.Available == true && playback.IsAvailable(entry.Definition)
            }).ToArray()
        }, LibraryStore.Json);
    }

    [HttpGet("Discs/{discId:guid}/Manifest")]
    public IActionResult Manifest(Guid discId)
    {
        var disc = provider.Find(discId.ToString("D"));
        if (disc is null) return NotFound();
        var manifest = JsonNode.Parse(disc.Manifest.GetRawText())!;
        var record = provider.Catalog().Libraries.Where(l => l.Enabled).SelectMany(l => l.Discs).First(d => d.Id == discId);
        manifest["metadataId"] = record.MetadataId?.ToString("D");
        manifest["metadata"] = System.Text.Json.JsonSerializer.SerializeToNode(metadata.View(record.MetadataId), LibraryStore.Json);
        manifest["discNumber"] = record.DiscNumber;
        manifest["sideNumber"] = record.SideNumber;
        manifest["playbackAvailable"] = sessions?.Available == true && playback.IsAvailable(disc);
        manifest["session"] = new JsonObject
        {
            ["schemaVersion"] = "starfin-dvd-session/1", ["startPath"] = $"{disc.Route}/Sessions",
            ["supportsChapterStart"] = false, ["supportsAudioSelection"] = true,
            ["supportsSeeking"] = false, ["supportsSubtitles"] = false,
            ["supportsInfoText"] = false, ["requiresHeartbeat"] = true
        };
        return new JsonResult(manifest, LibraryStore.Json);
    }

    [HttpGet("Metadata/{metadataId:guid}/Poster")]
    [HttpHead("Metadata/{metadataId:guid}/Poster")]
    public async Task<IActionResult> Poster(Guid metadataId, [FromQuery, Range(1, 2048)] int? width,
        [FromServices] IServiceProvider services)
    {
        if (!provider.Catalog().Libraries.Any(l => l.Enabled && l.Discs.Any(d => ScannedDiscProvider.IsVisible(d) && d.MetadataId == metadataId))) return NotFound();
        var value = metadata.Read(metadataId);
        var path = value is null ? null : metadata.PosterFile(value);
        if (path is null) return NotFound();
        string contentType = value!.PosterMimeType ?? "image/jpeg";
        if (width is int requestedWidth)
        {
            var images = services.GetRequiredService<IImageProcessor>();
            var size = images.GetImageDimensions(path);
            if (size.Width <= 0 || size.Height <= 0) return StatusCode(503, new { message = "Poster dimensions are unavailable." });
            double scaledHeight = Math.Max(1, Math.Round((double)size.Height * requestedWidth / size.Width));
            if (scaledHeight > int.MaxValue) return BadRequest(new { message = "Requested poster dimensions are too large." });
            var result = await images.ProcessImage(new ImageProcessingOptions
            {
                // Source identity and modification time are part of Jellyfin's cache key.
                Image = new ItemImageInfo { Path = path, DateModified = System.IO.File.GetLastWriteTimeUtc(path), Width = size.Width, Height = size.Height },
                Width = requestedWidth,
                Height = (int)scaledHeight,
                Quality = 90,
                SupportedOutputFormats = [contentType == "image/png" ? ImageFormat.Png : ImageFormat.Jpg]
            }).ConfigureAwait(false);
            path = result.Path;
            contentType = result.MimeType ?? contentType;
        }
        Response.Headers.CacheControl = "private, max-age=3600";
        return PhysicalFile(path, contentType, enableRangeProcessing: true);
    }

    [HttpGet("Discs/{discId:guid}/Assets/{generation}/{fileName}")]
    [HttpHead("Discs/{discId:guid}/Assets/{generation}/{fileName}")]
    public IActionResult Asset(Guid discId, string generation, string fileName)
    {
        var disc = provider.Find(discId.ToString("D"));
        if (disc is null) return NotFound();
        if (disc.Generation != generation) disc = DvdGenerationPins.Find(discId.ToString("D"), generation);
        if (disc is null) return NotFound();
        var stream = disc.OpenAsset(fileName);
        if (stream is null) return NotFound();
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(stream, fileName.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "image/jpeg", enableRangeProcessing: true);
    }
}
