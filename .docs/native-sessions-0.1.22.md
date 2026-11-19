# native-sessions-0.1.22 ? development record

Public documentation: [current contract](../docs/native-sessions.md).

## Verification and Roku handoff

Local checks exercise native startup, authenticated HLS under `/jellyfin`, token
isolation, capacity, command IDs/revisions, menu buttons and cleanup. The Pinocchio
native-host check exercises language selection, pause/resume, the completion
barrier, next-title continuation and an authored Menu request. These are server
checks, not device playback certification.

Validated locally on 2026-11-17:

- Release solution and Windows package builds: zero warnings/errors.
- Parser (13), import (36), metadata (58), migration (18) and folder-picker checks passed.
- HTTP session suite passed on Buck Rogers discs 1–3, Robots of Death, Raiders
  and Pinocchio. All six reached native menus and accepted button activation.
- Isolated rescan republished all six manifests, reused existing media, and kept
  the old asset generation accessible to an active session. Production library
  data was not modified.
- Pinocchio native-host lifecycle checks passed for English and Spanish. Spanish
  selected physical audio stream 1; both video and audio from its generated HLS
  decoded successfully. The earlier native exploration also covered French.
- No native helpers or their encoding processes remained after these checks.

The test suite needed two fixture corrections: its encoder proxy now points to
the workspace DVD-capable FFmpeg, and its folder-picker DOM double now locates
the library script by content and supports closing the existing Identify dialog.
Neither change alters production playback.

On Roku verify Authorization on every HLS request, correct EOF reporting for each
finite unit, audio selection/sync, transitions between units, pause buffering,
menu aspect-ratio/button placement, last-frame retention during stills, and cleanup
when leaving. Keep the existing still-image fallback while media starts/buffers.

Do not deploy this plugin expecting the old Starfin navigation client to work.

## Packaging correction

The initial 0.1.22 ZIP omitted the `assemblies` allowlist in `meta.json`.
Jellyfin recursively discovered `dvdnav/libdvdcss-2.dll`, tried to load it as a
managed assembly, and marked the plugin Malfunctioned with BadImageFormatException.
The rebuilt ZIP explicitly lists the seven root managed plugin/dependency DLLs;
native libraries and the helper remain exclusive to the helper process. This uses
Jellyfin's [manifest assembly allowlist](https://github.com/jellyfin/jellyfin/blob/master/Emby.Server.Implementations/Plugins/PluginManager.cs).

The corrected selection was verified against the installed Jellyfin 12.0
`TryGetPluginDlls` implementation, outside the running server. All seven selected
files have managed assembly metadata; no native/helper DLL is selected.
For an already extracted 0.1.22 installation, stop Jellyfin, overwrite the entire
installed `meta.json` with the corrected ZIP's file, then restart. This also clears
the stored Malfunctioned status. No rescan or media changes are required.
