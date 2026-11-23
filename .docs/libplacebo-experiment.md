# libplacebo experiment (retired)

We tested FFmpeg's `libplacebo` filter with mpv-compatible GLSL versions of
CRT-Lottes, CRT-Aperture and CRT-Royale. This was an alternative to the Slang
renderer, not an additional supported playback mode. Television comparisons
favored the Slang presets, which remain the supported filter implementation.

The experiment's embedded GLSL, native-filter recipes and runtime fallback have
been removed. Historical sources are available in Git at
`8a868ecd2623a430865e4586f16e30550f3111af`, under
`src/Starfin.Dvd.NativeHost/Shaders` and `DvdTranscoder.cs`.
There is no reason to ship those assets or preserve an executable experiment.

If revisited, libplacebo would require a compatible FFmpeg build and a working
Vulkan device. It does not solve the Vulkan device initialization failures seen
on the tested Synology containers. Hardware encoding support alone does not
establish Vulkan shader support.

References: [FFmpeg libplacebo filter](https://ffmpeg.org/ffmpeg-filters.html#libplacebo),
[libplacebo](https://libplacebo.org/),
[supported Slang preset upstream](https://github.com/libretro/slang-shaders).
