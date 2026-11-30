import collections
import csv
import glob
import json
import os
import re
import statistics
import sys

IDLE = 'FocusLossIdle'
ROOT = os.path.join(os.environ['USERPROFILE'], 'AppData', 'LocalLow', 'Ludeon Studios', 'RimWorld by Ludeon Studios', 'PerformanceHelper')


def latest_session():
    dirs = [d for d in glob.glob(os.path.join(ROOT, '*')) if os.path.isdir(d)]
    return max(dirs, key=os.path.getmtime)


def num(value):
    try:
        return float(value)
    except (TypeError, ValueError):
        return 0.0


def main():
    session = sys.argv[1] if len(sys.argv) > 1 else latest_session()
    out = [f'# Performance Helper session {os.path.basename(session)}', '']

    perf_path = os.path.join(session, 'perf.csv')
    if os.path.exists(perf_path):
        rows = list(csv.DictReader(open(perf_path, encoding='utf-8')))
        out += ['## Throughput', '', '| speed | windows | TPS median | target | reached | FPS median | frame p99 median ms |', '|---|---:|---:|---:|---:|---:|---:|']
        by_speed = collections.defaultdict(list)
        for r in rows:
            if r['speed'] != 'Paused' and num(r['tps_target']) > 0:
                by_speed[r['speed']].append(r)
        for speed, rs in by_speed.items():
            tps = statistics.median(num(r['tps']) for r in rs)
            target = statistics.median(num(r['tps_target']) for r in rs)
            out.append(f"| {speed} | {len(rs)} | {tps:.0f} | {target:.0f} | {100 * tps / target:.0f}% | "
                       f"{statistics.median(num(r['fps']) for r in rs):.0f} | {statistics.median(num(r['frame_p99_ms']) for r in rs):.1f} |")
        hitches = [r for r in rows if num(r['frame_max_ms']) >= 100]
        out += ['', f'Windows with a frame over 100 ms: {len(hitches)} of {len(rows)}; over 1 s: {sum(num(r["frame_max_ms"]) >= 1000 for r in rows)}.', '']
        last = rows[-1] if rows else {}
        out += [f"Colony at end: {last.get('pawns_spawned', '?')} pawns spawned, {last.get('things', '?')} things, {last.get('colonists', '?')} colonists, "
                f"heap {last.get('heap_mb', '?')} MB.", '']

    top_path = os.path.join(session, 'top.csv')
    if os.path.exists(top_path):
        rows = list(csv.DictReader(open(top_path, encoding='utf-8')))
        windows = {r['window_start']: num(r['frames']) for r in rows}
        frames = sum(windows.values()) or 1
        by_label, by_mod = collections.Counter(), collections.Counter()
        label_mod = {}
        rows = [r for r in rows if r['label'] != IDLE]
        for r in rows:
            by_label[r['label']] += num(r['self_ms'])
            by_mod[r['mod']] += num(r['self_ms'])
            label_mod[r['label']] = r['mod']
        out += ['## Main-thread self time by mod (instrumented methods, top 40 per minute)', '', '| mod | ms per frame | total s |', '|---|---:|---:|']
        out += [f'| {m} | {v / frames:.3f} | {v / 1000:.1f} |' for m, v in by_mod.most_common(25)]
        out += ['', '## Top methods by self time', '', '| method | mod | ms per frame | total s |', '|---|---|---:|---:|']
        out += [f'| `{k[:110]}` | {label_mod[k]} | {v / frames:.3f} | {v / 1000:.1f} |' for k, v in by_label.most_common(40)]
        out.append('')

    spikes_path = os.path.join(session, 'spikes.jsonl')
    if os.path.exists(spikes_path):
        spikes = [json.loads(line) for line in open(spikes_path, encoding='utf-8') if line.strip()]
        for s in spikes:
            s.setdefault('idleMs', sum(t['selfMs'] for t in s['top'] if t['path'].split(' > ')[-1] == IDLE))
            s['top'] = [t for t in s['top'] if t['path'].split(' > ')[-1] != IDLE]
        spikes = [s for s in spikes if s['ms'] - s['idleMs'] >= 50]
        out += [f'## Slow frames ({len(spikes)} over 50 ms busy, unfocused idle excluded)', '']
        culprits = collections.Counter()
        culprit_ms = collections.Counter()
        for s in spikes:
            if s['top']:
                leaf = s['top'][0]['path'].split(' > ')[-1]
                culprits[leaf] += 1
                culprit_ms[leaf] += s['ms']
        out += ['| biggest self cost in the frame | frames | total ms |', '|---|---:|---:|']
        out += [f'| `{k[:110]}` | {v} | {culprit_ms[k]:.0f} |' for k, v in culprits.most_common(20)]
        out += ['', '### Worst 10 frames', '']
        for s in sorted(spikes, key=lambda x: -x['ms'])[:10]:
            pauses = s.get('pauses', [])
            gc = f" in {len(pauses)} pauses, longest {max(p['ms'] for p in pauses):.1f} ms gen{max(pauses, key=lambda p: p['ms'])['gen']}" if pauses else ''
            out.append(f"- **{s['ms']:.0f} ms** at {s['time']} (tick {s['tick']}), GC {s['pauseMs']:.0f} ms{gc}, alloc {s['allocKB'] / 1024:.0f} MB")
            for a in sorted(s.get('allocTypes', []), key=lambda a: -a['kb'])[:3]:
                if a['kb'] >= 1024:
                    out.append(f"  - alloc {a['kb'] / 1024:.0f} MB in {a['count']} x `{re.sub(r', [^,\[\]]+, Version=[^\]]+', '', a['type'])[:100]}`")
            for t in s['top'][:5]:
                out.append(f"  - {t['selfMs']:.1f} ms self, {t['calls']} calls: `{t['path'][-160:]}`")
        out.append('')

    report = os.path.join(session, 'report.md')
    with open(report, 'w', encoding='utf-8') as f:
        f.write('\n'.join(out) + '\n')
    print(report)


if __name__ == '__main__':
    main()
