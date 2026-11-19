# DVD transport controls: agreed development scope

This supersedes the proposed transport/timeline handoff. The custom chapter picker
is out of scope. Use the disc's authored scene/chapter menus where provided.
Previous, Next, three-second restart behavior, automatic trailer skipping and a
title timeline are deferred. There is no arbitrary seek or saved resume.

## Duration-only display

Session snapshots now include nullable `playback.durationSeconds`. This is the
DVD-declared full runtime of the active linear title, not elapsed time, remaining
time, the HLS playlist length, or a frame-accurate measurement. Chapter-menu entry
still reports the full title runtime. Starfin may display it as `Runtime: 1h 42m`;
hide the label when the value is null. It does not enable a progress bar or seeking:
`titleTimeline` and `canSeek` remain false.

The helper reports title, title-set, program-chain and domain coordinates when
preparing a playback unit. The plugin matches those against the session's scanned
manifest and uses a positive finite `linearDurationSeconds` only for an exact,
single-program-chain title-domain match. Missing, malformed, ambiguous or nonlinear
timing returns null without failing playback. No additional ISO read is required.
The value remains associated with the same playback ID through playing and
awaiting-completion updates, and clears on replacement or termination. Stale native
generations cannot restore old timing.

No rescan is necessary when the manifest already contains the duration; older
manifests without it simply return null. Deploy the updated native helper along
with the plugin to provide the additional identity fields.

Duration-only information is included in Windows package 0.1.42. The solution
build and isolated HTTP/lifecycle checks pass; verification against real DVD
playback on Roku remains outstanding.

## Detection and availability

The session schema remains `starfin-dvd-session/1`. This source change adds:

```json
{
  "capabilities": {
    "transportVersion": 1,
    "canPause": true,
    "dvdMenu": true,
    "previous": false,
    "next": false,
    "chapterSelection": false,
    "titleTimeline": false
  },
  "transport": { "canPause": true, "canRequestMenu": true },
  "paused": false
}
```

These are excerpts; existing fields remain. Missing capability fields mean
unsupported. `canResume` in the existing capability object refers to saved resume,
not unpausing; it remains false. `transport` describes current action availability:

| State | Pause/resume | DVD Menu |
| --- | --- | --- |
| `playing`, `awaitingCompletion` | Yes, with current playback ID | Yes |
| `menu`, `still` | No | Yes |
| `starting`, `preparingPlayback`, `stopped`, `failed` | No | No |

Pause also requires a current playback ID. During an in-flight client command,
disable conflicting controls locally. DVD Menu means the command can be requested,
not a guarantee that the disc permits it or that the current screen is the root.
The native Root Menu request falls back to Title Menu; a native failure still
fails the session. Do not label this action “skip trailer.” It can be offered
even when already on a DVD menu, although the playback overlay is hidden there.

## Exact commands and responses

POST the session's `commandPath` using the existing authenticated connection.
Use real UUIDs; these examples illustrate the complete required fields.

```json
{
  "requestId": "a510cf07-7b87-4d35-b5e2-52955d006ead",
  "action": "pause",
  "playbackId": "b510cf07-7b87-4d35-b5e2-52955d006ead"
}
```

HTTP 200 returns the session snapshot, retaining its playback ID and state, with
`paused: true`. Resume uses `action: "resume"`, the current playback ID and a new
request UUID, returning `paused: false`. Pause/unpause the Roku player locally as
well: stopping server input does not pause already buffered video. Reconcile with
the returned snapshot on rejection. Each actual paused-state change increments
`revision`; a repeated pause with a new UUID does not increment it again.

```json
{
  "requestId": "c510cf07-7b87-4d35-b5e2-52955d006ead",
  "revision": 12,
  "action": "menu"
}
```

With revision 12 current and menu requests available, HTTP 200 returns a snapshot
with `state: "starting"`, `revision: 13`, `paused: false`, `playback: null`,
`menu: null` and both transport availability flags false. Poll for the next
snapshot. Stop old local media and discard its subsequent events. The native
engine clears its pending completion boundary and resumes when starting the
requested navigation. A menu request from paused playback needs no separate
resume command. Navigation may lead through authored video before reaching a menu.

Retries use the same UUID and identical command field values. An accepted duplicate
returns HTTP 200 with the latest snapshot without executing again. Reusing an
accepted UUID with different values returns 409 `request-id-conflict`. Replay
storage retains the latest 256 accepted commands per session; do not retry older
commands indefinitely. Unaccepted requests are not recorded as accepted retries.

Other errors use the existing controller error envelope and these codes:

| HTTP | Code | Meaning |
| --- | --- | --- |
| 409 | `stale-playback` | Playback ID missing or superseded; no action taken |
| 409 | `stale-revision` | Refresh before issuing a new menu request |
| 409 | `playback-not-ready` | Pause/resume attempted outside playable states |
| 409 | `navigation-not-ready` | Menu requested during transition or terminal state |
| 400 | `unsupported-command` | Includes `previous`, `next`, `selectChapter`, seek |

Unsupported actions are rejected before revision validation and never forwarded
to the native VM. Accepted duplicate replay is checked before state validation.
Native state changes increment revision; clients must discard older snapshots.
Progress reports do not change revision or move the VM. Never use encoder title,
chapter, elapsed time or playlist duration as viewer-relative title timing.
There are no public title-time mappings or chapter-picker fields in this contract.

## Frontend scope

Implement Play/Pause and DVD Menu using the existing application styles. Hide
Previous/Next, the custom chapter picker and the title progress bar. Display
catalog name/year when available; do not invent trailer names. The disc's menus
remain responsible for scene selection, audio choices and other authored actions.

The playback overlay can reveal on OK/direction, initially focus Play/Pause,
auto-hide after five seconds while playing, and remain visible while paused.
Remote Play toggles immediately; Options requests DVD Menu. Back first hides a
visible overlay, then exits on a subsequent press. Hide the overlay on DVD menus.
These are frontend requirements, not implemented by this plugin repository.

Keep heartbeats every 30 seconds even while paused. For each new playback ID start
its HLS once, with looping/seeking disabled. `awaitingCompletion` only means the
encoder finished; send `complete` after actual player EOF. A stale playback ID
must never advance the replacement media. Preserve base paths and MediaBrowser
authorization on all requests, including playlists and segments. Delete the
session on exit and stop client timers.
