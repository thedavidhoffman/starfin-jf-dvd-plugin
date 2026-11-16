> Historical milestone notes. For current behavior and removed demo paths, see [0.1.18 migration](demo-removal.md). Prepared-map results below are not evidence of generic navigation support.

# Full-length menu assets — Windows POC 0.1.11

The original inspection exporter capped motion previews at 12 seconds. Version 0.1.11 removes that cap and regenerates the packaged motion menus from existing extracted VOB cells, without rescanning either ISO. Both direct MP4 fallbacks and HLS stream-copy source MP4s contain full-cell video and audio. Still-only menus retain their existing images; menu mappings and playback selections are unchanged.

Four Robots of Death motion menus now have approximately 31.27-second MP4 durations. Eleven Raiders motion menus range from 15.04 to 45.57 seconds. These durations were read from generated MP4 headers; small differences from DVD cell durations include encoded frame/audio rounding. Full extracted cells do not emulate DVD virtual-machine transitions between cells.

Reproduce from the project root:

```powershell
python scripts/Regenerate-MenuVideos.py --ffmpeg tools/ffmpeg/win-x64/ffmpeg.exe
./scripts/Package-Plugin.ps1 -RebuildFixtures -FFmpeg "$PWD/tools/ffmpeg/win-x64/ffmpeg.exe"
```

The first step replaces only reviewed menus' existing motion MP4s, using a temporary output before each replacement. The second prepares the closed-GOP streaming versions, refreshes fixture manifests and hashes, and builds the Windows ZIP. Pass `-Python` to the packaging script if Python is not on PATH. `AssetExporter.cs` also has no duration cap for future ISO extraction.

These assets were generated using the bundled Windows FFmpeg. No server deployment, automated test suite or Roku device check was performed for this change. Verify full animation/music and loop boundaries on Starfin after installation. The package also incorporates the updated plugin description and BOM-free metadata fix.
