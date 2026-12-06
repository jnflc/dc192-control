"""Parse 'G' edge dump lines from the bridge log and print timing statistics."""
import sys, collections
log = sys.argv[1]
ev = []  # (t_cycles, pin, level)
for ln in open(log, encoding="utf-8", errors="replace"):
    parts = ln.split(" ", 2)
    if len(parts) < 3 or parts[1] != "G":
        continue
    for tok in parts[2].split():
        if len(tok) != 9: continue
        code = int(tok[0], 16); t = int(tok[1:], 16)
        ev.append((t, code >> 1, code & 1))
# unwrap
out = []; off = 0; prev = None
for t, p, l in ev:
    if prev is not None and t < prev: off += 1 << 32
    prev = t; out.append((t + off, p, l))
ev = out
MHZ = 240.0
print("edges", len(ev), "duration ms", (ev[-1][0] - ev[0][0]) / MHZ / 1000)
for pin in (0, 1):
    e = [x for x in ev if x[1] == pin]
    d = [(e[i + 1][0] - e[i][0]) / MHZ for i in range(len(e) - 1)]
    hist = collections.Counter(round(x, 0) for x in d if x < 2000)
    print("pin", "D-" if pin == 0 else "D+", "edges", len(e))
    print("  shortest intervals us:", sorted(d)[:10])
    print("  histogram (us:count):", sorted(hist.items())[:40])
# relative timing D+ vs D-
pairs = []
dm = [x[0] for x in ev if x[1] == 0]; dp = [x[0] for x in ev if x[1] == 1]
for a, b in zip(dm[:2000], dp[:2000]):
    pairs.append((b - a) / MHZ)
print("D+ minus D- first 20 (us):", [round(x, 2) for x in pairs[:20]])
print("first 40 events:", [(round((t - ev[0][0]) / MHZ, 1), "D+" if p else "D-", l) for t, p, l in ev[:40]])
