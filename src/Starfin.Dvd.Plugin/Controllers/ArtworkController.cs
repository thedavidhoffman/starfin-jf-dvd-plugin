using Starfin.Dvd.Plugin.Artwork;
using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Configuration;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Drawing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Starfin.Dvd.Plugin.Import;

namespace Starfin.Dvd.Plugin.Controllers;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("Starfin/Dvd/Configuration/Artwork")]
public sealed class ArtworkController(ArtworkStore artwork, ImportPaths paths) : ControllerBase
{
    private const long Limit = 10 * 1024 * 1024;
    [HttpGet] public IActionResult Get() => new JsonResult(artwork.Catalog(), LibraryStore.Json);
    [HttpDelete("Home")] public IActionResult ResetHome() => Reset(null);
    [HttpDelete("Libraries/{libraryId:guid}")] public IActionResult ResetLibrary(Guid libraryId) => Reset(libraryId);
    private IActionResult Reset(Guid? id)
    {
        try { artwork.Replace(id, null); return new JsonResult(artwork.Catalog(), LibraryStore.Json); }
        catch (KeyNotFoundException) { return NotFound(); }
    }
    [HttpPut("Home"), RequestSizeLimit(Limit + 65536), RequestFormLimits(MultipartBodyLengthLimit = Limit + 65536)]
    public Task<IActionResult> UploadHome([FromForm] IFormFile image, [FromServices] IImageProcessor images, CancellationToken token)
        => Upload(null, image, images, token);
    [HttpPut("Libraries/{libraryId:guid}"), RequestSizeLimit(Limit + 65536), RequestFormLimits(MultipartBodyLengthLimit = Limit + 65536)]
    public Task<IActionResult> UploadLibrary(Guid libraryId, [FromForm] IFormFile image, [FromServices] IImageProcessor images, CancellationToken token)
        => Upload(libraryId, image, images, token);
    private async Task<IActionResult> Upload(Guid? id, IFormFile image, IImageProcessor images, CancellationToken token)
    {
        if (image.Length <= 0 || image.Length > Limit) return BadRequest(new { message = "Choose a JPEG or PNG image up to 10 MB." });
        string scratch = Path.Combine(paths.Scratch, "artwork"); Directory.CreateDirectory(scratch);
        string temp = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".upload");
        try
        {
            artwork.Get(id); // Validate library before writing or decoding.
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            using (var input = image.OpenReadStream())
            {
                var buffer = new byte[65536]; long length = 0; int count;
                while ((count = await input.ReadAsync(buffer, token)) > 0)
                {
                    length += count;
                    if (length > Limit) return BadRequest(new { message = "Image exceeds 10 MB." });
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            byte[] signature = new byte[8];
            using (var input = System.IO.File.OpenRead(temp)) input.ReadExactly(signature);
            bool png = signature.AsSpan().SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            bool jpeg = signature[0] == 255 && signature[1] == 216 && signature[2] == 255;
            if (!png && !jpeg) return BadRequest(new { message = "Only JPEG and PNG images are supported." });
            var dimensions = images.GetImageDimensions(temp);
            if (dimensions.Width <= 0 || dimensions.Height <= 0 || dimensions.Width > 8192 || dimensions.Height > 8192
                || (long)dimensions.Width * dimensions.Height > 40000000) return BadRequest(new { message = "Image must be at most 8192 pixels per side and 40 megapixels." });
            // Force decoding through Jellyfin before publishing; retain the uploaded original.
            await images.ProcessImage(new ImageProcessingOptions
            {
                Image = new ItemImageInfo { Path = temp, DateModified = System.IO.File.GetLastWriteTimeUtc(temp), Width = dimensions.Width, Height = dimensions.Height },
                Width = dimensions.Width == 1 ? 2 : Math.Min(512, dimensions.Width - 1), Quality = 90,
                SupportedOutputFormats = [png ? ImageFormat.Png : ImageFormat.Jpg]
            });
            token.ThrowIfCancellationRequested();
            artwork.Replace(id, temp, png ? ".png" : ".jpg");
            return new JsonResult(artwork.Catalog(), LibraryStore.Json);
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
        { return BadRequest(new { message = "Could not read or save the image. Choose a valid JPEG or PNG and try again." }); }
        finally { if (System.IO.File.Exists(temp)) System.IO.File.Delete(temp); }
    }
}
