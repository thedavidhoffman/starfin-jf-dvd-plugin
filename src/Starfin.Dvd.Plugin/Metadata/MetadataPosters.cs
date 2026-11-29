using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Starfin.Dvd.Plugin.Metadata;

public sealed record PosterChoice(Guid CandidateId, string? ProviderName, string PreviewPath, bool Current, int? Width = null, int? Height = null);
public sealed record PosterChoices(IReadOnlyList<PosterChoice> Results, string? Message);

public sealed partial class MetadataService
{
    private sealed record PosterCandidate(Guid MetadataId, string Identity, MetadataArtworkCandidate Image, DateTimeOffset Expires);
    private readonly ConcurrentDictionary<Guid, PosterCandidate> _posters = new();
    private static string PosterIdentity(DvdMetadata value) => JsonSerializer.Serialize(new
    {
        value.Type, Ids = value.ProviderIds.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
    });

    public async Task<PosterChoices> PostersAsync(Guid libraryId, Guid discId, CancellationToken token)
    {
        var value = await GetAsync(libraryId, discId, token).ConfigureAwait(false);
        if (value.Status != "matched" || value.ProviderIds.Count == 0)
            throw new ArgumentException("Identify this title before choosing a poster.");
        var result = await services.GetRequiredService<IMetadataLookup>().PostersAsync(Identity(value), token).ConfigureAwait(false);
        foreach (var pair in _posters.Where(p => p.Value.Expires < DateTimeOffset.UtcNow)) _posters.TryRemove(pair.Key, out _);
        while (_posters.Count > 1000) _posters.TryRemove(_posters.First().Key, out _);
        var choices = result.Images.Where(i => i.Type == "Poster").DistinctBy(i => i.Url).Take(200).Select(image =>
        {
            Guid id = Guid.NewGuid();
            _posters[id] = new(value.Id, PosterIdentity(value), image, DateTimeOffset.UtcNow.AddMinutes(15));
            return new PosterChoice(id, image.ProviderName, $"Starfin/Dvd/Configuration/Metadata/Posters/{id:D}", image.Url == value.PosterSourceUrl,
                image.Width, image.Height);
        }).ToArray();
        return new(choices, result.Message);
    }

    private PosterCandidate PosterCandidateFor(Guid id) =>
        _posters.TryGetValue(id, out var choice) && choice.Expires > DateTimeOffset.UtcNow
            ? choice : throw new ArgumentException("Poster choices expired. Reopen Choose poster.");

    public Task<(byte[] Bytes, string Mime)> PosterPreviewAsync(Guid id, CancellationToken token) =>
        DownloadAsync(PosterCandidateFor(id).Image.Url, token);

    public async Task<DvdMetadata> ApplyPosterAsync(Guid libraryId, Guid discId, Guid candidateId, CancellationToken token)
    {
        using var libraryLease = libraries.BeginMetadata(libraryId);
        using var lease = await _locks.AcquireAsync(LockKey(libraryId, discId), token).ConfigureAwait(false);
        var value = EnsureRecord(libraryId, discId);
        var choice = PosterCandidateFor(candidateId);
        if (choice.MetadataId != value.Id || choice.Identity != PosterIdentity(value))
            throw new ArgumentException("Title identification changed. Reopen Choose poster.");
        var (bytes, mime) = await DownloadAsync(choice.Image.Url, token).ConfigureAwait(false);
        value.PosterSourceUrl = choice.Image.Url;
        value.ArtworkSources["Poster"] = choice.Image;
        value.PosterSelectedManually = true;
        await PublishImageAsync(value, "Poster", choice.Image.Url, bytes, mime, token).ConfigureAwait(false);
        return value;
    }
}
