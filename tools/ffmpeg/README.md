# Bundled DVD FFmpeg candidates

Acquired November 15, 2026 for the four-platform bundling experiment. The Windows x64 candidate is now included in the 0.1.10 Windows package and preferred by automatic DVD-reader discovery on Windows x64. Other platforms remain staged locally. The installed server has not been changed or deployed to.

| Runtime | Local executable | Executable size (decimal MB) | Publisher |
| --- | --- | ---: | --- |
| Windows x64 | `win-x64/ffmpeg.exe` | 165.85 | FFmpeg-Builds |
| Linux x64 | `linux-x64/ffmpeg` | 173.02 | FFmpeg-Builds |
| Linux ARM64 | `linux-arm64/ffmpeg` | 131.29 | FFmpeg-Builds |
| macOS ARM64 | `osx-arm64/ffmpeg` | 131.45 | ChanTrail |

The four executables total 601,612,464 bytes (601.61 MB / 573.74 MiB). This is not a plugin ZIP size estimate: the upstream archives also contain other tools, and a future package would compress the selected executables separately.

## Reproduce acquisition

Run from the project root with Python 3.11 or newer:

```powershell
python scripts/Fetch-DvdFfmpeg.py
```

`downloads.lock.json` pins archive URLs, sizes and SHA-256 hashes. The downloader checks the pinned hash before extraction and extracts only FFmpeg plus upstream documentation. It does not execute FFmpeg, build the plugin or create a package. Archives are cached under `tools/.generated/downloads/ffmpeg/`; generated runtime directories are ignored by source control. Each runtime directory includes provenance and archive inventory records.

The three Windows/Linux builds are pinned to [FFmpeg-Builds release autobuild-2026-11-15-12-40](https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-11-15-12-40), FFmpeg `n9.0.2-57-gd838f9f9ae`. The macOS build is pinned to [ChanTrail release 20261113](https://github.com/ChanTrail/FFmpeg-Builds-Full/releases/tag/20261113), FFmpeg commit `88c46fce27e311c73772d9b83db4047dd83b1294`. The platforms therefore do not yet use identical FFmpeg revisions. FFmpeg-Builds rotates daily releases; retain the cached archives rather than assuming these URLs will remain available indefinitely.

## Inspection results and limits

All four downloaded archives matched the publishers' SHA-256 checksums. Static inspection of the executable headers confirmed the expected architecture. Embedded configuration strings in all four include `--enable-libdvdread`, `--enable-libdvdnav`, `--enable-libx264` and `--enable-gpl`, with no `--enable-nonfree`. These are the relevant DVD dependencies described in the [FFmpeg dvdvideo documentation](https://www.ffmpeg.org/ffmpeg-formats.html#dvdvideo). Inspection evidence is recorded in `inspection-summary.json`; it is not runtime verification.

- Windows: PE x64. Upstream supports Windows 10 22H2 and newer. DLL loading and actual playback have not been checked.
- Linux: ELF x64 and AArch64. Both binaries reference glibc symbols through 2.28 and depend on system glibc libraries and `libgcc_s.so.1`. Upstream specifies glibc 2.28 and kernel 4.18 minimums. These are not standalone musl/Alpine binaries.
- macOS: Mach-O ARM64, declared minimum macOS 14.0. Direct load commands reference Apple system libraries/frameworks, without Homebrew paths. Loading, signing/quarantine behavior and playback remain unchecked.

No candidate was executed during acquisition. Subsequently, the Windows plugin was built and packaged with the Windows candidate; no playback tests or deployment were performed. See [Windows package instructions](WINDOWS-PACKAGE.md).

Build with `scripts/Package-Plugin.ps1` after acquiring the Windows FFmpeg bundle.
Output is `artifacts/Starfin.Dvd.Plugin-0.1.19-win-x64.zip`. No prepared DVD fixtures
or generated menu assets are required. The ZIP includes the plugin/scanner DLLs,
`ffmpeg/ffmpeg.exe`, its license, plugin image and metadata. Downloaded candidates
for other platforms remain local and are not packaged. Provenance remains in the
workspace. No runtime tree, upstream HTML manuals or development notices are packaged.

## Before shipping

Next work is to verify native DVD-to-HLS behavior with the bundled Windows executable. Future platform packages need runtime-specific selection and executable permissions when installing on Unix. Intel macOS, Windows ARM64 and other architectures are outside this four-platform experiment.

These are GPL-enabled builds. Included upstream documentation is retained, but the exact corresponding-source and third-party license/notice bundle has **not** been assembled. Complete redistribution requirements for each chosen build before publishing a plugin containing it; the [FFmpeg license information](https://ffmpeg.org/legal.html) and each publisher's build sources are starting points. Checksum matching and successful extraction alone do not establish redistribution readiness or runtime compatibility.
