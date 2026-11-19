# Native DVD sessions — 0.1.22

This is a breaking development release. Update Starfin together with the plugin.
The old static menu mappings and content-selection playback API are removed.
Libraries, metadata/poster APIs, menu images, MP4 previews and looping menu HLS
remain available. No prepared title mappings or title-specific rules are used.

## Architecture

The scanner still discovers DVD structure and extracts menu assets. It no longer
tries to simulate all possible DVD states or produce a static action graph.
`starfin-native-session/1` is its new navigation preparation profile. A scan reuses
unchanged extracted media and republishes the manifest with that profile. Existing
complete menu assets can be used without a rescan; rescan if a session reports a
missing/ambiguous asset.

Each open DVD runs a separate Windows x64 helper containing a libdvdnav VM.
libdvdnav executes authored commands and selects the actual MPEG program-stream
blocks. Those blocks are piped to bundled FFmpeg, rather than asking a second DVD
reader to independently reconstruct a title. FFmpeg retains the previous video
quality settings: H.264 CRF 16, fast preset, 8 Mbps maximum, frame-rate bwdif,
AAC stereo 192 kbps. Authored audio selection determines the mapped stream.

Since 0.1.24, opening walks original first-play without presenting its media,
stopping at the first interactive menu (including language/setup choices). A bounded
Root/Title Menu attempt and original-startup fallback cover discs that do not reach
a menu.  Button activation runs inside
the same VM; authored playback after a selection is unchanged. Media is divided into finite
HLS units at navigation boundaries (including title/PGC/domain/audio changes,
hops, waits and stills). The helper retains the next boundary and waits for the
client to report actual playback completion before continuing. Encoding EOF alone
does not advance to the next unit. This may introduce a player transition between
units; gapless playback is not claimed.

## Discovery and authentication

The catalog flow is unchanged: Libraries → library → disc manifest. Disc schema
is now `starfin-dvd-disc/2`, mode `native-session`. Use its `session.startPath`
and `session.schemaVersion` (`starfin-dvd-session/1`). Static `menuMap`,
`initialScreen`, `defaultSelection` and old playback selection are absent.

All returned paths are relative to the configured Jellyfin server base URL.
Preserve a base path such as `/jellyfin/`; do not resolve them against the host
root. Use the same `Authorization: MediaBrowser …` credential for start, commands,
status, heartbeats, playlists and every HLS segment. Session ownership is tied to
the authenticated token, not just the user. Tokens are never included in URLs.

## Session lifecycle

1. POST `Starfin/Dvd/Discs/{discId}/Sessions` with `{ "requestId": "<new UUID>" }`.
   This UUID is also the session ID. A retry with the same UUID returns that session.
2. Follow `statusPath`; poll while starting, preparing media or changing menus.
   A 250–500 ms interval during transitions is appropriate. Apply newer revisions;
   serialize commands and discard delayed responses with older revisions.
3. POST the returned `heartbeatPath` every 30 seconds, including while paused,
   showing a menu or displaying a still. Idle sessions expire after 120 seconds.
4. DELETE `stopPath` on Back/exit/player failure. Stop is idempotent. Opening a DVD
   again uses a new UUID and opens at the menu when reachable; there is no saved resume.

The server allows two open sessions. A third returns 429. Missing/foreign sessions
return 404; reuse of a retired start UUID returns 410. Media publication may return
503 with `Retry-After: 2`. A failed session includes `error`; display it and close
the session rather than silently falling back to static interpretation.

## State and rendering

| State | Client behavior |
| --- | --- |
| `starting`, `preparingPlayback` | Keep the previous still/fallback visible and poll. Do not start the new HLS yet. |
| `menu` | Display `menu.imagePath`, optionally play `menu.loopPath` with audio and client looping disabled. MP4 remains a fallback. |
| `playing`, `awaitingCompletion` | Start `playback.playlistPath` once per new `playbackId`, with looping and seeking disabled. `awaitingCompletion` means encoding finished, not that the viewer finished. |
| `still` | Retain the last video frame. For finite stills, wait until `still.expiresUtc`, then send `stillComplete`. An indefinite still has a null expiry; allow DVD Menu or exit. |
| `stopped` | DVD reached its authored stop. Close the session. |
| `failed` | Show the supplied error and close. |

