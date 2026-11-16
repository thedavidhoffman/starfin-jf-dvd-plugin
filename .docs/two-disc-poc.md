# Two-disc POC — plugin 0.1.7

Branding update **0.1.9**: the plugin is now named **Starfin DVD**, with the description “Adds DVD ISO menus, chapters, audio selection, and streaming support for compatible Starfin clients.” Install `artifacts/Starfin.Dvd.Plugin-0.1.9.zip` into the existing plugin folder. Its plugin ID is unchanged; do not install a second copy or rename the folder containing your ISOs. The supplied artwork is retained unchanged.

Artwork update **0.1.8**: install `artifacts/Starfin.Dvd.Plugin-0.1.8.zip` using the same procedure below, including its new `plugin-image.png`. The supplied 1280×720 PNG is stored in `src/Starfin.Dvd.Plugin/Assets/` and packaged beside the DLL; `meta.json` declares `imagePath: "plugin-image.png"` for Jellyfin's installed-plugin image endpoint. Restart Jellyfin after installing and refresh the dashboard. This update changes branding only; the two-disc behavior and client contract below are unchanged.

The Jellyfin 12.0 demo now serves Robots of Death and Indiana Jones and the Raiders of the Lost Ark (4:3) as separate catalog entries. Both have embedded menu media and optional content playback from their original ISOs. This is still a reviewed fixture implementation, not a general DVD VM or automatic library scanner.

## Install

Build output: `artifacts/Starfin.Dvd.Plugin-0.1.7.zip`.

The ZIP is 58,480,557 bytes (58.48 MB). Release build completed with zero warnings/errors. Raiders' larger contribution comes from eleven animated menus with both original and prepared previews, compared with four animated menus for Robots.

1. Stop Jellyfin and extract the ZIP into the existing plugin folder, replacing the DLL, `meta.json`, license and notice. Do not create a second installed copy of the plugin.
2. Preserve the existing Robots ISO. Copy `C:\Users\david\AppData\Local\VirtualStore\INDIANA_JONES_RAIDERS_4X3.ISO` into the same folder as the DLL. Its required filename is `INDIANA_JONES_RAIDERS_4X3.ISO`.
3. Restart Jellyfin. The existing installation folder may still be named `C:\ProgramData\Jellyfin\Server\plugins\Starfin DVD Demo_0.1.0.0`; the folder name does not determine the loaded DLL version.

Neither ISO nor FFmpeg is included in the ZIP. Menu images and previews work without the ISOs. Playback availability is reported separately for each disc and requires its ISO plus the DVD-capable helper at `C:\tools\yt-dlp-gui\tools\ffmpeg\ffmpeg.exe`. Availability checks file presence; playback also checks the fixture's expected byte length. This remains an administrator-trusted fixture, not cryptographic runtime ISO identification.

No installed server files or Starfin source were changed during development.

## Starfin handoff and exact contract additions

Fetch `GET Starfin/Dvd/Demos` and display its `demos` array as a disc picker. Follow each entry's `manifestPath`; do not hardcode the Robots URL or infer DVD title numbers from catalog order.

| Disc ID | Default movie selection | Playable DVD titles |
| --- | --- | --- |
| `robots-of-death-special-edition` | Title 6, chapter 1, audio 1 | 2–13 |
| `indiana-jones-raiders-4x3` | Title 1, chapter 1, audio 1 | 1 |

Existing route shapes and schema versions remain unchanged. All asset, menu HLS and playback paths are relative to the configured Jellyfin base URL, including any base path. Send `Authorization: MediaBrowser Token="…"` on manifests, playlists, and segments using the existing client authentication mechanism.

The following are additive manifest fields, present for both discs:

```json
{
  "defaultSelection": { "titleNumber": 1, "chapterNumber": 1, "audioTrackNumber": 1 },
  "playableTitles": [1]
}
```

