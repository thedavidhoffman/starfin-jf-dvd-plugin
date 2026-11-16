# Starfin Jellyfin DVD plugin documentation

This project is a sandbox for a Jellyfin server plugin that reads DVD ISO files and exposes a custom DVD structure to the Starfin Roku client. The longer-term ambition is a production codebase, with Starfin interpreting that structure and presenting a custom interface.

## Documentation

- [Scanner menu actions](menu-action-generation.md): 0.1.15 reviewed-disc mappings, bounded static command resolution and navigation-only updates of existing imports.

- [DVD library imports](library-import.md): 0.1.12 server-folder configuration, background scans, persistent assets and operation logs.

- [Full-length menu assets](full-length-menu-assets.md): 0.1.11 regeneration of both DVDs' motion menus without the original 12-second cap.

- [Bundled FFmpeg candidates](../tools/ffmpeg/README.md): four downloaded platform builds, provenance, sizes and pending integration/verification.

- [Plugin settings page](plugin-settings.md): source-only configuration UI, automatic DVD-reader discovery, persistence and pending verification.

- [Two-disc POC and Starfin handoff](two-disc-poc.md): plugin 0.1.7, Raiders alongside Robots, installation and client requirements.

- [ISO playback POC](iso-playback-poc.md): 0.1.4 content start/stop API and Starfin handoff.

- [Looping menu previews](looping-menu-previews.md): optional live HLS contract, audio, cleanup and pending Roku verification.

- [Plugin proof of concept](plugin-proof-of-concept.md): build, installation, authenticated demo API and Starfin integration contract.
- [Web proof of concept](web-proof-of-concept.md): single-file interactive DVD interface and rebuild instructions.
- [Scanning performance](scanning-performance.md): measured import timings and proposed background processing/cache design.
- [ISO proof of concept](iso-proof-of-concept.md): implementation, actual disc findings, extracted menus, and validation limits.
- [Development setup](development-setup.md): Jellyfin 12.4 target and .NET SDK selection.
- [Project goals](project-goals.md): confirmed intent, proposed boundaries, and success criteria.
- [Discussion summary](discussion-summary.md): the earlier conversation's goals, alternatives, and evolving recommendation.
- [Possible approaches](possible-approaches.md): architecture options, tradeoffs, and experiments, reconciled with that discussion.

## Evidence and status

The [Buck Rogers navigation update](buck-rogers-navigation.md) documents 0.1.17's
register-state interpretation, validation results and remaining limitations.

The [scanned-library client contract](scanned-library-client.md) describes the 0.1.16
Starfin catalog migration, scanned manifests, assets and playback endpoints.

Created on November 14, 2026. The goals above come directly from the project owner's request. The workspace contained no implementation or existing documentation when inspected.

The primary source is the [earlier project discussion, "Jellyfin DVD ISO Support"](https://chatgpt.com/share/6af85044-493c-83ea-84f0-5e36246a8964). Initial web retrieval failed and browser access was unavailable. A subsequent direct HTTP request with a browser-style user agent and `?view=full` returned the full page, including conversation text embedded in its serialized data. The discussion was read and these documents reconciled with it on November 14, 2026.

The discussion summary distinguishes the owner's preferences from the earlier assistant's recommendations. Technical assertions in the earlier chat are design leads, not proof of compatibility or implementation feasibility. No implementation architecture has been approved merely by recording it here.
