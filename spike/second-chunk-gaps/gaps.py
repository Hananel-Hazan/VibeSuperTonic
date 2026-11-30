"""Gaps from per-chunk render and play times, under the session's queue of one
(SpeechSession.cs:507): the renderer adds chunk k only once the player has taken
k-1, and the player takes k when k-1 has finished playing. Ignores the sound
device's own buffer, so it slightly over-counts short gaps."""
import csv, sys, statistics as st
from collections import defaultdict
rows = defaultdict(list)
for r in csv.DictReader(open(sys.argv[1])):
    rows[(int(r['para']), r['cap'])].append((float(r['render_ms']), float(r['play_ms']), int(r['chars'])))
by_cap = defaultdict(lambda: dict(trans=0, gaps=[], first=[], rtf=[], sec=[], n=0))
for (p, cap), ch in sorted(rows.items()):
    s = by_cap[cap]; s['n'] += 1
    add = take = play_end = None
    for k, (R, P, chars) in enumerate(ch):
        s['rtf'].append(R / P)
        if k == 0:
            add = R; take = R; play_end = R + P; s['first'].append(R); continue
        if k == 1: s['sec'].append(chars)
        start = add                      # renderer starts k after adding k-1
        add = max(start + R, take)       # may wait for the player to take k-1
        gap = max(0.0, add - play_end)
        s['trans'] += 1
        if gap > 0: s['gaps'].append((p, k, round(gap)))
        take = max(play_end, add); play_end = take + P
print(f"{'cap':>8} {'paras':>5} {'trans':>5} {'gaps':>4} {'>50ms':>5} {'max ms':>7} {'2nd chunk chars (median)':>24} {'RTF median':>10}")
for cap, s in sorted(by_cap.items(), key=lambda kv: ['today','sent2','clause2','clause3','punct3'].index(kv[0])):
    g = [x[2] for x in s['gaps']]
    print(f"{cap:>8} {s['n']:>5} {s['trans']:>5} {len(g):>4} {sum(x>50 for x in g):>5} {max(g, default=0):>7} {st.median(s['sec']) if s['sec'] else 0:>24} {st.median(s['rtf']):>10.2f}")
for cap, s in sorted(by_cap.items(), key=lambda kv: ['today','sent2','clause2','clause3','punct3'].index(kv[0])):
    if s['gaps']: print(f"cap {cap}: gaps (para, chunk, ms) {s['gaps']}")
