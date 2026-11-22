"""Write a compact CSV and report from completed filter timing runs."""
import csv
import json
import sys
from pathlib import Path

root = Path(sys.argv[1]).resolve()
rows = []
for path in sorted(root.glob('*/benchmark.json')):
    d = json.loads(path.read_text())
    segments = d['segments']
    gaps = [b['seconds'] - a['seconds'] for a, b in zip(segments, segments[1:])]
    durations = [float(line[8:].rstrip(',')) for line in (path.parent / 'index.m3u8').read_text().splitlines() if line.startswith('#EXTINF:')]
    lead = []
    coverage = 0
    for segment, duration in zip(segments, durations):
        if segment['seconds'] > d['readySeconds']:
            lead.append(coverage - (segment['seconds'] - d['readySeconds']))
        coverage += duration
    rows.append(dict(run=path.parent.name, speed=round(d['speed'], 3), startup_seconds=round(d['readySeconds'], 3),
                     max_segment_gap_seconds=round(max(gaps), 3), modeled_min_lead_seconds=round(min(lead), 3),
                     elapsed_seconds=round(d['elapsed'], 3), media_seconds=round(d['media'], 3), frames=d['frames']))
with (root / 'measurements.csv').open('w', newline='') as f:
    writer = csv.DictWriter(f, fieldnames=rows[0].keys())
    writer.writeheader(); writer.writerows(rows)
table = '\n'.join(f"{r['run']:44} {r['speed']:6.3f}x {r['startup_seconds']:7.3f}s {r['max_segment_gap_seconds']:8.3f}s {r['modeled_min_lead_seconds']:8.3f}s" for r in rows)
report = f'''DVD filter performance experiment — 2026-11-22

Findings
720-line rendering roughly doubles unrestricted throughput on this machine.
1080-line rendering already has comfortable processing headroom (2.48–2.65x).
The current input pacing produces long gaps despite that headroom. Changing
to 1.25x reading / 2x catch-up barely improves 1080-line delivery on this sample.
The diagnostic without subtitle processing cuts the worst 1080-line gap from
22.59s to 1.74s, strongly implicating pacing interactions with sparse subtitle
timestamps. This is a diagnosis, not a proposal to remove subtitles.

Setup
Windows, NVIDIA GeForce GTX 1660 Ti, driver 610.60, bundled FFmpeg
n9.0.2-57-gd838f9f9ae. Production Slang transport and h264_nvenc encoder.
Robot title 4, PGC position 1020.233s (about 17:00), captured once from the ISO.
120.454 seconds output, 3610 frames at 30000/1001, 4:3 aspect ratio.
1440x1080 versus 960x720. CPU bwdif/scaling/subtitle overlay, RGBA pipes,
Slang rendering, NVENC p4/VBR target and maximum 8 Mbps, stereo AAC 192 kbps.
Identical source, palette, forced-only subpicture stream and audio in all main runs.
Runs were sequential; the user confirmed playback was stopped.
The 30-second MP4s are remuxed from unrestricted runs without another encode.

Modes
unrestricted: no FFmpeg input read-rate cap; measures complete pipeline capacity.
current: 1x reading, 1x catch-up, 8-second initial burst.
faster: 1.25x reading, 2x catch-up, same initial burst.
no-subpictures: diagnostic-only faster run, subtitle decoding/overlay omitted.

Run                                           Speed  Startup  Max gap  Min lead
{table}

Interpretation
Speed is finished media duration divided by elapsed pipeline time, including
startup and final draining. Paced averages include bursts and are not GPU capacity.
Startup means three completed HLS segments, not Roku screen-on time.
Segments are sampled every 50 ms; maximum gap is between successive publications.
Min lead models a viewer starting when three segments exist and then consuming
one media second per wall-clock second. Negative values predict starvation under
that assumption; this is not measured Roku buffering. No network/player is modeled.

Video comparisons
Robot-newpixie-1080p-30s.mp4
Robot-newpixie-720p-30s.mp4
Robot-pvm-grille-1080p-30s.mp4
Robot-pvm-grille-720p-30s.mp4
All four passed FFmpeg decoding validation. All main timing runs emitted the same
3610 frames. TV viewing is still needed to judge scanlines, masks, glow, and lip sync.

Recommendation
Do not ship the 1.25x setting alone as the fix for 1080-line buffering.
Keep 1080 available: measured processing capacity does not require a downgrade.
Use the TV comparisons to decide whether 720 is an acceptable lower-cost option.
Next, design bounded production pacing around playable video/client progress,
preserving subtitle behavior, instead of relying on sparse subtitle timestamps
to regulate DVD input. Target a modest buffer and preserve pause, checkpoint,
filter replacement, and rolling-HLS retention semantics.

Evidence and limits
Per-run config.json, benchmark.json, run.log and HLS files remain beside this report.
measurements.csv contains machine-readable results. Production defaults and the
installed plugin were not changed; optional benchmark parameters default to the
existing 1080-line / 1x behavior. No distribution package was rebuilt.
Single sample and one timed pass per main configuration; no statistical confidence
interval, Synology measurement, injected disk stall, or live Roku playback test.
Input was captured locally to isolate processing; ISO disk contention is excluded.
FFmpeg's upstream pacing implementation chooses the slowest input timestamp,
consistent with the DVD-subtitle lag messages and diagnostic result:
https://ffmpeg.org/doxygen/trunk/ffmpeg__demux_8c_source.html
The upstream source is supporting context, not proof of the exact bundled build.
'''
(root / 'REPORT.txt').write_text(report, encoding='utf-8')
print(table)
print(root / 'REPORT.txt')
