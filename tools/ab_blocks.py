import json
import math
import sys

for path in sys.argv[1:]:
    r = json.load(open(path, encoding='utf-8-sig'))
    ab = r['ab']
    blocks = ab['blocks']
    diffs, ratios = [], []
    for a, b in zip(blocks, blocks[1:]):
        if a['on'] == b['on'] or not a['ticks'] or not b['ticks']:
            continue
        off, on = (a, b) if not a['on'] else (b, a)
        off_ms, on_ms = off['tick_ms'] / off['ticks'], on['tick_ms'] / on['ticks']
        diffs.append(on_ms - off_ms)
        ratios.append(on_ms / off_ms)
    n = len(diffs)
    mean = sum(diffs) / n
    se = math.sqrt(sum((d - mean) ** 2 for d in diffs) / (n - 1) / n) if n > 1 else float('nan')
    print(f"{ab['id']}: off {ab['off']['tick_mean_ms']:.3f} ms/tick {ab['off']['tps']:.0f} tps, on {ab['on']['tick_mean_ms']:.3f} ms/tick {ab['on']['tps']:.0f} tps; "
          f"adjacent-block delta {mean:+.3f} +- {se:.3f} ms/tick over {n} pairs, median ratio {sorted(ratios)[n // 2]:.3f}")
    for variant in ('off', 'on'):
        for row in ab.get('profile_' + variant, []):
            if row['label'].startswith('Auto:'):
                print(f"  {variant:3} {row['label'][5:90]:90} {row['total_ms']:9.1f} ms total, {row['calls']:8} calls, {1000 * row['total_ms'] / max(row['calls'], 1):8.2f} us/call")
