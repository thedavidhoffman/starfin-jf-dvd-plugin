#!/bin/sh
set -eu
cmp /out/wrapper-checks/Starfin.Dvd.Core.dll /out/package/Starfin.Dvd.Core.dll
/out/wrapper-checks/Starfin.Dvd.Checks --native-extraction /out/package/dvdnav/Starfin.Dvd.NativeHost /out/smoke/test.iso /out/smoke/container-wrapper
{ printf '%s\n' '{"action":"start","generation":1}'; sleep 5; printf '%s\n' '{"action":"stop","generation":2}'; } | /out/package/dvdnav/Starfin.Dvd.NativeHost /out/smoke/host.json > /out/smoke/official-playback.jsonl
grep -Eq '"state":"(playing|awaitingCompletion)"' /out/smoke/official-playback.jsonl
if grep -q '"state":"failed"' /out/smoke/official-playback.jsonl; then cat /out/smoke/official-playback.jsonl; exit 1; fi
printf '%s\n' '{"titleSet":1,"firstSector":0,"lastSector":0,"fileName":"official-menu.vob"}' | /out/package/dvdnav/Starfin.Dvd.NativeHost --extract-menus /out/smoke/test.iso /out/smoke/extracted > /out/smoke/official-extraction.json
grep -q '"ok":true' /out/smoke/official-extraction.json
echo 'PASS packaged DVD playback and extraction in official Jellyfin container'
