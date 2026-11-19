# Native DVD navigation bundle

Run `scripts/Prepare-DvdNavigation.ps1` from the repository. It downloads and
verifies the pinned MSYS2 UCRT64 packages and corresponding sources recorded in
`native-packages.lock.json` and `sources.lock.json`. Generated `win-x64/` is ignored.

The bundle uses libdvdnav 7.0.0-2, libdvdread 7.1.1-1 and libdvdcss 1.6.0-1.
Only their DLLs are runtime dependencies; licensing and source material accompany
them in the package. No FFplay, ISO or extracted DVD media is included.

The packaged `sources/` directory contains upstream source archives, exact MSYS2
PKGBUILD recipes, the libdvdnav patch, and package `.BUILDINFO`/`.PKGINFO` records.
To rebuild a native package, use an MSYS2 UCRT64 environment with the dependencies
in its build record, place its recipe at `PKGBUILD` with the corresponding archive
and patch, and run `makepkg-mingw`. The lock files record original source URLs and
SHA-256 values. Consult the accompanying upstream licenses for their terms.

The managed helper source is included under `sources/managed/src` with its linked
Inspector source files. With .NET 10 SDK, run
`dotnet build src/Starfin.Dvd.NativeHost -c Release` from `sources/managed`.
The helper uses the repository's GPL license, also copied there. Native DLLs must
be next to the helper executable. The main plugin invokes it from `dvdnav/`.

The scanner also uses this helper in `--extract-menus` mode. One isolated process
opens each disc with libdvdread and reads menu VOB sector ranges through
`DVDReadBlocks`, allowing the bundled libdvdcss to handle scrambled sectors.
Only one temporary cell is retained at a time; FFmpeg conversion settings are
unchanged. Missing/outdated helpers, short reads and conversion failures fail the
scan without replacing previously published assets. Cancellation stops the helper
before scratch cleanup. Replace the complete `dvdnav/` folder when upgrading.

The native-reader change in 0.1.45 preserved the media processing profile.
The subsequent menu-selection revision increments that profile to `/2`: the next
scan regenerates older assets, while scans already using `/2` remain cached.

Pre-encoding retains all cells with interactive NAV snapshots plus noninteractive
cells of at least three seconds in those same menu program chains. Membership is
scoped by title set and exact cell sector range across language units. Standalone
noninteractive program chains are excluded regardless of duration; their video
remains available through live native DVD playback. PGC links and VM jumps are
not treated as background dependencies, since they also lead to unrelated content.
The complete disc structure remains in the manifest. No title-specific mappings
or duration caps are used, and the FFmpeg encoding profile is unchanged.

## Native checkpoint extension

Saved resume uses `tools/dvdnav/checkpoint.c`, a GPL-2.0-or-later extension built
with the pinned upstream libdvdnav 7.0.0 source archive. The checkpoint ABI is
version 1: 480 explicit little-endian bytes, disc identity, logical VM fields,
rebased counter ages and an integrity checksum. It contains no native pointers.
Any incompatible format/library change must bump this ABI and reject old data.

Developers need Zig 0.14.1 to build the extension; set `STARFIN_ZIG` to its executable
path, then run `scripts/Build-DvdCheckpoint.ps1` after preparing the native
dependencies. No compiler is required on an end user's server. The package script
builds the extension and replaces its staged `libdvdnav-4.dll`, leaving the acquired
upstream bundle unchanged. It includes `checkpoint-build.json`, extension source
and build script alongside the upstream source archives and existing licenses.

The modified DLL is compiled directly from upstream source; the MSYS2 packaging
patch is not applied to this build. The build record identifies the source and
extension hashes. The tested target is Windows x64; Linux distribution remains
separate work. Replace the complete plugin/native bundle when upgrading.
