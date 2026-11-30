import collections
import csv
import datetime
import json
import os
import sys

sys.path.insert(0, os.path.dirname(__file__))
import analyze

session, anchor_clock, anchor_offset_s = sys.argv[1], sys.argv[2], float(sys.argv[3])
threshold = float(sys.argv[4]) if len(sys.argv) > 4 else 250

data = json.load(open(os.path.join(session, 'trace.speedscope.json'), encoding='utf-8'))
frames = [f['name'] for f in data['shared']['frames']]
main = next(p for p in data['profiles'] if any('RimWorldWaylith.Program.Main' in frames[e['frame']] for e in p['events'][:200] if e['type'] == 'O'))
start = main['startValue']

def clock_to_ms(text):
    t = datetime.datetime.strptime(text, '%H:%M:%S')
    a = datetime.datetime.strptime(anchor_clock, '%H:%M:%S')
    return start + (anchor_offset_s + (t - a).total_seconds()) * 1000

self_mode = '--self' in sys.argv

rows = list(csv.DictReader(open(os.path.join(session, 'perf.csv'), encoding='utf-8')))
spikes = [r for r in rows if float(r['frame_max_ms']) >= threshold]
normal = [r for r in rows if float(r['frame_max_ms']) < 30 and r['speed'] != 'Paused']

def profile(lo, hi):
    c, t, last = collections.Counter(), 0.0, start
    stack = []
    for ev in main['events']:
        at = ev['at']
        if stack and at > last and lo <= last <= hi and not any(m in f for f in stack[-6:] for m in analyze.IDLE_MARKERS):
            if self_mode:
                c[analyze.owner(stack)] += at - last
            else:
                for f in set(stack):
                    if f not in analyze.PSEUDO and not analyze.FRAMEWORK.match(analyze.assembly_of(f)):
                        c[f] += at - last
            t += at - last
        last = at
        if ev['type'] == 'O':
            stack.append(frames[ev['frame']])
        elif stack:
            stack.pop()
    return c, t

base, base_t = collections.Counter(), 0.0
for r in normal[:12]:
    hi = clock_to_ms(r['time'])
    c, t = profile(hi - 5000, hi)
    base.update(c)
    base_t += t
for r in spikes:
    hi = clock_to_ms(r['time'])
    if hi < start or hi - 5000 > main['endValue']:
        continue
    c, t = profile(hi - 5000, hi)
    print(f"== {r['time']} max frame {r['frame_max_ms']} ms, busy {t:.0f} ms in window, alloc {r['alloc_mb_s']} MB/s, gc0 {r['gc0']}")
    excess = collections.Counter({k: v - base[k] * t / max(base_t, 1) for k, v in c.items()})
    for k, v in excess.most_common(8):
        if v > 50:
            print(f'   +{v:6.0f} ms  {k[:150]}')
