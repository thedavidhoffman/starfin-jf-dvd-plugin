#!/bin/sh
set -eu
runtime=/out/package/dvdnav/slangfx
mkdir -p /out/container-presets
find "$runtime/presets" "$runtime/newpixie" -name '*.slangp' | sort > /out/container-presets/list.txt
test "$(wc -l < /out/container-presets/list.txt)" -eq 14
while IFS= read -r preset; do
    name=$(basename "$preset" .slangp)
    dd if=/dev/zero of=/out/container-presets/input.rgba bs=307200 count=1 2>/dev/null
    "$runtime/slangfx" --preset "$preset" --width 320 --height 240 < /out/container-presets/input.rgba > /out/container-presets/output.rgba 2> "/out/container-presets/$name.log"
    test "$(wc -c < /out/container-presets/output.rgba)" -eq 307200
    echo "PASS official Jellyfin container preset $name"
done < /out/container-presets/list.txt
