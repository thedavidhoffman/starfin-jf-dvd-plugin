# Scanned library client contract — plugin 0.1.16

Starfin should switch its library entry point from `Starfin/Dvd/Demos` to
`Starfin/Dvd/Libraries`. Embedded demos remain unchanged at the former endpoint
for regression testing; they are never injected into the new catalog. Robots
and Raiders appear in the new catalog only when scanned from configured folders.

All endpoints require Jellyfin authentication. Send `Authorization: MediaBrowser …`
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
The existing admin configuration API remains administrator-only.

## Verification

The local HTTP harness checks both real imported manifests, asset ranges,
authenticated menu and ISO HLS playlist/segment requests, base-path URLs and demo
regressions. It uses a test authentication handler, not a deployed Jellyfin server.
Roku still needs verification of the new discovery flow, segment authentication,
menu loop boundaries/audio, title selection and return-to-menu behavior.

Run the optional fixture integration check with:

```powershell
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release -- --catalog-data <isolated-import-data-directory> --library-live
```

That fixture directory must contain the two published test scans and their assets,
with source ISOs still at the recorded paths. The catalog is read, not rescanned.
