# Starfin: A Jellyfin DVD ISO Player

The Starfin DVD player is a Jellyfin 12.4 / .NET 10 plugin that scans DVD ISO libraries, extracts menu assets, and creates a DVD manifest. The
[Starfin](https://github.com/thedavidhoffman/starfin-roku) Roku client then reads the manifest for a DVD and requests the DVD menu assets, rebuilding interactable DVD menus on the front-end and streaming playback directly from the ISO file.

This plugin is currently only supported by my [Starfin](https://github.com/thedavidhoffman/starfin-roku) Roku client, but there is an API that is documented in this project
 that would allow other clients for both Roku and other platforms to support DVD ISO
 playback using this plugin.

ISSUES ARE TURNED OFF IN THIS REPO. Please use [Discussions](https://github.com/thedavidhoffman/starfin-jf-dvd-plugin/discussions) instead. I've turned off issues since this is a beta and highly experimental and don't want 1,000 issues open. This is a temporary measure and we'll see how discussions work for the time being.

## Table of contents

- [AI disclaimer](#ai-disclaimer)
- [Beta disclaimer](#beta-disclaimer)
- [Functionality and platform support](#functionality-and-platform-support)
- [Installation](#installation)
- [DVD file and folder conventions](#dvd-file-and-folder-conventions)
- [Architecture](#architecture)
- [API](#api)
- [Build and package](#build-and-package)
- [Use and upgrade](#use-and-upgrade)
- [Checks](#checks)

## AI disclaimer
This plugin was built using Codex.

## Beta disclaimer
 THIS IS AN EARLY BETA; see the supported/unsupported details below.
 Expect bugs, incomplete DVD compatibility, and breaking changes to APIs and stored data.
 Updates may require rescanning libraries and a matching Starfin client update.
 Back up your Jellyfin configuration and plugin data before installing updates.

## Functionality and platform support

Starfin DVD provides the Jellyfin server functionality used by the
[Starfin](https://github.com/thedavidhoffman/starfin-roku) Roku client. It is not a standalone DVD player.

Supported functionality includes:

- Multiple DVD ISO libraries, with recursive folder scanning and background
  extraction of DVD structure and menu assets.
- Related discs and sides grouped under a shared title, with metadata matching,
  manual identification and posters.
- Interactive original DVD menus through libdvdnav, including authored chapter,
  audio/language and bonus-feature selections where supported by the disc.
- Original DVD button highlights, extracted during scanning and served as transparent
  sprite sheets, with rectangle fallback for unsupported or time-varying artwork.
  See the [menu highlight client contract](docs/menu-highlights.md).
- Best-effort opening at the DVD's root menu, bypassing introductory content where
  the disc's navigation allows it while preserving required language/setup choices.
- Best-effort skipping of animated/video transitions between menu screens. Even
  with short buffering times, fetching these brief transitions from the server
  introduces delays that disrupt navigation. A local DVD player can present them
  smoothly; this server-to-client streaming approach cannot reliably reproduce
  that experience.
- Streaming selected content, play/pause, DVD main-menu navigation and return to
  the last menu within the same session.
- Per-user DVD playback resume: stop watching and return to your saved position,
  with DVD navigation context, audio and subtitle selections preserved. Progress
  is saved periodically and when stopping playback through a resume-capable
  Starfin client, and survives Jellyfin restarts. Clients can resume or start over;
  see the [resume protocol](docs/transport-controls.md#saved-dvd-resume).

Testing has primarily used **Region 1 DVDs**, with some testing against **Region 2 DVDs**.

Current limitations:

- Seeking and scrubbing are not supported.
- Separate client subtitle selection and angle switching are not supported.
- Jellyfin watched-state updates are not supported.
- Some dynamic or timed DVD menus are not fully supported; compatibility with
  every DVD is not guaranteed.
- Chapter selection uses the disc's own menus; there is no separate chapter picker.
- All authenticated Jellyfin users can access every configured DVD library.
  The plugin does not provide per-user DVD permissions or apply Jellyfin's normal
  library access restrictions. Shared access is the current access model;
  per-user permissions are not planned for this release.

The initial release targets **Windows x64 and Linux x64**:

The Linux alpha targets the official Debian-based Jellyfin container. ARM64 and
macOS are outside the initial release targets.

## Installation

This beta uses **manual ZIP installation**; there is no plugin repository URL to
add in Jellyfin. These instructions cover the current **Windows x64** package.
For Linux x64 Docker installation, see [Linux package](LINUX-PACKAGE.md).

### Requirements

- Jellyfin 12.4 on Windows x64 or Linux x64.
- A compatible Starfin Roku client build with DVD support.
- The .NET 10 x64 runtime available to run the bundled native-session helper.
  The .NET SDK is only needed when building from source.
- DVD ISO folders readable by the account running Jellyfin. For network storage,
  use a path that account can access; your desktop's mapped drives may not be
  visible to a Windows service.

The ZIP includes the DVD-capable FFmpeg and native DVD navigation dependencies;
you do not need to install a separate FFmpeg.

### Install on Windows

1. Obtain `Starfin.Dvd.Plugin-win-x64.alpha.01.zip`. If building it yourself,
   follow [Build and package](#build-and-package); the ZIP is created in `artifacts`.
2. Stop the Jellyfin server, including its Windows service if installed as one.
3. Locate the server's configured `plugins` directory. A common Windows location
   is `C:\ProgramData\Jellyfin\Server\plugins`; custom installations may use a
   different data location.
4. Create a `Starfin DVD` folder inside `plugins` and extract the ZIP's contents
   directly into it. Do not add an extra nested package folder.
5. Start Jellyfin. Open its dashboard's Plugins page and confirm **Starfin DVD**
   is listed as active. If it reports an error, check the Jellyfin server log and
   confirm the complete package was extracted and the server version matches.
6. Open the plugin configuration, add your server-side ISO folders using
   **Manage folders**, save them, and select **Scan library**. Scanning continues
   if you leave the page. Review progress and the Logs tab for failures.
7. Open DVDs in the compatible Starfin client after scanning completes. Use
   **Identify title** in the plugin configuration for missing or incorrect metadata.

The installed layout should look like this, with additional dependency DLLs and
license files from the ZIP retained:

```text
plugins/
  Starfin DVD/
    Starfin.Dvd.Plugin.dll
    meta.json
    plugin-image.png
    ffmpeg/
      ffmpeg.exe
    dvdnav/
      Starfin.Dvd.NativeHost.exe
      ...
```

Keep ISOs outside the plugin installation folder. Generated libraries, manifests,
metadata and artwork are stored under Jellyfin's data directory in `starfin-dvd`,
separately from the installed binaries. The plugin's **About** tab shows both its
installation and data directories.

## DVD file and folder conventions

Each folder added in the plugin settings is one library, named after that folder.
For example, adding `X:\Doctor Who` and `X:\Disney` creates two libraries. Scans
include ISO files in all subfolders; those subfolders do not create additional
library navigation levels.

### Single-disc titles

Use `Title (YYYY).iso`, with the year in parentheses at the end of the filename:

```text
DVD ISO/
  The Aristocats (1970).iso
  Pinocchio (1940)/
    Pinocchio (1940).iso
```

A separate folder is optional for a single disc. Its filename supplies the title
and year, even when it is inside a folder. The year is optional, but including it
helps automatic metadata matching. Underscores in title names are treated as spaces.
If a title does not match automatically, use **Identify title** in the plugin UI.

### Multiple discs and double-sided DVDs

Put related discs or sides under one `Title (YYYY)` folder. Include numbered
`Disc`, `Disk`, or `Side` markers in the filenames or in intermediate folders.
The plugin groups these into one title with shared metadata and artwork.

These are supported layouts; choose whichever suits your collection:

```text
DVD ISO/
  Buck Rogers (1979)/
    Buck Rogers - Disc 1.iso
    Buck Rogers - Disc 2.iso
    Buck Rogers - Disc 3.iso
  Starship Troopers (1997)/
    Starship Troopers - Side 1.iso
    Starship Troopers - Side 2.iso
```

- Markers are case-insensitive and can appear anywhere in a filename:
  `Season 1 Disc-01 complete.iso`, `DISK02.iso`, and `Side_2.iso` are accepted.
- Use positive numbers. Spaces, dots, underscores, hyphens, and leading zeros are
  supported. Use `Side 1` / `Side 2`, rather than `Side A` / `Side B`.
- Keep intermediate folder names to numbered markers, such as `Disc 1` and
  `Side 2`. A folder such as `Disc 1 Extras` is treated as a title folder instead.
- For grouped titles, the nearest folder above those numbered folders supplies
  the title and optional trailing `(YYYY)`. Files directly under the title folder
  must contain a disc or side marker to join the group.
- If a filename and its folders both specify a disc or side number, the filename
  takes precedence. Keep them consistent to avoid incorrect labels.
- Numbered ISOs directly in the configured library root remain separate titles.
  Add a title subfolder to group them; the library name is not used as their title.
- Groups stay within their library and title folder. Matching names elsewhere do
  not merge automatically. Season labels are not a separate grouping level.

Naming controls title identification and disc/side organization. DVD menus and
playback actions come from the DVD itself, not from these filenames.

## Architecture

### DVD ISO scanning

Scanning builds the library catalog and reusable menu assets. It does not
pre-render the title's video or its visual filters; title playback reads the
original ISO when requested.

```mermaid
flowchart TD
    Settings["Plugin configuration: library folders and Scan"] --> Scanner["LibraryScanner: discover ISO files"]
    ISO[("Original DVD ISOs")] --> Scanner
    Scanner --> Reuse{"Compatible, unchanged assets?"}
    Reuse -->|Yes| Existing["Reuse published assets"]
    Reuse -->|No| Inspect["DVD.Core DiscInspector: DVD structure and menu inventory"]
    Inspect --> Extract["NativeHost + libdvdnav: extract menu media"]
    Extract --> Export["MenuAssetProcessor + FFmpeg: convert menu media and extract highlights"]
    Export --> Stage["Staged manifest, menu images, preview videos and highlight sheets"]
    Existing --> Stage
    Stage --> Validate["Validate assets and recheck source ISO"]
    Validate --> Publish["Publish completed generation and update library catalog"]
    Publish --> Store[("Jellyfin plugin data: catalog, manifests and menu assets")]
    Publish --> Metadata["MetadataService: group discs and match title metadata/artwork"]
    Metadata --> Store
```

New results become visible only after successful publication. Failed or
interrupted scans retain the previous published results. Metadata lookup failures
do not prevent DVD playback; source ISOs remain unchanged.

### Serving menus and streaming playback

The plugin exposes authenticated APIs to Starfin Roku. Menu presentation uses
scanned assets, while a native session runs the DVD's navigation and selects the
title, audio and subtitles. The server applies visual filters before encoding;
the Roku receives an ordinary HLS video stream.

```mermaid
flowchart TD
    Roku["Starfin Roku: library, DVD controls and video player"]
    API["Jellyfin plugin: authenticated DVD controllers"]
    Roku -->|Browse, session commands, filter selection and progress| API
    API -->|Catalog, menu state, timeline and media URLs| Roku
    Store[("Published catalog, manifests and menu assets")]
    Store --> API
    Store -->|Menu preview video| Loop["MenuLoopManager + FFmpeg: looping menu HLS"]
    Loop --> API

    API --> Session["DvdSessionManager: session ownership and commands"]
    Session <-->|Commands and state| Native["NativeHost + libdvdnav: DVD navigation and selected content"]
    ISO[("Original DVD ISO")] --> Native

    subgraph Pipeline["Server-side title playback pipeline"]
        Decode["Checkpoint-aware FFmpeg decoder: deinterlace and composite selected/forced subtitles"]
        Prepare["Scale and normalize frame rate; RGBA video frames"]
        Shader["slangfx / Vulkan: selected shader preset and its render passes"]
        Bridge["Bounded media bridge: frame/sample timestamps, single NUT stream"]
        Encode["FFmpeg: H.264 video, AAC audio and HLS muxing"]
        HLS[("Session workspace: playlist and video segments")]
        Decode -->|Filter enabled| Prepare --> Shader --> Bridge --> Encode
        Decode -->|Filtered path: PCM audio bypasses shader| Bridge
        Decode -->|No filter: raw video + PCM audio in NUT transport| Encode
        Encode --> HLS
    end

    Native -->|Selected DVD program stream| Decode
    HLS --> API
    API -->|HLS playlists and segments| Roku
    Session <-->|Save and restore playback position| Bookmarks[("Per-user DVD bookmarks")]
```

- **Filters:** Subtitle composition happens before the visual effect. NewPixie
  CRT uses multiple shader passes; simpler presets can use one. Audio bypasses
  the shader. Encoding follows Jellyfin's configured hardware backend when
  available, with software fallback.
- **Track endings:** Filtered video and audio share one NUT input to the encoder.
  A two-packet queue and bounded mux interleaving let either track finish first
  without blocking the other, dropping frames, or padding audio. The native
  bridge uses the pinned FFmpeg libraries and existing process supervision.
- **Timing and filter changes:** Native checkpoints are associated with decoder
  source locations and encoded output timing, accounting for DVD timestamp
  boundaries. A filter change restores a checkpoint and creates a replacement
  stream while preserving DVD state and pause intent.
- **Buffering and cleanup:** Reported player progress bounds title production.
  Shared process supervision and workspace cleanup manage native helpers,
  decoder/renderer/encoder workers, menu loops and temporary media. See
  [native sessions](docs/native-sessions.md) and
  [worker ownership](docs/worker-ownership.md) for details.

## API

The [OpenAPI specification](docs/openapi.yaml) documents the endpoints, request and
response schemas, parameters, media types, caching headers and error responses.
It describes the current contract, including duration-only playback information
packaged in version 0.1.42.

All routes are relative to the Jellyfin server URL, including its configured base
path (for example, `/jellyfin`). Send `Authorization: MediaBrowser ...` on every
request, including images, HLS playlists and segments. Configuration endpoints
require administrator/elevated access; playback sessions belong to the token that
created them.

## Build and package

Distribution ZIPs contain only files needed to run/operate the plugin, applicable
licenses/notices, and debugging symbols. Retain helper PDBs and runtime diagnostic
support. Do not ship source trees, downloaded source archives, build logs, build
records/provenance, developer documentation, or unused/empty directories.
Stage dependencies explicitly and shader assets from current source inputs, not
accumulated build-output trees. `scripts/Check-Package.py` validates both ZIPs.
The reviewed inventories in `scripts/package-manifests/` list every permitted
and required file, including shader assets and private runtime libraries. Update
them deliberately when runtime dependencies change; do not regenerate them from
an unchecked ZIP. Run `python -m unittest discover -s tests -p test_package_contents.py`
when changing packaging rules.

Source distribution belongs at the release/repository level: link each release
to its exact source tag/commit and provide corresponding third-party source and
patches there as required. Generated dependency downloads are not committed Git
source; verify source availability before public release. Keep tracked source,
patches, lock files, and build scripts in the repository, not the installed ZIP.

Prerequisites: .NET 10 SDK, Python 3.11+, PowerShell, Windows `tar` with
Zstandard support, and Docker Desktop running Linux containers. Internet access
is needed for the first dependency restore and container/package downloads.

```powershell
./scripts/Package-Plugin.ps1 -Runtime win-x64
./scripts/Package-Plugin.ps1 -Runtime linux-x64
```

Packaging automatically prepares the selected platform's pinned FFmpeg, DVD
sources/libraries, Slang runtime, checkpoint decoder, and (for Windows) Zig
0.14.1. Downloads are checked against tracked SHA-256 locks. `STARFIN_ZIG` may
explicitly select an installed Zig 0.14.1 instead. No ISOs or experiment outputs
are required. `-NoRestore` is for an already restored .NET workspace only.

Build-time dependencies live in ignored `tools/.generated/`: `downloads/`,
`toolchains/zig/`, and `dependencies/dvdnav/`. Existing generated runtime bundles
remain under `tools/{ffmpeg,dvdnav,slangfx,decoder,process-guard}/<runtime>`.
All are regenerable; tracked source, patches, lock files, and preparation scripts
must be retained. A corrupt cached archive produces a checksum error: remove the
identified archive and retry. Interrupted downloads are never accepted as complete.
Missing or damaged files in the downloaded Zig installation are repaired from its
verified archive. Invalid generated FFmpeg provenance triggers restoration rather
than blocking setup.

`artifacts/` contains disposable build outputs, caches, test results, and packages.
It can be removed when no build/test is running; keep any samples or packages you
want to retain. No dependency needs to be copied from an experiment directory.

Outputs: `artifacts/Starfin.Dvd.Plugin-win-x64.beta.0.1.zip` and
`artifacts/Starfin.Dvd.Plugin-linux-x64.beta.0.1.zip`. Packaging does not deploy.
Use `-OutputDirectory .artifacts/build` to put release ZIPs and packaging staging
under `.artifacts/build` instead of the default output directory.
See [FFmpeg setup](tools/ffmpeg/README.md) and
[native dependency details](tools/dvdnav/README.md).

See [native sessions and Starfin handoff](docs/native-sessions.md)
for the current contract, implementation scope and device verification requirements.

See [client integration](docs/client-integration.md) for library grouping, metadata,
posters and API usage.

## Use and upgrade

In Starfin DVD settings, add server folders, save libraries, and scan. Each folder
is a library; ISOs in its subfolders belong to that library. Assets and manifests
are persisted in Jellyfin's data directory. Starfin uses the authenticated
`Starfin/Dvd/Libraries` catalog and follows returned manifest and media paths.

Removing a library in **Manage folders** and saving immediately withdraws its library/disc
records and queues background deletion of extracted menus and manifests, custom library
artwork, and title metadata and images that no other library references. **Source folders and ISO files are
never deleted.** Stop playback and finish or cancel scans before removing a library;
wait for any title identification to finish. Re-adding the folder requires a fresh
scan. Cleanup failures are logged and retried at startup and every five minutes.
Jellyfin manages its own resized-image cache separately.

Cleanup detaches generated directories into the plugin data directory's `trash`
folder before deleting their contents, so recursive deletion does not hold catalog
or playback locks. Interrupted cleanup resumes after restart.

### Upgrading a manual installation

1. Check the new package's notes for matching Starfin requirements and any rescan
   or migration instructions. Back up your Jellyfin configuration and plugin data.
2. Stop Jellyfin and move the previous plugin installation folder outside the
   `plugins` directory so Jellyfin cannot load duplicate copies.
3. Create a fresh `Starfin DVD` folder and extract the complete new ZIP into it.
   Replace **all** bundled components, including `dvdnav` and `ffmpeg`; copying
   only the plugin DLL can leave an incompatible helper installed.
4. Preserve the separate `starfin-dvd` data directory and your source ISOs.
5. Restart Jellyfin, confirm the plugin is active, and check its version on the
   **About** tab. Update Starfin when required by the package notes.

Scans reuse unchanged media when compatible. Rescan when the release notes or
plugin request it; an upgrade does not automatically require disc re-extraction.

## Checks

```powershell
dotnet run --project tests/Starfin.Dvd.Checks -c Release
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release
dotnet run --project tests/Starfin.Dvd.Import.Checks -c Release
node tests/folder-picker-checks.cjs
```

Real ISO/streaming checks are optional and use isolated workspace data. Structural
fixtures in `tests/Fixtures` contain no DVD media or prepared navigation overrides.

The standalone inspector remains available:

```powershell
dotnet run --project src/Starfin.Dvd.Inspect -- 'X:\DVD ISO\disc.iso' artifacts/inspection
```

For asset export, add `--ffmpeg <ffmpeg.exe> --dvd-helper <Starfin.Dvd.NativeHost.exe>`.
The helper must have its native `dvdnav` dependencies beside it. Inspection and
plugin imports use the same native extraction and optimized media conversion;
inspection retains its raw VOBs and exported files under `assets/`.

See [public documentation](docs/README.md). Project plans, experiments and historical
verification records live separately in [working documentation](.docs/README.md).

### Worker ownership and crash recovery

Menu loops and playback workers share process supervision and workspace recovery.
See [worker ownership](docs/worker-ownership.md) for lifecycle guarantees, build
requirements and crash tests. Existing idle-session timeouts remain in effect.
