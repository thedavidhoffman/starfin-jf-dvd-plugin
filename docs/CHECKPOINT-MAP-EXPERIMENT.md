# Measured DVD playback mapping

Measured output mapping is now the permanent title-playback path. The server
checkbox, configuration endpoint, and legacy NAV-timestamp bookmark selector have
been removed. Native bookmark serialization remains ABI 1, so existing bookmarks
remain readable. A complete plugin package includes the updated decoder; replacing
only the plugin DLL is insufficient.

## Playback and title progress

The packaged decoder reports frame ordinal, source byte position, original source
presentation time and time base. The encoder reports the corresponding output
frame and mux timestamp. Two local TCP channels join these records by ordinal.
Source offsets include injected subtitle packets. Startup retries discard output
measurements and replay the same indexed bytes. Selection requires current playback
identity, completed HLS publication and retained output coverage. Missing or corrupt
telemetry never falls back to the retired timestamp arithmetic.

Decoder telemetry ABI 2 records timestamps before FFmpeg repairs them. For packets
without PTS, it preserves the exact per-packet timestamp correction and applies it
to decoded presentation time. Parser byte spans identify additional frames within
one PES packet when the parser's timestamp-associated position is absent. Unknown
metadata remains explicitly unknown; no previous packet is substituted.

Authored duration uses a shared analyzer for inspection and existing manifests.
It counts verified equal-duration angle groups once and follows supported terminal
cell commands, excluding skipped dummy cells. The original declared duration remains
in inspection data; `playableDurationSeconds` records the verified duration in new
scans. Old manifests with complete structures need no rescan. Branches, malformed
angle groups, stills and unproved exits remain unavailable.

`capabilities.titleTimelineVersion: 2` advertises `mapping.type: piecewise` with
`ranges` containing `outputStartSeconds`, `outputEndSeconds`, `titleStartSeconds`
and `titleEndSeconds`. Ranges join original frame timestamps to the source NAV's
authored clock, are bounded to retained/published HLS, and never extrapolate across
unknown frames. Duplicate frames form holds. Roku interpolates at Video.position,
preserves the playback/disc identity checks and supports older linear responses.
This does not enable seeking or change the client polling cadence.

Build decoder artifacts with `scripts/Prepare-CheckpointDecoder.ps1 -Runtime`
`win-x64` or `linux-x64`; the packaging scripts include source, patch, build record
and license. Native regression checks cover timestamp resets, publication, holds,
gaps, retry and stale identity. The real-media `--output-map-native` scenario covers
Time Warrior boundaries, paused filter on/off replacement and fresh-helper resume.
Roku verification follows the companion repository's explicit development-cycle
gate; implementing source/tests does not authorize device tests or deployment.

## Review follow-up

`HlsPublicationWindow` owns publication and retention state shared by pacing,
readiness and `PlaybackMeasurements`. Completion forces a fresh playlist read,
including when it occurs within the normal 100 ms polling interval. Retry resets
the shared window along with measurement state.

Authored analysis operates on typed disc models. `AuthoredTimelineManifest` adapts
existing JSON manifests, and session preparation reuses the resulting analysis
and rejection reason. Cell commands are decoded once. Natural completion permits
NOP and assignment-only post commands when there is no next PGC; an early cell
exit still requires a proven terminal destination.

`DvdPlaybackPipeline` describes both filtered and unfiltered transport; renderer
status reflects whether a renderer actually exists. Decoder and encoder argument
construction are separate methods. The old timestamp mapper and its comparison
pipeline live only in `tests/Starfin.Dvd.Native.Checks/LegacyTimeline`, preserving
historical regression scenarios without shipping that implementation.

Roku DVD session requests parse fractional JSON values as doubles and preserve
that precision through interpolation, so short ranges do not collapse later in
a title. The parser's `d` flag requires Roku OS 14.6 or newer. Regression sources
cover one-tick ranges and unaffected neighboring ranges; Roku checks remain
subject to its explicit verification gate.

