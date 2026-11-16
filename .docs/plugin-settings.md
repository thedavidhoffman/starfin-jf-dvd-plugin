# Starfin DVD settings page

Version 0.1.12 adds a separate DVD libraries section, background scanning and the operation-log viewer. See [DVD library imports](library-import.md) for the current UI and storage/API behavior. The prepared-demo controls documented below remain available. Background import limitations below describe the original settings implementation and are superseded by that document.

Source implementation added after 0.1.9 and included in the 0.1.10 Windows x64 package. Release compilation passed with zero warnings/errors. The existing 0.1.9 ZIP does not contain this page. Configuration UI and device verification remain pending.

After installing 0.1.10, open Dashboard → Plugins → Starfin DVD → Settings. The plugin registers an embedded configuration page through Jellyfin's `IHasWebPages` mechanism. It does not depend on a repository catalog entry; the separate repository-details warning may still appear.

The subsequent source change removes the FFmpeg override from the UI and configuration model. Legacy saved override values are ignored. This removal is included in the rebuilt 0.1.10 Windows ZIP.

## Controls

- **DVD folder:** an absolute server path containing the prepared DVDs under their original filenames. Blank uses the installed DLL's directory, preserving the existing POC behavior.
- **Individual ISO locations:** optional absolute file paths for Robots of Death and Raiders. Each takes precedence over the DVD folder and permits the ISO to retain another filename. Missing/offline paths can be saved; status reports whether the file is accessible and matches the expected fixture size.
- **DVD reader:** automatic capability detection and readiness. No executable path is required in the normal setup flow. There is no executable-path setting; bundled-reader selection is automatic.
- **DVD status:** resolved paths, playback readiness, menu-screen count, asset count and stored media size for both prepared discs. Refresh status rechecks saved settings and reader capabilities.
- **Processing and stored assets:** explains that the two discs were prepared in advance and their menu data remains embedded. No import/scan action or configurable external asset destination is exposed before those features exist.

Paths refer to the server filesystem, including container mounts when applicable, and must be readable by Jellyfin's service account. Surrounding quotes are not part of a path. The size check is a fixture sanity check, not proof of ISO identity.

## Persistence and runtime behavior

Jellyfin's existing plugin configuration API stores `IsoDirectory`, `RobotsIsoPath` and `RaidersIsoPath` in the plugin configuration XML (`Starfin.Dvd.Plugin.xml` under Jellyfin's plugin configurations directory). Existing empty configuration files continue to use blank defaults.

The page uses `ApiClient.getPluginConfiguration` / `updatePluginConfiguration`. It preserves unrelated configuration properties and uses the existing authenticated client. Nonempty paths are validated as absolute server paths before saving.

Runtime settings read the current configuration for new playback starts. The ISO and reader paths are captured once per start, so later saves do not change a running process's inputs. Existing playback quality, menu streams and public DVD route shapes are retained. During initial capability detection, content availability can briefly be false; prepared menu assets remain available.

On Windows x64, automatic discovery first checks `ffmpeg/ffmpeg.exe` relative to the installed plugin assembly. It then checks Jellyfin's configured encoder, executable candidates on the server process's PATH, then the historical Windows POC location `C:\tools\yt-dlp-gui\tools\ffmpeg\ffmpeg.exe`. Legacy FFmpeg override values are no longer read. Discovery probes `-hide_banner -demuxers` for `dvdvideo`. This establishes DVD-reader support, not exhaustive validation of every codec/encoder or runtime option. It does not search entire drives, download helpers or install software. The Windows package includes the helper; other platform packages are not yet implemented.

Probes run in the background, one detection job at a time, with at most eight distinct existing candidates, a five-second timeout per executable and bounded captured output. Results are cached for five minutes, invalidated by Refresh status. The server's shutdown token cancels discovery and probe processes are cleaned up. Normal menu streaming continues using Jellyfin's encoder independently.

Two admin-only endpoints support the page:

- `GET Starfin/Dvd/Configuration/Status`: cached reader detection plus current DVD file readiness and asset totals.
- `POST Starfin/Dvd/Configuration/Refresh`: invalidate discovery and return refreshed status.

Both require Jellyfin's `RequiresElevation` policy and return `Cache-Control: no-store`. Responses include local paths, so they are deliberately unavailable to ordinary Starfin playback clients. URLs are created through `ApiClient.getUrl`, preserving the configured server base path. No browser-supplied executable or ISO path is accepted by the status endpoints; they use saved administrator configuration.

## Verification remaining

The 0.1.10 Windows package build was explicitly authorized and compiled successfully. No tests were added, changed or run. Runtime checks remain pending for:

- Configuration-page discovery, load/save errors, navigation away during requests, and persistence across restart.
- Blank defaults retaining current playback; folder and per-disc overrides; missing, unreadable, relative and wrong-size paths.
- Automatic detection with/without `dvdvideo`, legacy saved override being ignored, refresh, timeout and shutdown cleanup.
- Admin access versus anonymous/ordinary users, including a Jellyfin base path.
- Save during existing playback, followed by a new playback request using the changed location.
- Both existing DVD demos and menu loops remaining functional.
