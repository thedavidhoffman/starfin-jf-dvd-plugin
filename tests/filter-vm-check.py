"""Explicit synthetic smoke ISO (menu movie -> title) and isolated output only."""
import json
import queue
import subprocess
import sys
import threading
import time
import uuid
from pathlib import Path

helper, ffmpeg, iso, folder = map(lambda p: Path(p).resolve(), sys.argv[1:])
folder.mkdir(parents=True, exist_ok=True)
config = folder / 'host.json'
config.write_text(json.dumps(dict(iso=str(iso), ffmpeg=str(ffmpeg), output=str(folder),
    checkpointEnabled=True, filterId='none', encoding=dict(Backend='nvenc', Enabled=True))))
events = queue.Queue()
with (folder / 'stderr.log').open('w') as errors, (folder / 'events.jsonl').open('w') as log:
    process = subprocess.Popen([str(helper), str(config)], stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=errors, text=True)
    def read():
        for line in process.stdout:
            log.write(line); log.flush()
            events.put(json.loads(line))
    threading.Thread(target=read, daemon=True).start()
    def send(**value):
        process.stdin.write(json.dumps(value) + '\n'); process.stdin.flush()
    def wait(predicate):
        deadline = time.monotonic() + 45
        while True:
            value = events.get(timeout=max(.1, deadline - time.monotonic()))
            assert value.get('state') != 'failed', value
            if predicate(value):
                return value
            if time.monotonic() >= deadline:
                raise TimeoutError(value)
    try:
        send(action='start', generation=1)
        # The fixture's noninteractive menu movie jumps to its title on completion.
        menu = wait(lambda v: v.get('state') == 'awaitingCompletion')
        send(action='complete', playbackId=menu['playbackId'], generation=2)
        title = wait(lambda v: v.get('state') == 'preparingPlayback')
        assert title['domain'] == 2, title
        ready = wait(lambda v: v.get('state') in ('playing', 'awaitingCompletion'))
        playback = ready['playbackId']
        send(action='pause', playbackId=playback, generation=2)
        for generation, selected in [(2, 'grain'), (3, 'mono'), (4, 'none')]:
            send(action='setFilter', requestId=str(uuid.uuid4()), filterId=selected,
                 playbackId=playback, positionSeconds=1000, generation=generation)
            rejected = wait(lambda v: v.get('signal') == 'filterResult')
            assert not rejected['accepted'] and rejected['reason'] == 'filter-checkpoint-unavailable', rejected
            send(action='setFilter', requestId=str(uuid.uuid4()), filterId=selected,
                 playbackId=playback, positionSeconds=2, generation=generation)
            result = wait(lambda v: v.get('signal') == 'filterResult')
            assert result['accepted'] and result['restart'], result
            replacement = wait(lambda v: v.get('state') == 'preparingPlayback' and v.get('generation') == generation + 1)
            assert replacement['filterId'] == selected, replacement
            for key in ('title', 'audio', 'subpictureStream', 'forcedSubpicturesOnly', 'hasMenuCheckpoint'):
                assert replacement.get(key) == title.get(key), (key, title, replacement)
            ready = wait(lambda v: v.get('state') in ('playing', 'awaitingCompletion')
                         and v.get('generation') == generation + 1)
            assert ready['paused'] and ready['playbackId'] != playback, ready
            playback = ready['playbackId']
        print('PASS native VM None -> grain -> mono -> None: checkpoint restoration, stream selections and pause preserved')
    finally:
        process.stdin.close()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill(); process.wait()
