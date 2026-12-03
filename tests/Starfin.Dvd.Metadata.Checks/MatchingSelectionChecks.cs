using Starfin.Dvd.Plugin.Library;
using Starfin.Dvd.Plugin.Metadata;
using Starfin.Dvd.Plugin.Import;

static class MatchingSelectionChecks
{
    public static Task Run(LibraryStore libraries, MetadataStore metadata, MetadataService service, Lookup lookup, Action<bool, string> check) =>
        new Scenarios(libraries, metadata, service, lookup, check).Run();

    private sealed class Scenarios(LibraryStore libraries, MetadataStore metadata, MetadataService service, Lookup lookup, Action<bool, string> check)
    {
        private readonly Guid library = Guid.NewGuid();
        // Retained only for the version-upgrade scenario, which starts with an unresolved match.
        private (DiscRecord Disc, DvdMetadata Metadata) wrongYear;
        public async Task Run()
        {
            libraries.Update(c => c.Libraries.Add(new() { Id = library, Name = "Matching v3 fixtures", Path = Path.GetFullPath("artifacts/matching-fixtures") }));
            try
            {
                await EquivalentProvidersPreferTmdbWithoutMergingUnprovenIds();
                await ExactTitlesOutrankVariantsWithoutGuessingYears();
                await AmbiguousIdentitiesAndSearchFailuresRemainUnmatched();
                await SharedIdsMergeOnlyProvenIdentity();
                await MatchingVersionRetriesOnlyUnresolvedTitles();
            }
            finally { libraries.Update(c => c.Libraries.RemoveAll(l => l.Id == library)); }
        }

        private static MetadataCandidate Tmdb(string name, int? year, string id = "tmdb-one", string type = "Movie") =>
            new(type, name, year, null, new() { ["Tmdb"] = id }, "TheMovieDb", null);
        private static MetadataCandidate Omdb(string name, int? year, string id = "tt-one") =>
            new("Movie", name, year, null, new() { ["Imdb"] = id }, "The Open Movie Database", null);
        private async Task<(DiscRecord Disc, DvdMetadata Metadata)> Search(string name, int? year, MetadataCandidate[] candidates, string[]? errors = null)
        {
            // Unique folder keeps each scenario's metadata independent.
            var disc = new DiscRecord { Id = Guid.NewGuid(), Name = name,
                RelativePath = $"{Guid.NewGuid():N}/{name}{(year.HasValue ? $" ({year})" : "")}.iso", State = "ready" };
            libraries.Update(c => c.Libraries.Single(l => l.Id == library).Discs.Add(disc));
            lookup.Result = new(candidates, errors ?? []);
            await service.EnsureAsync(library, disc.Id, default);
            return (disc, metadata.Read(DvdTitleGrouping.Identity(library, disc).Id)!);
        }

        private async Task EquivalentProvidersPreferTmdbWithoutMergingUnprovenIds()
        {
            foreach (string title in new[] { "Mysterious Island", "The Time Machine" })
            foreach (bool reversed in new[] { false, true })
            {
                int year = title == "Mysterious Island" ? 1961 : 1960;
                var tmdb = Tmdb(title, year); var omdb = Omdb(title, year);
                MetadataCandidate[] candidates = reversed ? [omdb, tmdb] : [tmdb, omdb];
                var result = await Search(title, year, [.. candidates, Tmdb("The Amber " + title, null, "weak", "Series")]);
                check(result.Metadata.Status == "matched" && result.Metadata.ProviderName == "TheMovieDb",
                    "Equivalent provider matches prefer TMDb regardless of order: " + title);
                check(!result.Metadata.ProviderIds.ContainsKey("Imdb"), "Text-equivalent candidates do not merge provider IDs");
            }
        }

        private async Task ExactTitlesOutrankVariantsWithoutGuessingYears()
        {
            var exact = await Search("The Time Machine", 1960,
                [Tmdb("The Time Machine: The Journey Back", 1960, "variant"), Omdb("The Time Machine", 1960)]);
            check(exact.Metadata.ProviderName == "The Open Movie Database", "Exact OMDb result beats weaker TMDb variant");
            foreach (bool reversed in new[] { false, true })
            {
                var unknown = Tmdb("The Time Machine", null);
                var variant = Omdb("The Time Machine: The Journey Back", 1960);
                var ambiguous = await Search("The Time Machine", 1960, reversed ? [variant, unknown] : [unknown, variant]);
                check(ambiguous.Metadata.Status == "unmatched" && ambiguous.Metadata.Message!.Contains("stronger title match"),
                    "Exact unknown-year title prevents weaker expanded-title selection in either order");
            }
            var confirmed = await Search("The Time Machine", 1960,
                [Tmdb("The Time Machine", 1960), Omdb("The Time Machine: The Journey Back", null)]);
            check(confirmed.Metadata.Status == "matched", "Confirmed exact match still beats unknown-year variant");
            var fallback = await Search("Mysterious Island", 1961, [Omdb("Mysterious Island", 1961)]);
            check(fallback.Metadata.Status == "matched", "OMDb fallback works without a suitable TMDb result");
        }

