#!/bin/bash
set -euo pipefail
rid=${1:?runtime required}
case "$rid" in linux-x64|win-x64) ;; *) exit 2;; esac
mkdir -p /work/source /out
python3 - <<'PY'
import hashlib,json,pathlib
root=pathlib.Path('/repo/tools/decoder')
lock=json.loads((root/'source.lock.json').read_text())
assert hashlib.sha256((root/'sources'/lock['archive']).read_bytes()).hexdigest()==lock['sha256']
PY
tar -xzf /repo/tools/decoder/sources/ffmpeg-d838f9f9ae.tar.gz -C /work/source --strip-components=1
python3 /repo/tools/decoder/patch-telemetry.py /work/source
cd /work/source
cross=()
executable=ffmpeg
if [[ $rid == win-x64 ]]; then
    cross=(--enable-cross-compile --target-os=mingw32 --arch=x86_64 --cross-prefix=x86_64-w64-mingw32- --extra-ldflags=-static)
    executable=ffmpeg.exe
fi
# Decode only. Existing packaged FFmpeg remains responsible for hardware selection
# and HLS encoding. Include every DVD audio format, subtitles and current probes.
./configure "${cross[@]}" --disable-doc --disable-debug --disable-x86asm --disable-autodetect --disable-everything \
    --enable-ffmpeg --disable-ffprobe --enable-protocol=file,pipe,tcp \
    --enable-demuxer=mpegps,mpegvideo --enable-parser=mpegvideo,ac3,dca,mpegaudio,dvdsub \
    --enable-decoder=mpeg1video,mpeg2video,ac3,dca,mp1,mp2,mp3,pcm_dvd,dvdsub \
    --enable-encoder=rawvideo,pcm_s16le --enable-muxer=rawvideo,pcm_s16le,nut \
    --enable-filter=bwdif,scale,fps,format,setsar,null,anull,split,select,showinfo,nullsink,aresample,overlay \
    > /out/configure.log 2>&1
# DVD SPUs span PES packets, including with forced-only subtitles. The decoder
# alone is insufficient: missing reassembly can fail the error-rate check at EOF.
grep -qx '#define CONFIG_DVDSUB_PARSER 1' config_components.h
make -j4 > /out/build.log 2>&1
cp "$executable" /out/
cp /repo/tools/decoder/media-bridge.c tools/starfin_media_bridge.c
cat >> Makefile <<'MAKE'

tools/starfin_media_bridge$(EXESUF): tools/starfin_media_bridge.o $(FF_DEP_LIBS)
	$(call LINK,$(LDFLAGS) $(LDEXEFLAGS) $(LD_O) tools/starfin_media_bridge.o $(FF_EXTRALIBS))
MAKE
make -j4 "tools/starfin_media_bridge${executable#ffmpeg}" >> /out/build.log 2>&1
cp "tools/starfin_media_bridge${executable#ffmpeg}" "/out/dvd-media-bridge${executable#ffmpeg}"
mkdir -p /out/sources
cp /repo/tools/decoder/sources/ffmpeg-d838f9f9ae.tar.gz /repo/tools/decoder/patch-telemetry.py /repo/tools/decoder/source.lock.json /repo/scripts/decoder/build.sh /repo/scripts/decoder/Dockerfile /out/sources/
cp COPYING.LGPLv2.1 /out/LICENSE.txt
cp /repo/tools/decoder/media-bridge.c /out/sources/
python3 - "$rid" "$executable" <<'PY'
import hashlib,json,pathlib,sys,subprocess
root=pathlib.Path('/out'); sha=lambda p:hashlib.sha256(p.read_bytes()).hexdigest()
record=dict(runtime=sys.argv[1],executableSha256=sha(root/sys.argv[2]),source=json.loads((root/'sources/source.lock.json').read_text()),patchSha256=sha(root/'sources/patch-telemetry.py'),buildScriptSha256=sha(root/'sources/build.sh'),telemetryAbi=2)
record.update(bridgeAbi=1,bridgeSourceSha256=sha(root/'sources/media-bridge.c'),bridgeSha256=sha(root/('dvd-media-bridge'+('.exe' if sys.argv[1]=='win-x64' else ''))))
(root/'build.json').write_text(json.dumps(record,indent=2)+'\n')
PY
