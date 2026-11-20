# Scanner highlight implementation — 2026-11-20

Replaced the manual Journey Python generator/installer with C# scan processing.
The ignored `artifacts/journey-highlights` experiment is retained as comparison
evidence; no title identity, sector override, or manual assets enter production.
Public contract: [menu highlights](../docs/menu-highlights.md).

Responsibilities: bounded PES/SPU assembly and 2-bit RLE decoding; context/palette
rendering and atlas packing; portable RGBA PNG encoding; native-session variant
selection. Scanner and playback share the same DVD CLUT conversion. Extraction runs
while each temporary menu VOB exists. Existing staging/publication and generation
cleanup register and manage PNGs without a separate asset store.

Scanner processing profile /3 forces regeneration on the next ordinary scan.
Source version is 0.1.57; not packaged/deployed in this implementation pass.
The native helper must be updated as well: menu events now include the actual
palette and physical subpicture selection used by server-side matching.

## Verification

- 74 core parser/selection/highlight checks: interlaced RLE fields, malformed and
  truncated input, split PES packets, repeated/changing bitmaps, timed controls,
  terminal stops, palettes/alpha, padding, signatures, shared VMGM contexts,
  delayed SPU fallback and cancellation.
- 243 plugin checks, including 23 highlight HTTP/selection assertions: authenticated
  PNG/HEAD delivery, MIME, caching, server base path, matching/mismatched contexts,
  ambiguity, unavailable/forced-only streams, unchanged JPEG/MP4 behavior.
- 115 native overlay checks passed after sharing CLUT conversion.
- 42 isolated import checks, including the production per-disc scan/publication
  path for Journey: registered PNGs, manifest descriptors, cleaned VOBs, unchanged
  disc skip. Installed server data was not used as an output destination.
- Isolated extraction/processing: Journey 27/27 interactive menu assets, Robots
  22/22, Buck Rogers disc 1 16/16 (17 variants), Raiders 13/14.
- Raiders' remaining cell (`menu-vts02-s0-e24200`) uses timed SPU control behavior
  outside static-atlas support. It reports rectangle fallback; no title exception.
- 79 generated PNGs checked for CRC/geometry; Journey main menu's eight sprites
  are pixel-identical to the successful original experiment.
- Isolated native opening events for Journey and Robots select the scanned
  descriptors using the production matching function.

Finite static SPUs commonly stop near the final cell frame. Those stops are accepted
only when at/after cell duration (allowing 50 ms for DVD/SPU time quantization) and
terminal in their command chain. Earlier stops, delayed starts, changing bitmap
geometry/pixels and regional color controls retain rectangle fallback. Source
subpicture timing must precede the authored highlight interval.

The client still needs to consume session `menu.highlightSheet` instead of the
experiment's singular manifest property. No Roku/device checks or deployment were
performed here.
