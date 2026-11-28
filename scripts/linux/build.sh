#!/bin/bash
set -euo pipefail
# /repo is read-only; all compilation occurs in this disposable container.
mkdir -p /work/repo /work/native /out
cd /repo
tar --exclude=bin --exclude=obj -cf - src tests tools/Libdvdnav.Experiment/NuGet.Config tools/ffmpeg/downloads.lock.json tools/dvdnav/native-packages.lock.json | tar -xf - -C /work/repo
mkdir -p /work/repo/tools/decoder
cp -r /repo/tools/decoder/linux-x64 /work/repo/tools/decoder/
chmod 755 /work/repo/tools/decoder/linux-x64/{ffmpeg,dvd-media-bridge}
python3 - <<'PY'
import hashlib,json,pathlib
root=pathlib.Path('/repo')
for item in json.loads((root/'tools/dvdnav/sources.lock.json').read_text()):
    if item['file'].endswith('.tar.gz'):
        path=root/'tools/.generated/dependencies/dvdnav/sources'/item['file']
        assert hashlib.sha256(path.read_bytes()).hexdigest()==item['sha256'], str(path)
entry=json.loads((root/'tools/ffmpeg/linux-x64/provenance.json').read_text())
assert hashlib.sha256((root/'tools/ffmpeg/linux-x64/ffmpeg').read_bytes()).hexdigest()==entry['executableSha256']
decoder=root/'tools/decoder/linux-x64'
record=json.loads((decoder/'build.json').read_text())
assert record['telemetryAbi']==2 and hashlib.sha256((decoder/'ffmpeg').read_bytes()).hexdigest()==record['executableSha256']
assert record['bridgeAbi']==1 and hashlib.sha256((decoder/'dvd-media-bridge').read_bytes()).hexdigest()==record['bridgeSha256']
PY
for archive in /repo/tools/.generated/dependencies/dvdnav/sources/*.tar.gz; do tar -xf "$archive" -C /work/native; done
export PKG_CONFIG_PATH=/work/prefix/lib/pkgconfig
for component in libdvdcss-1.6.0 libdvdread-7.1.1 libdvdnav-7.0.0; do
    source=/work/native/$component
    if [[ $component == libdvdnav-* ]]; then
        cp /repo/tools/dvdnav/checkpoint.c "$source/src/checkpoint.c"
        python3 - "$source/src/meson.build" <<'PY'
import pathlib,sys
p=pathlib.Path(sys.argv[1]); s=p.read_text(); s=s.replace("'dvdnav.c',", "'dvdnav.c', 'checkpoint.c',"); assert 'checkpoint.c' in s; p.write_text(s)
PY
    fi
    meson setup "$source/build" "$source" --prefix=/work/prefix --libdir=lib -Ddefault_library=shared -Dbuildtype=release
    meson compile -C "$source/build"
    meson install -C "$source/build"
done
python3 /repo/scripts/linux/prepare-slang.py
export VK_DRIVER_FILES="${VK_DRIVER_FILES:-/out/test-vulkan/lvp.json}"
export LD_LIBRARY_PATH=/out/test-vulkan/lib
cd /work/repo
mkdir -p tools/process-guard/linux-x64
cc -O2 /repo/tools/process-guard/process-guard.c -o tools/process-guard/linux-x64/dvd-process-guard
dotnet build src/Starfin.Dvd.Plugin -c Release
dotnet publish src/Starfin.Dvd.NativeHost -c Release -r linux-x64 --self-contained true -o /work/helper
stage=/out/package
mkdir -p "$stage/dvdnav/sources/managed/src" "$stage/ffmpeg"
cp -r /work/helper/. "$stage/dvdnav/"
cp -r /repo/tools/decoder/linux-x64/. "$stage/dvdnav/decoder/"
chmod 755 "$stage/dvdnav/decoder/ffmpeg" "$stage/dvdnav/decoder/dvd-media-bridge"
for lib in libdvdnav.so.4 libdvdread.so.8 libdvdcss.so.2; do
    cp -L "/work/prefix/lib/$lib" "$stage/dvdnav/$lib"
    patchelf --set-rpath '$ORIGIN' "$stage/dvdnav/$lib"
done
cp /repo/tools/.generated/dependencies/dvdnav/sources/*.tar.gz /repo/tools/dvdnav/checkpoint.c /repo/tools/dvdnav/sources.lock.json /repo/scripts/linux/build.sh "$stage/dvdnav/sources/"
cp /repo/tools/process-guard/process-guard.c "$stage/dvdnav/sources/"
python3 /repo/scripts/Stage-ManagedSources.py /repo "$stage/dvdnav/sources/managed/src/"
cp /repo/src/Starfin.Dvd.Plugin/LICENSE "$stage/dvdnav/sources/managed/"
mkdir -p "$stage/dvdnav/licenses"
for component in libdvdcss-1.6.0 libdvdread-7.1.1 libdvdnav-7.0.0; do cp "/work/native/$component/COPYING" "$stage/dvdnav/licenses/$component.txt"; done
for assembly in Starfin.Dvd.Plugin Starfin.Dvd.Core DiscUtils.Core DiscUtils.Iso9660 DiscUtils.Streams DiscUtils.Udf LTRData.Extensions; do
    cp "src/Starfin.Dvd.Plugin/bin/Release/net10.0/$assembly.dll" "$stage/"
done
cp /repo/tools/ffmpeg/linux-x64/ffmpeg "$stage/ffmpeg/ffmpeg.bin"
cp /repo/tools/ffmpeg/linux-x64/provenance.json "$stage/ffmpeg/"
# The upstream executable loads X11 libraries while initializing QSV, even
# headlessly. The official Jellyfin image omits these; keep them private.
mkdir -p "$stage/ffmpeg/lib" "$stage/ffmpeg/licenses"
for lib in libX11.so.6 libX11-xcb.so.1 libxcb.so.1 libXau.so.6 libXdmcp.so.6 libbsd.so.0 libmd.so.0; do
    cp -L "/usr/lib/x86_64-linux-gnu/$lib" "$stage/ffmpeg/lib/"
done
for package in libx11-6 libx11-xcb1 libxcb1 libxau6 libxdmcp6 libbsd0 libmd0; do
    cp "/usr/share/doc/$package/copyright" "$stage/ffmpeg/licenses/$package.txt"
done
cp /repo/scripts/linux/ffmpeg.sh "$stage/ffmpeg/ffmpeg"
find /repo/tools/ffmpeg/linux-x64/upstream -name LICENSE.txt -exec cp '{}' "$stage/ffmpeg/LICENSE.txt" \;
cp /repo/src/Starfin.Dvd.Plugin/LICENSE "$stage/"
cp /repo/src/Starfin.Dvd.Plugin/Assets/plugin-image.png "$stage/"
chmod 755 "$stage/dvdnav/Starfin.Dvd.NativeHost" "$stage/ffmpeg/ffmpeg" "$stage/ffmpeg/ffmpeg.bin"
dotnet run --project tests/Starfin.Dvd.Checks -c Release
dotnet run --project tests/Starfin.Dvd.Native.Checks -c Release
dotnet run --project tests/Starfin.Dvd.Native.Checks -c Release -- --ffmpeg "$stage/ffmpeg/ffmpeg" /out/encoding-checks
dotnet run --project tests/Starfin.Dvd.Native.Checks -c Release -- --media-bridge "$stage/ffmpeg/ffmpeg" /out/media-bridge-checks
bash /repo/scripts/linux/smoke.sh
dotnet publish tests/Starfin.Dvd.Checks -c Release -r linux-x64 --self-contained true -o /out/wrapper-checks
/out/wrapper-checks/Starfin.Dvd.Checks --native-extraction "$stage/dvdnav/Starfin.Dvd.NativeHost" /out/smoke/test.iso /out/smoke/wrapper
dotnet publish tests/Starfin.Dvd.Native.Checks -c Release -r linux-x64 --self-contained true -o /out/native-checks
python3 /repo/scripts/linux/check-slang.py
python3 /repo/scripts/linux/package.py
