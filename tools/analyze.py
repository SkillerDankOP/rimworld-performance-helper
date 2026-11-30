import collections
import csv
import glob
import json
import os
import re
import sys

FRAMEWORK = re.compile(r'^(System|Microsoft|mscorlib|netstandard|Waylith|Brutal|RimWorld$|UnityStubs|0Harmony|MonoMod|\?|CPU_TIME|UNMANAGED_CODE_TIME|Process64|Thread|Threads|\(Non-Activities\))', re.I)
PSEUDO = {'CPU_TIME', 'UNMANAGED_CODE_TIME'}
IDLE_MARKERS = ('ThrottleToTargetFrameRate',)
TICK_MARKERS = ('Verse.TickManager.DoSingleTick', 'Verse.TickManager.TickManagerUpdate')
WORKSHOP = r'C:\Program Files (x86)\Steam\steamapps\workshop\content\294100'
LOCAL_MODS = r'C:\Program Files (x86)\Steam\steamapps\common\RimWorld\Mods'


def assembly_of(frame):
    return frame.split('!', 1)[0] if '!' in frame else frame


def mod_map(modsconfig):
    active = set()
    if modsconfig and os.path.exists(modsconfig):
        text = open(modsconfig, encoding='utf-8').read()
        block = re.search(r'<activeMods>(.*?)</activeMods>', text, re.S)
        active = {x.strip().lower() for x in re.findall(r'<li>([^<]+)</li>', block.group(1) if block else '')}
    owners = {'Assembly-CSharp': 'RimWorld (core)'}
    for root in (WORKSHOP, LOCAL_MODS):
        if not os.path.isdir(root):
            continue
        for mod in os.listdir(root):
            about = os.path.join(root, mod, 'About', 'About.xml')
            try:
                xml = open(about, encoding='utf-8', errors='replace').read()
            except OSError:
                continue
            pid = re.search(r'<packageId>\s*([^<]+?)\s*</packageId>', xml, re.I)
            name = re.search(r'<name>([^<]*)', xml)
            if active and (not pid or pid.group(1).lower() not in active):
                continue
            for dp, _, files in os.walk(os.path.join(root, mod)):
                if os.path.basename(dp).lower() != 'assemblies':
                    continue
                for f in files:
                    if f.lower().endswith('.dll'):
                        owners.setdefault(f[:-4], name.group(1) if name else mod)
    return owners


def trace_path(session):
    if os.path.isfile(session):
        return session
    path = os.path.join(session, 'trace.speedscope.json')
    return path if os.path.exists(path) else sorted(glob.glob(os.path.join(session, '*.speedscope.json')))[-1]


def walk(profile, frames):
    stack, last = [], profile['startValue']
    for ev in profile['events']:
        at = ev['at']
        if stack and at > last:
            yield stack, at - last
        last = at
        if ev['type'] == 'O':
            stack.append(frames[ev['frame']])
        elif stack:
            stack.pop()


def owner(stack):
    for f in reversed(stack):
        a = assembly_of(f)
        if not FRAMEWORK.match(a):
            return f
    return stack[-1] if stack else '?'


