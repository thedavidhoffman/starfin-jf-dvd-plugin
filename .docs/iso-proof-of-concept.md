> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# ISO inspection proof of concept

Inspected on November 14, 2026 using `X:\090 - The Robots of Death (special edition).iso` (7,798,450,176 bytes). The ISO was opened read-only, without mounting or modifying it.

## What works

The C# console prototype opens the UDF filesystem with `LTRData.DiscUtils.Udf` 1.0.90, parses DVD IFO tables and menu PCI/NAV packets, and exports:

- Disc identity, title sets, global/local title numbers, chapters, programs, and cells.
- Declared durations and approximate chapter positions within a PGC (program chain).
- Video attributes, audio/subtitle attributes, and per-PGC stream availability/control values.
- Menu language units and PGCs, including command-only PGCs, pre/post/cell commands, palette values, and still times.
- Distinct menu-cell sector ranges, button rectangles, directional neighbors, highlight colors, and raw button commands.
- Optional extracted VOB cells, JPEG images, and H.264/AAC MP4 samples capped at 12 seconds.
- A local HTML report and optional fingerprint-checked, manually reviewed interpretation.

The filesystem parser is a reused library. The DVD parser is a small, managed, read-only subset written for this experiment because the installed Jellyfin FFmpeg lacks `dvdvideo`. It is not a replacement for libdvdread/libdvdnav and should be evaluated against those engines before production use. No DVD virtual machine is implemented.

## Findings on this disc

Volume label: `1000182032`. Five title sets, 13 global titles, 34 unique menu cells, and 22 menu cells containing button information.

The completed extraction generated 28 JPEG images and 10 MP4 video samples. Seven sparse/still menu cells produced first-frame images with an explicit note that a continuous-video preview was omitted. No media-conversion failures remained on the final run.

| Global title | Reviewed candidate meaning | Declared duration | Chapters |
| --- | --- | --- | --- |
| 1 | Short/dummy title; purpose unresolved | 00:02 | 1 |
| 2 | Part One | 24:08.50 | 7 |
| 3 | Part Two | 24:16.07 | 7 |
| 4 | Part Three | 23:52.70 | 7 |
| 5 | Part Four | 23:44.23 | 7 |
| 6 | Play All | 96:00 | 25 |
| 7 | Studio Sound | 01:24.93 | 2 |
| 8 | Model Shots | 08:00.03 | 2 |
| 9 | Continuity | 00:53.73 | 2 |
| 10 | Photo Gallery | 05:36.67 | 1 |
| 11 | The Sandmine Murders | 32:23 | 3 |
| 12 | Robophobia | 11:48.27 | 1 |
| 13 | Coming Soon | 01:27 | 1 |

These labels are reviewed candidates from artwork and static command paths, not automatically recovered title names or confirmed playback destinations. The generic parser leaves semantic labels unset and identifies the longest title only as a main-feature candidate. The title table includes shared content: do not add these durations together to estimate unique video duration.

Title set 2 contains the four episode titles and Play All. Its video is NTSC 720×480, 4:3. It declares three English AC-3 stereo audio tracks at 48 kHz and two English bitmap subtitle streams. All three audio streams have the same descriptive IFO attributes; the extracted audio screens distinguish **Feature Audio**, **Commentary 1**, and **Commentary 2**. Their reviewed track mapping is retained as a candidate, not inferred from language alone. The two subtitle streams need further semantic verification; one menu offers an Info Text toggle.

### Home menu and artwork

The actual home menu is title-set 2, menu PGC 7, cell sectors 12177–22614. Its five visible choices are Play All, Episode Selection, Scene Selection, Special Features, and Subtitles. The inspector extracts their rectangles, directional navigation, and commands. The cell's declared duration is approximately 31.23 seconds.

Local artifacts after running the command in the root README:

- `artifacts/robots/assets/menu-vts02-s12177-e22614.jpg`: home-menu image.
- `artifacts/robots/assets/menu-vts02-s12177-e22614.mp4`: 12-second home-menu video sample, including an audio stream.
- `artifacts/robots/assets/menu-vts02-s12177-e22614.vob`: complete extracted source cell.

The preview has been converted to square-pixel 4:3 presentation rather than stretching the DVD's 720×480 pixel grid. Button coordinates remain in original DVD coordinates; a client must transform them to its display rectangle. Video samples are not seamless loops and have not been tested on a Roku.

The original menu text and controls are baked into the artwork. We can supply original graphics/video, but cannot claim to have a clean background suitable for arbitrary replacement controls. A Starfin UI can initially display the original art with compatible focus overlays or use a distinct native layout.

### Extras are not all video titles

