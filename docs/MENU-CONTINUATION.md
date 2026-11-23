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

When the probe finds an authored continuation, state and timer publish atomically:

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

The deadline remains anchored to initial server publication. It is not extended
by evaluation, polling, or client rendering. Timer identity stays stable until
navigation or cancellation. Button commands and timer expiry remain serialized;
only the winner may navigate the displayed menu.

Frontend guidance:

- While `pending`, continue short status polling until evaluation completes.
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
