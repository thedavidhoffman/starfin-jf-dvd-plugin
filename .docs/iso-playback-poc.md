# ISO playback POC — plugin 0.1.6 / Jellyfin 12.0

The plugin now accepts a DVD menu selection and starts a finite H.264/AAC HLS
session directly from the test ISO. It does not extract a whole episode first,
modify the ISO, loop content, or update Jellyfin watched/resume state. The working
menu streams and both sets of preview assets remain separate and unchanged.

## Install and prerequisites

Build/package using `scripts/Package-Plugin.ps1`; output is
`artifacts/Starfin.Dvd.Plugin-0.1.6.zip`. Stop Jellyfin and overwrite the plugin
files in the existing installed demo folder, preserving the ISO. The folder's
version suffix need not change. Do not delete that folder with the ISO inside.
Restart Jellyfin and check that the loaded plugin version is 0.1.6.0.

The exact ISO filename beside the loaded DLL must be:

```text
090 - The Robots of Death (special edition).iso
```

Content playback specifically uses the existing machine-local executable:

```text
C:\tools\yt-dlp-gui\tools\ffmpeg\ffmpeg.exe
```

This is a Windows fixture POC. Neither the ISO nor this executable is embedded in
the ZIP. Jellyfin's own configured FFmpeg continues to handle animated menus.
The server process needs read/execute access to those files and write access to
its temporary directory. Source paths cannot be supplied by a client.

The manifest's `playbackAvailable` checks for the ISO and helper executable.
The start endpoint additionally compares ISO size with the fixture (7,798,450,176
bytes). These are prerequisite/sanity checks, not content-hash verification. The
POC trusts the administrator to supply this exact disc; it is not arbitrary-disc
discovery or protected-DVD decryption support.

## Starfin handoff: replace the stub

The existing manifest gains a `playback` object, retaining schema version
`starfin-dvd-demo/0.1` and all menu fields:

```json
{
  "playbackAvailable": true,
  "playback": {
    "schemaVersion": "starfin-dvd-playback/0.1",
    "startPath": "Starfin/Dvd/Demos/robots-of-death-special-edition/Playback",
    "supportsChapterStart": true,
    "supportsAudioSelection": true,
    "supportsSeeking": false,
    "supportsSubtitles": false,
    "supportsInfoText": false,
    "requiresHeartbeat": true
  }
}
```

When activating a content selection:

1. Save the current menu screen, focus and selection state. Stop/pause its menu
   video so menu audio cannot overlap content audio. Keep artwork while loading.
2. If `playbackAvailable` is false or the capability is absent, retain the stub
   or show a source-unavailable message. Otherwise send the request below.
3. Switch to the regular content player using the returned `playlistPath`.
   Configure HLS, **finite content (`isLive: false`), audio enabled, no looping,
   no seeking**. Pause/resume is supported while the session is kept alive.
4. Send a heartbeat every 30 seconds while starting, playing, buffering or
   paused. Keep doing so until playback ends or the user leaves.
5. On Back, natural player completion, or abandoning a failed playback: stop the
   player, DELETE the session, stop heartbeats, and restore the saved menu/focus.
   Restart its menu preview using the original menu stream URL.

Authenticate every request using the same Jellyfin session token, including
playlists, segments, heartbeats and DELETE. The plugin binds each content session
to a hash of that authenticated token. A different token cannot read/control the
session even for the same user account. No token appears in returned URLs.

Paths returned by JSON are relative to the configured Jellyfin base URL (include
any `/jellyfin/` prefix). Segment names in HLS are relative to the playlist URL.

### Start request

`POST {playback.startPath}`, JSON content type:

```json
{
  "requestId": "82c7a8d6-a7c4-4de2-96ab-c5d99ac65e1c",
  "titleNumber": 2,
  "chapterNumber": 1,
  "audioTrackNumber": 1,
  "requestedSubtitlesEnabled": false,
  "requestedInfoTextEnabled": false
}
```

Generate a new UUID for each intentional selection. Reuse it only when retrying
that same POST after a transport failure. An active identical request returns
the existing session; reusing the ID with different selections returns 409.