The example above is Raiders. Robots uses the values in the table. Initialize playback from `defaultSelection` and then use the selected button's `title`/`chapter`. Reset audio, subtitle intent, selected chapter, screen, focus and asset caches when changing discs. Cache by disc ID plus asset ID, not asset ID alone. Stop the old content session and menu video when leaving a disc. Generate a fresh playback request UUID for each new selection.

Raiders uses the existing `navigate`, `select`, `audio`, and `subtitles` action shapes. Its setup screen stays on the same artwork for all three audio selections: audio action `track` is 1=English, 2=French, 3=Spanish. The optional `screen` field on settings actions directs the client back to `setup`. The `audio` and `subtitles` aliases also resolve to `setup`. Do not assume audio labels or default movie titles from Robots.

Raiders adds these menu-map fields/behavior:

- `screen.buttonGroup: 1`: choose only the matching group from the cell's navigation buttons. Raiders has two aspect/layout groups; group 1 matches the exported widescreen menu images and video. Use the title set's **menuVideo** dimensions (720×480) to scale rectangles to the displayed menu; do not use the movie's 4:3 aspect for menus. Raiders menu assets are 1024×576, while its movie remains 720×480 with 4:3 display aspect.
- `button.hidden: true`: retain this button for directional navigation but do not draw a visible overlay. Scene-page edge buttons also have raw `autoAction: true`; on focus, execute their mapped navigation immediately and honor `focusButton` on the destination. Guard against repeated automatic-action cycles. The THX hidden test variant is not automatic.
- `button.action: "unsupported"`, with a `reason`: keep the original menu artwork and show the reason on activation; do not POST a playback request or substitute another title. These entries cover subtitle-on choices and THX calibration tests. Optional `candidateTitle`/`candidateSubtitleTrack` fields are evidence only, not executable selections. Unknown future actions should also fail closed with an explanatory message.

These additions do not change existing Robots actions. A client which only understands the previous actions must handle `unsupported` before presenting Raiders as fully interactive.

Use `previewLoop` for animated menus with client looping disabled, audio enabled, and no seeking. Keep the JPEG fallback while buffering; MP4 endpoints remain available. Content uses the existing finite event-HLS API with heartbeats and stop requests. Quality remains CRF 16, fast preset, original dimensions/aspect, 8 Mbps maximum, AAC stereo 192 kbps.

## Raiders findings and intentional limitations

- ISO: 8,327,755,776 bytes. IFO fingerprint: `9a79f537910dafc78bec5dd1b87ccb69564c963471dc2e01af8aafe8c3be13d7`.
- Nine DVD titles; main feature is global title 1, VTS 2 local title 1, approximately 115m10s, with 31 chapters.
- Three AC-3 tracks map to physical IDs `0x80` English, `0x81` French, `0x82` Spanish; independently confirmed with the DVD-capable FFprobe.
- Thirteen packaged screens: two main-menu backgrounds, setup, website information, eight scene pages, and THX Optimizer. There are 157 reviewed button actions, including hidden navigation buttons.
- The opening animation is omitted. `initialScreen: "home"` uses PGC 10, where the menu options are already visible. `home-alternate` exposes PGC 11's alternate background for testing; original automatic background alternation is not emulated.
- The website item opens the original DVD information screen; it does not launch an external website.
- THX audio/video calibration titles are nonlinear and require DVD test progression; their playback is deliberately unavailable. Other dummy/intro titles remain in the raw structure but are not selectable playback targets. Subtitle rendering is still unavailable. These limitations are carried in the manifest as well as this document.
- Menu animations are short previews, not seamless reconstructions of the full original loops. Continuous timestamps avoid stream EOF but do not eliminate visible/audible cuts in the source preview itself.

## Assets and build

| Disc | JPEGs | Original MP4s | Prepared MP4s | Total media bytes |
| --- | ---: | ---: | ---: | ---: |
| Robots | 22 | 4 | 4 | 9,126,421 |
| Raiders | 13 | 11 | 11 | 49,536,257 |
| Combined | 35 | 15 | 15 | 58,662,678 |

