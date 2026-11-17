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
