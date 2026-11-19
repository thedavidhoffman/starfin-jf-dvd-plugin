# DVD metadata and configuration — 0.1.20

Configuration now has Libraries, Logs, and Diagnostics tabs. Libraries keeps folder
selection, saving, scan status/results and Identify together. Switching tabs does
not discard pending library edits. Logs loads on entry; Diagnostics shows bundled
FFmpeg status and the generated data location.

## Identification during scans

The scanner performs a metadata pass for every ready disc, including discs whose
unchanged assets/navigation were skipped. Metadata does not change the menu
processing profile or force media extraction. Provider/poster failures do not fail
the DVD import or disable playback. Operations are written to the existing log.

Standalone ISOs use their filename without `.iso`. A trailing `(YYYY)` is parsed
as the year. Files containing a distinct case-insensitive `Disc` or `Disk` plus a
positive number anywhere in their name use the immediate parent subfolder as the
shared metadata source. Spaces, dots, underscores, hyphens and leading zeros are
accepted: `Show Disc-01 complete.iso`, `DISK02.iso`, `disc_3.iso`.

Example: `Buck Rogers (1979)/Season 1 Disc 3.iso` shares metadata with the other
disc-marked files in that folder. `Disney/Raiders (1981).iso` uses its own filename.
Disc-marked files directly in the configured library root remain standalone;
the library label itself is not assumed to identify a movie/series. Groups are
scoped to a library and immediate subfolder; no fuzzy cross-folder grouping.

The plugin uses Jellyfin's `IProviderManager.GetRemoteSearchResults` for Movie and
Series in parallel, using the server's installed metadata providers, without
separate plugin API keys. Automatic acceptance requires a supplied year and exactly
one result matching both the year and normalized name (case/punctuation ignored).
Results of the same type sharing a provider ID count once; equal names alone do not.
Ambiguous results, missing years, and no matches remain available for Identify.
If a search reports a failure, its partial results are not automatically accepted.
Provider availability and provider-side error handling determine returned results.

Saved automatic and manual matches are reused. Unmatched records are not searched
again on every scan: use Identify to retry or change the query. Records with a
reported lookup error retry on a later scan. Missing downloaded posters retry
without replacing the match. Manual Identify searches both types, previews
posters and saves the selected result for every disc sharing the metadata ID.

## Storage

Under Jellyfin's `data/starfin-dvd/`:

```
libraries.json                       # disc metadataId and discNumber references
metadata/<metadataId>/metadata.json   # query, match, provenance, provider IDs
metadata/<metadataId>/poster-<id>.jpg  # or .png, based on returned image bytes
discs/<discId>/<generation>/...       # existing DVD assets and structure
logs/log.txt
```

Metadata IDs are deterministic per library/folder group or standalone disc ID.
Disc IDs and labels are preserved. JSON publication is atomic. Posters have
immutable filenames so metadata replacement cannot expose a partially written
image. Previous poster files are retained on correction; no automatic metadata
garbage collection is introduced. Posters accept JPEG/PNG, at most 10 MiB, with a
20-second download timeout. Search candidates expire after 15 minutes and are
held only in server memory; Apply accepts a candidate ID, never a client URL.

## Starfin contract (additive)

`GET Starfin/Dvd/Libraries/{libraryId}` keeps its schema and `titles` array.
Every disc entry adds `metadataId`, `discNumber`, and nullable `metadata`:

```json
{
  "id": "disc-id",
  "name": "Buck Rogers Season 1 Disc 3",
  "metadataId": "shared-metadata-id",
  "discNumber": 3,
  "metadata": {
    "name": "Buck Rogers in the 25th Century",
    "year": 1979,
    "type": "Series",
    "overview": "...",
    "providerIds": { "Tmdb": "..." },
    "status": "matched",
    "matchSource": "manual",
    "posterPath": "Starfin/Dvd/Images/Titles/shared-metadata-id/Poster?v=...",
    "message": null
  }
}
```

Types are `Movie`, `Series`, or null; status is `matched`, `unmatched`, or `error`;
matchSource is `automatic`, `manual`, or null. Unmatched metadata supplies the
parsed name/year with a null poster. Existing top-level `year` and `posterPath`
also reflect the shared metadata for compatibility. The disc Manifest response
adds the same metadata fields. No DVD title numbers or menu actions change.

Starfin should use `metadata.name/year/overview`, retain `name` as the disc label,
and fall back to its existing display when metadata is null. Fetch posterPath
relative to the configured Jellyfin base URL, preserving its base path and using
the same `Authorization: MediaBrowser ...` header as other plugin assets. Posters
require authentication; disabled libraries are not exposed. No client join needed.

### Optional poster width (0.1.21)

The poster endpoint accepts `width` from 1 through 2048 pixels, for GET and HEAD:
`Starfin/Dvd/Images/Titles/{metadataId}/Poster?v=...&width=252`.
Omit width to receive the original image. Invalid/noninteger widths return 400.
Height is rounded from the source aspect ratio, with a minimum of one pixel;
there is no cropping or stretching. Larger requested widths may upscale.

The plugin supplies the original path, modification time, dimensions, and quality
90 to Jellyfin's `IImageProcessor`. JPEG stays JPEG and PNG stays PNG. Jellyfin
owns generation and caching of resized images; the plugin serves the processor's
result as image bytes, never as a cache URL. Original poster files are unchanged.
Jellyfin may return the original if its encoder is unavailable or fails, following
its standard image-processing fallback. No plugin thumbnail directory is created.

Clients append width to the returned posterPath while retaining the `v` query,
authentication, and server base path. No manifest shape or scanner changes are
required, and no rescan is needed. The frontend must permit this query parameter
in its poster-path validation before adding it. This plugin change does not alter
the frontend. Focused checks use an image-processor double to verify dimensions,
cache inputs, image response, validation, authentication, HEAD and source preservation;
real cached encoding still needs validation against the running Jellyfin build.

Admin-only configuration routes:

- POST `Configuration/Libraries/{libraryId}/Discs/{discId}/Metadata`: initialize/read shared record; returns metadataId, queryName, queryYear, metadata.
- POST the same path plus `/Search`, body `{ "name": "...", "year": 1979 }`: results (candidateId, type, name, year, overview, posterPath) and errors.
- POST the same path plus `/Apply`, body `{ "candidateId": "..." }`: save confirmed match, return metadata view.
- GET `Configuration/Metadata/Candidates/{candidateId}/Poster`: authenticated admin preview.

All paths above are below `Starfin/Dvd/`. GET `Configuration/Libraries` adds a
metadata dictionary keyed by metadata ID for the configuration UI. Existing data
without references remains valid; next Scan or Identify creates the references.
The existing scanner still identifies disc records by relative ISO path. Moving
or renaming an ISO produces a new disc record and extraction; the old record is
marked missing. Metadata support does not implement file-move detection.

## Verification and rollout

Focused metadata checks cover naming/grouping, automatic acceptance, ambiguity,
shared lookup reuse, persistence, manual correction, provider/poster failures,
retry, cancellation, API permissions, base paths and library/manifest projection.
Import and existing client checks remain applicable. No installed catalog or ISO
is modified by checks. Install 0.1.20 and restart Jellyfin; scan libraries to add
metadata, or use Identify on existing results immediately. No rescanning of menu
assets is required for this feature. External provider matches and the rendered
dialog still need confirmation in the installed Jellyfin UI.
