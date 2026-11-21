# Linux x64 alpha

Package: `Starfin.Dvd.Plugin-linux-x64.alpha.02.zip` (plugin version 0.1.62).
This corrects the Windows-only check in the scanner's extraction wrapper that
prevented alpha.01 from scanning on Linux. Replace the complete plugin package,
restart Jellyfin, and retry the scan; this error requires no NAS configuration change.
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
   `ffmpeg/ffmpeg.bin`. The container user needs read/execute access to the package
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
preserves an explicitly supplied `LIBVA_DRIVERS_PATH`. NAS GPU encoding has not
yet been tested; the local Linux checks ran without a passed-through GPU.

## Build and checks

With Docker Desktop running its Linux engine and the pinned dependency archives
already acquired, run:

```powershell
./scripts/Package-Plugin.ps1 -Runtime linux-x64
./scripts/Package-Plugin.ps1 -Runtime win-x64 -NoRestore
```

Linux compilation runs in a disposable container with the repository mounted
read-only. It checks source/FFmpeg hashes, builds the checkpoint-enabled native
libraries, runs core and FFmpeg subtitle/fallback checks, and verifies extraction
and playback of a generated DVD ISO. ZIP entries preserve executable permissions.
The official Jellyfin image was also tested for plugin loading, native extraction,
and software playback. Real-disc navigation/resume and Intel GPU validation on
the NAS remain alpha acceptance tests.
