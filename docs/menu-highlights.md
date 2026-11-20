# Original DVD menu highlights

The scanner attempts highlight extraction for every interactive menu cell, including
VIDEO_TS menus and all title-set menus. It reads DVD subpicture masks, PGC palettes,
stream mappings, and PCI selected/activated colors. There are no title-specific
definitions, manual manifest edits, or installation scripts.

## Client contract

Use the active session's **`menu.highlightSheet`**, which is either a rendering
descriptor or null. The server selects it against the current PGC/cell, physical
subpicture stream, palette, and button definition. A changed selection alone does
not change the image URL. Do not select the first atlas from a disc manifest.

```json
{
  "schemaVersion": "starfin-dvd-highlight-sheet/1",
  "path": "Starfin/Dvd/Discs/<discId>/Assets/<generation>/<assetId>-highlights-1.png",
  "width": 1024,
  "height": 128,
  "sourceWidth": 720,
  "sourceHeight": 480,
  "buttonGroup": 1,
  "sprites": [
    {
      "buttonId": 1,
      "state": "selected",
      "source": { "x": 2, "y": 2, "width": 90, "height": 48 },
      "destination": { "x": 205, "y": 207, "width": 90, "height": 48 }
    }
  ]
}
```

Dimensions and packing vary; the numbers above illustrate the shape only. Each
sprite is `selected` or `activated`. Missing/invisible button artwork is omitted.

- Load the returned PNG once, preserving its exact pixel dimensions and alpha.
  Resolve its relative path against the server base path; use normal authenticated
  image requests. It uses the existing private one-hour asset cache policy.
- Choose the sprite for the live focused button and desired state. Crop `source`
  from the sheet, then place it at `destination` using the same DVD raster-to-screen
  transform as the menu buttons. Respect the menu aspect ratio and letterboxing;
  DVD source pixels are often anamorphic.
- A translated Poster inside a clipped Group can display the crop. Keep clipping
  in sheet coordinates before applying the destination's display transform.
- Use rectangle highlighting until the PNG is ready. Fall back for null/absent
  descriptors, unknown schemas, missing sprites, or image failures. Never show
  both highlights. A failed activated sprite can retain the selected highlight.
- Hide/release the overlay when leaving the menu or changing sheets. Guard async
  image completion against a newer menu so old artwork cannot flash over it.
- Moving focus is local; do not download per button or change existing navigation
  commands. An activated sprite may be shown while the normal command is sent;
  do not delay that command to animate the press.

`disc.menuAssets[].highlightSheets` lists scan variants. Each also records `pgc`,
`cell`, `subpictureStream`, `palette`, and `navigationKey` for server matching.
Clients should use the session-selected descriptor instead. The experimental
singular `disc.menuAssets[].highlightSheet` is retired. No new endpoint is needed.

## Scanning and fallback

The processing profile is now `dvd-menu-h264-30fps-gop60-no-bframes-aac128-highlights/3`.
Run the normal library scan after installing the updated plugin and complete native
helper. The profile change regenerates old results, preserving disc identities and
metadata. Sheets are hashed, published, cached, and cleaned up with their immutable
disc generation. Failed or cancelled scans retain the previous generation.

Static masks and repeated identical subpictures are supported, including a stop at
the final frame of a looping cell. Changing masks, delayed controls, regional color
changes, missing/cross-cell subpictures, malformed data, or oversized atlases use
rectangle fallback and record a reason in asset warnings and the operation log.
Fallback does not fail an otherwise usable disc scan. Current rendering follows
the existing group-1 original-raster button contract, not letterbox/pan-scan groups.

Extraction bounds packets to 64 KiB, sheets to 2048 × 2048, and each menu to 64
variants and a 32-megapixel aggregate sheet budget. Cancellation is observed during
packet decoding, rendering, and PNG compression. Raw VOBs remain temporary.

This source change is not yet packaged or deployed. Device verification is still
needed across menus, aspect ratios, pressed states, and rectangle fallback.
