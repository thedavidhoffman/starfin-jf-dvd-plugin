"""Real-disc startup regression: no title-specific behavior is used in the helper.
Usage: python check_opening_menus.py <isolated catalog data directory>
"""
import json, pathlib, subprocess, threading, queue, time, sys

repo = pathlib.Path(__file__).resolve().parents[2]
catalog = json.loads((pathlib.Path(sys.argv[1]) / 'libraries.json').read_text(encoding='utf-8-sig'))
host = repo / 'src/Starfin.Dvd.NativeHost/bin/Release/net10.0/Starfin.Dvd.NativeHost.exe'
out = repo / 'artifacts/opening-menu-checks'
out.mkdir(parents=True, exist_ok=True)

def check(library, disc, button=None):
    directory = out / (disc['id'] + ('-' + str(button) if button else ''))
    directory.mkdir(exist_ok=True)
    config = directory / 'host.json'
    config.write_text(json.dumps(dict(iso=str(pathlib.Path(library['path']) / disc['relativePath']),
        ffmpeg=str(repo / 'tools/ffmpeg/win-x64/ffmpeg.exe'), output=str(directory))))
    events = queue.Queue()
    trace = []
    with (directory / 'stderr.log').open('w') as errors:
        process = subprocess.Popen([str(host), str(config)], stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=errors, text=True)
        def read():
            for line in process.stdout:
                events.put(json.loads(line))
        threading.Thread(target=read, daemon=True).start()
        def send(**command):
            process.stdin.write(json.dumps(command) + '\n'); process.stdin.flush()
        def event():
            value = events.get(timeout=30); trace.append(value)
            assert value.get('state') != 'failed', value
            return value
        started = time.monotonic()
        try:
            send(action='start')
            while True:
                value = event()
                assert value.get('state') not in ['preparingPlayback', 'playing', 'awaitingCompletion', 'still', 'stopped'], value
                if value.get('state') == 'menu': break
            menu = value['menu']
            if button:
                # Pinocchio's authored language menu must survive opening optimization.
                assert menu['Vts'] == 2 and menu['Sector'] == 419, menu
                assert len([b for b in menu['navigation']['Buttons'] if b['Group'] == 1]) == 3
                send(action='button', button=button)
                while True:
                    value = event()
                    if value.get('state') == 'preparingPlayback': break
                assert value['title'] == 11, value
                assert value['audio'] == (1 if button == 3 else 0), value
            print(f"PASS {disc['name']} button={button}: menu VTS {menu['Vts']} sector {menu['Sector']}, {time.monotonic()-started:.2f}s", flush=True)
            send(action='stop')
            while event().get('state') != 'stopped': pass
        finally:
            process.stdin.close()
            try: process.wait(timeout=10)
            except subprocess.TimeoutExpired: process.kill(); process.wait()
            (directory / 'trace.json').write_text(json.dumps(trace, indent=2))

for library in catalog['libraries']:
    for disc in library['discs']:
        if 'Pinocchio' in disc['name']:
            for button in (1, 2, 3): check(library, disc, button)
        else: check(library, disc)
