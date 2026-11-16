> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Continuous menu preview contract (version 0.1.3 experiment)

This extends only the four Robots of Death MP4 menu previews. The original four
MP4s are preserved, with four separately prepared MP4s embedded alongside them. Catalog,
image and MP4 endpoints, reviewed actions, and the manifest schema version
`starfin-dvd-demo/0.1` remain unchanged. Movie playback is still unavailable.

## Manifest addition

Each video-bearing entry in `disc.menuAssets` now includes an optional string:

```json
{
  "previewLoop": "Starfin/Dvd/Demos/robots-of-death-special-edition/Loops/menu-vts02-s12177-e22614/index.m3u8"
}
```

This field is added at runtime, so fixture generation does not need to change.
Still-only assets omit it. `previewVideo` retains its existing original MP4 URL.
Version 0.1.3 adds `previewRemuxVideo`, the direct MP4 path for the prepared copy,
and four corresponding entries in `assets`. The inventory now contains 22 JPEGs
and eight MP4s, not live segments. Existing clients need no change: `previewLoop`
automatically uses the prepared set; `previewVideo` remains the original fallback.

Resolve `previewLoop` relative to the configured Jellyfin server base URL,
including any `/jellyfin/` prefix. Do not prepend a root slash or resolve it
relative to the manifest URL. Segment references inside the HLS playlist ARE
relative to that playlist, such as `<generation>/segment-<sequence>.ts`.

## Endpoints and authentication

- `GET Starfin/Dvd/Demos/{discId}/Loops/{assetId}/index.m3u8`: starts or joins the
  asset's shared live stream. Returns `application/vnd.apple.mpegurl`.
- `GET Starfin/Dvd/Demos/{discId}/Loops/{assetId}/{generation}/{fileName}`:
  returns a completed MPEG-TS segment as `video/mp2t`.
- Both require the current Jellyfin `Authorization: MediaBrowser Token="..."`
  header, and both return `Cache-Control: no-store`. No tokens appear in URLs.
- Unknown IDs and absent/expired segments return 404. Startup failure or timeout
  returns 503 with `Retry-After: 30`. Errors contain no FFmpeg filesystem details.
- A generation is an output identifier, not an authentication credential.
  Segment requests cannot start a stream or revive an expired generation.

## Starfin behavior

Prefer `previewLoop` when present. Configure the Roku player for live HLS with
audio enabled, client looping disabled, and seeking disabled. Apply the session
authentication to every playlist refresh AND every segment request. Keep the
existing still image during startup/buffering and if playback fails. Older
plugins/clients can continue using the finite MP4 field.

The first playlist request still waits for three completed segments (about six
seconds of media), with a 15-second startup deadline. Version 0.1.3 allows eight
seconds of input media to be read without real-time pacing at startup, then
paces ongoing production at 1x. Thus six seconds of media no longer intentionally
requires six seconds of server wall time. Actual startup speed has not been
measured. Further Roku buffering can add latency. Streams are shared per asset:
viewers may join partway through a clip.
Leaving a menu should stop its player; no stop API or heartbeat is required.
After an expired or failed stream, reopen the manifest's playlist URL rather
than retrying old segment URLs. Honor the retry delay instead of rapidly retrying.

## FFmpeg and lifecycle

The manager uses Jellyfin's `IMediaEncoder.EncoderPath`, safe argument-list
process launching and no shell. It repeats the prepared local MP4 with
`-stream_loop -1` in one continuous FFmpeg process, using `-c:v copy -c:a copy`.
It performs no runtime video/audio encoding. Input pacing uses `-readrate 1
-readrate_initial_burst 8 -readrate_catchup 1`: a finite initial burst followed by
1x pacing, rather than producing indefinitely ahead of the wall-clock timeline.
This is a production-rate bound, not feedback from Roku's actual playback position.
No idle streams are prewarmed. Runtime FFmpeg must support those readrate options;
an unsupported binary fails through the existing fallback/error path.

