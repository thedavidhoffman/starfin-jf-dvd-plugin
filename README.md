# Starfin DVD inspection sandbox

**Starfin DVD 0.1.9** adds DVD ISO menus, chapters, audio selection, and streaming support for compatible Starfin clients. The current POC serves reviewed Robots of Death and Raiders of the Lost Ark (4:3) fixtures. See [installation and Starfin handoff](.docs/two-disc-poc.md). Build output: `artifacts/Starfin.Dvd.Plugin-0.1.9.zip`.

C#/.NET 10 DVD inspection sandbox and Jellyfin 12.0 plugin proof of concept for the Starfin Roku interface. The plugin serves prepared DVD menus and, in 0.1.4, finite playback sessions from the test ISO. See [the playback API and Starfin handoff](.docs/iso-playback-poc.md).

The owner reports the 0.1.3 Starfin menu POC working well on Roku. It includes both original previews and a second set prepared for live HLS stream-copy with an initial production burst. Those menu capabilities remain intact in 0.1.4. See [the looping-menu contract](.docs/looping-menu-previews.md).

Build and package the **fixture plugin** with `./scripts/Package-Plugin.ps1` (Python and FFmpeg required for preparing embedded previews). See [plugin installation, API contract and validation](.docs/plugin-proof-of-concept.md). Menu navigation needs no ISO; content playback requires the test ISO beside the installed DLL and the DVD-capable helper described in the playback handoff.

The console tool reads a DVD ISO's UDF filesystem, parses a bounded subset of IFO and menu NAV structures, writes JSON, and optionally extracts menu images and video samples with FFmpeg.

```powershell
dotnet build
dotnet run --project src/Starfin.Dvd.Inspect -- `
  'X:\090 - The Robots of Death (special edition).iso' `
  artifacts/robots `
  --ffmpeg 'C:\Program Files\Jellyfin\Server\ffmpeg.exe' `
  --annotations examples/robots-of-death.annotations.json
```

Omit `--ffmpeg` for structure-only inspection. Omit `--annotations` for other discs: annotations are manually reviewed fixture data, guarded by an IFO fingerprint. Output files in the selected directory may be replaced on a subsequent run; use a separate output directory per disc. The input ISO is only opened for reading.

Open `artifacts/robots/index.html` for the report, `disc.json` for the structure, and `assets/` for extracted media. Generated assets are ignored by Git.

For the interactive, single-file DVD interface, run `python scripts/Build-WebPoc.py` and open `artifacts/robots/starfin-dvd-poc.html` in a browser. It embeds its media and works without a server. See [web prototype details](.docs/web-proof-of-concept.md).

For **POC 2: Original DVD menus**, run `python scripts/Build-WebPoc.py --variant original-menus` and open `artifacts/robots/starfin-dvd-menu-poc.html`. It navigates the original extracted screens, with automatic muted menu animation. POC 1 remains available for comparison.

Run the parser checks:

```powershell
dotnet run --project tests/Starfin.Dvd.Checks
```

See [proof-of-concept findings and limitations](.docs/iso-proof-of-concept.md), [development setup](.docs/development-setup.md), and [project documentation](.docs/README.md).
