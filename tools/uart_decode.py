"""Software-UART decode of the D+ line from an edge dump (idle high)."""
import sys
log, bit_us = sys.argv[1], float(sys.argv[2]) if len(sys.argv) > 2 else 26.667
nbits = int(sys.argv[3]) if len(sys.argv) > 3 else 8
parity = sys.argv[4] if len(sys.argv) > 4 else "N"
out_path = sys.argv[5] if len(sys.argv) > 5 else None
ev = []
for ln in open(log, encoding="utf-8", errors="replace"):
    parts = ln.split(" ", 2)
    if len(parts) < 3 or parts[1] != "G": continue
    for tok in parts[2].split():
        if len(tok) != 9: continue
        code = int(tok[0], 16); t = int(tok[1:], 16)
        if code >> 1 == 1: ev.append((t, code & 1))
off = 0; prev = None; e2 = []
for t, l in ev:
    if prev is not None and t < prev: off += 1 << 32
    prev = t; e2.append(((t + off) / 240.0, l))
ev = e2
# level reconstruction: level after edge i = alternate (ISR level reads can lag); assume first edge is falling (idle high)
times = [t for t, _ in ev]
def level_at(t, idx):
    # idx = number of edges <= t ; even -> high (idle), odd -> low
    return 1 if idx % 2 == 0 else 0
import bisect
data = []; errors = 0; i = 0
while i < len(times):
    t0 = times[i]  # assumed falling edge = start bit
    if bisect.bisect_right(times, t0) % 2 == 0:  # this edge results in high -> not a start edge
        i += 1; continue
    bits = []
    for b in range(nbits + (1 if parity != "N" else 0) + 1):  # data + parity + stop
        ts = t0 + bit_us * (1.5 + b)
        bits.append(level_at(ts, bisect.bisect_right(times, ts)))
    val = sum(bit << k for k, bit in enumerate(bits[:nbits]))
    stop = bits[-1]
    if parity != "N":
        p = bits[nbits]; ones = sum(bits[:nbits]) + p
        if (parity == "E" and ones % 2) or (parity == "O" and ones % 2 == 0): errors += 1
    if stop != 1: errors += 1
    data.append(val)
    tend = t0 + bit_us * (nbits + (1 if parity != "N" else 0) + 1.0)
    i = bisect.bisect_left(times, tend - bit_us * 0.4)
print(f"bytes={len(data)} framing/parity errors={errors}")
print(" ".join(f"{b:02x}" for b in data[:256]))
if out_path: open(out_path, "wb").write(bytes(data))