`scripts/Prepare-MenuRemux.py` creates the separate set from the original MP4s:
H.264/yuv420p, 30fps CFR, closed 60-frame GOPs, scene-cut insertion disabled,
no B-frames, faststart MP4. Dimensions and aspect ratio are retained; frame rate
is normalized to 30fps for predictable two-second GOP boundaries. Existing AAC
audio is copied unchanged, not muted, removed, or re-encoded. Silent source
clips remain silent. This preparation re-encodes video once, introducing another
lossy generation in the experimental set only.

The package script runs preparation before fixture generation and compilation.
Pass `-FFmpeg` to select the preparation executable. Prepared files and their
source/output hashes are stored in `artifacts/menu-remux/`; fixture generation
rejects stale or changed preparations. Originals in `artifacts/robots/` and the
existing HTML POCs are untouched. To compare against the previous runtime
encoding approach, retain the 0.1.2 ZIP; 0.1.3's HLS path uses prepared copies only.

HLS uses approximately two-second independently decodable MPEG-TS segments,
six playlist entries, and a six-segment deletion grace setting. FFmpeg handles
timestamp advancement across source repetitions; sequence numbers start at
zero (`-hls_start_number_source generic -start_number 0`) and increase throughout
a generation. This is a focused Roku parser compatibility experiment replacing
epoch-microsecond numbering, not a confirmed fix. Playlists have no
end marker and do not insert discontinuity markers at source loop boundaries.
Each new process gets unique segment URLs. Completed output is published by
temporary-file rename rather than serving partly written segments.

At most one process runs per known video asset (four total). Valid playlist and
segment requests refresh activity. A ten-second sweep stops streams idle for
60 seconds, processes that exited, and stalled output. Failures impose a
30-second restart cooldown; there is no automatic restart loop. Startup wait
cancellation does not terminate a stream other viewers may be opening.

Files live under `IApplicationPaths.TempDirectory/starfin-dvd-loops/<generation>/`.
Only component-owned GUID directories are eligible for deletion. Exclusive
owner files protect active directories belonging to another server instance.
Normal shutdown/disposal kills owned processes and removes their directories;
failed deletes are retried, and stale directories are cleaned on next use.
Segment responses snapshot bytes before cleanup, so active responses do not
hold open output files. An OS/server hard crash can bypass normal process
cleanup; this POC does not implement an external orphan-process supervisor.

The clips are still short excerpts. Server looping removes the client EOF and
restart cycle; it does not promise a musically seamless cut at the excerpt's
end. No watched state, normal playback sessions, or ISO streaming is involved.

## Review status and pending verification

Version 0.1.3: prepared all four secondary assets and built/packaged the plugin
as requested, with zero build warnings/errors. No tests were added/changed or
run at that stage; no live stream timing, deployment, or Roku checks were performed
by the agent. The owner subsequently reported these menus working well on Roku.
During authorized 0.1.4 playback work, fixture checks were updated for the expanded
30-asset fixture and passed. This does not establish exhaustive menu timing or
long-run loop-continuity measurements.

When explicitly authorized, verify on the actual server/Roku:

- Authorization reaches child segments and playlist refreshes, including with a
  configured server base path.
- A/V timestamps and media sequences progress across multiple repetitions;
  no EOF/restart/seek occurs and audio remains audible without progressive drift.
- Compare cold-start wall time with 0.1.2, then verify segment production settles
  to 1x after the initial burst and temporary storage stays bounded. Do not
  infer actual Roku startup time from successful compilation.
- AAC priming or input-duration differences do not cause noticeable boundary
  stalls; distinguish these from an audible cut already present in the source.
- Still-image fallback works during initial buffering and failures; menu switching
  releases old players, and shared viewers do not terminate each other's streams.
- Idle/failing/shutdown processes stop and their working directories disappear.
- Existing catalog, manifest, JPEG and finite-MP4 consumers remain compatible.

Reference APIs: [Jellyfin encoder](https://github.com/jellyfin/jellyfin/blob/v12.0/MediaBrowser.Controller/MediaEncoding/IMediaEncoder.cs),
[FFmpeg input looping](https://ffmpeg.org/ffmpeg.html), and
[FFmpeg HLS muxer](https://ffmpeg.org/ffmpeg-formats.html#hls).
