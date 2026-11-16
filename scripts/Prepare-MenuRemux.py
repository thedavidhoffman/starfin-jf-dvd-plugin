"""Prepare a second preview set for runtime HLS stream-copy; originals are untouched."""
import argparse
import hashlib
import json
import subprocess
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument('--ffmpeg', required=True)
parser.add_argument('--disc', default='robots-of-death-special-edition')
args = parser.parse_args()
root = Path(__file__).resolve().parent.parent
registry = json.loads((root / 'examples/demo-discs.json').read_text(encoding='utf-8'))
config = next(d for d in registry if d['id'] == args.disc)
source = root / config['source']
output = root / config['remux']
disc = json.loads((source / 'disc.json').read_text(encoding='utf-8'))
disc['reviewedInterpretation'] = json.loads((root / config['annotations']).read_text(encoding='utf-8'))
menus = json.loads((root / config['menuMap']).read_text(encoding='utf-8'))
if disc['ifoSha256'] != menus['ifoSha256']:
    raise ValueError('Fixture fingerprint mismatch')
ids = {screen['assetId'] for screen in menus['screens'].values()}
output.mkdir(parents=True, exist_ok=True)
prepared = {}
for asset in disc['menuAssets']:
    if asset['id'] not in ids or not asset['previewVideo']:
        continue
    original = (source / asset['previewVideo']).resolve()
    if not original.is_relative_to(source.resolve()):
        raise ValueError('Preview leaves source directory')
    destination = output / (asset['id'] + '-remux.mp4')
    # Fixed 30fps and closed 60-frame GOPs make segment boundaries predictable.
    # No B-frames: decode and presentation order agree at the repetition boundary.
    # Existing AAC audio is copied, avoiding another lossy audio encode.
    subprocess.run([args.ffmpeg, '-hide_banner', '-loglevel', 'warning', '-nostdin', '-y',
        '-i', str(original), '-map', '0:v:0', '-map', '0:a:0?', '-sn', '-dn',
        '-c:v', 'libx264', '-preset', 'fast', '-crf', '22', '-pix_fmt', 'yuv420p',
        '-r', '30', '-fps_mode', 'cfr', '-g', '60', '-keyint_min', '60', '-sc_threshold', '0',
        '-bf', '0', '-flags', '+cgop', '-x264-params', 'open-gop=0',
        '-c:a', 'copy', '-movflags', '+faststart', str(destination)], check=True)
    prepared[asset['id']] = dict(fileName=destination.name,
        sourceSha256=hashlib.sha256(original.read_bytes()).hexdigest(),
        sha256=hashlib.sha256(destination.read_bytes()).hexdigest())
    print(f'Prepared {destination.name} ({destination.stat().st_size:,} bytes)', flush=True)
(output / 'preparation.json').write_text(json.dumps(dict(profile='h264-30fps-closed-gop-60-no-bframes-audio-copy/1',
    ifoSha256=disc['ifoSha256'], assets=prepared), indent=2), encoding='utf-8')
