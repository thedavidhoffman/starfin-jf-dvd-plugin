# Menu continuation contract

Session responses add nullable `menuContinuation`. Existing `automaticContinuation`
is unchanged. Both fields are explicitly null outside `state: "menu"`.

Evaluation begins before the menu's first publication:

```json
{
  "state": "menu",
  "revision": 12,
  "menuContinuation": {
    "menuInstance": "90f7f1c2-9792-449f-ab8a-c1fa307cb319",
    "state": "pending"
  },
  "automaticContinuation": null
}
```

Evaluation completion always publishes a new revision, even when the bounded
probe finds no timer. The menu instance remains the same:

```json
{
  "state": "menu",
  "revision": 13,
  "menuContinuation": {
    "menuInstance": "90f7f1c2-9792-449f-ab8a-c1fa307cb319",
    "state": "waitingForInput"
  },
  "automaticContinuation": null
}
```

`waitingForInput` guarantees that no autonomous menu navigation is armed. The
active DVD VM remains parked at the displayed menu until a navigation command
arrives. There is no background reevaluation. This describes plugin behavior,
including inconclusive or exhausted probes; it does not claim the disc author
intended an indefinite menu. Session expiration, shutdown, or failure can still
end the session. Heartbeats and status polls do not navigate the DVD.

When the probe finds an authored continuation before client presentation, it
publishes `awaitingPresentation` with a null timer. After presentation is
acknowledged, state and timer publish atomically:

```json
{
  "state": "menu",
  "revision": 13,
  "serverTimeUtc": "2026-11-22T19:00:01Z",
  "menuContinuation": {
    "menuInstance": "90f7f1c2-9792-449f-ab8a-c1fa307cb319",
    "state": "scheduled"
  },
  "automaticContinuation": {
    "timerId": "3faaf032-1c8c-4810-bede-f61cba2b92c2",
    "expiresUtc": "2026-11-22T19:00:12Z"
  }
}
```

The deadline is anchored to the first presentation acknowledgment, less the
client's reported elapsed visible time. Network transit can delay this estimate;
client UTC clocks are not used. Repeated acknowledgments do not restart the clock.
Changing selection replaces native lookahead and its timer identity while retaining
the presentation origin. Button commands and timer expiry remain serialized;
only the winner may navigate the displayed menu.

## Selection and presentation reports

Servers advertise `capabilities.menuSynchronization: true`. Send `menuState` to
the existing command endpoint, using a fresh request ID and a monotonically
increasing `menuSequence` scoped to `menuInstance`:

```json
{
  "requestId": "<UUID>", "action": "menuState",
  "menuInstance": "90f7f1c2-9792-449f-ab8a-c1fa307cb319",
  "menuSequence": 1, "button": 3, "positionSeconds": 0.25
}
```

`button` is the currently highlighted button, not an activation. Omit
`positionSeconds` until the menu is visible; afterward it means elapsed seconds
since this menu was first presented (not an HLS timestamp). Report it on the first
presentation acknowledgment and subsequent selection reports, capped at 3600.
The authored continuation limit remains 600 seconds. Animated menus acknowledge
after actual frame progress; still fallbacks acknowledge when revealed. Later
buffering does not pause this presentation clock. Timed overlays and continuous
video-position synchronization remain outside this contract.

Reports are menu-instance guarded rather than revision guarded. Old instances
return 409; the native engine ignores duplicate/out-of-order sequences and checks
its generation again. `menuContinuation.selectionSequence` reports the highest
sequence applied by the native engine. The HTTP response can precede that event;
poll until the sequence is acknowledged or the menu changes. Retry delivery with
the original request ID/body; coalesce only unsent reports.

Selection updates the native highlighted-button register and refreshes lookahead
from the unadvanced VM. It does not execute a button command. Directional
auto-action remains a single `button` activation. Normal highlighting stays local
and responsive while reports are in flight; older selection snapshots must not
undo newer local input. A new menu instance restores the native selection.

Lookahead initializes its duplicated reader through the exact starting NAV before
restoring the current highlighted button. This prevents libdvdnav's VOB reopening
from replacing the viewer's selection with the authored default; later authored
selection changes remain effective. Filter restoration shares this preparation.
Before a timed transition takes ownership of the advanced reader, the displayed
VM refreshes both the live return-to-menu checkpoint and serialized bookmark.

Menu filter choices may carry `menuInstance`, so background selection reports do
not block the picker or invalidate its queued command through revision changes.
Replacement menus still invalidate those choices.

An optional native regression check runs against a read-only DVD ISO without an
encoder: `Starfin.Dvd.Native.Checks --menu-selection-native <host-config.json>`.
The config accepts `menuButtons` (an array of button numbers to reach a menu with
a forced default and an alternative selection), plus the usual native host paths
and `checkpointEnabled: true`. Full Circle uses `[2]`. It reproduces the raw
duplicate's reset, checks preparation and checkpoint contents, and exercises
timed handoff/menu return with a deterministic terminal still. It does not replace
an on-device test of an authored timed transition.

No presentation acknowledgment means no timed transition. There is no fabricated
server-side presentation timeout; normal session expiry and shutdown release the
parked VM. Deploy the coordinated Roku client with this backend for timed menus.

Frontend guidance:

- While `pending`, continue short status polling until evaluation completes.
- While `awaitingPresentation`, reveal the menu and send its presentation report.
  Poll outstanding reports until `selectionSequence` acknowledges them.
- While `waitingForInput`, stop aggressive polling; retain session heartbeats and
  refresh after commands as usual.
- While `scheduled`, use `expiresUtc - serverTimeUtc` to arrange a status refresh
  near expiry. Refresh again if navigation is still in progress.
- Apply responses only to the current session and in revision order. Associate
  continuation information with its `menuInstance`.
- A null `menuContinuation` in menu state means unknown (for example, an older
  helper). A null timer alone must never be interpreted as `waitingForInput`.
- Finite and indefinite still screens retain their separate `still` contract.

Native evaluation completions carry the current generation and menu instance;
obsolete completions cannot overwrite another menu or restore a navigated-away
menu. Ordinary republication of the current menu preserves its continuation
state. Polling does not itself increase revision.

These are additive API changes; packaging and deployment are separate from source
implementation and automated verification.
