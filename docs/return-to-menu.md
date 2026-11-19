# Return to last menu — 0.1.27

Adds `returnToLastMenu` to `starfin-dvd-session/1`. This is separate from `menu`,
which continues to request authored Root Menu with Title Menu fallback.

## Behavior

The helper keeps one in-memory checkpoint of the latest interactive menu it
displayed. Before activating a button it refreshes that checkpoint with the chosen
button selected, but without executing the button's command. The checkpoint
survives playback-unit boundaries, trailers and stills until another interactive
menu replaces it. It is not a back stack or saved resume across sessions.

Returning stops current encoding, clears pending completion and still timing,
restores a copy of the checkpoint, and publishes the saved menu without advancing
the VM. The session ID stays the same. Paused state is cleared, and the menu
snapshot's `selectedButton` is the button last activated there. Audio/language and
other DVD registers return to their checkpoint values; later authored changes are
rolled back, not merged. Menu animation can restart rather than resume its old
timestamp. From a currently displayed menu, return restores that same menu.

Without a checkpoint, this command performs the existing Root/Title Menu request.
It does not guess title numbers or skip trailers according to custom heuristics.
That fallback can fail when the disc provides no usable menu. Native failures use
the existing failed-session behavior; do not silently restart the disc.

## Starfin contract

The snapshot adds these fields (excerpt):

```json
{
  "capabilities": { "returnToLastMenu": true },
  "transport": {
    "canReturnToLastMenu": true,
    "hasMenuCheckpoint": true
  }
}
```

An absent/false capability means unsupported. `canReturnToLastMenu` is true in
`menu`, `playing`, `awaitingCompletion` and `still`, and false during startup,
media preparation and terminal states. `hasMenuCheckpoint` distinguishes a saved
menu from Root/Title fallback; false does not make the command unavailable. It
reports checkpoint existence, not whether a root-menu fallback will succeed.
Capability changes arrive in revisioned session snapshots.

POST to the existing `commandPath`, with a new UUID and the current revision:

```json
{
  "requestId": "61404f27-48a5-41ef-bfe8-a73a141807a2",
  "revision": 24,
  "action": "returnToLastMenu"
}
```

HTTP 200 returns a snapshot of the same session at revision 25 with
`state: "starting"`, `paused: false`, `playback: null`, `menu: null`, and
`transport.canReturnToLastMenu: false`. Stop old client media, disable conflicting
commands and poll `statusPath`. A successful checkpoint restore publishes `menu`
with normal asset paths, buttons and `selectedButton` at a newer revision. Render
that snapshot and focus its selected button. Starting content again produces a
new playback ID; no separate resume command is required after returning from pause.

Recommended control labels: **Return to menu** for `returnToLastMenu` and
**DVD main menu** for `menu`. This repository does not change the Roku UI.

| Case | Response |
| --- | --- |
| Same accepted UUID and same command values | 200, latest snapshot; no repeated navigation |
| Same accepted UUID, different values | 409 `request-id-conflict` |
| Stale revision | 409 `stale-revision`; refresh before a new request |
| Current revision but transition/terminal state | 409 `navigation-not-ready` |
| Late progress/pause/resume/complete/failure with old playback ID | 409 `stale-playback` |
| Media request for invalidated playback ID | 404 |

Errors use `{ "error": "<code>", "message": "<description>" }`. As before,
accepted duplicate replay precedes validation and returns the current snapshot;
it never reexecutes an old completion command. The latest 256 accepted requests
are retained per session. Clients must discard delayed older revisions and video
events from obsolete playback IDs even if local media was already buffered.


## Installation

Replace the plugin and the complete matching `dvdnav` folder together. Existing
scan assets remain reusable; no rescan is needed for return-to-menu support.
