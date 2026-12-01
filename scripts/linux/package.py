import ctypes
import hashlib
import json
import os
import re
import subprocess
from pathlib import Path
import zipfile

root = Path('/repo')
stage = Path('/out/package')
lib = ctypes.CDLL(str(stage / 'dvdnav/libdvdnav.so.4'))
assert lib.starfin_checkpoint_version() == 1
subprocess.run(['python3', str(root / 'scripts/Write-PackageMetadata.py'), str(stage)], check=True)
build = dict(checkpointAbi=1, libdvdnav='7.0.0', runtime='linux-x64',
    extensionSha256=hashlib.sha256((root / 'tools/dvdnav/checkpoint.c').read_bytes()).hexdigest(),
    executableSha256=hashlib.sha256((stage / 'dvdnav/libdvdnav.so.4').read_bytes()).hexdigest())
(Path('/out') / 'checkpoint-build.json').write_text(json.dumps(build, indent=2) + '\n')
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
subprocess.run(['python3', str(root / 'scripts/Check-Package.py'), str(archive), 'linux-x64'], check=True)
print(hashlib.sha256(archive.read_bytes()).hexdigest(), archive)
