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

The library detail response's `titles` array sorts disc entries by metadata title
or disc name, ignoring case. For equal titles, earlier premiere dates come first
and entries with an unknown premiere date come last. Group entries
with the same non-null `metadataId` into one title card, preserving each disc's ID,
`discNumber`, `sideNumber` and `manifestPath`. Treat entries without a metadata ID
as separate discs. The catalog's `titleCount` counts visible discs, not grouped cards.

Use metadata name/year when present and supplied `posterPath` values for posters.
Metadata and posters may be unavailable; retain a disc-name and placeholder fallback.
Library entries expose nullable `premiereDate` for release-date sorting (series
premiere for TV, not DVD edition release). Fall back to `year` when missing without
inventing a displayed month/day. The nested `metadata` is a lightweight summary.
Fetch the entry's `metadataPath` only when full title information is needed; its
response includes `details` and an `artwork` map of tagged relative title-image URLs.
See [title metadata and artwork](title-metadata.md).
Use supplied paths rather than constructing image tags; append `width` when needed.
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

Continue refreshing session status while a menu is displayed: a timed DVD prompt
can advance without a button press. The server follows the authored continuation
after the menu's presentation interval; clients must not synthesize a button press
or send playback completion for a menu preview. Looping menus and indefinite
choices remain displayed. Button requests retain the normal session revision checks.
Use the snapshot's `automaticContinuation.timerId` and `expiresUtc`, together with
`serverTimeUtc`, for a display-only countdown. The descriptor is explicitly null
when inactive. Timing may arrive in a later revision of the same menu; update the
countdown without restarting its media. See [session timing](native-sessions.md#state-and-rendering)
for deadline semantics and the distinction from finite/indefinite still screens.

## Administration and access

Folder configuration, scans, identification, uploads and logs require elevated
Jellyfin access. Ordinary client discovery and playback require authentication.
Configured DVD libraries are currently plugin-wide; the plugin does not apply
Jellyfin's ordinary per-library user restrictions to these separate DVD libraries.

Metadata identification applies to the shared title group. Scans run on the server
and continue after the configuration page closes. Artwork uploads are independent
of ISO scans and use stable library IDs.

Saving folder removal deletes the library/disc records and queues deletion of
generated disc assets, unshared title metadata/images and custom library artwork.
Source folders/ISOs and Home artwork are preserved. The library is immediately
absent from discovery; locked-file cleanup retries at startup and every five
minutes. Removal returns 409 while any scan is active, or while that library has
an active DVD session or title metadata write. Re-adding the folder creates a new
library ID and requires scanning. Previously disabled legacy records are not
automatically purged by this change.
