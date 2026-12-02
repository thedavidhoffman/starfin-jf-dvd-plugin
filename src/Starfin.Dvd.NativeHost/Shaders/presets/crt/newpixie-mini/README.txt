NewPixie Mini
Upstream: https://github.com/libretro/slang-shaders/blob/master/crt/newpixie-mini.slangp
Shader: crt/shaders/newpixie-mini/newpixie-mini.slang in that repository.
Original copyright/license notices are retained in the shader.
Original shader SHA256:
0f8eb2257ae90644663eb7f562c78fc739da0f625c8ee5fdf37e44715aec1df5

Compatibility changes for slangfx v0.1.0-build.14:
- Reflect vertex Y around zero (-Position.y), matching slangfx clip-space
  positions. Upstream's 1.-Position.y offsets half the image off-screen.
- Apply linear filtering to pass 0; upstream names nonexistent pass 1.

One pass, no external textures or temporal accumulation. The shipped preset
keeps upstream curvature and disables vignette darkening while retaining the
original center gain. The catalog does not expose tuning controls.
