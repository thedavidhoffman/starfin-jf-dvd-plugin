using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Import;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Starfin.Dvd.Plugin.Controllers;

[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("Starfin/Dvd/Configuration")]
public sealed class ImportController(LibraryStore store, LibraryScanner scanner, ImportPaths paths, OperationLog log, MetadataStore metadata, LibraryCleanup cleanup) : ControllerBase
{
    [HttpGet("Libraries")]
    public IActionResult Libraries() => Execute(() =>
    {
        var catalog = store.Read();
        catalog.Libraries = catalog.LibrariesByName().ToList();
        var ids = catalog.Libraries.SelectMany(l => l.Discs).Where(d => d.MetadataId is not null).Select(d => d.MetadataId!.Value).Distinct();
        return JsonResponse(new { catalog, dataPath = paths.Root, scan = scanner.Status,
            metadata = ids.ToDictionary(id => id.ToString("D"), id => metadata.View(id)) });
    });

    [HttpPut("Libraries")]
    public IActionResult SaveLibraries([FromBody] List<LibraryDefinition> libraries) => Execute(() =>
    {
        var saved = store.SaveDefinitions(libraries);
        cleanup.Request();
        log.Write("INFO", $"Saved {saved.Count} library folders.");
        return JsonResponse(saved);
    });

    [HttpPost("Libraries/{libraryId:guid}/Scan")]
    public IActionResult Scan(Guid libraryId) => Execute(() => JsonResponse(scanner.Start(libraryId), 202));

    [HttpGet("Scan")]
    public IActionResult Status() => JsonResponse(scanner.Status);

    [HttpPost("Scan/{jobId:guid}/Cancel")]
    public IActionResult Cancel(Guid jobId) => Execute(() => { scanner.Cancel(jobId); return JsonResponse(scanner.Status); });

    [HttpGet("Log")]
    public IActionResult ReadLog([FromQuery] string? before = null) => Execute(() => JsonResponse(log.Read(before)));

    [HttpDelete("Log")]
    public IActionResult ClearLog() => Execute(() => { log.Clear(); return NoContent(); });

    // Do not inherit Jellyfin's PascalCase/null-omitting defaults: this API has a camelCase contract.
    private static JsonResult JsonResponse(object value, int? status = null) =>
        new(value, LibraryStore.Json) { StatusCode = status };

    private IActionResult Execute(Func<IActionResult> operation)
    {
        try { return operation(); }
        catch (ArgumentException e) { return BadRequest(new { message = e.Message }); }
        catch (InvalidOperationException e) { return Conflict(new { message = e.Message }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return StatusCode(503, new { message = e.Message }); }
    }
}