Use the **global title number**, one-based chapter number, and one-based logical
audio track from the reviewed menu selection. Defaults are chapter 1/audio 1;
null audio is accepted only for a title with no audio. The server validates these
against its own fixture manifest. It resolves physical audio substreams from
the PGC mappings, not from an assumed zero-based stream order. For example,
feature audio maps to AC-3 ID `0x80`, commentary 1 to `0x81`, commentary 2 to `0x82`.

Do not send a filesystem path, approximate seek time, PGC or program. Starting at
a scene plays from that chapter to the **end of the selected title**, not merely
to the end of the chapter. Play All uses title 6. Full episodes use titles 2–5;
extras use their existing reviewed title IDs. Dummy title 1 is rejected.

Subtitle and Info Text requests return 422 instead of silently playing with the
wrong settings. Starfin should explain that these are not supported yet and let
the user turn them off. Do not silently change the saved selections.

### Start/status response

Start returns HTTP 201 immediately after the FFmpeg process is launched. Its
`state` is usually `starting`; this does not mean media is already available.
The response and `GET statusPath` have this form:

```json
{
  "schemaVersion": "starfin-dvd-playback/0.1",
  "sessionId": "82c7a8d6-a7c4-4de2-96ab-c5d99ac65e1c",
  "state": "starting",
  "error": null,
  "playlistPath": "Starfin/Dvd/Demos/robots-of-death-special-edition/Playback/82c7a8d6-a7c4-4de2-96ab-c5d99ac65e1c/index.m3u8",
  "statusPath": "Starfin/Dvd/Demos/robots-of-death-special-edition/Playback/82c7a8d6-a7c4-4de2-96ab-c5d99ac65e1c",
  "heartbeatPath": "Starfin/Dvd/Demos/robots-of-death-special-edition/Playback/82c7a8d6-a7c4-4de2-96ab-c5d99ac65e1c/Heartbeat",
  "stopPath": "Starfin/Dvd/Demos/robots-of-death-special-edition/Playback/82c7a8d6-a7c4-4de2-96ab-c5d99ac65e1c",
  "streamFormat": "hls",
  "isLive": false,
  "loop": false,
  "canSeek": false,
  "canPause": true,
  "heartbeatIntervalSeconds": 30,
  "idleTimeoutSeconds": 120,
  "titleNumber": 2,
  "chapterNumber": 1,
  "audioTrackNumber": 1,
  "subtitlesEnabled": false,
  "infoTextEnabled": false,
  "playbackPositionBasis": "relative-to-selected-chapter"
}
```

States are `starting`, `streaming`, `completed`, `failed`. **Completed means
FFmpeg finished producing output, not that the viewer finished watching.**
Wait for the player's actual completion event before returning to the menu.
Use status when diagnosing startup/buffering failures; do not loop POST requests.

| Operation | Behavior |
| --- | --- |
| `GET playlistPath` | Waits up to 30 seconds for three segments (or shorter completed content); serves `application/vnd.apple.mpegurl` |
| `GET .../{sessionId}/segment-N.ts` | Authenticated completed segment, `video/mp2t` |
| `GET statusPath` | Current state/error; refreshes activity |
| `POST heartbeatPath` | Empty body; 204, refreshes activity |
| `DELETE stopPath` | Stops content and removes its output; idempotent 204 for absent sessions |

All content responses disable caching. Invalid selections return 400; unavailable
prerequisites/start failures return 503; unsupported subtitle requests return
422; mismatched request IDs return 409; recently retired IDs return 410; resource
limit returns 429. Unknown or another owner's sessions/segments return 404.
Error JSON contains `error` (code) and `message`; status errors are human-readable
in `error`. A 503 includes `Retry-After: 2`; inspect status before retrying.

## Server implementation and cleanup

