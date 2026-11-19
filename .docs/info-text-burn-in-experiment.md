# DVD Info Text burn-in experiment

Local experiment, November 18, 2026. No production code, installed plugin, client, or package was changed.

## Result

The bundled FFmpeg can decode and composite Robots of Death's selected DVD bitmap subpictures onto video. Matched 60-second MP4 clips and short HLS outputs were generated under `artifacts/info-text-experiment/`.

- `info-text-on.mp4`: authored Info Text appears, changes, and clears.
- `info-text-off.mp4`: identical source footage without the overlay.
- Decoded audio SHA-256 is identical between both MP4 outputs.
- Source MPEG captures with the setting on and off are byte-identical. The DVD VM's selection controls which already-present subpicture packets to display; the source does not remove unselected streams.
- Native selection is physical stream 1 with Info Text enabled (MPEG ID 0x21). Disabled state is 0x80: physical stream 0 with the hide bit set. A hide bit is not equivalent to absence of a stream; forced-display handling still matters.
- Returning through the authored root menu, toggling Info Text, and starting playback again changes the selection in both directions. Normal audio remains stream 0.

## Method

An isolated partial-class harness copied the current native helper sources into the ignored artifact directory and instrumented `Read()` to observe `DVDNAV_SPU_STREAM_CHANGE` (3) and `DVDNAV_SPU_CLUT_CHANGE` (10). The harness follows actual menu commands and captures bounded MPEG payload through libdvdnav. Only its fixture navigation sequence is title-specific.

The 16-entry DVD Y/Cr/Cb palette was converted to RGB using limited-range BT.601 coefficients and passed through FFmpeg's `-palette` decoder option. The selected bitmap stream was connected to an overlay filter:

```text
[0:v]bwdif=mode=send_frame[v];[v][0:s:1]overlay=eof_action=pass:repeatlast=0[out]
```

The subtitle ordinal above belongs only to this experiment. Production must resolve the physical stream dynamically. Both outputs use the same video quality settings and selected audio. Comparison MP4s use normal MP4 encoder defaults for GOP/B-frames; the separate HLS test uses the production pacing, GOP, no-B-frame, and three-segment readiness settings.

Visual checks confirmed readable text, transparent backgrounds, italics, placement, and several successive facts. A raw-frame difference check confirmed no overlay before approximately 3.50 seconds and no residual text during the gap from approximately 22.79 to 31.10 seconds. Full measured intervals are in `overlay-intervals.json`; this is observed rendering behavior, not a comparison against a physical DVD player.

One local paced HLS run reached three segments in 1.325 seconds without overlays and 1.892 seconds with overlays. Both completed successfully. These are feasibility measurements, not representative performance benchmarks or device checks.

## Remaining production work

- Preserve stream/display/palette state across native events, transition probes, and duplicated menu checkpoints. Current production code does not retain palette events.
- Interpret the hide bit and forced-display commands correctly; select the physical stream appropriate for the video presentation mode.
- Handle palette or stream changes during a playback unit without leaking old overlays or altering authored timing.
- Handle missing/sparse subpicture packets and absent selected streams without unbounded startup waits or filter failures. The successful test has early subtitle packets.
- Keep the existing audio selection, quality, session invalidation, and cleanup behavior.
- Add focused regression coverage before advertising general DVD subtitle support. No subtitle/client capability was changed by this experiment.

An initial harness that opened two DVDs sequentially in one process hit a native access violation during the second open. Re-running each case in its own process succeeded, matching production's one-helper-per-session architecture. This does not establish that the library is safe for multiple sequential sessions in a shared process.

## Local reproduction artifacts

`artifacts/info-text-experiment/` contains the copied-source harness, `Program.cs`, `Experiment.csproj`, native event/state captures, source MPEG files, palette, clips, screenshots, `check-startup.py`, and `check-timing.py`. These are ignored local artifacts, not shipped assets. Each capture invocation takes ISO path, output directory, and a Boolean Info Text setting and runs in a separate helper process.
