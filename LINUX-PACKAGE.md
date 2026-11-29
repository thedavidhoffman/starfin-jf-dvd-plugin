# Linux x64 plugin

Package: `Starfin.Dvd.Plugin-linux-x64.alpha.0.1.zip` (plugin version 0.1).
Title playback supports None or one selected Slang preset. Filter changes use
checkpoint-based replacement streams; filters do not cycle. Filtered output is
720 lines high. There is no libplacebo fallback.

Target: official `jellyfin/jellyfin` Docker image on x86-64, including the Synology DS1520+.
Validated with Jellyfin 12.4.0, Debian 13, image digest
`sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771`.
This is a Jellyfin plugin ZIP, not a DSM package. Older Linux distributions and
Alpine/musl containers are not supported by this alpha.

## Install

1. Set up the official Jellyfin container with persistent `/config` and `/cache`
   mounts. Mount your DVD folder read-only, for example at `/media/dvd`.
2. Stop the container. In the host folder mapped to `/config`, create
   `plugins/Starfin DVD` and extract the entire ZIP into that folder.
   `meta.json` and `Starfin.Dvd.Plugin.dll` must be directly inside it.
3. Preserve ZIP executable permissions. If your extraction utility strips them,
   run `chmod +x` on `dvdnav/Starfin.Dvd.NativeHost`, `ffmpeg/ffmpeg`, and
   `ffmpeg/ffmpeg.bin`, `dvdnav/slangfx/slangfx`, and `dvdnav/slangfx/slangfx.bin`. The container user needs read/execute access to the package
   and write access to its `/config` and `/cache` folders.
4. Start Jellyfin and confirm **Starfin DVD** loads. Add the container-side DVD
   path (such as `/media/dvd`) in the plugin configuration, then scan.

The package includes FFmpeg, DVD libraries, and a self-contained .NET 10 helper.
No separate runtime installation is required. Replace the full plugin directory
when upgrading; do not merge Windows and Linux package contents.

## Intel hardware encoding on the DS1520+

First verify software playback with hardware acceleration set to None. For Intel
encoding, expose `/dev/dri` to the container and give its user access to the render
device. Select Intel QuickSync in Jellyfin and enable hardware encoding. Stop and
reopen the DVD session, then check the plugin log for `h264_qsv` and a successful
probe. VA-API is also supported by the policy. Failed probes use `libx264`.

The FFmpeg launcher uses the official image's Intel driver/library locations and
preserves an explicitly supplied `LIBVA_DRIVERS_PATH`. Unfiltered Linux playback was tested on Synology. Vulkan initialization failed on the tested DS918+ and DS1520+ installations; filter support must be established separately on each installation. Local container checks use an explicitly selected CPU Vulkan driver, outside the ZIP, and do not establish NAS performance.

## Build and checks

Follow the [distribution contents policy](README.md#build-and-package): ship
runtime/operational files, licenses/notices, and debugging symbols only. The
self-contained .NET runtime and its diagnostic tools remain included. Source
archives, source copies, build logs/records, and this document stay outside the
installed ZIP. Packaging checks contents and executable permissions automatically.

With Docker Desktop running its Linux engine and the pinned dependency archives
already acquired, run:

```powershell
./scripts/Package-Plugin.ps1 -Runtime linux-x64 -ReleaseLabel alpha.0.1
```

Linux compilation runs in a disposable container with the repository mounted
read-only. It checks source/FFmpeg hashes, builds the checkpoint-enabled native
libraries, runs core/native checks, verifies extraction of a generated DVD ISO, and runs
Slang rendering and fixed-filter HLS checks. ZIP entries preserve executable permissions.
The official Jellyfin container checks native extraction, all 12 presets and
fixed-filter HLS output, including software encoder retry with the selected
filter retained. These use software Vulkan and software H.264 encoding for
compatibility testing; they do not establish GPU throughput on a NAS.

## Filter verification on Synology

The ZIP includes the Linux Slang executable, private Vulkan loader/shader
compiler libraries and 12 presets. No software Vulkan driver is bundled.
The Slang launcher discovers the official image's Intel Vulkan ICD and preserves
explicit VK_DRIVER_FILES/VK_ICD_FILENAMES overrides. Expose `/dev/dri` and grant
the container user access to its render device. QuickSync encoding and Vulkan
shader rendering are separate capabilities; successful QSV does not prove Slang.

On an installation reporting filter support, select a filter and check continuous
audio, saved resume, filter replacement and menu return. Check CPU use and
buffering. Logs identify the selected encoder and shader, process exit codes,
and completed-renderer fps and realtimeRatio. These rates include startup,
input pacing and encoder backpressure; they do not measure spare GPU capacity.
Renderer diagnostics are saved beside HLS output in `slang-renderer.log`, with
start/completion records in `slang-renderer.jsonl`. Startup encoder retry retains
the selected shader. A shader failure does not silently select a different effect.

Linux build.14 compatibility: NewPixie's disabled optional frame-image overlay is
removed from the Linux shader copy because upstream leaves that texture unbound.
The active CRT effect is unchanged; original/Windows shaders remain intact.
