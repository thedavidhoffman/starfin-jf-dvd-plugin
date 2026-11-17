using System.Text;
using System.Text.RegularExpressions;

namespace Starfin.Dvd.Plugin.Import;

/// <summary>Conservative title matching across movie and series search results.</summary>
internal static class MetadataMatcher
{
    public const int Version = 2;
    internal sealed record Assessment(MetadataCandidate Candidate, bool Eligible, bool Plausible, string Reason);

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
            return new(candidate, false, true, "Candidate year is unknown; cannot confirm supplied year.");
        if (year is null && !exact)
            return new(candidate, false, true, "Expanded/shortened title requires a matching year.");
        return new(candidate, true, true, exact
            ? (year is null ? "Exact title; no query year supplied." : "Exact title and year.")
            : "Complete shortened/expanded title and matching year.");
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
