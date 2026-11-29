# Starfin DVD 0.1.18 - Windows x64 alpha

Current builds follow the [distribution contents policy](../../README.md#build-and-package):
ship only runtime/operational files, licenses/notices, and debugging symbols.
Do not include source copies, source archives, build logs/records, developer
documentation, or unused directories in the installed ZIP. The notes below
describe the historical 0.1.18 package.

For Jellyfin 12.0 on Windows x64. Stop Jellyfin, extract the whole ZIP into the existing Starfin DVD plugin directory, replacing the previous plugin files, and restart Jellyfin. Keep the `ffmpeg` folder beside `Starfin.Dvd.Plugin.dll`; it contains `ffmpeg.exe` and `LICENSE.txt`. Previous packages' root-level `ffmpeg.exe`, `runtimes` folder and `licenses/ffmpeg` folder are no longer used and can be removed after stopping Jellyfin. Existing ISO files and saved configuration remain in place. Do not install a second copy of the same plugin alongside the existing one.

The plugin now includes its settings page and a DVD-capable FFmpeg. DVD reader discovery checks the bundled executable first, then Jellyfin's encoder and PATH. Reader selection is automatic; legacy saved FFmpeg overrides are ignored. The settings page reports the selected executable. Menu preview streaming continues to use Jellyfin's encoder.

Bundled executable: `ffmpeg/ffmpeg.exe`, from FFmpeg-Builds release `autobuild-2026-11-15-12-40`, FFmpeg `n9.0.2-57-gd838f9f9ae`. Upstream supports Windows 10 22H2 and newer. Upstream license text is in `ffmpeg/LICENSE.txt`. Acquisition provenance remains in the development workspace; provenance and upstream HTML manuals are omitted from the ZIP. Other downloaded platforms are retained in the development workspace but excluded from this ZIP.

This is an early alpha package. The bundled executable has successfully generated assets for both test ISOs in isolated import checks. Building the package does not deploy it or verify Roku playback, configuration UI behavior or DVD-to-HLS compatibility.

The FFmpeg build is GPL-enabled and separate from the plugin assembly. Upstream license text is included at `ffmpeg/LICENSE.txt`. Exact corresponding sources and the complete third-party license/notice bundle still need to be assembled before public distribution. Upstream build project: https://github.com/FFmpeg-Builds/FFmpeg-Builds .

Version 0.1.18 adds library imports and the shared scanner dependencies. Extract the entire ZIP, including all DLLs. See `.docs/library-import.md` in the project for configuration, storage and logging behavior.

Version 0.1.18 removes embedded demos and scanner shortcuts. Rescan saved libraries after upgrade; see `.docs/demo-removal.md`. The package requires no prepared DVD assets.
