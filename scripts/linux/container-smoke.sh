#!/bin/sh
set -eu
export VK_DRIVER_FILES=/out/test-vulkan/lvp.json
export LD_LIBRARY_PATH=/out/test-vulkan/lib
/bin/sh /repo/scripts/linux/container-presets.sh
diff -qr /out/package/dvdnav/slangfx /out/native-checks/slangfx
/out/native-checks/Starfin.Dvd.Native.Checks --slang-cycle /out/package/ffmpeg/ffmpeg "$(mktemp -d /out/container-slang-cycle-XXXXXX)" 32
cmp /out/wrapper-checks/Starfin.Dvd.Core.dll /out/package/Starfin.Dvd.Core.dll
/out/wrapper-checks/Starfin.Dvd.Checks --native-extraction /out/package/dvdnav/Starfin.Dvd.NativeHost /out/smoke/test.iso /out/smoke/container-wrapper
printf '%s\n' '{"titleSet":1,"firstSector":0,"lastSector":0,"fileName":"official-menu.vob"}' | /out/package/dvdnav/Starfin.Dvd.NativeHost --extract-menus /out/smoke/test.iso /out/smoke/extracted > /out/smoke/official-extraction.json
grep -q '"ok":true' /out/smoke/official-extraction.json
echo 'PASS packaged DVD extraction in official Jellyfin container'
