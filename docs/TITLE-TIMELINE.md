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
| `origin-pending` | Measured ranges are not ready; keep polling normally. |
| `measurement-failed` | The current stream measurement failed. |
| `invalid-ranges` | The current measurement snapshot contains invalid ranges. |
| `unknown-title` | No unique authored title identity could be established. |
| `duration-unavailable` | Existing scanner/runtime rules do not establish full duration. |
| `nonlinear-title` | Authored structure is ambiguous or has unsupported navigation/stills/angles. |
| `origin-unverified` | Stream normalization cannot establish a reliable linear origin. |
| `timestamp-discontinuity` | Source continuity or an already-published offset was invalidated. |

Treat unknown future reasons as unavailable. For a title with verified runtime, a
later valid measured snapshot can restore the progress bar at the same command
revision. The authored eligibility decision still belongs to the playback unit.

Timestamp repair diagnostics count explicit FFmpeg output DTS repairs separately
for each audio/video stream and encoder generation, including after rejection.
Observations at counts 1, 2, 4, 8, etc. include the current adjustment and largest
absolute adjustment; completion reports exact totals. Sizes are stream ticks,
not seconds, and must not be compared across streams without their time bases.
These diagnostics do not relax timestamp validation.

With playback diagnostics enabled, checkpoint entries also report
`rawStreamMinusSavedPgcSeconds`, `titleTimelineStatus`, `titleTimelineReason`, and
`titleOffsetSeconds`. The raw difference compares different clocks; resumed
streams can have different origins. It is not a measured resume error or an
offset correction. Missing or non-finite input produces a null difference.

## Frontend behavior

Filtered streams verify the first source frame and the first frame after CFR
normalization independently. A measured opening delay of up to two seconds may
be filled with repeated frames when normalized output starts at zero at
30000/1001 fps. The mapping follows that normalized media clock, including the
opening padding; it does not add the first decoded image's delay to the offset.
Measurements reset on encoder retry and belong only to the current playback ID.
Missing or inconsistent evidence remains unavailable. This requires no contract
or frontend changes.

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
origin is the measured input start. Frame quantization is expected. Measured initial
padding of up to two seconds is supported only with independently verified normalized
zero-origin output, as described above; otherwise timing remains unavailable.

The mapping is constant only while authored time and source presentation timestamps
advance together. Native NAV continuity and FFmpeg diagnostics can revoke it. Native
updates are scoped to generation and playback ID and change the session revision.
No timestamps are extrapolated from encoder read-ahead. Full duration remains the
existing single-PGC declared runtime; timeline eligibility is deliberately stricter.

Cell-command eligibility recognizes referenced NOPs and unconditional `LinkTailPGC`.
The post-command proof follows forward `Goto` branches and checks both outcomes of
each comparison. Every reachable path must finish naturally or take a proven exit.
Proven exits include JumpSS/CallSS into a menu and JumpVTS_TT to a uniquely identified
different title with its own PGC in the same title set. The destination gets its
own identity, duration, playback ID, and measured mapping.
Self or ambiguous title targets, backward branches, first-play jumps, malformed
references, and other unsupported reachable operations leave timing unavailable.

Small, explicitly identified AAC output DTS repairs (at most 1024 samples in the
48 kHz output clock) do not by themselves invalidate video timing. This covers the
960-sample audio overlaps observed on Mysterious Island, whose video/NAV clock was
verified locally. The first such repair is logged once per encoder generation.
Video/source warnings, unidentified or larger repairs, corruption, and NAV/PES
discontinuities remain invalidating; the exception does not alter encoded media.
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
