"""Sequential comparison using a captured DVD source.vob/source.json pair."""
import json
import subprocess
import sys
from pathlib import Path

repo = Path(__file__).resolve().parents[1]
root = Path(sys.argv[1]).resolve()
ffmpeg = repo / 'tools/ffmpeg/win-x64/ffmpeg.exe'
checks = repo / 'tests/Starfin.Dvd.Native.Checks/bin/Release/net10.0/Starfin.Dvd.Native.Checks.dll'
results = []
for mode, rate, catchup in [('unrestricted', 0, 1), ('current', 1, 1), ('faster', 1.25, 2)]:
    for preset in ['newpixie', 'pvm-grille']:
        for height in [1080, 720]:
            name = f'{preset}-{height}-{mode}'
            folder = root / name
            folder.mkdir()  # Refuse stale HLS files that would corrupt timing measurements.
            config = dict(output=str(folder), source=str(root / 'source.vob'), ffmpeg=str(ffmpeg),
                          filter=preset, height=height, rate=rate, catchup=catchup)
            path = folder / 'config.json'
            path.write_text(json.dumps(config))
            print('START', name, flush=True)
            with (folder / 'run.log').open('w') as log:
                subprocess.run(['dotnet', str(checks), '--filter-benchmark', str(path)],
                               stdout=log, stderr=subprocess.STDOUT, check=True, timeout=500)
            result = json.loads((folder / 'benchmark.json').read_text())
            results.append(result)
            (root / 'results.json').write_text(json.dumps(results, indent=2))
            print('DONE', name, 'speed', round(result['speed'], 3), 'startup', round(result['readySeconds'], 3), flush=True)
            if mode == 'unrestricted':
                video = root / f'Robot-{preset}-{height}p-30s.mp4'
                subprocess.run([str(ffmpeg), '-hide_banner', '-loglevel', 'error', '-y', '-i', str(folder / 'index.m3u8'),
                                '-t', '30', '-c', 'copy', '-movflags', '+faststart', str(video)], check=True)
                with (root / f'{video.stem}-validation.log').open('w') as log:
                    subprocess.run([str(ffmpeg), '-hide_banner', '-v', 'warning', '-i', str(video), '-f', 'null', '-'],
                                   stdout=log, stderr=subprocess.STDOUT, check=True)
                print('VIDEO', video, flush=True)
