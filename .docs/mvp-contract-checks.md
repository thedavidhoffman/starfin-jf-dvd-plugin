# MVP contract verification — November 18, 2026

Updated the isolated checks for the current `/Info`, image `tag`, and duration-only
contracts. No installed-server data, real ISO scans, packaging, deployment or Roku
checks were performed.

## Changes

- Discovery verifies authentication under `/jellyfin`, assembly version, no-store,
  exactly two response fields, the current Home tag, and removal of `/Version`.
- Artwork fixtures emit `tag`; checks cover Home cache revalidation, legacy `v`
  remaining unversioned, upload/reset identities, failed uploads, stable store
  reloads and library renames. Poster checks prove metadata timestamp changes do
  not change the image identity, while replacing the poster does.
- Duration checks use synthetic manifests and native events through the production
  event handler, then read real HTTP snapshots. They cover exact coordinates,
  chapter entry, missing/nonlinear/ambiguous/malformed timing, explicit null
  serialization, retention, replacement, terminal cleanup and stale generations.
- Extracted native event application into a private method so tests do not copy
  the production lifecycle logic. No public API was added for testing.
- Plugin HTTP fixtures now reproduce Jellyfin's null-omission/naming options.
  The duration property remains explicitly null when unavailable.
- Import checks needed the artwork-store/application-path registrations introduced
  by the artwork feature. The first run exposed this stale fixture; it is corrected.

## Results

Final Release solution build: **zero warnings and zero errors**.

| Suite | Passed checks |
| --- | ---: |
| Parser | 13 |
| Import | 36 |
| Metadata | 63 |
| Artwork | 36 |
| Home artwork caching | 35 |
| Duration | 29 |
| Hardening | 21 |
| Migration | 18 |
| Library/discovery client | 8 |
| Configuration browser | 23 |
| Artwork browser | 14 |
| **Total** | **296** |

Build: `dotnet build Starfin.Dvd.slnx -c Release --no-restore`.
Checks used the Release parser/import/metadata/plugin check executables, without
live/catalog-data options, plus `node tests/folder-picker-checks.cjs` and
`node tests/artwork-ui-checks.cjs`. Browser checks used headless Edge and isolated
fixtures. Backend data was written under unique workspace `artifacts` directories.

The first duration run lacked a visible-disc fixture and correctly received 404;
the fixture now registers its synthetic disc rather than bypassing availability.
Crashed test apphosts briefly held binaries during an intermediate rebuild. The
final build completed cleanly after those processes exited; corrected suites passed.

## Remaining gaps

These checks do not validate native timing against a real DVD, actual Jellyfin image
encoding, Roku playback, full-feature continuity, prolonged pause/recovery or HLS
segment authentication on-device. Image processing is a test double; native session
duration events are synthetic. No package was created for these changes.
