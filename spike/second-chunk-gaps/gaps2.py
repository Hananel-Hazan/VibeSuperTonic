"""As gaps.py, with each policy's real playing time. today: chunks as rendered,
200 ms written after every chunk but the last. tight (listening file c): edge
silences trimmed to 150 ms a side at a mid-sentence cut and 250 ms a side at a
sentence boundary, nothing added; the first chunk's start and the last's end kept."""
import csv, sys, statistics as st
from collections import defaultdict
rows = defaultdict(list)
for r in csv.DictReader(open(sys.argv[1])):
    rows[(int(r['para']), r['cap'])].append({k: (float(v) if k not in ('cap',) else v) for k, v in r.items()})
def plays(ch, policy):
    out = []
    for k, c in enumerate(ch):
        P = c['play_ms']; last = k == len(ch) - 1
        if policy == 'today':
            out.append(P + (0 if last else 200)); continue
        mid_after = policy == 'tight' and k == 1 and c['cap'] == 'punct3' and len(ch) > 2
        mid_before = policy == 'tight' and k == 2 and c['cap'] == 'punct3'
        if k > 0: P -= max(0, c['lead_sil_ms'] - (150 if mid_before else 250))
        if not last: P -= max(0, c['trail_sil_ms'] - (150 if mid_after else 250))
        out.append(P)
    return out
def gaps(R, P):
    add = take = play_end = None; g = []
    for k in range(len(R)):
        if k == 0: add = take = R[0]; play_end = R[0] + P[0]; continue
        start = add; add = max(start + R[k], take); gap = max(0.0, add - play_end)
        if gap > 0: g.append((k, round(gap)))
        take = max(play_end, add); play_end = take + P[k]
    return g
for cap, policy in (('today', 'today'), ('punct3', 'today'), ('today', 'tight'), ('punct3', 'tight')):
    trans = 0; G = []
    for (p, c), ch in sorted(rows.items()):
        if c != cap: continue
        trans += len(ch) - 1
        G += [(p, k, ms) for k, ms in gaps([x['render_ms'] for x in ch], plays(ch, policy))]
    print(f"chunks {cap:7} silences {policy:6}: {len(G)} gaps in {trans}, largest {max([g[2] for g in G], default=0)} ms  {G}")
lead = [c['lead_sil_ms'] for ch in rows.values() for c in ch]; trail = [c['trail_sil_ms'] for ch in rows.values() for c in ch]
print(f"edge silence per chunk: start median {st.median(lead):.0f} ms, end median {st.median(trail):.0f} ms")
