# Linux x64 Slang cycling POC

Package: `Starfin.Dvd.Plugin-linux-x64.slangcycle.02.zip` (plugin version 0.1.72).
Cycles the same 12 presets every 15 seconds with a top-left label during title playback.
NewPixie mode and the libplacebo startup fallback remain in the code.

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
preserves an explicitly supplied `LIBVA_DRIVERS_PATH`. The earlier Linux package was tested on the NAS; Slang rendering on the NAS is the new acceptance test. Local container checks use an explicitly selected CPU Vulkan driver, outside the ZIP, and do not establish NAS performance.

## Build and checks

With Docker Desktop running its Linux engine and the pinned dependency archives
already acquired, run:

```powershell
./scripts/Package-Plugin.ps1 -Runtime linux-x64 -ReleaseLabel slangcycle.02
```

Linux compilation runs in a disposable container with the repository mounted
read-only. It checks source/FFmpeg hashes, builds the checkpoint-enabled native
libraries, runs core/native checks, verifies extraction of a generated DVD ISO, and runs
Slang rendering and HLS switching checks. The legacy libplacebo GPU subtitle/
fallback suite is not run in CPU-only Docker. ZIP entries preserve executable permissions.
The current POC checks native extraction, all 12 presets and a 32-second HLS
sequence in the official Jellyfin image. These use software Vulkan and software
H.264 encoding for compatibility testing. Real-disc navigation/resume and Intel
GPU throughput with Slang on the NAS remain acceptance tests.

## Slang POC acceptance on Synology

Replace the complete plugin directory while Jellyfin is stopped. The ZIP includes
the Linux Slang executable, private Vulkan loader/shader compiler libraries, the
12 presets and DejaVu Sans label font. No software Vulkan driver is bundled.
The Slang launcher discovers the official image's Intel Vulkan ICD and preserves
explicit VK_DRIVER_FILES/VK_ICD_FILENAMES overrides. Expose `/dev/dri` and grant
the container user access to its render device. QuickSync encoding and Vulkan
shader rendering are separate capabilities; successful QSV does not prove Slang.

Play a title for at least three minutes and check all 12 labels, continuous audio,
seek/resume and menu return. Check CPU use and buffering on the NAS. The plugin
logs the selected encoder, Slang startup, each preset and completed-slot fps and
realtimeRatio. These rates include startup, input pacing and encoder backpressure;
a rate near 1 during paced playback is not a measurement of spare GPU capacity.
Renderer stderr is saved beside the HLS output in `slang-cycle.log`; cycle events
are in `slang-cycle.jsonl`. A startup fallback to libplacebo is explicitly logged
and is not a successful Slang test. Keep those logs if rendering fails or stalls.

Linux build.14 compatibility: NewPixie's disabled optional frame-image overlay is
removed from the Linux shader copy because upstream leaves that texture unbound.
The active CRT effect is unchanged; original/Windows shaders remain intact.
