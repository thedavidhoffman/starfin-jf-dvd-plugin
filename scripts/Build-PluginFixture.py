"""Package a reviewed disc's menu media; never opens the ISO or changes the HTML POCs."""
import argparse
import hashlib
import json
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument('--disc', default='robots-of-death-special-edition')
args = parser.parse_args()
root = Path(__file__).resolve().parent.parent
registry = json.loads((root / 'examples/demo-discs.json').read_text(encoding='utf-8'))
config = next(d for d in registry if d['id'] == args.disc)
source = root / config['source']
output = root / 'artifacts/plugin-fixture' / args.disc
disc = json.loads((source / 'disc.json').read_text(encoding='utf-8'))
disc['reviewedInterpretation'] = json.loads((root / config['annotations']).read_text(encoding='utf-8'))
menus = json.loads((root / config['menuMap']).read_text(encoding='utf-8'))
remux_root = root / config['remux']
preparation = json.loads((remux_root / 'preparation.json').read_text(encoding='utf-8'))
assert preparation['ifoSha256'] == disc['ifoSha256'], 'Prepared previews belong to another disc'
assert disc['ifoSha256'] == menus['ifoSha256'] == disc['reviewedInterpretation']['ifoSha256'], 'Fixture fingerprint mismatch'

disc_id = config['id']
ids = {s['assetId'] for s in menus['screens'].values()}
selected = [a for a in disc['menuAssets'] if a['id'] in ids]
assert len(selected) == len(ids), 'Missing menu asset'
by_id = {a['id']: a for a in selected}
titles = {t['number']: t for t in disc['titles']}
targets = set(menus['screens']) | set(menus['aliases'])
for screen in menus['screens'].values():
    buttons = {str(b['number']) for b in by_id[screen['assetId']]['navigation'][0]['buttons'] if b['group'] == 1}
    assert buttons == set(screen['buttons']), 'Geometry and reviewed actions differ'
    for button in screen['buttons'].values():
        if button['action'] == 'navigate':
            assert button['screen'] in targets, 'Unknown screen target'
        if button['action'] == 'select':
            assert button['title'] in config['playableTitles'], 'Menu selects a title not approved for playback'
            assert any(c['number'] == button['chapter'] for c in titles[button['title']]['chapters']), 'Unknown chapter'
        if button['action'] == 'unsupported':
            assert button.get('reason'), 'Unsupported actions need a client-facing reason'
        assert button['action'] in {'navigate', 'select', 'audio', 'subtitles', 'infoText', 'resume', 'unsupported'}, 'Unknown menu action'
files = {}
assets = []
for asset in selected:
    assert asset['image'], 'Missing menu image'
    for field, extension, mime in [('image', '.jpg', 'image/jpeg'), ('previewVideo', '.mp4', 'video/mp4')]:
        if not asset[field]:
            continue
        path = (source / asset[field]).resolve()
        assert path.is_relative_to(source.resolve()), 'Asset escapes fixture directory'
        data = path.read_bytes()
        name = asset['id'] + extension
        files[name] = data
        route = f'Starfin/Dvd/Demos/{disc_id}/Assets/{name}'
        assets.append(dict(fileName=name, path=route, contentType=mime, bytes=len(data), sha256=hashlib.sha256(data).hexdigest()))
        asset[field] = route
        if field == 'previewVideo':
            prepared = preparation['assets'][asset['id']]
            assert prepared['sourceSha256'] == hashlib.sha256(data).hexdigest(), 'Prepared preview is stale; run Prepare-MenuRemux.py'
            name = asset['id'] + '-remux.mp4'
            assert prepared['fileName'] == name, 'Unexpected prepared filename'
            remux_data = (remux_root / name).read_bytes()
            assert prepared['sha256'] == hashlib.sha256(remux_data).hexdigest(), 'Prepared preview changed'
            files[name] = remux_data
            route = f'Starfin/Dvd/Demos/{disc_id}/Assets/{name}'
            assets.append(dict(fileName=name, path=route, contentType=mime, bytes=len(remux_data), sha256=prepared['sha256']))
            asset['previewRemuxVideo'] = route
    asset['vob'] = None
disc['menuAssets'] = selected
manifest = dict(schemaVersion='starfin-dvd-demo/0.1', id=disc_id,
    mode='fixture-preview-only', playbackAvailable=False, initialScreen='home',
    limitations=['Reviewed mappings for this disc only; no DVD virtual machine.',
                 'Movie and extra playback is not implemented.',
                 'Subtitle and Info Text stream mappings remain unresolved.',
                 'Motion menus contain full extracted cells; DVD virtual-machine transitions are not emulated.'],
    defaultSelection=dict(titleNumber=config['defaultTitle'], chapterNumber=1, audioTrackNumber=1),
    playableTitles=config['playableTitles'], disc=disc, menuMap=menus, assets=assets)
files['manifest.json'] = json.dumps(manifest, ensure_ascii=True, indent=2).encode('utf-8')
output.mkdir(parents=True, exist_ok=True)
for name, data in files.items():
    (output / name).write_bytes(data)
# Remove only stale files in this script-owned output directory.
for path in output.iterdir():
    if path.is_file() and path.name not in files:
        path.unlink()
print(f'Prepared {len(assets)} media assets and manifest ({sum(map(len, files.values())):,} bytes) in {output}')
