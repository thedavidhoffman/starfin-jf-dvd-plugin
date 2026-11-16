"""Build one offline HTML file from the real inspection manifest and extracted assets."""
import argparse
import base64
import json
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument('--manifest', type=Path, default=Path('artifacts/robots/disc.json'))
parser.add_argument('--variant', choices=['custom', 'original-menus'], default='custom')
parser.add_argument('--output', type=Path)
args = parser.parse_args()
root = Path(__file__).resolve().parent.parent
original_output = root / 'artifacts/robots/starfin-dvd-poc.html'
if args.output is None:
    args.output = Path('artifacts/robots/starfin-dvd-menu-poc.html' if args.variant == 'original-menus' else 'artifacts/robots/starfin-dvd-poc.html')
if args.variant == 'original-menus' and args.output.resolve() == original_output.resolve():
    raise ValueError('The original-menu variant cannot overwrite the first prototype.')
disc = json.loads(args.manifest.read_text(encoding='utf-8'))
annotations = disc.get('reviewedInterpretation')
if not annotations or annotations['ifoSha256'] != disc['ifoSha256']:
    raise ValueError('The prototype requires fingerprint-matched reviewed annotations.')

def embedded(relative, mime):
    asset_root = args.manifest.resolve().parent
    path = (asset_root / relative).resolve()
    if not path.is_relative_to(asset_root):
        raise ValueError('Asset path leaves manifest directory')
    return 'data:' + mime + ';base64,' + base64.b64encode(path.read_bytes()).decode('ascii')

images = {a['id']: embedded(a['image'], 'image/jpeg') for a in disc['menuAssets'] if a['image']}
home = next(a for a in disc['menuAssets'] if a['id'] == annotations['homeMenuAssetId'])
media = {'images': images, 'homeVideo': embedded(home['previewVideo'], 'video/mp4')}
menu_map = None
if args.variant == 'original-menus':
    menu_map = json.loads((root / 'examples/robots-of-death.menu-map.json').read_text(encoding='utf-8'))
    if menu_map['ifoSha256'] != disc['ifoSha256']:
        raise ValueError('Menu map belongs to a different disc.')
    assets = {a['id']: a for a in disc['menuAssets']}
    targets = set(menu_map['screens']) | set(menu_map['aliases'])
    titles = {t['number']: t for t in disc['titles']}
    for screen in menu_map['screens'].values():
        source = assets[screen['assetId']]
        if not source['image']:
            raise ValueError('Menu image is missing')
        buttons = {str(b['number']) for b in source['navigation'][0]['buttons'] if b['group'] == 1}
        if buttons != set(screen['buttons']):
            raise ValueError('Reviewed buttons do not match extracted geometry')
        for button in screen['buttons'].values():
            if button['action'] == 'navigate' and button['screen'] not in targets:
                raise ValueError('Unknown destination in reviewed menu map')
            if button['action'] == 'select':
                if not any(c['number'] == button['chapter'] for c in titles[button['title']]['chapters']):
                    raise ValueError('Unknown title/chapter in reviewed menu map')
    ids = {s['assetId'] for s in menu_map['screens'].values()}
    media = {'images': {key: value for key, value in images.items() if key in ids},
             'videos': {key: embedded(assets[key]['previewVideo'], 'video/mp4') for key in sorted(ids) if assets[key]['previewVideo']}}

def safe_json(value):
    return json.dumps(value, ensure_ascii=True, separators=(',', ':')).replace('<', '\\u003c')

template_path = 'web/dvd-menu-poc.template.html' if args.variant == 'original-menus' else 'web/dvd-poc.template.html'
template = (root / template_path).read_text(encoding='utf-8')
html = template.replace('__DISC_DATA__', safe_json(disc)).replace('__MEDIA_DATA__', safe_json(media))
if menu_map:
    html = html.replace('__MENU_DATA__', safe_json(menu_map)).replace('__APP_SCRIPT__', (root / 'web/dvd-menu-app.js').read_text(encoding='utf-8'))
args.output.parent.mkdir(parents=True, exist_ok=True)
args.output.write_text(html, encoding='utf-8')
print(f'Created {args.output.resolve()} ({len(html.encode("utf-8")):,} bytes). No server or external assets required.')
