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

Accepted native state events advance the session revision only when the resulting
client-visible state or menu command identity changes. Equivalent events preserve
the revision and transition timestamp, but still acknowledge pending navigation.
Changes to menu selection acknowledgments, timer deadlines, playback identity,
pause state or errors remain revision-worthy even when the state name is unchanged.
A newer revision alone is not a reason to restart menu media; retain it when its
media sources are unchanged. `serverTimeUtc` sampling does not advance revisions.

1. POST `Starfin/Dvd/Discs/{discId}/Sessions` with `{ "requestId": "<new UUID>" }`.
   This UUID is also the session ID. A retry with the same UUID returns that session.
2. Follow `statusPath`; poll while starting, preparing media or changing menus.
   A 250–500 ms interval during transitions is appropriate. Apply newer revisions;
   serialize commands and discard delayed responses with older revisions.
3. POST the returned `heartbeatPath` every 30 seconds, including while paused,
   showing a menu or displaying a still. Idle sessions expire after 120 seconds.
4. DELETE `stopPath` on Back/exit/player failure. Stop is idempotent. Opening a DVD
   again uses a new UUID. `startMode: "normal"` opens at the menu when reachable;
   `resume` restores saved user progress and `startOver` clears it. See
   [saved DVD resume](transport-controls.md#saved-dvd-resume).

The server allows two open sessions. A third returns 429. Missing/foreign sessions
return 404; reuse of a retired start UUID returns 410. Media publication may return
503 with `Retry-After: 2`. A failed session includes `error`; display it and close
the session rather than silently falling back to static interpretation.

## State and rendering

Every session snapshot includes `serverTimeUtc` (the server's UTC time at snapshot
creation) and `automaticContinuation` (an object for an active timed menu, otherwise
explicitly `null`). For example, these fields on a `state: "menu"` snapshot are:

```json
{
  "serverTimeUtc": "2026-11-19T15:00:00Z",
  "automaticContinuation": {
    "timerId": "9584892c-1448-4891-aef8-4425c569eec7",
    "expiresUtc": "2026-11-19T15:00:12Z"
  }
}
```

The timer waits for the client's `menuState` presentation acknowledgment. While
lookahead is ready but the menu has not been presented, `menuContinuation.state`
is `awaitingPresentation` and there is no deadline. Successful scheduling publishes
the same menu again with timing and a higher revision. Polling, heartbeats, and
unrelated snapshot updates retain the timer UUID and deadline. Each newly scheduled
timer receives a new UUID. The descriptor clears on cancellation, menu replacement,
session termination, or continuation start. Sampling `serverTimeUtc` does not
increment revision.

For a nonfocusable countdown, calculate `expiresUtc - serverTimeUtc` at receipt,
then subtract locally measured elapsed time rather than comparing device UTC clocks.
Reconcile from subsequent snapshots, round remaining seconds up and clamp at zero.
Show “Continuing…” at zero until the next state arrives. This estimate may lag by
response transit time. Do not reset the countdown on unchanged timer snapshots,
restart menu media for a timing-only revision, or add a Skip/early-continuation command.
The server alone advances timed menus.

A cell boundary can be part of the same interactive menu animation. When bounded
native lookahead confirms a repeating segment with unchanged controls in the same
PGC and scanned command evidence proves that its cell/post commands are only
no-ops or unconditional in-PGC cell/program links, the server keeps the current
looping presentation and publishes no automatic continuation. Repeated sectors
alone are insufficient: a DVD can count loop iterations and later advance.
Missing/ambiguous evidence, conditional or state-changing commands, changed
button commands, and PGC/domain transitions remain eligible
for timing; matching appearance alone does not suppress a countdown.

This descriptor is separate from `still`: finite still screens continue to use
`still.seconds`, `still.expiresUtc`, and the existing `stillComplete` command;
indefinite still screens have a null expiry. Neither receives a timed-menu descriptor.
Clients may also use `serverTimeUtc` to interpret finite-still deadlines without
assuming synchronized clocks.

| State | Client behavior |
| --- | --- |
| `starting` | Navigation is unresolved. Keep the previous still/fallback visible and poll; a retained menu does not need a playback spinner. |
| `preparingPlayback` | Navigation has committed to a stream. Show the playback spinner over the retained surface and poll. Do not start the new HLS yet. |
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
When `capabilities.menuSynchronization` is true, also report ordinary selection
and the first visible presentation with `menuState`, as described in
[menu continuation](MENU-CONTINUATION.md#selection-and-presentation-reports).

## Commands

POST JSON to `commandPath`. Every command has a new `requestId` UUID. Retry the
same command with exactly the same body and UUID; do not issue duplicate new IDs.

Button commands wait up to 500 ms after dispatch for the current native generation
to resolve navigation. The response is the latest session snapshot: ordinarily
`menu` or `preparingPlayback`, or `starting` if the wait expires. Still, failure and
stop outcomes also end the wait. Apply this response immediately; normal status
polling handles later results. The native helper publishes `preparingPlayback`
before encoder discovery and pipeline construction, not after video becomes ready.
There is no per-button intent prediction and no change to the session schema.

```json
{ "requestId": "<UUID>", "revision": 12, "action": "button", "button": 3 }
```

`button` and menu-state `setFilter` may supply the displayed `menuInstance` instead of relying on revision;
this permits activation across harmless selection/timing revisions, never across
menu replacement. Without that identity, it still requires the current revision.
An identified menu filter command must not include `playbackId` and is rejected
if the session has left that menu. Playback filter commands retain their existing
revision, playback identity, and position requirements.
`menu`, `returnToLastMenu` and `stillComplete` require the current `revision`. A stale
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
  server. Manifest `session.supportsSubtitles` and `session.supportsInfoText`, and
  session `capabilities.subtitles`, are true for this support; this does not advertise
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

### Filtered media transport and ending checks

Title playback associates three bounded telemetry streams: decoder source identity,
HLS encoder input identity/PTS, and muxed packet PTS. The encoder retains the NUT
input time base (`-enc_time_base:v:0 demux`) so nearby frames at DVD cell boundaries
are not rounded onto the same timestamp. Before publishing a checkpoint or title
range, the helper verifies the one-to-one frame sequence and matches the pre-encode
timestamp to the packet timestamp using FFmpeg's integer rescaling rule.

Quick Sync may report an unknown input identity on muxed packets. That sentinel is
accepted only with a matching pre-encode identity and timestamp; it never triggers
an ordinal-only fallback. Duplicate timestamps, conflicting identities, missing
telemetry, and unmatched frames at EOF reject the attempt's mapping. All three
channels reset on encoder retry and share the existing telemetry lifetime. This
association uses the encoder clock, not the original DVD timestamps, so DVD cell
timestamp resets remain handled by the measured source/title mapping.

Normal logs report timeline measurement status/reason changes and accepted source,
pre-encode, output, and joined frame counts, with a bounded rejected record when
available. No per-frame diagnostic logging is enabled.

Filtered playback sends rendered RGBA frames and stereo 48 kHz PCM through
`DvdMediaBridge` to `decoder/dvd-media-bridge`. A two-packet managed queue applies
backpressure; the native helper uses pinned FFmpeg libraries to mux one NUT input
for the HLS encoder. Video timestamps count frames at 30000/1001; audio timestamps
count samples at 48000 Hz, preserving the decoder's existing rebased timeline.
Mux interleaving is bounded so either track can finish first without waiting for
more packets from the finished track. No tail frames are dropped and no silence
is added to equalize track lengths.

The internal packet protocol uses an eight-byte header: kind, three reserved zero
bytes, and little-endian payload length. Kinds 1/2 carry one complete RGBA frame
or aligned stereo PCM (at most 65536 bytes); kinds 3/4 explicitly finish each track.
Malformed, truncated, or trailing input fails the worker. The existing pipeline
monitor owns all processes and tears down the complete pipeline on failure or
cancellation. Unfiltered playback continues to use decoder-produced NUT directly.

`scripts/Prepare-CheckpointDecoder.ps1 -Runtime win-x64` (or `linux-x64`) builds
both the checkpoint decoder and bridge. Build provenance records the bridge ABI,
source hash, and executable hash; the complete decoder directory is packaged.

The native check suite validates the packet protocol. Additional media checks:

```text
dotnet run -c Release --project tests/Starfin.Dvd.Native.Checks -- --media-bridge <ffmpeg> <isolated-output>
dotnet run -c Release --project tests/Starfin.Dvd.Native.Checks -- --slang-transport <ffmpeg> <isolated-output>
```

These cover exact RGBA/PCM round trips, unequal track lengths through the production
checkpoint decoder (including a long video-only tail), complete HLS decoding, audio/video sync, short silent units,
checkpoint mapping, cancellation, and shader/bridge failure cleanup. Real-disc
ending checks use `--completion-native <fixture.json>` with an isolated saved
checkpoint or title seek; they verify retained final segments, explicit viewer
completion, duplicate-completion rejection, and authored menu return.

The default native suite also checks managed transport with controlled streams:
full-queue backpressure, cancellation and destination failure with blocked producers,
fragmented PCM, rejected incomplete samples, and exact pooled-buffer release.
The pipeline owns renderer execution and TCP connections; the managed bridge
accepts media streams and frames without knowing about either external worker.

### Decoder subtitle regression

The private checkpoint decoder requires both the `dvdsub` decoder and parser.
The parser reassembles subtitle packets spanning MPEG PES packets, including
when ordinary subtitles are off and only forced displays are selected. Omitting
it can accumulate subtitle errors that cause FFmpeg to exit with code 69 at EOF,
preventing buffered playback from completing. The shared Windows/Linux decoder
build asserts that the parser is enabled; changing the build script invalidates
cached decoder binaries automatically.

The normal native check suite automatically runs a synthetic regression: a
one-second black video plus generated non-forced 2x2 subtitle bitmaps split across
PES packets. Repeated packets exercise fragment accumulation under forced-only
decoding. It fails with exit 69 on the old decoder and succeeds with the parser.
The 2 KiB black-video fixture contains no disc content and is regenerated with:

```text
ffmpeg -y -f lavfi -i color=black:size=32x32:rate=25 -t 1 -an -c:v mpeg2video -g 12 -f vob tests/Starfin.Dvd.Native.Checks/Fixtures/subtitle-black-video.vob
```

To check another decoder against this same synthetic fixture, use
`--generated-subtitle-check <decoder-executable>`. Run the additional local-capture regression with:

```text
dotnet run -c Release --project tests/Starfin.Dvd.Native.Checks -- --subtitle-decoder-check <decoder-executable> <captured-source.vob> <source.json>
```

Use the capture harness's metadata and a sample containing fragmented subtitles
(the Meglos reproduction fails with the previous decoder). The check requires
decoded video, no subtitle decode errors, and successful exit after EOF. Disc
captures remain local artifacts and are not distributed with the tests.

`--completion-native <config.json>` additionally exercises the native helper
with an isolated output directory and a real-disc resume checkpoint within the
last 30 seconds of a title that returns to a menu. Supply `expectedRemainingSeconds`
from the authored reachable endpoint minus the checkpoint position, excluding
cells skipped by DVD commands; never derive it from the output under test. Run
with `filterId` set to `none` and `newpixie`. It verifies finite HLS duration within
0.5 seconds of that expectation, re-reads and compares the final segment before
simulated viewer completion, and verifies the authored return to menu.

### HTTP response lifetime diagnostics

With playback diagnostics enabled, DVD discovery and session endpoints emit
`http-request` events on arrival and on response completion, request cancellation,
or unhandled execution failure. `serverRequestId` correlates these records with
HLS `response-prepared` events. Records contain fixed controller/action names,
parsed disc/session/playback IDs, status, outcome, and elapsed milliseconds;
URLs, credentials, and bodies are excluded. A failed execution may still carry
the pre-error response status, so use the outcome as well as the status.

`response-completed` means the server finished its response, not that the Roku
received or decoded the video. Aborts and completion races produce one terminal
event. Diagnostics do not change buffering, request timeouts, or response bodies.

### Short title transitions with absent audio

DVD navigation can advertise an audio selection even when a short title contains
no packets for that stream. Before launching a filtered transport, a per-unit
startup buffer looks for the selected physical MPEG audio or private audio PES
identity. Ordinary audio starts the pipeline as soon as it is observed. If the
whole unit ends first, video-only playback is used without skipping the unit,
changing the selected filter, or changing the DVD VM's audio selection.

The prefix is limited to 16 MiB. Reaching that limit is inconclusive: the requested
audio path is retained, rather than silently discarding audio that might arrive
later. This fixes complete short silent units, not arbitrary long streams whose
advertised audio never arrives. The next unit makes its own decision. Buffered
bytes are forwarded unchanged, and checkpoint measurement begins before native
NAV indexing so deferred startup preserves source offsets and timeline mapping.

Workers report their logical stage on failure. Full diagnostics stay in server
logs; native session failure responses contain a concise playback message.

The `--slang-transport` native checks include half-second units with advertised
but absent audio, audio returning in the next unit, measured checkpoint mapping,
invalid source rejection, cancellation, A/V synchronization, and worker cleanup.
`--completion-native` also accepts an explicit `title`, `startSeconds`, and
`titleDurationSeconds` for an isolated end-of-title seek. `continuationSeconds`
lists independently determined durations of subsequent authored units before
menu return. An `expectedRemainingSeconds` override must be based on independently
measured source timing when authored IFO duration differs from decodable media;
the seek fixture saves `completion-source.vob` for that measurement. Copyrighted
captures and machine-specific configurations remain local artifacts.
