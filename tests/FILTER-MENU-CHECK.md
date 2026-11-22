# Interactive menu restoration check

This isolated fixture tests None → grain → mono → None changes, paused and
playing replacements, rejection of a mismatched menu checkpoint, and activation
of the saved menu button after each return. It requires working Vulkan.

1. Create a fresh artifact directory and generate a ten-second NTSC DVD MPEG
   named `input.mpg` using the bundled FFmpeg (`testsrc2=size=720x480:rate=30000/1001`,
   a 48 kHz sine audio source, `-t 10 -target ntsc-dvd`).
2. Run `tests/filter-menu-fixture.sh` in `starfin-dvd-linux-builder:alpha01`, with
   that directory mounted at `/out` and the repository mounted read-only at `/repo`.
   This authors `test.iso` with a real interactive Play button.
3. Build `tests/Starfin.Dvd.Native.Checks` in Release. Its output must contain the
   checkpoint-enabled libdvdnav and its dependencies, plus the Slang runtime.
   On Windows, use `artifacts/native-checkpoint/win-x64/libdvdnav-4.dll`, not the
   upstream DLL without the checkpoint extension.
4. Run the checks executable with
   `--filter-menu <test.iso> <bundled-ffmpeg> <fresh-output-directory>`.

The check starts isolated playback processes and does not access installed
Jellyfin data. Keep its output directory and captured stderr when diagnosing failures.
