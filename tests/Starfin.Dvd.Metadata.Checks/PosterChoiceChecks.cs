using System.Net;
using System.Net.Http.Json;
using Starfin.Dvd.Plugin.Metadata;

sealed partial class MetadataScenarios
{
    private async Task PosterChoicesPreserveTitleAndManualSelection()
    {
        client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-User", "user");
        Check((await client.PostAsync(route + "/Posters", null)).StatusCode == HttpStatusCode.Forbidden,
            "Poster choices require administrator access");
        client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-User", "admin");
        var prior = metadata.Read(movieId)!;
        lookup.Artwork = [new("Poster", "https://images.example/alternate.jpg", "Images", 1000, 1500),
            new("Poster", "https://images.example/alternate.jpg", "Duplicate")];
        images.Payloads["/alternate.jpg"] = [255, 216, 255, 1, 217];
        int downloads = images.Requests;
        var response = await client.PostAsync(route + "/Posters", null);
        response.EnsureSuccessStatusCode();
        var choices = (await response.Content.ReadFromJsonAsync<PosterChoices>())!;
        Check(choices.Results.Count == 1 && images.Requests == downloads, "Browsing returns distinct choices without downloading images");
        var choice = choices.Results[0];
        Check(choice.Width == 1000 && choice.Height == 1500, "Poster choices expose original image dimensions");
        Check((await client.GetAsync("/jellyfin/" + choice.PreviewPath)).IsSuccessStatusCode, "Poster candidate preview is available");
        try { await service.ApplyPosterAsync(lib, first.Id, choice.CandidateId, default); throw new Exception("Wrong title accepted"); }
        catch (ArgumentException) { Check(true, "Poster choice cannot be applied to another title"); }
        images.Fail = true;
        Check((await client.PostAsJsonAsync(route + "/Posters/Apply", new { choice.CandidateId })).StatusCode == HttpStatusCode.ServiceUnavailable,
            "Failed poster download is reported");
        Check(metadata.Read(movieId)!.PosterFile == prior.PosterFile, "Failed selection preserves the existing poster");
        images.Fail = false;
        (await client.PostAsJsonAsync(route + "/Posters/Apply", new { choice.CandidateId })).EnsureSuccessStatusCode();
        var saved = metadata.Read(movieId)!;
        Check(saved.PosterSelectedManually && saved.PosterSourceUrl!.EndsWith("alternate.jpg") && saved.PosterFile != prior.PosterFile,
            "Selected poster is published and marked manual");
        Check(saved.Name == prior.Name && saved.Type == prior.Type && saved.ProviderIds.OrderBy(p => p.Key).SequenceEqual(prior.ProviderIds.OrderBy(p => p.Key)),
            "Choosing a poster preserves title identification");
        saved.ArtworkDiscoveryVersion = saved.ArtworkVersion = 0; metadata.Save(saved);
        lookup.Artwork = [new("Poster", "https://images.example/default.jpg", "Images")];
        await service.EnsureAsync(lib, movie.Id, default);
        Check(metadata.Read(movieId)!.ArtworkSources["Poster"].Url.EndsWith("alternate.jpg"), "Artwork rediscovery preserves manual poster choice");
        saved = metadata.Read(movieId)!; saved.ProviderIds["Tmdb"] = "changed"; metadata.Save(saved);
        Check((await client.PostAsJsonAsync(route + "/Posters/Apply", new { choice.CandidateId })).StatusCode == HttpStatusCode.BadRequest,
            "Choices from an obsolete title identification are rejected");
        saved.ProviderIds = prior.ProviderIds; metadata.Save(saved);
        lookup.Artwork = [];
    }
}
