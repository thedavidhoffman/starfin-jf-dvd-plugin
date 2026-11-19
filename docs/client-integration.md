# Client integration

Use the [OpenAPI specification](openapi.yaml) for endpoint and object definitions.
Authenticate every request with Jellyfin's `Authorization: MediaBrowser ...` header,
including images, playlists and segments. Resolve returned paths relative to the
configured server base URL, preserving any base path such as `/jellyfin`.

## Discovery and library browsing

Call `/Starfin/Dvd/Info` after authentication. Its `version` and `homeImageTag`
allow the client to discover the plugin and request Home artwork without loading
the catalog. A successful response confirms availability, not playback readiness.
See [discovery](plugin-discovery.md) for error handling and timeout guidance.

Fetch `/Starfin/Dvd/Libraries` when the user opens DVDs. Each enabled library
supplies its name, ID, artwork path and detail path. A configured server folder is
one library; nested folders do not create library navigation levels.

The library detail response's `titles` array contains disc entries. Group entries
with the same non-null `metadataId` into one title card, preserving each disc's ID,
`discNumber`, `sideNumber` and `manifestPath`. Treat entries without a metadata ID
as separate discs. The catalog's `titleCount` counts visible discs, not grouped cards.

Use metadata name/year when present and supplied `posterPath` values for posters.
Metadata and posters may be unavailable; retain a disc-name and placeholder fallback.
Use each library's `artworkPath` for a multi-library chooser. A single-library client
can open its contents directly. See [artwork](artwork.md) for resizing and cache tags.

## Opening a DVD

Fetch the selected disc's manifest and inspect playback availability and session
capabilities. Start a native session using `session.startPath`; do not interpret
static scanner command bytes or infer playback actions from title numbers.

Follow the [session lifecycle](native-sessions.md), [transport controls](transport-controls.md),
[return-to-menu behavior](return-to-menu.md), and [automatic-action rules](menu-auto-action.md).
Keep heartbeats running while paused or on menus. Start media once per playback ID,
discard stale events, and release the session when leaving the DVD.

## Administration and access

Folder configuration, scans, identification, uploads and logs require elevated
Jellyfin access. Ordinary client discovery and playback require authentication.
Configured DVD libraries are currently plugin-wide; the plugin does not apply
Jellyfin's ordinary per-library user restrictions to these separate DVD libraries.

Metadata identification applies to the shared title group. Scans run on the server
and continue after the configuration page closes. Artwork uploads are independent
of ISO scans and use stable library IDs.
