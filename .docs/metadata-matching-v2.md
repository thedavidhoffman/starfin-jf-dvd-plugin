# Automatic metadata matching, rules version 2

Automatic matching still searches Jellyfin movie and series providers together.
Manual Identify and the library/client metadata response are unchanged.

## Acceptance rules

- Accept one unambiguous exact title even without a supplied year. Case,
  punctuation, a leading English article and `&` versus `and` are normalized.
- With a supplied year, require the candidate's year to match. Allow a shortened
  or expanded name when the complete shorter title contains at least two words
  and appears contiguously in the longer title. This supports names such as
  `Buck Rogers` / `Buck Rogers in the 25th Century` without a disc-specific rule.
- Do not discard numeric/Roman sequel tokens to create a shortened-title match.
  Ordinals such as `25th` in an expanded title are not treated as sequel numbers.
- Accept only when exactly one plausible candidate remains and it is eligible.
  Movie/series ambiguity, multiple adaptations, unknown candidate years when a
  year was supplied, and plausible expanded names without a query year block
  automatic selection. Related one-word titles also block yearless selection.
- Provider failures block acceptance. Duplicate provider results continue to be
  merged only using shared provider identifiers, never names alone.

This is deterministic matching, not a fuzzy-score or first-result selection.
Uniqueness is assessed within returned provider results; it is not a guarantee
that an unknown alternative does not exist. A year remains useful for remakes.

## Retry and preservation

Metadata records gain an additive `matchingVersion` field; missing values read
as zero. The storage schema remains `starfin-dvd-metadata/1`.

On the next library scan, previously attempted unmatched records with an older
matching version are searched again. Once attempted with version 2, unchanged
unmatched records are not repeatedly searched. Provider errors retain their
existing retry behavior. Correcting an unmatched title's parsed name/year also
clears its prior attempt so it can be searched again.

Already matched records, including all manual identifications, remain untouched
apart from existing retries for missing poster downloads. Metadata IDs, multi-disc
grouping and DVD assets are unchanged. The scanner already runs metadata matching
after reusable ready-disc processing, so this change does not force DVD extraction.

## Diagnostics and verification

The operation log records matching version, query/year, each deduplicated
candidate's title/year/type/provider and assessment, and the final decision.
It distinguishes no results, insufficient title/year evidence, ambiguity and
provider errors. No poster URLs, credentials or provider payloads are logged.

Packaged in Windows x64 plugin 0.1.28. Plugin and native helper Release builds
succeeded with zero warnings/errors. No tests changed or run, live-provider
checks, deployment or production data edits. The existing check asserting that
every missing-year query must remain unmatched now represents the old behavior;
update it when test work is authorized. Focused verification should cover unique
yearless titles, remakes, movie/series ambiguity, shortened names with matching
years, sequel numbers, provider errors, versioned retries, corrected queries,
shared multi-disc records and preservation of manual identifications.
