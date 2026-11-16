# Scanned ISO playback contract — 0.1.18

Follow `playback.startPath` from the disc manifest. POST JSON with a new UUID
`requestId`, `titleNumber`, `chapterNumber` (default 1), and `audioTrackNumber`
(one-based logical track, or null for titles without audio). Retry the same intent
with the same UUID. Subtitles/Info Text requests are rejected; seeking and watched
state are not implemented. AC-3 input audio is supported.

POST returns 201 with `sessionId`, `state`, `playlistPath`, `statusPath`,
`heartbeatPath`, `stopPath`, stream capabilities and selection fields. Poll status
or request the playlist while starting; report errors and respect retry responses.
POST heartbeat every 30 seconds, including while paused. DELETE stopPath on exit.
Idle sessions expire after 120 seconds; concurrent playback remains bounded.

All routes are under `Starfin/Dvd/Discs/{id}/Playback` and require Jellyfin
authentication. Sessions are bound to the authenticated token. Resolve returned
paths against the configured Jellyfin base URL, preserving its base path; resolve
relative segments against the playlist URL. Authenticate segments as well.

Content is finite event HLS, H.264 CRF 16 with an 8 Mbps cap, native resolution and
deinterlacing, plus AAC stereo 192 kbps. Content does not loop. Menu previews are
separate continuous live HLS streams. Stop content and restore the client's menu
state on return; the plugin does not execute DVD post-playback VM commands.

Only configured scanned ISO paths are used. Size/time changes require rescanning.
Retired prepared mappings return HTTP 409 `rescan-required`, even for selections
cached by older clients. The old `/Demos` routes no longer exist.
