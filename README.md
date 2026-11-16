# Starfin DVD

A Jellyfin 12.0 / .NET 10 plugin that scans DVD ISO libraries, extracts menu assets,
generates navigation for compatible Starfin clients, and streams selected content.
This is an early alpha: generic DVD navigation is incomplete and unsupported actions
are reported explicitly. There are no embedded titles or title-specific navigation overrides.

## Build and package

```powershell
dotnet build -c Release
```

Building the source requires no ISOs, generated assets, or FFmpeg downloads.
Windows packaging additionally requires the DVD-capable FFmpeg acquired using
`scripts/Fetch-DvdFfmpeg.py`; see [FFmpeg setup](tools/ffmpeg/README.md).

```powershell
./scripts/Package-Plugin.ps1
```

Output: `artifacts/Starfin.Dvd.Plugin-0.1.21-win-x64.zip`. Install the complete ZIP
while Jellyfin is stopped, then restart. Packaging does not deploy the plugin.

See [0.1.19 generic navigation improvements](.docs/generic-navigation-0.1.19.md) for current compatibility and remaining title-continuation limits.

See [0.1.20 metadata and configuration](.docs/metadata-0.1.20.md) for movie/TV
identification, shared posters, the three-tab settings page, and Starfin API additions.

## Use and upgrade

In Starfin DVD settings, add server folders, save libraries, and scan. Each folder
is a library; ISOs in its subfolders belong to that library. Assets and manifests
are persisted in Jellyfin's data directory. Starfin uses the authenticated
`Starfin/Dvd/Libraries` catalog and follows returned manifest and media paths.

Upgrading to 0.1.18 requires rescanning libraries to replace any retired prepared
navigation mappings. Those mappings cannot be served or played before regeneration.
Unchanged extracted media is reused. See [removal and migration notes](.docs/demo-removal.md)
for the actual generic results and known regressions.

## Checks

```powershell
dotnet run --project tests/Starfin.Dvd.Checks -c Release
dotnet run --project tests/Starfin.Dvd.Plugin.Checks -c Release
dotnet run --project tests/Starfin.Dvd.Import.Checks -c Release
node tests/folder-picker-checks.cjs
```

Real ISO/streaming checks are optional and use isolated workspace data. Structural
fixtures in `tests/Fixtures` contain no DVD media or prepared navigation overrides.

The standalone inspector remains available:

```powershell
dotnet run --project src/Starfin.Dvd.Inspect -- 'X:\DVD ISO\disc.iso' artifacts/inspection
```

See [documentation](.docs/README.md) and [client contract](.docs/scanned-library-client.md).
