"""Focused native-host lifecycle check; writes only isolated artifacts."""
import json, pathlib, subprocess, threading, queue, time, sys
repo = pathlib.Path(__file__).resolve().parents[2]
button = int(sys.argv[2]) if len(sys.argv) > 2 else 1
out = repo / ('artifacts/native-host-check-' + str(button))
out.mkdir(parents=True, exist_ok=True)
host = repo / 'src/Starfin.Dvd.NativeHost/bin/Release/net10.0/Starfin.Dvd.NativeHost.exe'
config = out / 'host.json'
config.write_text(json.dumps(dict(iso=sys.argv[1], ffmpeg=str(repo/'tools/ffmpeg/win-x64/ffmpeg.exe'), output=str(out))))
events = queue.Queue()
trace = []
errors = open(out/'host.log', 'w')
p = subprocess.Popen([str(host), str(config)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=errors, text=True)
def read():
    for line in p.stdout:
        try: events.put(json.loads(line))
        except Exception: events.put(dict(state='failed', error='invalid protocol: '+line))
threading.Thread(target=read, daemon=True).start()
def send(**command):
    p.stdin.write(json.dumps(command)+'\n'); p.stdin.flush()
def until(state, timeout=90):
    deadline=time.monotonic()+timeout
    while time.monotonic()<deadline:
        event=events.get(timeout=max(.1,deadline-time.monotonic()))
        trace.append(event)
        print(json.dumps(event)[:300], flush=True)
        assert event.get('state')!='failed', event
        if event.get('state')==state: return event
    raise AssertionError('timeout '+state)
try:
    send(action='start')
    for _ in range(30):
        menu=events.get(timeout=90); trace.append(menu)
        print(json.dumps(menu)[:200],flush=True)
        assert menu.get('state')!='failed',menu
        if menu.get('state')=='menu':break
        if menu.get('state')=='awaitingCompletion':send(action='complete',playbackId=menu['playbackId'])
    else:raise AssertionError('startup did not reach menu')
    assert menu['menu']['Sector']==419
    send(action='button',button=button)
    prepared=until('preparingPlayback')
    assert prepared['title']==11
    assert prepared['audio']==(1 if button==3 else 0)
    playback=prepared['playbackId']
    until('playing')
    send(action='pause')
    time.sleep(1)
    send(action='resume')
    until('awaitingCompletion')
    time.sleep(1)
    assert events.empty(), 'advanced without client completion'
    playlist=out/playback.replace('-','')/'index.m3u8'
    assert '#EXT-X-ENDLIST' in playlist.read_text()
    send(action='complete',playbackId=playback)
    following=until('preparingPlayback')
    assert following['title']==12 and following['playbackId']!=playback
    # Fast Play contains repeated button-bearing NAV packets inside title video.
    # They must remain in one unit, not turn into half-second player restarts.
    fast_play=following['playbackId']
    finished=until('awaitingCompletion')
    assert finished['playbackId']==fast_play
    playlist=out/fast_play.replace('-','')/'index.m3u8'
    durations=[float(line.split(':',1)[1].split(',')[0]) for line in playlist.read_text().splitlines() if line.startswith('#EXTINF:')]
    assert sum(durations)>10, durations
    assert '#EXT-X-ENDLIST' in playlist.read_text()
    time.sleep(1)
    assert events.empty(), 'Fast Play advanced without client completion'
    send(action='complete',playbackId=fast_play)
    next_title=until('preparingPlayback')
    if button==1: assert next_title['title']==38, next_title
    assert next_title['playbackId']!=fast_play
    print('PASS: continuous Fast Play duration='+str(sum(durations))+'; following title='+str(next_title['title']),flush=True)
    send(action='menu')
    # Authored menu request may itself play an intro; acknowledge completed units.
    for _ in range(10):
        event=events.get(timeout=90); trace.append(event)
        assert event.get('state')!='failed',event
        if event.get('state')=='menu': break
        if event.get('state')=='awaitingCompletion': send(action='complete',playbackId=event['playbackId'])
    else: raise AssertionError('menu did not arrive')
    assert event['menu']['Vts']==1
    send(action='stop'); until('stopped')
    print('PASS: native stream, pause, completion barrier, continuation, menu request, stop',flush=True)
finally:
    p.stdin.close()
    try:p.wait(timeout=10)
    except subprocess.TimeoutExpired:p.kill();p.wait()
    errors.close()
    (out/'trace.json').write_text(json.dumps(trace,indent=2))
