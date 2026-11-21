#!/bin/bash
set -euo pipefail
stage=/out/package
mkdir -p /out/smoke/dvd /out/smoke/playback /out/smoke/extracted
"$stage/ffmpeg/ffmpeg" -hide_banner -loglevel error -y -f lavfi -i testsrc2=size=720x480:rate=30000/1001 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 10 -target ntsc-dvd /out/smoke/test.mpg
cat > /out/smoke/dvd.xml <<'XML'
<dvdauthor dest="/out/smoke/dvd"><vmgm /><titleset><menus><video format="ntsc" /><pgc><vob file="/out/smoke/test.mpg" /><post>jump title 1;</post></pgc></menus><titles><video format="ntsc" /><pgc><vob file="/out/smoke/test.mpg" /><post>exit;</post></pgc></titles></titleset></dvdauthor>
XML
VIDEO_FORMAT=NTSC dvdauthor -x /out/smoke/dvd.xml
genisoimage -quiet -dvd-video -o /out/smoke/test.iso /out/smoke/dvd
cat > /out/smoke/host.json <<'JSON'
{"iso":"/out/smoke/test.iso","ffmpeg":"/out/package/ffmpeg/ffmpeg","output":"/out/smoke/playback"}
JSON
printf '%s\n' '{"titleSet":1,"firstSector":0,"lastSector":0,"fileName":"menu.vob"}' | "$stage/dvdnav/Starfin.Dvd.NativeHost" --extract-menus /out/smoke/test.iso /out/smoke/extracted > /out/smoke/extraction.json
grep -q '"ok":true' /out/smoke/extraction.json
test "$(stat -c %s /out/smoke/extracted/menu.vob)" = 2048
{ printf '%s\n' '{"action":"start","generation":1}'; sleep 5; printf '%s\n' '{"action":"stop","generation":2}'; } | "$stage/dvdnav/Starfin.Dvd.NativeHost" /out/smoke/host.json > /out/smoke/playback.jsonl
grep -Eq '"state":"(playing|awaitingCompletion)"' /out/smoke/playback.jsonl
if grep -q '"state":"failed"' /out/smoke/playback.jsonl; then cat /out/smoke/playback.jsonl; exit 1; fi
echo 'PASS Linux native menu extraction and synthetic DVD playback'
