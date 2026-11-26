import ctypes
import hashlib
import json
import os
import re
import shutil
import xml.etree.ElementTree as ET
from pathlib import Path
import zipfile

root = Path('/repo')
stage = Path('/out/package')
shutil.copytree(root / 'scripts/linux', stage / 'dvdnav/sources/linux', dirs_exist_ok=True)
shutil.copyfile(root / 'scripts/linux/build.sh', stage / 'dvdnav/sources/build.sh')
shutil.copyfile(root / 'LINUX-PACKAGE.md', stage / 'LINUX-PACKAGE.md')
lib = ctypes.CDLL(str(stage / 'dvdnav/libdvdnav.so.4'))
assert lib.starfin_checkpoint_version() == 1
manifest = dict(category='General', changelog='DVD playback with selectable filters and bounded process diagnostics.',
    description='DVD ISO support for Starfin clients.', guid='ac620b96-557e-44ee-874f-59d66172a67b',
    name='Starfin DVD', overview='DVD ISO support for compatible Starfin clients', owner='Starfin',
    targetAbi='12.0.0.0', version=ET.parse(root / 'src/Starfin.Dvd.Plugin/Starfin.Dvd.Plugin.csproj').findtext('.//Version') + '.0', imagePath='plugin-image.png',
    assemblies=sorted(p.name for p in stage.glob('*.dll')))
(stage / 'meta.json').write_text(json.dumps(manifest, indent=2) + '\n')
build = dict(checkpointAbi=1, libdvdnav='7.0.0', runtime='linux-x64',
    extensionSha256=hashlib.sha256((root / 'tools/dvdnav/checkpoint.c').read_bytes()).hexdigest(),
    executableSha256=hashlib.sha256((stage / 'dvdnav/libdvdnav.so.4').read_bytes()).hexdigest())
(stage / 'dvdnav/checkpoint-build.json').write_text(json.dumps(build, indent=2) + '\n')
for name in ['Starfin.Dvd.NativeHost', '../ffmpeg/ffmpeg', '../ffmpeg/ffmpeg.bin', 'slangfx/slangfx', 'slangfx/slangfx.bin', 'decoder/ffmpeg', 'decoder/dvd-media-bridge']:
    (stage / 'dvdnav' / name).chmod(0o755)
release_label = os.environ.get('STARFIN_RELEASE_LABEL', 'beta.0.1')
if not re.fullmatch(r'[a-z]+\.[0-9]+(?:\.[0-9]+)*', release_label):
    raise ValueError('Invalid package release label')
archive = Path('/out') / f'Starfin.Dvd.Plugin-linux-x64.{release_label}.zip'
with zipfile.ZipFile(archive, 'w', zipfile.ZIP_DEFLATED) as z:
    for path in sorted(stage.rglob('*')):
        if path.is_file():
            z.write(path, path.relative_to(stage))
print(hashlib.sha256(archive.read_bytes()).hexdigest(), archive)
