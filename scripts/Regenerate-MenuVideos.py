"""Regenerate reviewed motion menu MP4s from existing full VOB cells, without rescanning ISOs."""
import argparse
import json
from pathlib import Path
import subprocess

parser = argparse.ArgumentParser()
parser.add_argument('--ffmpeg', required=True)
args = parser.parse_args()
root = Path(__file__).resolve().parent.parent
for config in json.loads((root / 'examples/demo-discs.json').read_text(encoding='utf-8')):
    source = (root / config['source']).resolve()
    disc = json.loads((source / 'disc.json').read_text(encoding='utf-8'))
    menus = json.loads((root / config['menuMap']).read_text(encoding='utf-8'))
    if disc['ifoSha256'] != menus['ifoSha256']:
        raise ValueError('Fixture fingerprint mismatch')
    ids = {screen['assetId'] for screen in menus['screens'].values()}
    for asset in disc['menuAssets']:
        if asset['id'] not in ids or not asset['previewVideo']:
            continue  # Preserve still-only menus and their existing images.
        vob = (source / asset['vob']).resolve()
        destination = (source / asset['previewVideo']).resolve()
        if not vob.is_relative_to(source) or not destination.is_relative_to(source):
            raise ValueError('Asset escapes source directory')
        temporary = destination.with_name(destination.stem + '.full.mp4')
        print(f"Encoding {config['id']}/{asset['id']} (cell {asset['seconds']:.2f}s)", flush=True)
        subprocess.run([args.ffmpeg, '-hide_banner', '-loglevel', 'error', '-nostdin', '-y',
            '-i', str(vob), '-map', '0:v:0', '-map', '0:a:0?',
            '-vf', "bwdif=mode=send_frame,scale=w='trunc(576*dar/2)*2':h=576,setsar=1",
            '-c:v', 'libx264', '-preset', 'fast', '-crf', '22', '-pix_fmt', 'yuv420p',
            '-c:a', 'aac', '-b:a', '128k', '-movflags', '+faststart', str(temporary)],
            check=True, timeout=600)
        if temporary.stat().st_size == 0:
            raise ValueError('Empty generated video')
        temporary.replace(destination)
        print(f'Generated {destination.name}: {destination.stat().st_size:,} bytes', flush=True)
