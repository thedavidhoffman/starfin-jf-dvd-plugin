> Results below describe 0.1.18. See [0.1.19](generic-navigation-0.1.19.md) for subsequent generic fixes and current limits.

# Scanned-only plugin — 0.1.18

Embedded DVD media, demo providers/routes, prepared ISO settings, reviewed navigation
maps, annotation support and demo-only HTML/tooling have been removed. The scanner
has no fingerprint-based navigation override or switch to restore one. Structural
fixtures remain only in tests; none is packaged or used to interpret library titles.
Older source is in Git history. Ignored local assets and original ISOs were not deleted.

## Upgrade and Starfin handoff

Install the complete Windows ZIP while Jellyfin is stopped, restart, and scan each
saved library. Navigation profile `starfin-menu-actions/3` rebuilds older manifests
using the generic interpreter while reusing unchanged, valid media. Disc IDs and
library definitions persist. The installed server and its data were not modified
by development checks.

Old `reviewed` results are blocked immediately by the client projection, even before
rescanning. Title listings and manifests return `navigationStatus: rescan-required`,
`playbackAvailable: false`, null initial/default selection, no playable titles and
an empty menu screen map. Cached playback requests return HTTP 409 with error
`rescan-required`. Existing images/video remain available. A failed or cancelled
upgrade retains old assets but does not reactivate the retired navigation mapping.

Starfin must show a rescan message for this status and refetch the manifest after
scanning. All `/Demos` routes now return 404. Continue using `/Libraries` and `/Discs`.
Partial maps with an initial screen can be rendered; partial maps without one cannot
provide menu navigation. Do not equate a successful scan with complete DVD support.

The admin reader-status response now contains only `reader:{state,path,message}`;
prepared-disc status and default ISO directory fields are removed. Library/log APIs
are unchanged. Old plugin XML location fields are ignored without changing library data.

## Generic results measured in isolated rescans

| Disc | Starting screen | Supported / unsupported actions | Remaining gap |
|---|---|---|---|
| Buck Rogers disc 1 | Resolved | 25 / 12 | Subtitle selection |
| Buck Rogers discs 2 and 3 | Resolved | 27 / 12 each | Subtitle selection |
| Robots of Death | Resolved | 1500 / 5 | State graph reaches the 256-screen bound |
| Raiders | **Unresolved** | 31 / 133 | Generic navigation cannot establish the starting menu |

Counts include repeated actions across register-state variants, not distinct DVD
buttons. In particular, Robots' large count is not evidence of more complete support.
It needs state-graph work and device verification. Raiders loses the formerly prepared
menu flow; another rescan with this version cannot resolve that remaining interpreter gap.
No title-specific fallback is provided. Interpreter improvements are separate work.

## Verification

Isolated copies of all five installed imports upgraded while keeping source IDs and
asset inventories/hashes unchanged; subsequent scans skipped the up-to-date results.
Parser/navigation checks exercise raw structural fixtures, not prepared maps.
HTTP migration checks verify that catalog-only and manifest-only retired markers both
prevent action disclosure/playback, generic publications become visible without a
restart, and retired routes/resources are absent. Scanned-client checks cover protected
assets/ranges, live menu and ISO playlists/segments, heartbeat, owner isolation and stop.
Content streaming was checked for the four discs with starting menus; Raiders' menu
navigation remains unavailable. Test authentication is local, not a device check.

Source-only builds no longer need `artifacts/plugin-fixture`. Packaging still requires
the downloaded Windows FFmpeg bundle, which dominates ZIP size. The existing FFmpeg
license and release-preparation requirements remain unchanged.