Review validation passed: 299 native assertions on Windows and Linux, the plugin
check suite (including six new natural-completion/early-exit scenarios), and 115
parser/asset checks. Time Warrior boundary selection, paused filter on/off changes
and fresh-helper resume passed on Windows NVENC and Linux software encoding.
Linux also passed injected encoder-failure recovery and telemetry EOF checks for
both filtered and unfiltered transport. These are harness results, not Roku
device acceptance or a deployment.

Device testing exposed command-revision churn: repeated timeline publication
invalidated filter-picker commands before they reached the native helper.
Timeline telemetry now refreshes status without advancing the control revision;
actual playback/navigation transitions retain stale-command protection. An HTTP
regression covers repeated range updates, filter acceptance and rejection after
a real playback transition. Roku already refreshes its timeline on same-revision
snapshots.

The catalog also includes `newpixie-mini` (NewPixie Mini): "A lighter CRT look
with curved edges and static scanlines, without motion trails." Its bundled
single-pass shader retains upstream license notices and documents the vertex
coordinate and pass-index compatibility adjustments beside the preset. It uses
the existing filter replacement path and requires no client-specific catalog.
The measured transport/retry and paused replacement scenarios include Mini.

`gameboy` (Game Boy) uses the slangfx DMG LCD shader with `res_px=480` and
`dither_gb=1` stored in the bundled preset. Remaining settings, including
ghosting, retain upstream defaults. Catalog coverage and paused playback
replacement scenarios include this preset; it uses the same client discovery
and rendering path as the other effects.

## Historical experiment notes

The following records describe the earlier isolated experiment, before the measured
path became permanent. References to opt-in acceptance and legacy comparisons below
are historical, not current setup instructions.

The experimental index associates checkpoints with byte offsets in the exact
MPEG input delivered to one decoder generation. Decoded-frame source locations
are associated with measured mux timestamps. For filtered output, a second
association connects normalized raw-frame ordinals to source-frame identities;
the shader must preserve that frame sequence. Original DVD timestamp resets do
not erase already observed mappings. Unknown source identity remains unmapped.

## Run

Run the ordinary native checks, including the experimental index regressions:

```powershell
dotnet run --project tests/Starfin.Dvd.Native.Checks -c Release --no-restore
```

Run a synthetic reset and duplicated-frame example (no DVD or FFmpeg needed):

```powershell
dotnet run --project tests/Starfin.Dvd.Native.Checks -c Release --no-build -- --checkpoint-map-experiment tests/Starfin.Dvd.Native.Checks/Fixtures/CheckpointMap/config.json
```

Reports use create-new semantics. For repeat runs, copy the configuration to a
scratch directory, use absolute input paths, and choose a fresh report path.
The checked-in fixture is deliberately synthetic, sparse telemetry; it is not
evidence of media compatibility. Output should show four experimental selections
and four legacy rejections after read-ahead crosses the reset.

## Real-capture inputs

All paths in the JSON configuration resolve relative to the configuration file:

- `nav`: chronological checkpoint records with `offset` (delivered MPEG byte
  offset), `nav` (raw NAV seconds), and `pgc` (authored elapsed seconds).
- `sourceFrames`: reference ffprobe `-show_frames` JSON, in decoder output order,
  with `pkt_pos` identifying the original source location. Missing positions are
  permitted and remain unknown. Do not join traces from different captures.
- `modes`: each has `name` and `muxStats`; filtered modes also provide
  `normalizedStats` from the rawvideo output encoder before the shader.
- `positions`: requested viewer times in seconds; `report`: fresh JSON output.

Both stats files must use explicit FFmpeg format
`{n} {ni} {tb} {pts} {tbi} {ptsi}`. `muxStats` comes from
`-stats_mux_pre:v:0`; `normalizedStats` from `-stats_enc_pre:v:0` in the decode
process. Raw-frame counts and ordinal correspondence must agree. Generation
changes, missing frames, backward output time and unavailable output timestamps
must not be bridged by guessing. The index is bounded to 4096 checkpoints and
retains the current one-second rewind / 2.5-second maximum replay policy.

