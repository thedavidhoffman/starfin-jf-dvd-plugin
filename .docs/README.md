# Starfin DVD working documentation

- [Retired libplacebo experiment](libplacebo-experiment.md): historical shader approach and references.

- [MVP contract verification](mvp-contract-checks.md): current discovery, tags and
  duration checks; 296 checks passed with a clean Release build.

This folder holds project plans, experiments, implementation history and verification
records. Public user and client documentation belongs in [`/docs`](../docs/README.md).
Historical contracts below may describe superseded behavior; use the public API
reference for current integration.

- [Artwork and images](../docs/artwork.md): home/library artwork, uploads, cleanup and unified image routes.

- [Disc and side folders](disc-side-folders.md): nested title organization, metadata grouping and the `sideNumber` client field.

- [Metadata matching v2](metadata-matching-v2.md): conservative title variations, yearless matching, diagnostics and versioned retries.

- [0.1.27 return to last menu](../docs/return-to-menu.md): checkpoint restoration, command/capability contract and playback invalidation.

- [Return-to-last-menu experiment](menu-return-experiment.md): native checkpoint restoration results and integration limits.

- [DVD transport controls](../docs/transport-controls.md): Play/Pause and DVD Menu contract; custom chapter picker, Previous/Next and title timeline out of scope.

- [0.1.25 continuous title playback](continuous-title-playback-0.1.25.md): prevent Fast Play button data from fragmenting video.

- [0.1.24 opening menus](opening-menus-0.1.24.md): skip startup video while preserving authored language/setup choices.

- [0.1.23 startup playback](startup-playback-0.1.23.md): short HLS startup clips and preserved playback errors.

- [0.1.22 native sessions](../docs/native-sessions.md): current DVD navigation/playback contract and Starfin handoff. Supersedes the static navigation and playback APIs in older documents.

- [0.1.20 metadata and configuration](metadata-0.1.20.md): shared movie/TV metadata, posters, Identify, tabs, and client contract.

- [0.1.19 generic navigation](generic-navigation-0.1.19.md): safe state reduction, command support, measured results and remaining playback limits.

- [0.1.18 removal and migration](demo-removal.md): scanned-only operation and honest generic navigation coverage.
- [Client contract](scanned-library-client.md): libraries, manifests, assets and playback discovery.
- [Menu-action generation](menu-action-generation.md): generic navigation interpretation.
- [Library imports](library-import.md): storage, scanning and logging.
- [Plugin settings](plugin-settings.md): folders, scan controls and diagnostics.
- [Playback contract](iso-playback-poc.md): content selection, sessions and HLS.
- [Windows packaging](../tools/ffmpeg/WINDOWS-PACKAGE.md): install and FFmpeg requirements.

Other documents record earlier experiments. Their demo-based results are historical;
they do not establish generic support for those DVDs. Removed demo source is available
in Git history, not in the current build.
