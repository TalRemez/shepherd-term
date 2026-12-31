"""Splits end-to-end echo latency into phases.

  python bench/perf/screen-latency/phases.py <e2e-trace> <frame-trace> [qpc-frequency]

e2e-trace (ScreenLatency STERM_E2E_TRACE): "sent screen" per sample (raw QPC).
frame-trace (app STERM_FRAME_TRACE): "change built drawn" per drawn frame (raw QPC).
For each sample: the first frame whose change is after the send.
"""
import statistics
import sys

e2e = [tuple(map(int, l.split())) for l in open(sys.argv[1]) if l.strip()]
frames = sorted(tuple(map(int, l.split())) for l in open(sys.argv[2]) if l.strip() and not l.startswith("0 "))
freq = int(sys.argv[3]) if len(sys.argv) > 3 else 10_000_000
ms = lambda a, b: (b - a) * 1000.0 / freq

phases = {"send->output parsed": [], "parsed->built": [], "built->drawn": [], "drawn->screen": [], "total": []}
for sent, screen in e2e:
    f = next((f for f in frames if f[0] >= sent), None)
    if f is None or f[2] > screen:
        continue
    change, built, drawn = f
    phases["send->output parsed"].append(ms(sent, change))
    phases["parsed->built"].append(ms(change, built))
    phases["built->drawn"].append(ms(built, drawn))
    phases["drawn->screen"].append(ms(drawn, screen))
    phases["total"].append(ms(sent, screen))

for name, xs in phases.items():
    if xs:
        xs.sort()
        print(f"{name:22} median {statistics.median(xs):6.1f} ms  p10 {xs[len(xs)//10]:6.1f}  p90 {xs[int(len(xs)*0.9)]:6.1f}  (n={len(xs)})")
