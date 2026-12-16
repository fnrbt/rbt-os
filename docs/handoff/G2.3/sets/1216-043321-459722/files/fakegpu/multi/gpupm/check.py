#!/usr/bin/env python3
"""gpupm check: the [g2] lines of fakegpu/multi/gpupm/guest.sh (DMC, DC states, PSR, runtime PM).
   check.py GUEST_LOG [psr1|psr2|none|auto] [QEMU_STDERR_LOG]"""
import re, sys
txt = open(sys.argv[1], errors="replace").read()
expect_psr = sys.argv[2] if len(sys.argv) > 2 else "auto"   # psr1|psr2|none|auto
g = [l[5:] for l in txt.splitlines() if l.startswith("[g2] ")]
res = []
def check(name, ok, detail=""):
    res.append((name, ok, detail))
def line(prefix):
    return next((l for l in g if l.startswith(prefix)), None)
def dc(tag):
    l = line("dc %s:" % tag)
    m = l and re.search(r"DC3 -> DC5 count: (\d+) DC5 -> DC6 count: (\d+)", l)
    return (int(m.group(1)), int(m.group(2))) if m else None
check("dmc fw loaded", "fw loaded: yes" in g)
v = line("version:")
check("dmc version", bool(v), v or "")
t0, t2 = dc("t0"), dc("t2")
psr = line("psr idle:") or ""
if expect_psr == "auto":
    expect_psr = "psr2" if "DEEP_SLEEP" in psr or "SLEEP" in psr and "SRD" not in psr else ("psr1" if "SRD" in psr else "none")
if expect_psr != "none":
    check("DC6 entered while idle (PSR)", bool(t0 and t2 and t2[1] > 0), "t0=%s t2=%s" % (t0, t2))
if expect_psr == "psr2":
    check("PSR2 deep sleep when idle", "DEEP_SLEEP" in psr, psr)
    check("PSR2 deep sleep after re-flip", "DEEP_SLEEP" in (line("psr final:") or ""), line("psr final:") or "")
elif expect_psr == "psr1":
    check("PSR1 active (SRDENT) when idle", "SRDENT" in psr, psr)
    check("PSR1 active after re-flip", "SRDENT" in (line("psr final:") or ""), line("psr final:") or "")
for tag in ("blanked", "blanked2"):
    l = line("rpm %s:" % tag) or ""
    check("runtime suspended (%s)" % tag, "status=suspended" in l, l)
for tag in ("unblanked", "unblanked2"):
    l = line("rpm %s:" % tag) or ""
    check("runtime resumed (%s)" % tag, "status=active" in l, l)
end = dc("end")
check("DC9 reset the DMC counters", bool(end and t2 and (end[0] < t2[0] or t2[0] == 0)), "t2=%s end=%s" % (t2, end))
# Display memory latencies: on parts that serve them over MMIO (MTL_LATENCY_*,
# display 14) the model logs what it served; i915_pri_wm_latency must show
# exactly that after i915's own sanitising (skl_watermark.c adjust_wm_latency:
# a 0 level disables the levels above it, levels made monotonic, +6 us read
# latency on every valid level when level 0 is 0).
model = open(sys.argv[3], errors="replace").read() if len(sys.argv) > 3 else ""
mw = re.search(r"i915 wm latency served \(us\): ([\d ]+)", model)
if mw:
    wm = [int(x) for x in mw.group(1).split()]
    for i in range(1, len(wm)):
        if wm[i] == 0:
            wm[i + 1:] = [0] * (len(wm) - i - 1)
            break
    for i in range(1, len(wm)):
        if wm[i] == 0:
            break
        wm[i] = max(wm[i], wm[i - 1])
    if wm[0] == 0:
        wm = [wm[0] + 6] + [v + 6 if v else 0 for v in wm[1:]]
    seen = [int(m.group(2)) for m in (re.match(r"WM(\d+) (\d+) \(", l) for l in g) if m]
    check("i915_pri_wm_latency = served latencies", seen == wm, "debugfs=%s expected=%s" % (seen, wm))
check("kms after resume", "flip=delivered" in (line("kms again:") or ""))
bad = [r for r in res if not r[1]]
for n, ok, d in res:
    print("%-4s %s %s" % ("ok" if ok else "FAIL", n, d))
print("G2CHECK: %s (%d/%d, psr=%s)" % ("PASS" if not bad else "FAIL", len(res) - len(bad), len(res), expect_psr))
sys.exit(1 if bad else 0)
