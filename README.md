# Starfin DVD

A Jellyfin 12.0 / .NET 10 plugin that scans DVD ISO libraries, extracts menu assets,
uses libdvdnav sessions for menu actions, and streams selected content to compatible
Starfin clients. This is an early alpha; see the native session scope and limitations
below. There are no embedded titles or title-specific navigation overrides.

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

Packaging also acquires the pinned [native DVD libraries and sources](tools/dvdnav/README.md).

Output: `artifacts/Starfin.Dvd.Plugin-0.1.25-win-x64.zip`. Install the complete ZIP
while Jellyfin is stopped, then restart. Packaging does not deploy the plugin.

See [0.1.22 native sessions and Starfin handoff](.docs/native-sessions-0.1.22.md)
for the current contract, implementation scope and device verification requirements.

See [0.1.20 metadata and configuration](.docs/metadata-0.1.20.md) for movie/TV
identification, shared posters, the three-tab settings page, and Starfin API additions.

## Use and upgrade

In Starfin DVD settings, add server folders, save libraries, and scan. Each folder
is a library; ISOs in its subfolders belong to that library. Assets and manifests
are persisted in Jellyfin's data directory. Starfin uses the authenticated
`Starfin/Dvd/Libraries` catalog and follows returned manifest and media paths.

0.1.22 replaces static navigation with server-owned native DVD sessions. Update
Starfin with the plugin; the old navigation/playback client is incompatible.
Scans reuse unchanged media. Existing complete menu assets remain usable by sessions.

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
