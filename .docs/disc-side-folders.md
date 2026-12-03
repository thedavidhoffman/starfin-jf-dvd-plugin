# Title folders, discs and sides

The scanner recognizes numeric `disc`, `disk` and `side` markers in ISO filenames
and organizational folders. Matching is case-insensitive and accepts separators
such as spaces, periods, underscores and hyphens, plus leading zeroes.

Examples of supported relative paths:

| Path | Metadata title | Disc | Side |
| --- | --- | --- | --- |
| `Starship Troopers (1997)/Starship Troopers - side 1.iso` | Starship Troopers (1997) | null | 1 |
| `Starship Troopers (1997)/Side 2/movie.iso` | Starship Troopers (1997) | null | 2 |
| `Example (2000)/Disc 1/movie.iso` | Example (2000) | 1 | null |
| `Example (2000)/Disc 2/Side 1/movie.iso` | Example (2000) | 2 | 1 |
| `Example (2000)/Disc 2/Side 2.iso` | Example (2000) | 2 | 2 |
| `Example (2000)/Disc 2 - Side 1.iso` | Example (2000) | 2 | 1 |
| `Disney/Example (2000)/Disk_01/Side-02/movie.iso` | Example (2000) | 1 | 2 |
| `Example (2000) - Disc 2 - Side 1.iso` | Example (2000) | 2 | 1 |

All files belonging to the same title folder share a metadata identity within
their configured library, regardless of disc/side nesting. This does not introduce
nested libraries: the configured library root remains the navigation boundary.

Walk upward through folders consisting only of disc/side markers and separators,
then use the nearest remaining folder as the title. Do not continue into a
collection above it. For a numbered file directly under the library root, remove
the markers and use the remaining title and optional trailing year as the shared
metadata identity within that root. Case, whitespace and standalone separators
can vary. Edition names remain part of the title. Files without markers or without a title after removing
them retain their per-file identity. Numeric markers require word
boundaries: `Discipline` and `disc1extra` are not recognized. Letter sides (`Side A`)
and words (`Disc One`) are not included. When different filename titles in one
folder reuse the same disc and side numbers, the scanner groups by filename title
and year within that folder. The same rule applies when a named numbered set
sits beside a differently named unnumbered ISO and the folder name differs from
the numbered titles, or when two differently named sets each span multiple
numbered positions. The catalog retains this grouping on later scans,
and Identify uses the same groups. Prefer consistent numbering; if multiple
levels specify a number, filename values take precedence, then nearer folders.

## Existing libraries and client contract

On the next scan, unmatched old per-file records regroup under the derived title
identity and search using its name/year. Already identified records retain their
metadata identity and selection, including manual matches; they are not silently
merged into a different identified group. Existing DVD asset generations remain
reusable. Once a scan completes discovery, it hides paths confirmed absent before
importing files at new paths. A moved ISO is imported at its new path, and the
former record and assets remain available internally for recovery. If discovery
skips a link or cannot read a folder, the catalog retains entries in that path
and its descendants. Confirmed missing entries elsewhere are still hidden.
Discovery only saves new collection decisions for folders it could fully inspect.

An additive nullable integer `sideNumber` is returned beside `discNumber` in both
library title entries and disc manifests and persisted in the internal catalog.
For side-only paths, `discNumber` stays null; do not overload it with the side.
Starfin should group by `metadataId`, sort by disc then side number (with stable
name/ID tie-breaking), and label entries `Disc 2, Side 1`, `Side 1`, or `Disc 2`
as appropriate. Missing numbers should not be invented. Older responses omit
`sideNumber`; clients should treat that as null. Names and disc IDs are unchanged.

## Verification status

Packaged in Windows x64 plugin 0.1.29, including the missing-disc client filtering
fix. Plugin and native helper Release builds succeeded with zero warnings/errors.
No automated tests or deployment were performed. Synthetic path records can
verify this parser without additional DVDs.
When authorized, verify every example above plus stable grouping across siblings,
collection boundaries, old disc-only identities, unmatched-record migration,
manual-match preservation, marker boundaries and API side-number serialization.
