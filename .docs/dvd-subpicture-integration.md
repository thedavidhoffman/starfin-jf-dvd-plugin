# DVD subpicture integration

Implements the [local Info Text experiment](info-text-burn-in-experiment.md). No title-specific mappings were added to production. The installed plugin and its data remain untouched; no package or device deployment was performed.

## Behavior

- `DvdSubpicture` translates libdvdnav's physical subpicture selection and immutable CLUT snapshot into FFmpeg decoder options. Signed selection values are interpreted as bytes: bit 7 means forced-only; 0xff means no stream. Mode 0 selects the stream for the original/anamorphic raster, before display-aspect expansion.
- Palette events are retained at NAV boundaries and in menu checkpoints. Speculative transition probes restore the prior palette when discarded; return-to-last-menu restores the saved palette with its VM.
- Title playback overlays decoded bitmap subtitles after the existing deinterlace step. DVD colors, packet timestamps, positions and display commands drive the renderer. No font selection or OCR is involved.
- Ordinary subtitles off means `forced_subs_only=1`, not discarding the entire subpicture stream. A physical stream/visibility/palette change starts a replacement playback unit at the next NAV; the existing EOF/complete protocol advances it. Existing audio and quality settings are preserved.
- Every overlay-enabled unit starts with a stop-display SPU PES packet on the selected physical stream, timestamped from its first NAV. It declares a sparse or absent stream to FFmpeg without visible pixels or altered source packets. The decoder/overlay heartbeat can then pass video before the first real caption. This avoids guessing whether a late stream exists from a short pre-scan.
- Missing/malformed palette or NAV information fails explicitly instead of selecting a guessed track/color. Noninteractive menu video keeps the previous video path; menu highlight rendering is outside this change.

The implementation uses FFmpeg's [DVD subtitle decoder](https://github.com/FFmpeg/FFmpeg/blob/master/libavcodec/dvdsubdec.c); decoding/compositing remains in the bundled FFmpeg. No native dependency was added.

## Client contract and deployment

`capabilities.subtitles` is now true for DVD-menu-controlled server burn-in. There are no new endpoints, subtitle URLs, HLS subtitle renditions, or picker commands. Existing Starfin playback needs no change; no library rescan is required. Replace the helper along with the plugin when eventually deploying a newly built package. This work built source only, without producing a new installation ZIP.

## Verification

- Release solution build: zero warnings and errors.
- 76 native/encoder checks, including synthetic bitmap decode, start/clear times, forced-only behavior, missing packets, late captions, a replacement palette, and HLS readiness before stdin EOF. Synthetic fixtures use generated blue video and small authored test bitmaps, not copyrighted assets.
- Four isolated Robots of Death menu flows: Info Text, regular subtitles, commentary and subtitles off. Each exercised HLS startup, audio selection, return-to-last-menu, palette restoration, replacement playback identity and encoder cleanup. These use production native-helper code linked into the check executable, with fixture-only button sequences.
- Visually inspected Info Text in actual helper-generated HLS. Separately verified regular dialogue captions from the captured title payload through the same FFmpeg decoder/overlay path. Off output is clear.
- Existing transition traversal checks on the local Doctor Who folder passed with palette comparison included.
- Plugin HTTP checks cover the updated subtitle capability alongside duration and existing discovery/artwork/hardening/migration behavior.

Native checks without an ISO:

```powershell
dotnet run --project tests/Starfin.Dvd.Native.Checks -c Release --no-build
dotnet run --project tests/Starfin.Dvd.Native.Checks -c Release --no-build -- --ffmpeg tools/ffmpeg/win-x64/ffmpeg.exe artifacts/subpicture-checks
```

For fixture integration, copy the three `libdvd*.dll` dependencies from the existing native bundle into the check executable's output directory, then run each scenario in its own process:

```powershell
dotnet tests/Starfin.Dvd.Native.Checks/bin/Release/net10.0/Starfin.Dvd.Native.Checks.dll '<Robots ISO path>' tools/ffmpeg/win-x64/ffmpeg.exe info artifacts/subpicture-info
```

Other scenario names: `subtitles`, `commentary`, `off`. Use a fresh output folder. Tests never deploy to Jellyfin or access installed library data.

## Limits

No Roku verification, exhaustive disc compatibility claim, or continuous mid-unit palette-update mechanism is included. Changes use the existing finite playback-unit boundary, so the client may buffer at that boundary. Unusual DVD subtitle commands remain subject to the bundled decoder's capabilities. Client subtitle selection, external subtitles, and original menu subpicture highlights remain outside scope.
