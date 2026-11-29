using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Import;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin.Controllers;

public sealed record MetadataSearchRequest(string Name, int? Year);
public sealed record MetadataApplyRequest(Guid CandidateId);

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("Starfin/Dvd/Configuration")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MetadataController(MetadataService service, MetadataStore store) : ControllerBase
{
    [HttpPost("Libraries/{libraryId:guid}/Discs/{discId:guid}/Metadata/Posters")]
    public Task<IActionResult> Posters(Guid libraryId, Guid discId, CancellationToken token) =>
        Run(async () => new JsonResult(await service.PostersAsync(libraryId, discId, token).ConfigureAwait(false), LibraryStore.Json));

    [HttpPost("Libraries/{libraryId:guid}/Discs/{discId:guid}/Metadata/Posters/Apply")]
    public Task<IActionResult> ApplyPoster(Guid libraryId, Guid discId, MetadataApplyRequest request, CancellationToken token) => Run(async () =>
    {
        var value = await service.ApplyPosterAsync(libraryId, discId, request.CandidateId, token).ConfigureAwait(false);
        return new JsonResult(store.View(value.Id), LibraryStore.Json);
    });

    [HttpGet("Metadata/Posters/{candidateId:guid}")]
    public Task<IActionResult> PosterPreview(Guid candidateId, CancellationToken token) => Run(async () =>
    {
        var image = await service.PosterPreviewAsync(candidateId, token).ConfigureAwait(false);
        return File(image.Bytes, image.Mime);
    });

    [HttpPost("Libraries/{libraryId:guid}/Discs/{discId:guid}/Metadata")]
    public Task<IActionResult> Get(Guid libraryId, Guid discId, CancellationToken token) => Run(async () =>
    {
        var value = await service.GetAsync(libraryId, discId, token).ConfigureAwait(false);
        return new JsonResult(new { metadataId = value.Id, queryName = value.QueryName, queryYear = value.QueryYear,
            metadata = store.View(value.Id) }, LibraryStore.Json);
    });
    [HttpPost("Libraries/{libraryId:guid}/Discs/{discId:guid}/Metadata/Search")]
    public Task<IActionResult> Search(Guid libraryId, Guid discId, MetadataSearchRequest request, CancellationToken token) =>
        Run(async () => new JsonResult(await service.SearchAsync(libraryId, discId, request.Name, request.Year, token).ConfigureAwait(false), LibraryStore.Json));
    [HttpPost("Libraries/{libraryId:guid}/Discs/{discId:guid}/Metadata/Apply")]
    public Task<IActionResult> Apply(Guid libraryId, Guid discId, MetadataApplyRequest request, CancellationToken token) => Run(async () =>
    {
        var value = await service.ApplyAsync(libraryId, discId, request.CandidateId, token).ConfigureAwait(false);
        return new JsonResult(store.View(value.Id), LibraryStore.Json);
    });
    [HttpGet("Metadata/Candidates/{candidateId:guid}/Poster")]
    public Task<IActionResult> Preview(Guid candidateId, CancellationToken token) => Run(async () =>
    {
        var image = await service.PreviewAsync(candidateId, token).ConfigureAwait(false);
        return File(image.Bytes, image.Mime);
    });
    private async Task<IActionResult> Run(Func<Task<IActionResult>> work)
    {
        try { return await work().ConfigureAwait(false); }
        catch (ArgumentException e) { return BadRequest(new { message = e.Message }); }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { return StatusCode(499); }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException)
        { return StatusCode(503, new { message = "Metadata lookup or storage is unavailable. Try again later." }); }
    }
}