def main():
    session = sys.argv[1]
    top = int(sys.argv[2]) if len(sys.argv) > 2 else 40
    data = json.load(open(trace_path(session), encoding='utf-8'))
    frames = [f['name'] for f in data['shared']['frames']]
    session = os.path.dirname(trace_path(session))
    mods = mod_map(sys.argv[3] if len(sys.argv) > 3 else os.path.join(session, 'ModsConfig.xml'))

    threads = []
    for p in data['profiles']:
        cpu = sum(dt for st, dt in walk(p, frames) if st[-1] == 'CPU_TIME')
        has_main = any('RimWorldWaylith.Program.Main' in frames[e['frame']] for e in p['events'][:200] if e['type'] == 'O')
        threads.append((cpu, p['name'], has_main, p))
    threads.sort(key=lambda t: -t[0])
    main_thread = next((t for t in threads if t[2]), threads[0])
    span = main_thread[3]['endValue'] - main_thread[3]['startValue']

    by_mod, by_owner, incl, tick_incl, native = (collections.Counter() for _ in range(5))
    total = tick = native_total = idle = 0.0
    for stack, dt in walk(main_thread[3], frames):
        if any(m in f for f in stack[-6:] for m in IDLE_MARKERS):
            idle += dt
            continue
        if stack[-1] == 'UNMANAGED_CODE_TIME':
            native_total += dt
            native[stack[-2] if len(stack) > 1 else '?'] += dt
            continue
        if stack[-1] != 'CPU_TIME':
            continue
        total += dt
        o = owner(stack)
        by_owner[o] += dt
        by_mod[mods.get(assembly_of(o), assembly_of(o))] += dt
        in_tick = any(m in f for f in stack for m in TICK_MARKERS)
        tick += dt if in_tick else 0
        for f in set(stack):
            if f not in PSEUDO:
                incl[f] += dt
                if in_tick:
                    tick_incl[f] += dt

    out = [f'# Profile: {os.path.basename(session)}', '',
           f'Main thread: {main_thread[1]}, wall {span / 1000:.1f} s: managed {total / 1000:.1f} s '
           f'({100 * total / span:.0f}%, of which ticking {100 * tick / max(total, 1):.0f}%), '
           f'native {native_total / 1000:.1f} s ({100 * native_total / span:.0f}%, render submission and waits), '
           f'frame-limiter idle {idle / 1000:.1f} s ({100 * idle / span:.0f}%).', '',
           'Percentages in the tables are of main-thread managed time.', '',
           '## Threads by managed CPU', '', '| thread | managed s |', '|---|---:|']
    out += [f'| {name}{" (main)" if t is main_thread else ""} | {cpu / 1000:.1f} |' for t in threads[:8] for cpu, name, _, _ in [t]]

    def table(title, counter, n, denom):
        rows = [f'## {title}', '', '| % main CPU | ms | where |', '|---:|---:|---|']
        rows += [f'| {100 * v / denom:.1f} | {v:.0f} | `{k[:140]}` |' for k, v in counter.most_common(n)]
        return rows + ['']

    out += [''] + table('Main-thread CPU by owning mod', by_mod, top, total)
    out += table('Main-thread CPU by owning method (first non-framework frame from the leaf)', by_owner, top, total)
    tick_only = collections.Counter({k: v for k, v in tick_incl.items() if not FRAMEWORK.match(assembly_of(k)) and 0.005 * tick < v < 0.995 * tick})
    out += table('Inclusive time inside the tick (methods between 0.5% and 99.5% of tick time)', tick_only, top, total)
    out += table('Main-thread native time by calling frame (% of native time)', native, 15, max(native_total, 1))

    counters = os.path.join(session, 'counters.csv')
    if os.path.exists(counters):
        series = collections.defaultdict(list)
        with open(counters, encoding='utf-8', errors='replace') as f:
            for row in csv.DictReader(f):
                name = row.get('Counter Name', '')
                try:
                    series[name].append(float(row.get('Mean/Increment', 'nan')))
                except ValueError:
                    pass
        out += ['## Runtime counters (mean over session)', '', '| counter | mean | max |', '|---|---:|---:|']
        for name in sorted(series):
            v = [x for x in series[name] if x == x]
            if v and any(k in name for k in ('gc.', 'allocated', 'working_set', 'cpu.time', 'jit.compiled_methods', 'lock_contentions', 'heap.size')):
                out.append(f'| {name} | {sum(v) / len(v):,.3f} | {max(v):,.3f} |')

    report = os.path.join(session, 'report.md')
    with open(report, 'w', encoding='utf-8') as f:
        f.write('\n'.join(out) + '\n')
    print('\n'.join(out[:12]))
    print('report:', report)


if __name__ == '__main__':
    main()