Prepared menu videos are a second set for runtime remuxing; both sets are embedded intentionally. Raw extracted VOB cells and unused intros are not packaged. Asset totals exclude manifests and plugin code. Registry: `examples/demo-discs.json`; reviewed Raiders mapping and annotations: `examples/raiders.*.json`. Existing Robots POCs and extracted source assets are preserved.

Reproduce Raiders extraction and reviewed mapping from the project root:

```powershell
dotnet run --project src/Starfin.Dvd.Inspect -c Release -- 'C:\Users\david\AppData\Local\VirtualStore\INDIANA_JONES_RAIDERS_4X3.ISO' artifacts/raiders --ffmpeg 'C:\Program Files\Jellyfin\Server\ffmpeg.exe'
python scripts/Build-RaidersMenuMap.py
```

`Build-RaidersMenuMap.py` materializes this fingerprint's explicitly reviewed mapping; it does not infer semantics for arbitrary DVDs. `Prepare-MenuRemux.py` and `Build-PluginFixture.py` accept `--disc <disc-id>`. `scripts/Package-Plugin.ps1` prepares and embeds both registered fixtures and builds the ZIP. Use its `-Python` argument if Python is not on PATH.

Live menu streams are keyed by disc plus asset, share a four-process global cap, and retire the least recently requested stream if a fifth is requested. Existing 60-second idle cleanup remains. Content retains two concurrent sessions globally, one per authenticated owner, 120-second idle retirement, and disc-bound session access. Missing ISO for one disc does not block the other disc or either disc's menus.

## Verification

Local checks passed: 13 parser checks; 147 existing HTTP/fixture checks; 92 existing real-ISO playback checks; 352 two-disc checks including real Raiders playback and live menu streams for both discs. The HTTP harness uses a test authentication handler with Jellyfin's token claim; this is not a deployed Jellyfin authentication/device check.

Reproduce the focused run:

```powershell
dotnet run --project tests/Starfin.Dvd.Checks -c Release
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release -- --iso-directory 'C:\ProgramData\Jellyfin\Server\plugins\Starfin DVD Demo_0.1.0.0' --raiders-iso 'C:\Users\david\AppData\Local\VirtualStore\INDIANA_JONES_RAIDERS_4X3.ISO' --loops
```

Omit the ISO options for fixture/HTTP checks without content processing. `--loops` independently enables the local live-menu check. Extraction timings on this machine were about 0.52 seconds for ISO/IFO/menu inspection and 45.83 seconds for the full raw menu-media extraction; preparing the second preview set and packaging are separate steps.

The parser fix walks MPEG pack/PES boundaries rather than searching inside compressed payloads. Actual Raiders sector 112862 contained a false PCI signature at offset 21 inside a video packet. Regression checks cover that header/payload layout, genuine truncated packets, and valid PCI following a pack header. A fresh Robots scan produced unchanged navigation data.

Raiders checks played chapters 1, 2 and 31 using English, French and Spanish respectively, confirmed H.264/AAC, original 720×480 pixels and 4:3 display aspect, and checked session cleanup. First playable playlist times were 0.79s, 1.41s and 1.14s after POST on this machine; they exclude Roku buffering. Cross-disc session status, playlist, segment, heartbeat and stop requests were rejected.

Both menu streams advanced media sequences across source repetitions without changing generation, and probed audio/video decode timestamps remained increasing across segments 5/6 at the 12-second loop boundary. Anonymous playlist and segment requests were rejected by the test host. Application shutdown removes the test streams.

After installation, verify on Starfin/Roku: both catalog choices; original Robots behavior; Raiders main menu → setup → all eight scene pages → chapter playback; audio selection; hidden directional page navigation; unsupported-action messaging; 16:9 menus versus 4:3 movie; authenticated HLS segment fetching; loop-boundary sound/picture; and switching discs during playback. Device checks and listening to the selected language remain pending.
