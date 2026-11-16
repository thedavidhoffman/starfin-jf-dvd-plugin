# Single-file DVD interface proof of concept

## Comparison: original DVD menus (POC 2)

The second page is `artifacts/robots/starfin-dvd-menu-poc.html`. The first page, `starfin-dvd-poc.html`, and its source template were retained byte-for-byte. POC 2 has a comparison link to POC 1 when both files remain in the same directory; each page otherwise works independently.

POC 2 keeps the page frame and selection sidebar but uses the original artwork throughout all 22 interactive screens. Its 118 reviewed actions cover episode selection, four scene pages, two extras pages with Info Text variants, three audio states, two subtitle states, PDF information, and seven floor-plan screens. Original Menu, Next, Back, and Resume controls are clickable. Resume prepares the current selection; it does not claim a live playback session. A separate Back control and Escape follow navigation history. Arrow keys follow extracted button neighbors.

The second HTML embeds 22 images and four video previews (home, first extras page, and two variants of the second extras page). Animation starts automatically and muted; a sound opt-in persists while navigating. Pause is available, and failed/blocked video playback leaves the original image usable. Videos remain repeated 12-second samples, not seamless DVD loops. The file is approximately 6.4 MB.

Audio artwork follows the saved episode-track preference. Extras retain their available audio track; returning to an episode restores the preference. Subtitle and Info Text artwork reflects requested on/off settings, without assigning unverified stream numbers. POC 2 selection JSON uses `starfin-dvd-selection/0.2-preview`, adds `requestedSubtitlesEnabled`, `requestedInfoTextEnabled`, and `subtitleMappingStatus`, and keeps `subtitleTrackNumber` null until mapping is verified. This is a preview-only interface, not a change to a production plugin API.

Rebuild and check the second page:

```powershell
python scripts/Build-WebPoc.py --variant original-menus
node tests/web-menu-poc.checks.cjs
```

The builder's existing default remains POC 1. The second variant defaults to a different filename and rejects attempts to overwrite POC 1's canonical HTML path. Its new source is `web/dvd-menu-poc.template.html` plus `web/dvd-menu-app.js`; the separate `examples/robots-of-death.menu-map.json` records labels and reviewed actions, guarded by the disc's IFO hash. Build checks require every mapped button to match extracted geometry and every destination/title/chapter to exist.

Automated checks exercised all 118 actions, validated geometry bounds, checked embedded JPEG/MP4 data, verified keyboard focus routing, audio resets/restoration, visual state selection, preview dialogs, video transition behavior and simulated autoplay/error fallback, and verified that POC 1's HTML/template hashes were unchanged. POC 1's existing checks also passed. These are logic checks with a DOM/media adapter; browser visual QA remained unavailable because the browser access host was unavailable. Responsive layout, actual autoplay/media behavior, and hotspot alignment still need a real-browser check.

## First prototype (POC 1)

Open `artifacts/robots/starfin-dvd-poc.html` directly in a browser. This is a local, self-contained file: the manifest, reviewed annotations, 28 JPEG menu screens, and one 12-second H.264/AAC home-menu preview are embedded. No server, CDN, account, or network access is required. The generated file is approximately 3.7 MB.

## Interactions

- The home screen uses actual extracted artwork. Its five clickable regions use parsed DVD button rectangles. Arrow keys follow the extracted directional neighbors when a home-screen hotspot has focus. Equivalent text buttons are available below the image.
- Animate Menu starts the embedded preview; sound is initially muted and can be enabled. The sample repeats and is not a reconstructed seamless DVD loop.
- Episodes opens the selected part's chapter list. Scenes also provides a selector for other non-dummy titles.
- Selecting a chapter updates the pending request. It does not seek or stream a movie.
- Extras offers the reviewed title candidates and an image browser for seven Studio Floor Plan screens. PDF Materials displays its extracted information screen; it does not claim to contain the PDFs.
- Audio and subtitle choices follow the selected title's PGC stream availability. Choices unavailable in a newly selected title are reset. Info Text opens subtitle selection without assuming which stream has that meaning.
- Prepare Selection opens an explicit preview dialog with the proposed JSON request. Copy and Download allow inspecting that request outside the page. Clipboard access may be unavailable in some local-file browser contexts; download remains available.
- Structure shows automatically parsed title data and clearly distinguishes reviewed labels from automatic interpretation.

This page uses the Robots of Death fixture's reviewed mappings. It is not a general DVD menu renderer, a DVD VM, a production API contract, or a streaming player. The request uses disc/title/program identifiers and approximate IFO chapter times; the future backend must authorize requests, resolve real playback selections, and derive accurate timing.

## Source and rebuild

- `web/dvd-poc.template.html`: inline CSS, JavaScript, and UI markup.
- `scripts/Build-WebPoc.py`: embeds the inspected data and media, guarding the annotation fingerprint and asset paths.
- `tests/web-poc.checks.cjs`: executes the generated page's actual script with a minimal DOM adapter to check application logic and media embedding.

From the repository root:

```powershell
python scripts/Build-WebPoc.py
node tests/web-poc.checks.cjs
```

The builder defaults to `artifacts/robots/disc.json`. Regenerate that file with the inspector and `--annotations examples/robots-of-death.annotations.json` if the reviewed interpretation is absent. The generated HTML is in the ignored artifacts directory; source/template and build script are retained in the project.

## Verification

The logic checks pass for initial home rendering, five button hotspots, episode/chapter navigation, audio/subtitle selection, extras, reset of incompatible tracks, the selection dialog, floor-plan navigation, unmapped Info Text, Play All, and titles without audio. Checks also verify embedded JPEG signatures, embedded MP4 presence, and absence of external asset dependencies.

Visual browser QA was unavailable: the browser access host was unavailable, and the native-browser access attempt timed out. Layout, media playback controls, clipboard behavior, downloads, and responsive rendering still need an interactive browser pass. The DOM adapter tests do not establish those browser behaviors.
