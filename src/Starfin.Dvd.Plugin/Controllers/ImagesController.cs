using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Drawing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Controllers;

[ApiController]
[Authorize]
[Route("Starfin/Dvd/Images")]
public sealed class ImagesController(ArtworkStore artwork, ScannedDiscProvider discs, MetadataStore metadata) : ControllerBase
{
    [HttpGet("Home"), HttpHead("Home")]
    public Task<IActionResult> Home([FromQuery, Range(1, 2048)] int? width, [FromServices] IServiceProvider services)
        => Artwork(null, width, services);
    [HttpGet("Libraries/{libraryId:guid}"), HttpHead("Libraries/{libraryId:guid}")]
    public Task<IActionResult> Library(Guid libraryId, [FromQuery, Range(1, 2048)] int? width, [FromServices] IServiceProvider services)
        => Artwork(libraryId, width, services);
    private async Task<IActionResult> Artwork(Guid? id, int? width, IServiceProvider services)
    {
        try { var source = artwork.Source(id); return await Serve(source.Path, source.Mime, width, services, revalidateHome: id is null); }
        catch (KeyNotFoundException) { return NotFound(); }
    }
    [HttpGet("Titles/{metadataId:guid}/Poster"), HttpHead("Titles/{metadataId:guid}/Poster")]
    public async Task<IActionResult> Poster(Guid metadataId, [FromQuery, Range(1, 2048)] int? width, [FromServices] IServiceProvider services)
    {
        if (!discs.Catalog().Libraries.Any(l => l.Enabled && l.Discs.Any(d => ScannedDiscProvider.IsVisible(d) && d.MetadataId == metadataId))) return NotFound();
        var value = metadata.Read(metadataId);
        var path = value is null ? null : metadata.PosterFile(value);
        return path is null ? NotFound() : await Serve(path, value!.PosterMimeType ?? "image/jpeg", width, services);
    }
    [HttpGet("Titles/{metadataId:guid}/{imageType}"), HttpHead("Titles/{metadataId:guid}/{imageType}")]
    public async Task<IActionResult> TitleArtwork(Guid metadataId, string imageType, [FromQuery, Range(1, 2048)] int? width, [FromServices] IServiceProvider services)
    {
        string? type = TitleArtworkTypes.Canonical(imageType);
        if (type is null) return NotFound();
        if (type == "Poster") return await Poster(metadataId, width, services);
        if (!discs.Catalog().Libraries.Any(l => l.Enabled && l.Discs.Any(d => ScannedDiscProvider.IsVisible(d) && d.MetadataId == metadataId))) return NotFound();
        var value = metadata.Read(metadataId);
        var path = value is null ? null : metadata.ArtworkFile(value, type);
        return path is null ? NotFound() : await Serve(path, value!.ArtworkFiles[type].Mime, width, services);
    }
    private async Task<IActionResult> Serve(string path, string mime, int? width, IServiceProvider services, bool revalidateHome = false)
    {
        if (width is int requestedWidth)
        {
            var images = services.GetRequiredService<IImageProcessor>();
            var size = images.GetImageDimensions(path);
            if (size.Width <= 0 || size.Height <= 0) return StatusCode(503, new { message = "Image dimensions are unavailable." });
            double height = Math.Max(1, Math.Round((double)size.Height * requestedWidth / size.Width));
            if (height > int.MaxValue) return BadRequest(new { message = "Requested image dimensions are too large." });
            var result = await images.ProcessImage(new ImageProcessingOptions
            {
                Image = new ItemImageInfo { Path = path, DateModified = System.IO.File.GetLastWriteTimeUtc(path), Width = size.Width, Height = size.Height },
                Width = requestedWidth, Height = (int)height, Quality = 90,
                SupportedOutputFormats = [mime == "image/png" ? ImageFormat.Png : ImageFormat.Jpg]
            }).ConfigureAwait(false);
            path = result.Path; mime = result.MimeType ?? mime;
        }
        Response.Headers.CacheControl = "private, max-age=3600";
        if (revalidateHome)
        {
            if (!Request.Query["tag"].Any(value => !string.IsNullOrEmpty(value)))
                Response.Headers.CacheControl = "private, no-cache";
            // Hash the actual representation, including Jellyfin's resized output.
            // Let ASP.NET Core handle conditional GET/HEAD and range semantics.
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 65536, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = await SHA256.HashDataAsync(file, HttpContext.RequestAborted).ConfigureAwait(false);
            var etag = new EntityTagHeaderValue("\"" + Convert.ToHexString(hash).ToLowerInvariant() + "\"");
            return PhysicalFile(path, mime, lastModified: null, entityTag: etag, enableRangeProcessing: true);
        }
        return PhysicalFile(path, mime, enableRangeProcessing: true);
    }
}
