# Starfin: A Jellyfin DVD ISO Player

The Starfin DVD player is a Jellyfin 12.0 / .NET 10 plugin that scans DVD ISO libraries, extracts menu assets, uses libdvdnav sessions for menu actions, and streams selected content to the
[Starfin](https://github.com/thedavidhoffman/starfin-roku) Roku client.

## Table of contents

- [AI disclaimer](#ai-disclaimer)
- [Alpha disclaimer](#alpha-disclaimer)
- [Functionality and platform support](#functionality-and-platform-support)
- [Installation](#installation)
- [DVD file and folder conventions](#dvd-file-and-folder-conventions)
- [API](#api)
- [Build and package](#build-and-package)
- [Use and upgrade](#use-and-upgrade)
- [Checks](#checks)

 I built this because I've forever wanted DVD ISO
 playback support in my home media server (Plex/Jellyfin) and finally having a
 pretty decent working model of that between this plugin and the [Starfin](https://github.com/thedavidhoffman/starfin-roku) Roku app
 I maintain is a dream come true for an old school DVD fan like me.

 Now if you're reading this and saying, why not just rip the DVD to MKV and
 host that on your home media server, I do that, all of the time. But I also
 have a lot of DVDs with extras and documentaries that I haven't ripped and
 going back and ripping those extras, identifying them, naming them, and organizing
 them is a bit of a PITA. So DVD ISO support is a nice option to have. And looking out
 on the internet, there seems to be a niche audience out there that might find this
 to be of interest.

 This plugin is currently only supported by my [Starfin](https://github.com/thedavidhoffman/starfin-roku) Roku client, but there is an API that is documented in this project
 that would allow other clients for both Roku and other platforms to support DVD ISO
 playback using this plugin.

## AI disclaimer
This plugin was built using Codex.

## Alpha disclaimer
 THIS IS AN EARLY ALPHA; see the supported/unsupported details below.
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
- Full provider title details and one image per available title-artwork type,
  including backdrops and logos. Existing matches are enriched on the next scan;
  season/episode catalogs and alternative artwork galleries are not fetched.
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
  that experience. Authored transitions remain when they cannot be safely skipped.
- Streaming selected content, play/pause, DVD main-menu navigation and return to
  the last menu within the same session.
- DVD-menu-selected subtitles and Info Text, rendered into the streamed video
  with the disc's colors and timing, including forced-display subpictures.
- Custom Home and library artwork, image resizing, and configuration/operation logs.
- Duration-only runtime information for supported linear titles (available in
  package 0.1.42 and later).
- Per-user DVD playback resume: stop watching and return to your saved position,
  with DVD navigation context, audio and subtitle selections preserved. Progress
  is saved periodically and when stopping playback through a resume-capable
  Starfin client, and survives Jellyfin restarts. Clients can resume or start over;
  see the [resume protocol](docs/transport-controls.md#saved-dvd-resume).

Testing has primarily used **Region 1 DVDs**, with some testing against **Region 2 DVDs**.

Current limitations:

- Seeking and scrubbing are not supported.
- Frame-exact resume is not supported; saved resume uses a short replay allowance.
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

| Platform | Status |
| --- | --- |
| Windows x64 | Current development builds and packages are available. |
| Linux x64 | Alpha package tested in the official Jellyfin 12.4.0 Docker image; Synology hardware validation remains pending. |

The Linux alpha targets the official Debian-based Jellyfin container. ARM64 and
macOS are outside the initial release targets.

## Installation

The alpha uses **manual ZIP installation**; there is no plugin repository URL to
add in Jellyfin. These instructions cover the current **Windows x64** package.
For Linux x64 Docker installation, see [Linux package](LINUX-PACKAGE.md).

### Requirements

- Jellyfin 12.0 on Windows x64.
- A compatible Starfin Roku client build with DVD support.
- The .NET 10 x64 runtime available to run the bundled native-session helper.
  The .NET SDK is only needed when building from source.
- DVD ISO folders readable by the account running Jellyfin. For network storage,
  use a path that account can access; your desktop's mapped drives may not be
  visible to a Windows service.

The ZIP includes the DVD-capable FFmpeg and native DVD navigation dependencies;
you do not need to install a separate FFmpeg.

DVD H.264 encoding follows Jellyfin's hardware acceleration backend and hardware
encoding switch. Windows supports QSV, NVENC, and AMF; unsupported backends use
software. The plugin tests its own FFmpeg with CPU filters and the selected encoder
before use, and follows the configured QSV device. ISO reading, DVD decoding,
deinterlacing, scaling, subtitles, and highlight extraction remain on the CPU.
Scan logs and session logs report requested settings/device, fresh probes versus
cached results, the applied encoder, and fallback reasons. Each FFmpeg launch
(probe, image, menu video, playback, or retry) logs its executable, working directory,
and exact argument array as JSON. Long commands use numbered parts with a shared
ID to avoid log-entry truncation; concatenate those parts to recover the JSON.
These are diagnostic arguments, not a shell command to paste directly. Settings are
read for each disc processed and each new playback session; existing scanned media
is reused without forcing a rescan just because the encoder settings changed.

Session start mode and bookmark resume requests/restoration are always logged.
Resume entries label the DVD title and position within its program chain;
unpausing is logged separately. In the plugin's Logs tab, **Enable playback
diagnostics** adds HLS request results, client position reports, and checkpoint
save/skip/timeout outcomes to both plugin and Jellyfin logs. It defaults off and
applies immediately to active sessions. HLS entries describe prepared responses,
not confirmed client delivery. Authentication tokens and native checkpoint
payloads are excluded.

Hardware output uses a separate bitrate profile (6 Mbps for menus, 8 Mbps for
playback, capped at 8 Mbps) and can be larger than software CRF output. Failed scan
encodes retry in software. Playback startup can retry from up to 16 MiB of buffered
input before video is published; failures after playback begins are reported
normally rather than restarting already-presented video. Capability results expire
after 30 minutes (5 minutes for failures) and are invalidated by relevant settings
or FFmpeg path, size, or modification-time changes. The native helper keeps its own
cache for the session. GPU/driver availability and container permissions still
determine whether the selected backend can be used.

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
  Example Title (2000)/
    Disc 1/
      dvd.iso
    Disc 2/
      dvd.iso
  Another Title (2001)/
    Side 1/
      dvd.iso
    Side 2/
      dvd.iso
  Example Disc and Side Set (2002)/
    Disc 1/
      Side 1/
        dvd.iso
      Side 2/
        dvd.iso
    Disc 2/
      Side 1/
        dvd.iso
      Side 2/
        dvd.iso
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

Starfin's normal flow is:

1. After authentication, call `/Starfin/Dvd/Info` with a three-second client timeout
   to discover the plugin version and `homeImageTag`.
2. Load `/Starfin/Dvd/Images/Home?tag=<homeImageTag>&width=600` directly. Discovery
   confirms plugin availability, not library or playback readiness.
3. Fetch `/Starfin/Dvd/Libraries` when the user opens DVDs, then follow each
   library's supplied path. Group disc entries by shared `metadataId` for title
   cards, retaining disc and side numbers.
4. Use supplied artwork, poster, manifest and session paths. Maintain session
   heartbeats and discard events for superseded playback IDs.

`/Info` replaces `/Version`, and image URLs use `tag`; there are no compatibility
aliases. No startup catalog fetch is required.

Behavior beyond the endpoint schemas is documented separately:

- [Discovery](docs/plugin-discovery.md)
- [Artwork, image caching and storage](docs/artwork.md)
- [Title metadata and provider artwork](docs/title-metadata.md)
- [Native DVD session protocol](docs/native-sessions.md)
- [Transport controls and duration-only display](docs/transport-controls.md)

## Build and package

```powershell
powershell -File scripts/Prepare-ProcessGuard.ps1 -IncludeTests # Requires Zig (STARFIN_ZIG)
dotnet build -c Release
```

Building the source requires no ISOs, generated assets, or FFmpeg downloads.
Windows packaging additionally requires the DVD-capable FFmpeg acquired using
`scripts/Fetch-DvdFfmpeg.py`; see [FFmpeg setup](tools/ffmpeg/README.md).

```powershell
./scripts/Package-Plugin.ps1
```

Packaging also acquires the pinned [native DVD libraries and sources](tools/dvdnav/README.md).

Output: `artifacts/Starfin.Dvd.Plugin-win-x64.alpha.01.zip`. Use `-Runtime linux-x64`
with Docker's Linux engine for the Linux alpha. Follow
[Installation](#installation) to install it. Packaging does not deploy the plugin.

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
