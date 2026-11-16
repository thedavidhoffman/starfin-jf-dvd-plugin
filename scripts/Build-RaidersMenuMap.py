"""Materialize the reviewed Raiders fixture mapping; not a general DVD VM interpreter.

Artwork reviewed against all eight scene pages, setup, main menus and THX screen.
Command targets below are specific to this IFO fingerprint.
"""
import json
from pathlib import Path

root = Path(__file__).resolve().parent.parent
disc = json.loads((root / 'artifacts/raiders/disc.json').read_text(encoding='utf-8'))
fingerprint = '9a79f537910dafc78bec5dd1b87ccb69564c963471dc2e01af8aafe8c3be13d7'
assert disc['ifoSha256'] == fingerprint
assets = {int(a['usedBy'][0].split('/pgc')[1].split('/')[0]): a
          for a in disc['menuAssets'] if a['titleSet'] == 2 and a['navigation']}
labels = ['South America, 1936', 'The Man With The Hat', 'The Golden Idol', 'Belloq And The Hovitos',
          'Archeology Lesson', 'Special Assignment', 'Cautious Guy', 'Nepal: The Raven',
          'Fight For The Medallion', 'To Cairo', 'The Marketplace', 'Basket Chase',
          'Meeting With Belloq', 'Bad Dates', 'Tanis Dig', 'The Map Room',
          'Reunited With Marion', 'Uncovering The Well Of Souls', 'Into The Well Of Souls', 'The Ark Revealed',
          'Trapped', 'The Flying Wing', 'Desert Chase', 'Dragged Behind',
          'The Bantu Wind', 'Confrontation At Sea', "The Nazis' Secret Island", "Indy's Bluff",
          'The Ark Ceremony', 'The Power Of The Ark', 'Washington D.C. And End Credits']
def nav(label, screen, **extra): return dict(label=label, action='navigate', screen=screen, **extra)
def unsupported(label, reason, **extra): return dict(label=label, action='unsupported', reason=reason, **extra)
screens = {}
def screen(key, asset, name, section, buttons):
    screens[key] = dict(assetId=asset['id'], name=name, section=section, buttonGroup=1, buttons=buttons)
home = {'1': dict(label='Play', action='select', title=1, chapter=1),
        '2': nav('Set Up', 'setup'), '3': nav('Scene Selection', 'scenes1'), '4': nav('IndianaJones.com', 'website')}
screen('home', assets[10], 'Main menu', 'home', home)
screen('home-alternate', assets[11], 'Alternate main menu', 'home', home)
screen('website', assets[15], 'IndianaJones.com information', 'extras', {'1': nav('Main Menu', 'home')})
setup = {str(i): dict(label=label, action='audio', track=i, screen='setup')
         for i,label in enumerate(['English', 'Français', 'Español'],1)}
for i,label in [(4,'English'),(5,'Français'),(6,'Español')]:
    setup[str(i)] = unsupported(label+' subtitles', 'Subtitle playback is not implemented.', candidateSubtitleTrack=i-3)
setup['7'] = dict(label='Subtitles: None', action='subtitles', enabled=False, screen='setup')
setup['8'] = nav('Main Menu', 'home')
setup['9'] = nav('THX Optimizer', 'thx')
screen('setup', assets[17], 'Set Up', 'audio', setup)
page_pgcs = [5,22,24,26,28,30,32,34]
pgc_pages = {5:1,21:1,36:1}
for page,pgc in enumerate(page_pgcs[1:],2):
    pgc_pages[pgc]=page; pgc_pages[pgc+1]=page
    if page < 8: pgc_pages[35+page]=page
for page,pgc in enumerate(page_pgcs,1):
    buttons={}
    for b in assets[pgc]['navigation'][0]['buttons']:
        if b['group'] != 1: continue
        cmd=bytes.fromhex(b['commandHex'])
        if cmd[:2] == bytes.fromhex('3005'):
            chapter=int.from_bytes(cmd[2:4],'big')
            action=dict(label=f'{chapter}. {labels[chapter-1]}', action='select', title=1, chapter=chapter)
        elif cmd[:2] == bytes.fromhex('7104'):
            target=pgc_pages[int.from_bytes(cmd[6:8],'big')]
            first=1+(target-1)*4; last=min(31,first+3)
            action=nav(f'Scenes {first}-{last}',f'scenes{target}',focusButton=int.from_bytes(cmd[4:6],'big'))
            if b['autoAction']: action['hidden']=True
        else:
            assert b['commandHex']=='200400000000000C'
            action=nav('Main Menu','home',focusButton=3)
        buttons[str(b['number'])]=action
    screen(f'scenes{page}',assets[pgc],f'Scene selection {page}','scenes',buttons)
thx=next(a for a in disc['menuAssets'] if a['titleSet']==4 and a['navigation'])
reason='Interactive THX calibration uses DVD VM/test progression that this POC does not implement.'
screen('thx',thx,'THX Optimizer','extras',{
    '1':unsupported('Audio Tests',reason,candidateTitle=5),
    '2':unsupported('Video Tests',reason,candidateTitle=7),
    '3':nav('Main Menu','setup'),
    '4':unsupported('Hidden THX test variant',reason,hidden=True)})
mapping=dict(ifoSha256=fingerprint, provenance='Reviewed extracted artwork and static DVD commands. Main PGC 10/11; scene JumpVTS_PTT chapter operands; setup SetSTN tracks; VMGM PGC13 -> JumpTT1. Not a general VM.',
             aliases=dict(audio=['setup','setup','setup'],subtitles=['setup','setup']),screens=screens)
annotations=dict(ifoSha256=fingerprint,discLabel='Indiana Jones and the Raiders of the Lost Ark (4:3)',
    provenance=mapping['provenance'],homeMenuAssetId=assets[10]['id'],mainTitle=1,
    chapters=[dict(number=i,label=label) for i,label in enumerate(labels,1)],
    audioOptions=dict(titleSet=2,options=[dict(label=label,candidateTrackNumber=i) for i,label in enumerate(['English','French','Spanish'],1)]),
    limitations=['THX test playback and subtitles are unsupported.',
                 'Opening animation is omitted; main menu uses the ready-to-interact PGC10 loop.',
                 'Alternate main-menu background is available as home-alternate; automatic background alternation is not emulated.',
                 'Hidden scene navigation buttons retain their automatic-action metadata; client must follow them without a visible overlay.'])
for name,value in [('raiders.menu-map.json',mapping),('raiders.annotations.json',annotations)]:
    (root/'examples'/name).write_text(json.dumps(value,ensure_ascii=True,indent=2)+'\n',encoding='utf-8')
print(f'Reviewed {len(screens)} screens, {sum(len(s["buttons"]) for s in screens.values())} actions and {len(labels)} chapters.')
