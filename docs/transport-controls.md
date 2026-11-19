# DVD transport controls: agreed development scope

This supersedes the proposed transport/timeline handoff. The custom chapter picker
is out of scope. Use the disc's authored scene/chapter menus where provided.
Previous, Next, three-second restart behavior, automatic trailer skipping and a
title timeline are deferred. There is no arbitrary seek. Saved DVD resume is
described below and requires an updated client.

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
not unpausing; it is true for authenticated user sessions with the new checkpoint
helper. `transport` describes current action availability:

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
session on exit and stop client timers. Resume-capable clients first send the
final-position `stop` command described below; DELETE remains a cleanup fallback.

## Saved DVD resume

The 0.1.53 backend source adds one bookmark per authenticated Jellyfin user and
disc. This is a backend feature requiring corresponding Starfin changes. No
separate `/Resume` endpoint exists, and native checkpoints never leave the server.

Each disc in `GET Starfin/Dvd/Libraries/{libraryId}` includes:

```json
"userData": {
  "resume": {
    "savedUtc": "2026-11-19T20:15:00Z",
    "titleNumber": 5,
    "positionSeconds": 3271.3
  }
}
```

`resume` is explicitly null without valid progress for the requesting user.
`positionSeconds` here is the position within an unambiguous linear DVD title;
it is null when full-title timing is ambiguous. A Play All title can contain
multiple episodes. This value is for display, not a position to send back.
Do not share cached library responses between users; these responses are
`Cache-Control: private, no-store`.

When the user opens a disc with progress, offer **Resume / Start over**. Create
the session through the existing authenticated endpoint:

```http
POST /Starfin/Dvd/Discs/{discId}/Sessions
Authorization: MediaBrowser …
Content-Type: application/json
```

```json
{ "requestId": "<new UUID>", "startMode": "resume" }
```

- `normal` (default): normal DVD menu startup; retain existing progress until
  newly selected content actually starts.
- `startOver`: clear progress and perform normal DVD startup.
- `resume`: restore the latest server bookmark, track choices, VM context and
  last-menu checkpoint into a new session. Do not reuse old playback IDs.

Reusing a request ID with a different start mode is a conflict. Missing, changed
or incompatible bookmarks return `409 resume-unavailable`; offer normal startup
or Start over. Userless API-key sessions may play normally but do not support
personal bookmarks. A renewed user token can resume that user's saved progress.
If deeper native restoration fails after session creation, the terminal snapshot
has `state: "failed"` and `errorCode: "resume-unavailable"`; offer the same fallback.

### Reporting progress

Send `started` only after the client begins playing a new playback ID. Report
`progress` every 15 seconds while playback advances:

```json
{
  "requestId": "<new UUID>",
  "action": "progress",
  "playbackId": "<current playback UUID>",
  "positionSeconds": 15
}
```

These positions are **relative to the original presentation origin of this HLS
playback unit**, starting at zero. They are not full-title time, wall-clock time,
time since a notification arrived, or offsets from the first segment of a sliding
playlist. Reset position tracking for every new playback ID, including resumed
playback. Keep `live=false` and `playStart=0`; do not start at the live edge.
Roku position behavior across playlist sliding still requires device verification.

On pause or a user-requested DVD Menu/return-to-last-menu action, include the
current `playbackId` and final `positionSeconds` alongside the command's existing
fields. Stop the local player after capturing its position. On exit send:

```json
{
  "requestId": "<new UUID>",
  "action": "stop",
  "playbackId": "<current playback UUID>",
  "positionSeconds": 16.2
}
```

`stop` saves before terminating the session and needs no revision. Menu commands
still need their current revision. Wait for the command response before DELETE;
use DELETE as best-effort cleanup if the stop request fails. DELETE itself never
guesses a final position. Continue existing 30-second heartbeats while paused.
Retry a command with the same request ID and identical body.

The session's `resume` field reports `{ "saveIntervalSeconds": 15, "status":
"saved" }`. Status is `pending`, `saved`, or `unavailable`. `saved` describes the
last successful update, not proof that playback has just finished. Bookmark
status does not advance DVD navigation revisions. Failure to save does not stop
playback. A missing/ambiguous checkpoint retains the last valid stored progress.

The backend picks a safe point before the report, usually replaying roughly
1–2 seconds (up to 2.5 seconds of checkpoint spacing/alignment). It refuses
unmapped timestamp discontinuities and positions outside its bounded history.
Do not infer saved progress from how far FFmpeg has read ahead.

### Completion and lifecycle

Newly started content replaces prior progress; failed preparation does not.
Restored playback preserves its old bookmark until a valid replacement is saved.
Ordinary menu browsing does not erase progress. Actual client EOF still uses
`complete`; automatic continuation between playback units preserves context.
When completed content naturally reaches an interactive menu or DVD stop, its
bookmark is cleared. A client-requested return to a menu keeps it.

Bookmarks live in `data/starfin-dvd/bookmarks/{userId}/{discId}.json`. They survive
server restarts and rescans of unchanged ISOs. Removed-library/disc bookmarks are
cleaned by background library maintenance. Changed-source, corrupt and
incompatible native checkpoints are not offered for resume. The latest started
playback for a user/disc owns updates; delayed reports from other sessions cannot
overwrite or clear it.

No watched-state integration, general seeking, frame-exact resume or restoring
an idle timed/still screen is added. Menu checkpoints are retained as playback
context, rather than periodically bookmarking menu timers.
