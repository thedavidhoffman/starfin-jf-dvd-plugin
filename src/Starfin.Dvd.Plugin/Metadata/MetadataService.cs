using Starfin.Dvd.Plugin.Import;
using Starfin.Dvd.Plugin.Library;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Starfin.Dvd.Plugin.Metadata;

public sealed record IdentifyResult(Guid CandidateId, string Type, string Name, int? Year, string? Overview, string? PosterPath);
public sealed record IdentifySearch(IReadOnlyList<IdentifyResult> Results, IReadOnlyList<string> Errors);

public sealed partial class MetadataService(LibraryStore libraries, MetadataStore metadata, OperationLog log,
    IServiceProvider services, IHttpClientFactory http)
{
    private readonly MetadataLocks _locks = new();
    private readonly ConcurrentDictionary<Guid, (Guid MetadataId, MetadataCandidate Candidate, DateTimeOffset Expires)> _candidates = new();

    public async Task EnsureAsync(Guid libraryId, Guid discId, CancellationToken token, ISet<Guid>? attemptedTitles = null)
    {
        using var libraryLease = libraries.BeginMetadata(libraryId);
        using var lease = await _locks.AcquireAsync(LockKey(libraryId, discId), token).ConfigureAwait(false);
        var value = EnsureRecord(libraryId, discId);
        var logContext = libraries.FindDisc(discId);
        if (attemptedTitles is not null && !attemptedTitles.Add(value.Id)) return;
        if (value.Status == "matched")
        {
            await EnrichAsync(value, token).ConfigureAwait(false);
            return;
        }
        if (value.AttemptedUtc is not null && value.Status != "error" && value.MatchingVersion >= MetadataMatcher.Version) return;
        log.Write("INFO", $"Matching metadata v{MetadataMatcher.Version}: query={JsonSerializer.Serialize(value.QueryName)} year={value.QueryYear?.ToString() ?? "unknown"}", libraryId, discId, logContext?.Disc.Name, logContext?.Library.Name);
        var results = await LookupAsync(value.QueryName, value.QueryYear, token).ConfigureAwait(false);
        var assessments = results.Results.Select(r => MetadataMatcher.Assess(value.QueryName, value.QueryYear, r)).ToArray();
        foreach (var assessment in assessments)
            log.Write("INFO", "Metadata candidate: " + JsonSerializer.Serialize(new {
                assessment.Candidate.Name, assessment.Candidate.Year, assessment.Candidate.Type,
                assessment.Candidate.ProviderName, assessment.Eligible, assessment.Plausible, assessment.Strength, assessment.Reason }), libraryId, discId, logContext?.Disc.Name, logContext?.Library.Name);
        var plausible = assessments.Where(a => a.Plausible).ToArray();
        var selection = MetadataMatcher.Select(assessments);
        value.AttemptedUtc = DateTimeOffset.UtcNow;
        value.MatchingVersion = MetadataMatcher.Version;
        // Never choose a movie merely because the series provider was unavailable (or vice versa).
        if (selection.Candidate is not null && results.Errors.Count == 0)
            await ApplyCandidateAsync(value, selection.Candidate, "automatic", token).ConfigureAwait(false);
        else
        {
            value.Status = results.Errors.Count > 0 ? "error" : "unmatched";
            value.Message = results.Errors.Count > 0 ? string.Join(" ", results.Errors)
                : results.Results.Count == 0 ? "Providers returned no candidates. Use Identify to search again."
                : selection.Reason;
            metadata.Save(value);
        }
        log.Write("INFO", "Metadata " + value.Status + ": " + JsonSerializer.Serialize(new {
            value.Name, candidates = assessments.Length, plausible = plausible.Length, value.Message,
            selectedProvider = results.Errors.Count == 0 ? selection.Candidate?.ProviderName : null,
            selectionReason = results.Errors.Count == 0 ? selection.Reason : "Provider lookup failed; automatic selection withheld." }), libraryId, discId, logContext?.Disc.Name, logContext?.Library.Name);
    }

    private Guid LockKey(Guid libraryId, Guid discId)
    {
        var match = libraries.FindDisc(discId) ?? throw new ArgumentException("Unknown disc.");
        if (match.Library.Id != libraryId) throw new ArgumentException("Unknown library.");
        if (match.Disc.MetadataId is Guid existing && metadata.Read(existing)?.Status == "matched") return existing;
        return MetadataStore.Identity(libraryId, match.Disc).Id;
    }

    private DvdMetadata EnsureRecord(Guid libraryId, Guid discId)
    {
        var library = libraries.Read().Libraries.FirstOrDefault(l => l.Enabled && l.Id == libraryId)
            ?? throw new ArgumentException("Unknown library.");
        var disc = library.Discs.FirstOrDefault(d => d.Id == discId) ?? throw new ArgumentException("Unknown disc.");
        var identity = MetadataStore.Identity(libraryId, disc);
        Guid id = disc.MetadataId ?? identity.Id;
        // Newly recognized folder layouts can replace old per-file identities.
        // Keep existing identifications intact; only regroup unresolved records.
        if (id != identity.Id && metadata.Read(id)?.Status != "matched")
        {
            id = identity.Id;
            log.Write("INFO", "Regrouping unresolved metadata under title: " + identity.Name, libraryId, discId, disc.Name, library.Name);
        }
        var value = metadata.Read(id) ?? new DvdMetadata { Id = id, Name = identity.Name,
            Year = identity.Year, QueryName = identity.Name, QueryYear = identity.Year };
        if (metadata.Read(id) is null) metadata.Save(value);
        metadata.PruneArtwork(value.Id);
        // A corrected filename/year should retry without changing shared metadata
        // identity or overwriting an existing manual/automatic identification.
        if (value.Status != "matched" && (value.QueryName != identity.Name || value.QueryYear != identity.Year))
        {
            value.QueryName = identity.Name; value.QueryYear = identity.Year;
            value.Name = identity.Name; value.Year = identity.Year;
            value.AttemptedUtc = null;
            metadata.Save(value);
        }
        libraries.Update(c =>
        {
            var current = c.Libraries.Single(l => l.Id == libraryId).Discs.Single(d => d.Id == discId);
            if (current.MetadataId is Guid previous && previous != id)
                c.RetiredMetadata.TryAdd(previous, DateTimeOffset.UtcNow);
            current.MetadataId = id; current.DiscNumber = identity.DiscNumber; current.SideNumber = identity.SideNumber;
        });
        return value;
    }

    public async Task<DvdMetadata> GetAsync(Guid libraryId, Guid discId, CancellationToken token)
    {
        using var libraryLease = libraries.BeginMetadata(libraryId);
        using var lease = await _locks.AcquireAsync(LockKey(libraryId, discId), token).ConfigureAwait(false);
        return EnsureRecord(libraryId, discId);
    }

    private async Task<MetadataSearch> LookupAsync(string name, int? year, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 250 || year is < 1800 or > 2200)
            throw new ArgumentException("Enter a title of at most 250 characters and an optional valid year.");
        var result = await services.GetRequiredService<IMetadataLookup>().SearchAsync(name.Trim(), year, token).ConfigureAwait(false);
        // Providers may return the same entity. Only shared provider IDs prove duplication;
        // matching names alone must not collapse remakes or movie/series ambiguity.
        var unique = new List<MetadataCandidate>();
        foreach (var candidate in result.Results)
        {
            int index = unique.FindIndex(existing => existing.Type == candidate.Type && !MetadataMatcher.ConflictingIds(existing, candidate) && existing.ProviderIds.Any(id =>
                candidate.ProviderIds.Any(other => string.Equals(id.Key, other.Key, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(id.Value) && string.Equals(id.Value, other.Value, StringComparison.OrdinalIgnoreCase))));
            if (index < 0) unique.Add(candidate);
            else
            {
                var current = unique[index];
                var preferred = MetadataMatcher.IsTmdb(candidate) && !MetadataMatcher.IsTmdb(current) ? candidate : current;
                var fallback = ReferenceEquals(preferred, candidate) ? current : candidate;
                var ids = new Dictionary<string, string>(current.ProviderIds, StringComparer.OrdinalIgnoreCase);
                foreach (var id in candidate.ProviderIds) ids.TryAdd(id.Key, id.Value);
                // Shared IDs establish identity, so retain a known year when the
                // preferred provider omits it. Text-only equivalence never enters
                // this merge, and a supplied preferred year is not overwritten.
                unique[index] = preferred with { ProviderIds = ids, Year = preferred.Year ?? fallback.Year, ImageUrl = preferred.ImageUrl ?? fallback.ImageUrl,
                    Overview = preferred.Overview ?? fallback.Overview };
            }
        }
        return new(unique, result.Errors);
    }

    public async Task<IdentifySearch> SearchAsync(Guid libraryId, Guid discId, string name, int? year, CancellationToken token)
    {
        var value = await GetAsync(libraryId, discId, token).ConfigureAwait(false);
        var result = await LookupAsync(name, year, token).ConfigureAwait(false);
        foreach (var entry in _candidates.Where(p => p.Value.Expires < DateTimeOffset.UtcNow)) _candidates.TryRemove(entry.Key, out _);
        while (_candidates.Count > 200) _candidates.TryRemove(_candidates.First().Key, out _);
        var choices = result.Results.Take(100).Select(candidate =>
        {
            Guid id = Guid.NewGuid();
            _candidates[id] = (value.Id, candidate, DateTimeOffset.UtcNow.AddMinutes(15));
            return new IdentifyResult(id, candidate.Type, candidate.Name, candidate.Year, candidate.Overview,
                candidate.ImageUrl is null ? null : $"Starfin/Dvd/Configuration/Metadata/Candidates/{id:D}/Poster");
        }).ToArray();
        return new(choices, result.Errors);
    }

    private (Guid MetadataId, MetadataCandidate Candidate, DateTimeOffset Expires) Candidate(Guid id)
    {
        if (!_candidates.TryGetValue(id, out var candidate) || candidate.Expires < DateTimeOffset.UtcNow)
            throw new ArgumentException("Search result expired. Search again.");
        return candidate;
    }

    public async Task<DvdMetadata> ApplyAsync(Guid libraryId, Guid discId, Guid candidateId, CancellationToken token)
    {
        using var libraryLease = libraries.BeginMetadata(libraryId);
        using var lease = await _locks.AcquireAsync(LockKey(libraryId, discId), token).ConfigureAwait(false);
        var value = EnsureRecord(libraryId, discId);
        var logContext = libraries.FindDisc(discId);
        var choice = Candidate(candidateId);
        if (choice.MetadataId != value.Id) throw new ArgumentException("Search result belongs to another title.");
        await ApplyCandidateAsync(value, choice.Candidate, "manual", token).ConfigureAwait(false);
        log.Write("INFO", "Metadata identified: " + value.Name + " (" + value.Type + ")", libraryId, discId, logContext?.Disc.Name, logContext?.Library.Name);
        return value;
    }

    private async Task ApplyCandidateAsync(DvdMetadata value, MetadataCandidate candidate, string source, CancellationToken token)
    {
        value.Name = candidate.Name; value.Year = candidate.Year; value.Type = candidate.Type;
        value.Overview = candidate.Overview; value.ProviderIds = candidate.ProviderIds; value.ProviderName = candidate.ProviderName;
        value.Status = "matched"; value.MatchSource = source; value.Message = null;
        value.Details = null; value.DetailsVersion = value.ArtworkDiscoveryVersion = value.ArtworkVersion = 0;
        value.DetailsMessage = value.ArtworkMessage = null; value.DetailsFetchedUtc = value.ArtworkFetchedUtc = null;
        value.ArtworkSources = []; value.ArtworkFiles = [];
        value.PosterSelectedManually = false;
        value.PosterFile = null; value.PosterMimeType = null; value.PosterSourceUrl = candidate.ImageUrl;
        token.ThrowIfCancellationRequested();
        metadata.Save(value);
        await EnrichAsync(value, token).ConfigureAwait(false);
    }

    private async Task SavePosterAsync(DvdMetadata value, CancellationToken token)
    {
        if (value.PosterSourceUrl is null) return;
        try
        {
            var (bytes, mime) = await DownloadAsync(value.PosterSourceUrl, token).ConfigureAwait(false);
            await PublishImageAsync(value, "Poster", value.PosterSourceUrl, bytes, mime, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            value.Message = "Metadata saved; poster download failed. A later scan will retry.";
            log.Write("WARN", value.Message + " " + value.Name);
        }
    }

    public Task<(byte[] Bytes, string Mime)> PreviewAsync(Guid id, CancellationToken token) =>
        DownloadAsync(Candidate(id).Candidate.ImageUrl ?? throw new ArgumentException("No poster available."), token);

    private async Task<(byte[] Bytes, string Mime)> DownloadAsync(string url, CancellationToken token)
    {
        // URLs come only from server-side provider results, never from an Apply request.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new IOException("Unsupported poster address.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = http.CreateClient();
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const int limit = 10 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new IOException("Poster exceeds size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (output.Length + count > limit) throw new IOException("Poster exceeds size limit.");
            output.Write(buffer, 0, count);
        }
        byte[] data = output.ToArray();
        string mime = data.Length >= 3 && data[0] == 255 && data[1] == 216 && data[2] == 255 ? "image/jpeg"
            : data.Length >= 8 && data.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
            : throw new IOException("Provider did not return a JPEG or PNG poster.");
        return (data, mime);
    }
}
