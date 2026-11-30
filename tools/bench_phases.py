import json
import sys

top = 40
results = [json.load(open(path, encoding='utf-8-sig')) for path in sys.argv[1:]]
for path, r in zip(sys.argv[1:], results):
    startup = r.get('startup', {})
    print(f'== {path}')
    print(f"   perf constructor at {startup.get('perf_ctor_ms', 0) / 1000:.1f}s, main menu at {startup.get('main_menu_ms', 0) / 1000:.1f}s")
    print('   outermost phases:')
    for p in sorted((p for p in r.get('phases', []) if p['depth'] == 0 and p['ms'] >= 100), key=lambda p: p['start_ms']):
        print(f"     {p['start_ms'] / 1000:7.1f}s  {p['ms'] / 1000:6.2f}s  {p['label'][:100]}")
    print(f'   top {top} labels by total time:')
    for t in r.get('phase_totals', [])[:top]:
        print(f"     {t['ms'] / 1000:7.2f}s  x{t['count']:<5} {t['label'][:100]}")
