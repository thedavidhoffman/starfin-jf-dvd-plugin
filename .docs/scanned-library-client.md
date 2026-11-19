> Historical working document. For the current contract, see
> [client integration](../docs/client-integration.md) and [OpenAPI](../docs/openapi.yaml).

# Scanned library client contract â€” 0.1.18

The only discovery path is `Starfin/Dvd/Libraries`. `/Demos` and its media/playback
routes are removed. All scanned discs use the generic navigation interpreter.

Old reviewed results return `navigationStatus: "rescan-required"` in both the title
listing and manifest, with `playbackAvailable: false`, no `initialScreen`, no
`defaultSelection`, empty `playableTitles` and empty `menuMap.screens`. Show a rescan
message; do not reuse cached actions. Playback POST rejects old selections with
HTTP 409 `rescan-required`. After rescanning, refetch the catalog and manifest.
Normal partial results with a non-null starting screen remain renderable. A null
starting screen means navigation is unavailable, even when the scan completed.

The rest of the scanned-library wire contract below is unchanged.

All endpoints require Jellyfin authentication. Send `Authorization: MediaBrowser â€¦`
for catalogs, manifests, images, MP4 files, HLS playlists and HLS segments.
Configured libraries are plugin-wide and available to authenticated users; this
does not implement Jellyfin library-specific user restrictions.

## Discovery and navigation

1. GET `Starfin/Dvd/Libraries` returns `schemaVersion: starfin-dvd-library-catalog/1`
   and `libraries: [{id, name, libraryPath, titleCount}]` for enabled folders.
2. GET each selected `libraryPath` returns `schemaVersion: starfin-dvd-library/1`,
   `id`, `name`, and flat `titles: [{id, name, year, posterPath, manifestPath,
   navigationStatus, state, playbackAvailable}]`. Subfolders remain part of their
   configured library. Only discs with published scan results are included.
   Poster paths are currently null; year may be null. Metadata fetching is not
   implemented by this change. Show a placeholder when these values are absent.
3. GET the selected `manifestPath` returns `schemaVersion: starfin-dvd-disc/1`,
   `id`, `libraryId`, `name`, `mode: scanned-disc`, `generation`, `initialScreen`,
   `navigationStatus`, `navigation`, `menuMap`, `defaultSelection`, `playableTitles`,
   `disc`, `assets`, `playbackAvailable`, and `playback`.

Reuse the existing menu renderer with `menuMap`, `disc.menuAssets`, and button
geometry. IDs are persisted UUIDs, not the embedded demo slugs. Do not hardcode
title identities or assume every manifest has an initial screen/default selection.
For partial or unsupported navigation, respect unsupported actions and show an
unavailable state when no initial screen exists. Do not infer unsupported DVD commands.

Refresh the catalog after scans and when reopening the library. Fetch manifests
on title selection. A rescan publishes a new generation; stale generation asset
URLs can return 404, so refresh the manifest. Missing/changed source ISOs can
retain menus while `playbackAvailable` is false. Removed/disabled libraries and
their discs disappear from client discovery without deleting stored scan assets.

## Assets, streams and playback

Follow returned paths instead of constructing demo URLs. Paths are relative to
the configured Jellyfin server base URL, including any base path (for example,
`https://host/jellyfin/`); do not resolve them against the domain root.

- Images/MP4: `Starfin/Dvd/Discs/{id}/Assets/{generation}/{fileName}` supports
  authenticated GET, HEAD and ranges. Only published JPG/MP4 assets are accessible.
- Menu `previewLoop`: `Starfin/Dvd/Discs/{id}/Loops/{generation}~{assetId}/index.m3u8`.
  This uses the existing live HLS implementation, optimized imported MP4s, audio,
  increasing sequence numbers and idle cleanup. Resolve segment references
  relative to the playlist URL. Disable client looping and seeking, enable audio,
  and retain the still-image fallback while loading/buffering.
- `playback.startPath`: `Starfin/Dvd/Discs/{id}/Playback`. POST the same UUID
  `requestId`, title/chapter/audio selection contract used for demos. Follow the
  returned status, playlist, heartbeat and stop paths. Send heartbeats every 30
  seconds while playing and DELETE the stop path on exit. See
  [ISO playback](iso-playback-poc.md) for the request/session contract.

Playback constraints are unchanged: selected chapters, AC-3 audio selection,
no subtitles/Info Text, no seeking or watched-state integration. A selectable
menu action does not imply unsupported codecs/features can play. The source ISO
must still match its scanned size and modification time; rescan changed sources.

The client receives a projection, not the server's raw `libraries.json` or import
manifest. Server filesystem paths, scan errors and configuration are omitted.
The admin configuration API remains administrator-only.

## Verification

The local HTTP harness checks scanned manifests, asset ranges/HEAD, menu and ISO HLS,
authentication, session ownership, retry and cleanup. Migration checks verify retired
navigation cannot be served or played. Test authentication is not a device check.

```powershell
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release -- --catalog-data <isolated-import-data-directory> --library-live
```

Use only an isolated workspace copy: the migration harness temporarily adds and removes
synthetic catalog records there. Original ISOs are read-only; source paths must still
resolve for live checks. Discs with no starting screen are reported rather than claimed
as successful navigation/streaming checks. See [measured results](demo-removal.md).

Version 0.1.19 adds optional navigation report fields: menuScreens, uniqueMenuAssets, limitReached. Existing actions and endpoints are unchanged. See [current navigation limits](generic-navigation-0.1.19.md), especially authored post-title continuation.