The special-features menus also contain Studio Floor Plan, Audio Options, Info Text On/Off, and PDF Materials. Studio Floor Plan consists of interactive menu images; treating it as a standalone movie would lose its structure. PDF Materials is an information screen; arbitrary data files on the disc have not been inspected. Several menus have a declared 60-second display time but only sparse/still video frames. These are exported as images when a frame at two seconds is unavailable, and continuous-video previews are omitted.

## Code and output boundaries

`DiscInspector` coordinates UDF reads and builds the model; `IfoReader` and `NavReader` parse the structure. `AssetExporter` extracts bounded menu ranges and invokes a caller-selected FFmpeg executable using argument lists. `ReportWriter` generates the local report. The console entry point is separate from these classes so they can be moved into a library/helper service after the experiment stabilizes.

`disc.json` is an experimental inspection schema, **not a production Starfin API**. It deliberately preserves low-level identifiers and raw commands. `reviewedInterpretation`, when supplied, contains labels transcribed by a human and proposed links to those identifiers. See `examples/robots-of-death.annotations.json` for provenance and the fingerprint guard. No automatic OCR, semantic menu classification, or general command resolver is claimed.

The inspector reads all IFO files and scans referenced menu cells, not the entire movie payload. It handles UDF DVD images only at present. It rejects some malformed offsets/counts but is not hardened against arbitrary malicious files, and it does not decrypt protected media. Production work should revisit parser coverage, limits, process isolation, licensing, and dependency versions.

For raw DVD still-time fields, 255 means an indefinite still, not a literal 255-second timeout. Menu-domain video attributes are retained separately from title video attributes for interpreting button coordinates.

## Validation and important discrepancies

The project builds with warnings treated as errors. Ten executable parser checks cover BCD timing, truncated structures, bad signatures, program-to-cell mappings, button geometry/commands, and invalid button counts. Run them with `dotnet run --project tests/Starfin.Dvd.Checks`.

A second existing local FFmpeg installation, `C:\tools\yt-dlp-gui\tools\ffmpeg`, includes the `dvdvideo` demuxer backed by libdvdnav/libdvdread. `scripts/Verify-Fixture.ps1` compares the nontrivial titles against that independent reader:

```powershell
./scripts/Verify-Fixture.ps1 `
  -IsoPath 'X:\090 - The Robots of Death (special edition).iso' `
  -ManifestPath artifacts/robots/disc.json `
  -FfprobePath 'C:\tools\yt-dlp-gui\tools\ffmpeg\ffprobe.exe'
```

For all 12 nontrivial titles, chapter counts, approximate chapter starts, and audio/subtitle counts agree with the independent metadata reader within the script's 100 ms timing tolerance. FFmpeg omits a chapter list for single-chapter titles; the comparison normalizes that case. Most declared durations agree, but **title 9 is a documented exception**: IFO PGC duration is 53.734 seconds, while FFprobe's unindexed metadata reports 31 seconds. With NAV preindexing, FFprobe reports 53.787 seconds. The discrepancy is retained in `ffprobe-validation.json`, not silently accepted as an exact match.

The Play All title has an IFO duration of 5760 seconds, but FFprobe with `-preindex 1` reports 5765.2595 seconds. Therefore **IFO durations and accumulated cell times must not be used as precise streaming seek timestamps**. A playback path needs NAV-derived timing and testing across chapter boundaries. The current JSON represents disc structure, not a verified playback timeline.

Full playback, subtitle correctness, audio-menu selection behavior, remote input, loop transitions, and Jellyfin authentication/stream delivery have not been verified. The original ISO and complete episode streams have not been copied into the project.

## Implication for Starfin

This disc demonstrates that we can obtain useful structure and real home-screen assets. A sensible next experiment is a manifest-driven Starfin prototype with reviewed title selections and an independently indexed playback path. Keep the native user experience separate from the raw DVD VM commands. If broad automatic compatibility becomes necessary, use a real navigation engine rather than expanding ad hoc command interpretation indefinitely.

## References

- [DiscUtils UDF package](https://www.nuget.org/packages/LTRData.DiscUtils.Udf/1.0.90): reused ISO filesystem dependency.
- [libdvdread IFO layouts](https://github.com/xbmc/libdvdread/blob/master/src/dvdread/ifo_types.h): reference for binary field layouts.
- [libdvdread navigation layouts](https://github.com/xbmc/libdvdread/blob/master/src/dvdread/nav_types.h): reference for PCI button/highlight fields. Header copies used during research are local ignored artifacts, not vendored into the implementation.
- [FFmpeg DVD demuxer](https://www.ffmpeg.org/ffmpeg-formats.html#dvdvideo): independent title inspection and preindexing capabilities.
