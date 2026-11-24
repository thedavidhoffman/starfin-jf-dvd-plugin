using System.Text;
using System.Text.RegularExpressions;

namespace Starfin.Dvd.Plugin.Metadata;

/// <summary>Conservative title matching across movie and series search results.</summary>
internal static class MetadataMatcher
{
    public const int Version = 3;
    internal sealed record Assessment(MetadataCandidate Candidate, bool Eligible, bool Plausible, string Reason, int Strength = 0);
    internal sealed record Selection(MetadataCandidate? Candidate, string Reason);

    internal static bool IsTmdb(MetadataCandidate candidate) =>
        candidate.ProviderName is string provider && (provider.Equals("TheMovieDb", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("TMDb", StringComparison.OrdinalIgnoreCase));

    private static bool IsOmdb(MetadataCandidate candidate) =>
        candidate.ProviderName is string provider && (provider.Equals("The Open Movie Database", StringComparison.OrdinalIgnoreCase)
            || provider.Equals("OMDb", StringComparison.OrdinalIgnoreCase));

    internal static bool ConflictingIds(MetadataCandidate a, MetadataCandidate b) => a.ProviderIds.Any(id =>
        !string.IsNullOrWhiteSpace(id.Value) && b.ProviderIds.Any(other =>
            string.Equals(id.Key, other.Key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(other.Value)
            && !string.Equals(id.Value, other.Value, StringComparison.OrdinalIgnoreCase)));

    internal static Selection Select(IReadOnlyList<Assessment> assessments)
    {
        var eligible = assessments.Where(a => a.Eligible).ToArray();
        if (eligible.Length == 0) return new(null, "No strong title match with a compatible year. Use Identify.");
        int strength = eligible.Max(a => a.Strength);
        // An exact title with a missing year may be the intended work. Do not
        // select a weaker expanded title just because its year is available.
        // A confirmed exact match still outranks unknown-year variants.
        if (assessments.Any(a => a.Plausible && !a.Eligible && a.Candidate.Year is null && a.Strength > strength))
            return new(null, "Ambiguous metadata: a stronger title match has an unknown year. Use Identify.");
        var strongest = eligible.Where(a => a.Strength == strength).ToArray();
        // Provider agreement is not competing adaptations. Prefer TMDb only for
        // equivalent identities; never merge their IDs based on text similarity.
        // Weaker/unknown-year variants must not veto a confirmed exact match.
        var remaining = strongest.Where(a => !IsOmdb(a.Candidate) || !strongest.Any(b =>
            IsTmdb(b.Candidate) && b.Candidate.Type == a.Candidate.Type && a.Candidate.Year.HasValue
            && b.Candidate.Year == a.Candidate.Year && SameTitle(a.Candidate.Name, b.Candidate.Name)
            && !ConflictingIds(a.Candidate, b.Candidate))).ToArray();
        if (remaining.Length != 1)
            return new(null, $"Ambiguous metadata: {remaining.Length} equally strong candidates. Use Identify.");
        return new(remaining[0].Candidate, remaining.Length < strongest.Length
            ? "Preferred TMDb over equivalent OMDb title/year/type results."
            : "Selected the unique strongest eligible match.");
    }

    private static bool SameTitle(string a, string b) => MetadataStore.Normalize(a) == MetadataStore.Normalize(b)
        || Words(a).SequenceEqual(Words(b));

    public static Assessment Assess(string name, int? year, MetadataCandidate candidate)
    {
        string[] query = Words(name), result = Words(candidate.Name);
        bool exact = query.Length > 0 && (MetadataStore.Normalize(name) == MetadataStore.Normalize(candidate.Name)
            || query.SequenceEqual(result));
        // A shortened/expanded title must contain the complete shorter title in
        // order, not merely share a few words. Never discard sequel numbers.
        var shorter = query.Length <= result.Length ? query : result;
        var longer = query.Length <= result.Length ? result : query;
        bool sameNumbers = query.Where(HasNumber).SequenceEqual(result.Where(HasNumber));
        bool contained = shorter.Length > 0 && sameNumbers
            && Enumerable.Range(0, longer.Length - shorter.Length + 1)
                .Any(i => longer.Skip(i).Take(shorter.Length).SequenceEqual(shorter));
        bool variant = !exact && shorter.Length >= 2 && contained;
        if (!exact && !variant && year is null && contained)
            return new(candidate, false, true, "Related short title without a year; possible alternative adaptation.");
        if (!exact && !variant) return new(candidate, false, false, "Title does not match strongly enough.");
        if (year is not null && candidate.Year is not null && candidate.Year != year)
            return new(candidate, false, false, "Release year differs.");
        if (year is not null && candidate.Year is null)
            return new(candidate, false, true, "Candidate year is unknown; cannot confirm supplied year.", exact ? 2 : 1);
        if (year is null && !exact)
            return new(candidate, false, true, "Expanded/shortened title requires a matching year.");
        return new(candidate, true, true, exact
            ? (year is null ? "Exact title; no query year supplied." : "Exact title and year.")
            : "Complete shortened/expanded title and matching year.", exact ? 2 : 1);
    }

    // Ordinals inside an expanded title (e.g. "25th Century") are not sequel numbers.
    private static bool HasNumber(string word) => word.All(char.IsDigit)
        || word is "II" or "III" or "IV" or "V" or "VI" or "VII" or "VIII" or "IX" or "X";

    private static string[] Words(string value)
    {
        var words = Regex.Matches(value.Normalize(NormalizationForm.FormKC).Replace("&", " and "), @"[\p{L}\p{N}]+")
            .Select(m => m.Value.ToUpperInvariant()).ToArray();
        // Ignore only a leading article; words inside the title remain significant.
        return words.Length > 1 && (words[0] is "THE" or "A" or "AN") ? words[1..] : words;
    }
}
