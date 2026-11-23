# Informational title timeline

Session create, status, and command responses use the same additive playback contract.
`capabilities.titleTimeline: true` means the server understands this contract; it does
not promise timing for every DVD or playback unit. `canSeek` remains false.

## Contract

Existing playback fields, including `durationSeconds`, retain their semantics.
These examples show the timing fields only; playlist and transport fields are unchanged.

Beginning of a verified linear title:

```json
{
  "revision": 12,
  "playback": {
    "playbackId": "11111111-1111-4111-8111-111111111111",
    "durationSeconds": 1500.0,
    "titleIdentity": { "discId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "titleNumber": 4 },
    "titleTimeline": {
      "status": "available",
      "reasonCode": null,
      "mapping": { "type": "linear", "titleOffsetSeconds": 0.0 }
    }
  }
}
```

Chapter entry at 600 seconds uses the same title identity and full duration, a new
playback ID, and `mapping: { "type": "linear", "titleOffsetSeconds": 600.0 }`.
The number is the measured presentation origin, not a rounded chapter label.

Saved resume or filter replacement after a checkpoint rewind might return:

```json
{
  "revision": 19,
  "playback": {
    "playbackId": "22222222-2222-4222-8222-222222222222",
    "durationSeconds": 1500.0,
    "titleIdentity": { "discId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "titleNumber": 4 },
    "titleTimeline": {
      "status": "available",
      "reasonCode": null,
      "mapping": { "type": "linear", "titleOffsetSeconds": 1028.4 }
    }
  }
}
```

Here Roku position zero means title position 1028.4, regardless of the previously
requested resume/filter-change position. Identity is `(discId, titleNumber)`, using
the authored global DVD title number, not chapter, PGC, provider episode, or playback ID.
Another unit within that title keeps identity and gets its own mapping. A trailer
with a different authored title number has a different identity.

Unavailable timing, with valid full runtime retained:

```json
{
  "revision": 20,
  "playback": {
    "playbackId": "22222222-2222-4222-8222-222222222222",
    "durationSeconds": 1500.0,
    "titleIdentity": { "discId": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "titleNumber": 4 },
    "titleTimeline": {
      "status": "unavailable",
      "reasonCode": "timestamp-discontinuity",
      "mapping": null
    }
  }
}
```

`durationSeconds`, `titleIdentity`, `reasonCode`, and `mapping` are explicitly nullable.
Unknown title identity is null; unknown duration is null. Reasons:

| reasonCode | Meaning |
| --- | --- |
| `origin-pending` | Initial stream measurements are not ready; keep polling normally. |
| `unknown-title` | No unique authored title identity could be established. |
| `duration-unavailable` | Existing scanner/runtime rules do not establish full duration. |
| `nonlinear-title` | Authored structure is ambiguous or has unsupported navigation/stills/angles. |
| `origin-unverified` | Stream normalization cannot establish a reliable linear origin. |
| `timestamp-discontinuity` | Source continuity or an already-published offset was invalidated. |

Treat unknown future reasons as unavailable. Terminal unavailable results do not become
available again within that playback ID; a new unit is evaluated independently.

## Frontend behavior

- Use only a response for the active session and playback ID. Discard older session
  revisions, including late command responses. Never carry the old stream's offset
  across a filter change, even when the authored title identity is unchanged.
- Show a timeline only in title playback, with available mapping and positive finite
  duration. Do not show it on menu/still screens. During replacement/startup hide the
  previous timeline until the new playback descriptor is available.
- Compute `elapsed = clamp(mapping.titleOffsetSeconds + Roku.position, 0, durationSeconds)`,
  `remaining = durationSeconds - elapsed`, and `progress = elapsed / durationSeconds`.
- Update locally from Roku position. Do not advance from wall-clock time while paused,
  add requests, or change the existing progress-report frequency.
- On unavailable timing, hide progress and retain runtime-only presentation when duration
  is known. `origin-pending` also uses that fallback; there is no speculative offset.
- Do not implement seeking/scrubbing or use playlist length, provider runtime, bookmark
  request positions, or encoder/VM read-ahead as viewer progress.

## Mapping limits and implementation

The offset is anchored to the first actual NAV's authored PGC time, then corrected
using measured FFmpeg input-start and first-decoded-frame timestamps. An open GOP can
discard frames after restoration; the requested checkpoint position is not reused.
The native timestamp checks run independently of bookmark eligibility/user identity.

For unfiltered HLS, the first presented video frame establishes the stream origin.
For filtered HLS, the raw frame transport uses a zero-based 30000/1001 frame grid; its
origin is the measured input start. Frame quantization is expected. Initial video
padding exceeding one output frame is explicitly unavailable (observed with restored
Robot content); we do not publish a piecewise or guessed mapping for it.

The mapping is constant only while authored time and source presentation timestamps
advance together. Native NAV continuity and FFmpeg diagnostics can revoke it. Native
updates are scoped to generation and playback ID and change the session revision.
No timestamps are extrapolated from encoder read-ahead. Full duration remains the
existing single-PGC declared runtime; timeline eligibility is deliberately stricter.

Cell-command eligibility recognizes referenced NOPs and unconditional `LinkTailPGC`
exits when the post-command list contains only NOPs/immediate GPRM assignments followed
by an unconditional JumpSS/CallSS into a menu domain. The latter includes saving a
return location before entering a menu. Conditional links, title/first-play jumps,
loops, malformed references, and unsupported post-command operations remain unavailable.
This is decoded command behavior, not a disc-name or exact-command-string exception.
Declared runtime is unchanged even when an authored exit skips a trailing dummy cell.

Initial eligibility is logged for every unit, including static rejection. Runtime
rejection logs the first failed check and its authored/NAV/PES or FFmpeg evidence once
per unit. Public `reasonCode` values and frontend behavior are unchanged.

Regression evidence: the Robot, Logopolis, and Warriors' Gate manifest fixtures now
reach origin validation despite terminal cell commands. Creature's 25-second intro
resets its source clock at authored time 24 seconds (approximately 23.46 seconds
backward); Journey's eight-second intro resets near authored time 7.5 seconds and
FFmpeg repairs timestamps. Those genuine discontinuities remain unavailable. Neither
case showed destination menu/title content incorrectly entering the previous unit.

Timing setup and availability/invalidation transitions are logged once. The first-frame
probe discards its image immediately and does not log every frame or save media.

## Delivery status

Source implementation and verification are reported separately in the change handoff.
Adding this document or building tests does not update a ZIP or the running Jellyfin
installation. Frontend deployment must target a backend containing this contract.