        private async Task AmbiguousIdentitiesAndSearchFailuresRemainUnmatched()
        {
            var conflict = await Search("Conflict", 2000, [Tmdb("Conflict", 2000) with { ProviderIds = new() { ["Tmdb"] = "one", ["Imdb"] = "tt-a" } }, Omdb("Conflict", 2000, "tt-b")]);
            check(conflict.Metadata.Status == "unmatched", "Conflicting shared provider IDs prevent text-based preference");
            var twoTmdb = await Search("Same Name", 2000, [Tmdb("Same Name", 2000, "one"), Tmdb("Same Name", 2000, "two"), Omdb("Same Name", 2000)]);
            check(twoTmdb.Metadata.Status == "unmatched", "Distinct TMDb candidates remain ambiguous");
            var types = await Search("Same Name", 2000, [Tmdb("Same Name", 2000), Tmdb("Same Name", 2000, "series", "Series")]);
            check(types.Metadata.Status == "unmatched", "Equally strong movie and series matches remain ambiguous");
            var remake = await Search("The Time Machine", null, [Tmdb("The Time Machine", 1960), Tmdb("The Time Machine", 2002, "remake")]);
            check(remake.Metadata.Status == "unmatched", "No-year remakes remain ambiguous");
            var noYear = await Search("Unique Title", null, [Omdb("Unique Title", 1980), Tmdb("Unique Title", 1980)]);
            check(noYear.Metadata.Status == "matched" && noYear.Metadata.ProviderName == "TheMovieDb", "No-year query accepts equivalent known-year exact matches");
            wrongYear = await Search("The Time Machine", 1960, [Tmdb("The Time Machine", 2002)]);
            check(wrongYear.Metadata.Status == "unmatched", "Conflicting known year stays rejected");
            var sequel = await Search("Rocky II", 1979, [Tmdb("Rocky III", 1979)]);
            check(sequel.Metadata.Status == "unmatched", "Different sequel numbers stay rejected");
            var outage = await Search("Exact Title", 2000, [Tmdb("Exact Title", 2000)], ["Series metadata lookup failed"]);
            check(outage.Metadata.Status == "error", "Search failure still withholds an otherwise exact automatic choice");
        }

        private async Task SharedIdsMergeOnlyProvenIdentity()
        {
            foreach (bool reversed in new[] { false, true })
            {
                var tmdb = Tmdb("Shared Identity", 2000) with { ProviderIds = new() { ["Tmdb"] = "shared", ["Imdb"] = "tt-shared" } };
                var omdb = Omdb("Shared Identity", 2000, "tt-shared");
                var shared = await Search("Shared Identity", 2000, reversed ? [omdb, tmdb] : [tmdb, omdb]);
                check(shared.Metadata.ProviderName == "TheMovieDb" && shared.Metadata.ProviderIds.Count == 2,
                    "Shared-ID deduplication retains TMDb representative in either order");
                var missingYear = await Search("Shared Identity", 2000, reversed ? [omdb, tmdb with { Year = null }] : [tmdb with { Year = null }, omdb]);
                check(missingYear.Metadata.Status == "matched" && missingYear.Metadata.ProviderName == "TheMovieDb" && missingYear.Metadata.Year == 2000,
                    "Shared-ID merge preserves OMDb year when TMDb omits it in either order");
                var knownYear = await Search("Shared Identity", 2000, reversed ? [omdb with { Year = 2001 }, tmdb] : [tmdb, omdb with { Year = 2001 }]);
                check(knownYear.Metadata.Status == "matched" && knownYear.Metadata.Year == 2000,
                    "Shared-ID merge never overwrites a known preferred year");
                var conflicting = tmdb with { Year = null, ProviderIds = new() { ["Tmdb"] = "conflicting", ["Imdb"] = "tt-other" } };
                var noBorrow = await Search("Shared Identity", 2000, reversed ? [omdb, conflicting] : [conflicting, omdb]);
                check(noBorrow.Metadata.ProviderName == "The Open Movie Database" && !noBorrow.Metadata.ProviderIds.ContainsKey("Tmdb"),
                    "Conflicting IDs cannot supply a missing year to TMDb");
                var unrelated = tmdb with { Year = null, ProviderIds = new() { ["Tmdb"] = "unproven" } };
                var textOnly = await Search("Shared Identity", 2000, reversed ? [omdb, unrelated] : [unrelated, omdb]);
                check(textOnly.Metadata.ProviderName == "The Open Movie Database" && !textOnly.Metadata.ProviderIds.ContainsKey("Tmdb"),
                    "Text-only equivalence cannot supply a missing year to TMDb");
            }
        }

        private async Task MatchingVersionRetriesOnlyUnresolvedTitles()
        {
            // An old unresolved match retries without touching a disc's assets.
            var old = wrongYear.Metadata; old.MatchingVersion = 2; metadata.Save(old);
            lookup.Result = new([Tmdb("The Time Machine", 1960)], []);
            int before = lookup.Calls;
            await service.EnsureAsync(library, wrongYear.Disc.Id, default);
            var retried = metadata.Read(old.Id)!;
            check(lookup.Calls == before + 1 && retried.Status == "matched" && retried.MatchingVersion == 3,
                "Version 2 unresolved metadata retries under version 3");
            foreach (string source in new[] { "automatic", "manual" })
            {
                retried.MatchSource = source; retried.MatchingVersion = 2; metadata.Save(retried);
                before = lookup.Calls;
                lookup.Result = new([Tmdb("Wrong Replacement", 2000)], []);
                await service.EnsureAsync(library, wrongYear.Disc.Id, default);
                check(lookup.Calls == before && metadata.Read(old.Id)!.Name == "The Time Machine",
                    "Version change preserves existing " + source + " identification");
            }
            // Manual search still offers distinct provider candidates.
            lookup.Result = new([Tmdb("The Time Machine", 1960), Omdb("The Time Machine", 1960)], []);
            var manual = await service.SearchAsync(library, wrongYear.Disc.Id, "The Time Machine", 1960, default);
            check(manual.Results.Count == 2, "Provider preference does not hide manual search choices");
        }
    }
}
