using System.Security.Cryptography;
using MediaBrowser.Controller.Drawing;
using Microsoft.Extensions.DependencyInjection;

namespace Starfin.Dvd.Plugin.Metadata;

public sealed partial class MetadataService
{
    public const int EnrichmentVersion = 1;
    private static MetadataCandidate Identity(DvdMetadata value) => new(value.Type!, value.Name, value.Year, value.Overview,
        value.ProviderIds, value.ProviderName, value.PosterSourceUrl);

    private async Task EnrichAsync(DvdMetadata value, CancellationToken token)
    {
        bool missingImage = value.PosterSourceUrl is not null && metadata.PosterFile(value) is null
            || value.ArtworkSources.Keys.Where(t => t != "Poster").Any(t => metadata.ArtworkFile(value, t) is null);
        if (value.DetailsVersion >= EnrichmentVersion && value.ArtworkVersion >= EnrichmentVersion && !missingImage) return;
        var lookup = services.GetRequiredService<IMetadataLookup>();
        log.Write("INFO", "Enriching title metadata and artwork: " + value.Name);
        if (value.DetailsVersion < EnrichmentVersion)
        {
            try
            {
                var result = await lookup.DetailsAsync(Identity(value), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (result.Details is not null && result.Identity is not null)
                {
                    if (value.Details is not null) result.Details.FillMissing(value.Details);
                    value.Details = result.Details;
                    value.Name = result.Identity.Name; value.Year = result.Identity.Year;
                    value.Overview = result.Identity.Overview; value.ProviderIds = result.Identity.ProviderIds;
                    if (result.Complete) { value.DetailsVersion = EnrichmentVersion; value.DetailsFetchedUtc = DateTimeOffset.UtcNow; }
                }
                value.DetailsMessage = result.Complete && value.DetailsVersion >= EnrichmentVersion ? null
                    : result.Message ?? "Title details are incomplete; a later scan will retry.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { value.DetailsMessage = "Title details lookup failed; a later scan will retry."; }
            metadata.Save(value);
        }

        if (value.ArtworkDiscoveryVersion < EnrichmentVersion)
        {
            try
            {
                var result = await lookup.ArtworkAsync(Identity(value), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                foreach (var image in result.Images)
                    if (TitleArtworkTypes.Canonical(image.Type) is string type && !(type == "Poster" && value.PosterSelectedManually))
                        value.ArtworkSources[type] = image with { Type = type };
                value.ArtworkMessage = result.Message;
                if (result.Complete) value.ArtworkDiscoveryVersion = EnrichmentVersion;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { value.ArtworkMessage = "Artwork lookup failed; a later scan will retry."; }
            metadata.Save(value);
        }

        bool downloadsComplete = true;
        if (metadata.PosterFile(value) is null)
        {
            if (value.ArtworkSources.TryGetValue("Poster", out var poster)) value.PosterSourceUrl = poster.Url;
            if (value.PosterSourceUrl is not null)
            {
                await SavePosterAsync(value, token).ConfigureAwait(false);
                downloadsComplete = metadata.PosterFile(value) is not null;
                metadata.Save(value);
            }
        }
        foreach (var source in value.ArtworkSources.Values.Where(i => i.Type != "Poster" && TitleArtworkTypes.Canonical(i.Type) == i.Type))
        {
            token.ThrowIfCancellationRequested();
            if (metadata.ArtworkFile(value, source.Type) is not null
                && value.ArtworkFiles[source.Type].SourceUrl == source.Url) continue;
            try
            {
                var (bytes, mime) = await DownloadAsync(source.Url, token).ConfigureAwait(false);
                await PublishImageAsync(value, source.Type, source.Url, bytes, mime, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException)
            { downloadsComplete = false; log.Write("WARN", $"Title artwork download failed: {value.Name}, {source.Type}. A later scan will retry."); }
        }
        if (downloadsComplete && value.ArtworkDiscoveryVersion >= EnrichmentVersion)
        {
            value.ArtworkVersion = EnrichmentVersion; value.ArtworkFetchedUtc ??= DateTimeOffset.UtcNow;
            value.ArtworkMessage = null;
        }
        else
        {
            value.ArtworkVersion = 0;
            value.ArtworkMessage ??= "Some title artwork is unavailable; a later scan will retry.";
        }
        token.ThrowIfCancellationRequested(); metadata.Save(value);
        if (value.DetailsMessage is not null) log.Write("WARN", value.Name + ": " + value.DetailsMessage);
        if (value.ArtworkMessage is not null) log.Write("WARN", value.Name + ": " + value.ArtworkMessage);
        log.Write("INFO", $"Title enrichment complete: {value.Name}; details={value.DetailsVersion}, artwork={value.ArtworkVersion}");
    }

    private async Task PublishImageAsync(DvdMetadata value, string type, string? sourceUrl, byte[] bytes, string mime, CancellationToken token)
    {
        string prefix = type == "Poster" ? "poster" : "artwork-" + type.ToLowerInvariant();
        string extension = mime == "image/png" ? ".png" : ".jpg";
        string file = prefix + "-" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() + extension;
        string directory = metadata.DirectoryFor(value.Id); Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, "pending-" + Guid.NewGuid().ToString("N") + extension);
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            try
            {
                var size = services.GetRequiredService<IImageProcessor>().GetImageDimensions(temporary);
                if (size.Width <= 0 || size.Height <= 0 || size.Width > 16384 || size.Height > 16384 || (long)size.Width * size.Height > 40_000_000)
                    throw new IOException("Provider image dimensions exceed limits.");
            }
            catch (Exception e) when (e is not OperationCanceledException) { throw new IOException("Provider image is invalid.", e); }
            token.ThrowIfCancellationRequested();
            metadata.PublishArtwork(value, temporary, file, type, mime, sourceUrl);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
