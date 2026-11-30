import json
import os
import sys

sys.path.insert(0, os.path.dirname(__file__))
import analyze

session, needle = sys.argv[1], sys.argv[2]
data = json.load(open(analyze.trace_path(session), encoding='utf-8'))
frames = [f['name'] for f in data['shared']['frames']]
main = next(p for p in data['profiles'] if any('RimWorldWaylith.Program.Main' in frames[e['frame']] for e in p['events'][:200] if e['type'] == 'O'))

variants = {}
for stack, dt in analyze.walk(main, frames):
    if stack[-1] != 'CPU_TIME':
        continue
    in_tick = any(m in f for f in stack for m in analyze.TICK_MARKERS)
    hit = next((f for f in stack if needle in f), None)
    key = None
    if hit:
        key = 'patched' if '_Patch' in hit or 'dynamicClass' in hit or 'DynamicMethods' in hit else 'original'
    for k in ([key] if key else []):
        v = variants.setdefault(k, {'method': 0.0})
        v['method'] += dt
    if in_tick:
        variants.setdefault('_tick', {'method': 0.0})['method'] += dt

segments = {}
current = None
tick_time = {'patched': 0.0, 'original': 0.0}
for stack, dt in analyze.walk(main, frames):
    if stack[-1] != 'CPU_TIME':
        continue
    hit = next((f for f in stack if needle in f), None)
    if hit:
        current = 'patched' if '_Patch' in hit or 'dynamicClass' in hit or 'DynamicMethods' in hit else 'original'
    if current and any(m in f for f in stack for m in analyze.TICK_MARKERS):
        tick_time[current] += dt

for k in ('patched', 'original'):
    m = variants.get(k, {'method': 0.0})['method']
    t = tick_time[k]
    print(f'{k:9}: method {m:8.0f} ms, tick time while active {t:8.0f} ms, share {100 * m / t if t else 0:5.2f}%')