The comparison deliberately feeds the entire NAV trace into the old selector
before selecting earlier viewer positions, reproducing read-ahead invalidation.
For this offline experiment only, origin confirmation is supplied by the
reference capture. This comparison does not test old startup-origin detection.
The published-media limit is the last mux observation; live integration must
instead gate selection on completed HLS output and the player's stream origin.

## Validation and limits

The local Time Warrior capture contains two cell-boundary resets in 65 seconds.
The C# comparison selected all 20 requested positions across unfiltered and mono
output, with checkpoint anchors 1.00–1.44 seconds behind the viewer. The old
selector rejected all 20 after encountering the resets. Native restore/frame
matching was performed separately by the research prototype; this replay harness
compares selection and does not claim to verify restored video by itself.

The C# comparison above uses a second reference decode. A subsequent isolated
native prototype now obtains identity from the main decoder; see below. Decoder
divergence or corruption makes ordinal joins between separate decodes unsafe.
No fallback to old timestamp arithmetic is permitted when identity is unknown.

This original comparison left main-decoder telemetry, live publication/eviction,
encoder retry and platform integration for the next phase. The on-device option
above now implements that phase; the isolated comparison still does not deploy.

## Main-decoder proof (2026-11-23)

Research files and full measurements are local, ignored artifacts under
`artifacts/timing-investigation`. A private FFmpeg build at revision
`d838f9f9ae` carries demux packet byte position through FFmpeg's existing opaque
frame metadata and exposes `{source_pos}` in encoder statistics. This is a
research patch, not a change to the packaged decoder. Main-decoder identity
survived MPEG-2 reordering, bwdif, scaling and 25-to-29.97 fps conversion.
The shader preserves raw-frame order; final mux statistics supply output time.

Results on the 65-second Time Warrior title-3 capture:

- All 1,634 main-decoder frame hashes and source locations matched the earlier
  independent reference. The reference was used for verification, not selection.
- Unfiltered HLS produced 1,634 mapped frame records; monochrome HLS produced
  1,955. Respectively 13 and 17 records had unknown identity and stayed unknown.
- All 20 requested checkpoint selections succeeded across the two NAV resets.
- Ten native checkpoint restores followed by opposite-filter replacement
  succeeded (five filter-on and five filter-off). Eight-frame matching located
  the restored content; measured replay was 0.929-1.400 seconds. Every resulting
  HLS stream decoded successfully. See `main-decoder-replacement-results.json`.
- The ordinary native checks, including generation, missing identity, malformed
  frame sequence, publication and bounded-history regressions, passed: 286.
- A running filtered pipeline exposed 128 source-identity records and 73 mux
  records while its first completed HLS segment was published, before EOF.
  This verifies incremental availability, not the live player's selection logic.

This establishes the source-identity-to-measured-output approach for these
boundary cases without a second decode in the selection path. Native restoration
used the Windows DVD library; the new telemetry and replacement pipelines used
Linux, software H.264 and the monochrome shader. The unfiltered research route
passes raw video and PCM through NUT to a separate encoder. It is not the exact
production unfiltered process topology. Earlier Windows experiments used the
reference-decode association, not the new telemetry build.

That research proof did not certify every disc, shader or hardware encoder or
implement a live client command. Those limitations motivated the subsequent
opt-in integration described above.

## Integrated validation

Windows NVENC and Linux software encoding passed the actual `DvdEngine` path on
Time Warrior: checkpoint selection at 5, 20, 29 and 40 seconds, paused filter-on
and filter-off replacement, and saved-bookmark restoration in a fresh helper
session. Linux also runs the new path inside the official Jellyfin container.
The isolated menu fixture passed grain/mono/none replacement, rejected-menu
rollback and return to the launching menu on both platforms. Injected encoder
startup failure passed exact-input software retry in filtered and unfiltered
measured pipelines, including matching source/output record counts at EOF.

The native regression suite passes 299 assertions. Plugin checks cover setting
default/persistence/save rollback and existing session/resume behavior; the
settings UI checks cover the new toggle and its new-session instructions.
Container testing exposed a transient missing-playlist race in the existing
buffer reader; it now retains the last completed range during replacement.

On-device client acceptance is still required before removing the legacy map.
No running Jellyfin installation was changed during these checks.