`menu` supplies `assetId`, `imagePath`, `videoPath`, `loopPath`, `sourceWidth`,
`sourceHeight`, `aspectRatio`, `selectedButton` and `buttons`. Each button contains
`id`, `x`, `y`, `width`, `height`, `up`, `down`, `left`, `right`, `autoAction`. Scale source-pixel
coordinates into the displayed video rectangle, including its aspect ratio and
letterboxing. Use the selected ID if valid, otherwise the first button. Directional
focus can follow the neighbors locally. If directional selection reaches a button
with `autoAction: true`, immediately send its button ID to the server without waiting
for OK. Missing flags default to false. See [automatic-action handling](menu-auto-action.md).
For ordinary buttons, OK sends the button ID to the server;
there are no client-executable DVD command bytes or title/chapter shortcuts.

## Commands

POST JSON to `commandPath`. Every command has a new `requestId` UUID. Retry the
same command with exactly the same body and UUID; do not issue duplicate new IDs.

```json
{ "requestId": "<UUID>", "revision": 12, "action": "button", "button": 3 }
```

`button`, `menu`, `returnToLastMenu` and `stillComplete` require the current `revision`. A stale
revision returns 409; refresh before a new action. `menu` requests the DVD Root
Menu, with authored Title Menu as fallback if Root is unavailable. It interrupts
the current media; it is not a return-to-exact-position operation.

Playback commands use the current `playbackId` instead of revision:

```json
{ "requestId": "<UUID>", "action": "complete", "playbackId": "<UUID>" }
```

Supported playback actions are `started`, `progress` (with nonnegative
`positionSeconds`), `pause`, `resume`, `complete` and `playbackFailed`.
Pause/resume the Roku player locally and send the matching command to pause/resume
server feeding. Continue heartbeats. Progress is acknowledged but does not seek
or reposition the native VM. On player EOF, send `complete` only for that playback
ID; if the server still reports encoding in progress, poll and retry. Never send
completion merely because `encodingComplete` became true. Ignore stale player
events after changing playback IDs. A mismatched ID returns 409.

## Scope and remaining work

- Windows x64 only. The native libraries, matching source archives/build recipes,
  patch, licenses and helper source are bundled in `dvdnav/`.
- Region 1 and English are initial defaults; authored language/audio menu choices
  persist in the native VM. User-configurable defaults remain future work.
- Pause and authored continuation are supported. Seeking, exact resume,
  angle switching and watched-state updates are not implemented.
- DVD-menu-selected subtitles and Info Text are burned into title video by the
  server. `capabilities.subtitles` is true for this support; it does not advertise
  a client subtitle picker, separate subtitle URLs, or selectable HLS renditions.
  Starfin continues playing the returned video normally. Turning subtitles off
  suppresses ordinary captions while retaining DVD-authored forced displays.
  Selection/palette changes can end the current playback unit; use the existing
  EOF/`complete` flow to continue with its replacement. No rescan is required.
- Core menu presentation freezes navigation at the first interactive NAV packet
  and uses the extracted preview. It is not yet a continuously clocked DVD player:
  changing button layouts, timed/automatic button activation and counter-sensitive
  behavior need further integration. Forced activation is explicitly rejected.
- Highlight group 1 is currently used. Alternative wide/letterbox button groups
  and original subpicture highlights need further work.
- Helpers are stopped on exit, inactivity, library removal/disable, or server
  shutdown. Session media is temporary; active sessions pin their asset generation
  during rescans. Released generations are cleaned on subsequent scan/startup.


See [transport controls](transport-controls.md) for pause and duration display,
and [return to last menu](return-to-menu.md) for checkpoint navigation.
