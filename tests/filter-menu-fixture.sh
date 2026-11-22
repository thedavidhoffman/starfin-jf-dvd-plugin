#!/bin/sh
# Run in the Linux builder with an isolated /out containing an NTSC DVD input.mpg.
set -eu
cd /out
python3 - <<'PY'
import struct, zlib
def chunk(kind, data):
    return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
rows = b''.join(b'\0' + b''.join(bytes((255,255,255,255) if 100 <= x < 220 and 100 <= y < 140 else (0,0,0,0)) for x in range(720)) for y in range(480))
open('highlight.png', 'wb').write(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB',720,480,8,6,0,0,0)) + chunk(b'IDAT',zlib.compress(rows)) + chunk(b'IEND',b''))
PY
cat > spu.xml <<'XML'
<subpictures><stream><spu start="00:00:00.00" highlight="highlight.png" select="highlight.png" force="yes"><button name="play" x0="100" y0="100" x1="219" y1="139" /></spu></stream></subpictures>
XML
spumux spu.xml < input.mpg > menu.mpg
cat > dvd.xml <<'XML'
<dvdauthor dest="dvd"><vmgm /><titleset><menus><video format="ntsc" /><pgc entry="root"><vob file="menu.mpg" pause="inf" /><button name="play">jump title 1;</button></pgc></menus><titles><video format="ntsc" /><pgc><vob file="input.mpg" /><post>call menu;</post></pgc></titles></titleset></dvdauthor>
XML
VIDEO_FORMAT=NTSC dvdauthor -x dvd.xml
genisoimage -quiet -dvd-video -o test.iso dvd