FFmpeg's `dvdvideo` demuxer selects `-title` and `-chapter_start`, with `-trim 0`
and no expensive full-title preindex. We do not use approximate IFO seconds as
seek offsets. MPEG-2 video is deinterlaced and encoded as H.264 preserving the
filter output's source frame timing (`-fps_mode passthrough`, no forced 30fps).
Version 0.1.6 uses CRF 16 and the `fast` preset, retaining the 8 Mbps VBV video cap
and 16 Mbit VBV buffer. It removes the resize and square-pixel conversion, keeping
the original DVD dimensions and sample-aspect metadata. For this fixture, output
is 720x480: SAR 8:9 displays as 4:3; SAR 32:27 displays as 16:9. Roku must honor
that metadata rather than treating each encoded pixel as square. This needs a
device comparison for stretching and picture quality. The 0.1.5 package remains
available as the previous CRF 18 / veryfast / square-pixel baseline.
Time-based forced keyframes keep approximately two-second HLS boundaries without
requiring 30fps. Deinterlacing remains one output frame per input frame; this is
not a field-rate motion upgrade. Audio, menu assets and the API are unchanged.
Selected AC-3 audio is
converted to stereo AAC. No subtitles are mapped.

Output is an EVENT playlist with approximately two-second segments, sequence
numbers starting at zero, and a natural `EXT-X-ENDLIST` at EOF. There is no loop
or forced duration limit. The eight-second initial input burst then 1x pacing
limits how far processing intentionally runs ahead of wall time; it is not
feedback from the client's playback position.

Unlike menu streams, content streams are private per authenticated session.
One content session per token is allowed; a successful new selection replaces
that token's old content. At most two content sessions run on this POC server.
Menu loops have independent lifecycle limits.

Output lives beneath `IApplicationPaths.TempDirectory/starfin-dvd-playback/` in
session-specific directories. Segments are retained for pause/resume until
cleanup. A ten-second sweep removes sessions after 120 seconds without requests,
or three hours total lifetime; an 8 GiB per-session output limit stops processing.
The limit increased from 4 GiB in 0.1.5 to accommodate the higher bitrate for
the 96-minute Play All title. Actual usage depends on encoded bitrate.
Startup/stalled-output timeout is 45 seconds. Stop/server shutdown kills the
process and cleans output; failed deletions are retried. Exclusive owner files
protect concurrent instances during stale-directory cleanup. Hard crashes can
bypass normal process cleanup; there is no external orphan-process supervisor.

## Verification

0.1.6 quality comparison: clean release build; 147 HTTP/fixture checks and 92
focused playback checks passed. Output probes confirmed 720x480 at 30000/1001
fps with 4:3 (SAR 8:9) for the episode and 16:9 (SAR 32:27) for a widescreen
extra, plus H.264/AAC and natural EOF. First-playlist waits in this local run
were 0.79–1.65 seconds after POST, excluding Roku buffering. Visual improvement
and Roku aspect handling are not established by these checks.

The first authorized local run passed 147 HTTP/fixture checks plus focused
playback checks. First playable playlists were available 0.54–1.06 seconds after
the POST response for the exercised episode/chapter/extra selections. This is a
local test-host measurement with potentially warm filesystem caches, excludes
Roku buffering, and is not a cold-storage startup guarantee. The Continuity extra
was allowed to finish and emitted ENDLIST naturally.

Final 0.1.4 pass: 147 HTTP/fixture checks and 79 focused playback checks passed;
the release build had zero warnings/errors. Warm repeated-start playlist waits
were 0.43–0.47 seconds after POST. The package contains only DLL, metadata,
license and notice, with the menu assets embedded; no ISO or FFmpeg binary.

The focused harness uses ASP.NET TestServer, a test authentication handler, and
the actual ISO/FFmpeg. It does not install the plugin or touch server state.

```powershell
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release -- `
  --iso-directory 'C:\ProgramData\Jellyfin\Server\plugins\Starfin DVD Demo_0.1.0.0'
```

Checks cover selection validation, physical audio mapping, actual ISO-to-HLS
output, H.264/AAC probing, chapter-start playback, extras, natural EOF, owner
isolation, anonymous denials, duplicate requests, session limits, heartbeat,
explicit stop, and output deletion. Existing static assets are checked as well.

Pending Roku verification: correct visible scene and audible commentary, finite
EVENT-HLS behavior, child-request authentication, pause/heartbeat, buffering,
Back/natural-end return to the exact menu, long titles/Play All, and gallery
behavior. No claim of exact seek timing or production-wide DVD compatibility.
