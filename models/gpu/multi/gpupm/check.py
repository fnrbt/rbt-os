#!/usr/bin/env python3
"""gpupm check: the [g2] lines of models/gpu/multi/gpupm/guest.sh (DMC, DC states, PSR, runtime PM).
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
model = open(sys.argv[3], errors="replace").read() if len(sys.argv) > 3 else ""
# Counters can advance several times before the guest reads debugfs after
# resume. Check both DC9 cycles from the transitions, not end < t2: KVM can
# have *more* DC6 entries during one resume than during the initial idle.
if len(sys.argv) > 3:
    cycles = model.rsplit("i915 dc enter DC9 ", 2)[1:]
    reset = len(cycles) == 2
    counts = []
    for cycle in cycles:
        _, exited, resumed = cycle.partition("i915 dc exit DC9")
        if not exited:
            reset = False
        counts = [(0, 0)]
        for level, dc5, dc6 in re.findall(r"i915 dc enter DC([56]) \(DC5 count (\d+), DC6 count (\d+)\)", resumed):
            prev5, prev6 = counts[-1]
            counts.append((int(dc5), int(dc6)))
            if counts[-1] != (prev5 + 1, prev6 + (level == "6")):
                reset = False
    final = dc("final")
    check("DC9 reset the DMC counters", reset and end in counts and final in counts and final >= end,
          "DC9 cycles=%d end=%s final=%s" % (len(cycles), end, final))
else:
    # Without a model trace only an observed decrease proves a reset.
    check("DC9 reset observed in debugfs", bool(end and t2 and end[0] < t2[0]),
          "t2=%s end=%s (supply QEMU_STDERR_LOG for transition counts)" % (t2, end))
# Compare i915's debugfs levels to the Punit's *raw* PCODE/MMIO data.
# skl_watermark.c adjust_wm_latency doubles DG2 values before sanitizing;
# WaWmMemoryReadLatency then adds 3 us on display 12/13, 6 us on MTL.
mw = re.search(r"i915 wm latency served \(us\): ([\d ]+) platform=([\w-]+)", model)
if len(sys.argv) > 3:
    check("Punit reported watermark latencies", mw is not None)
if mw:
    platform = mw.group(2)
    scale = 2 if platform == "dg2" else 1
    wm = [int(x) * scale for x in mw.group(1).split()]
    for i in range(1, len(wm)):
        if wm[i] == 0:
            wm[i + 1:] = [0] * (len(wm) - i - 1)
            break
    for i in range(1, len(wm)):
        if wm[i] == 0:
            break
        wm[i] = max(wm[i], wm[i - 1])
    if wm[0] == 0:
        offset = 6 if platform == "mtl" else 3
        wm = [offset] + [v + offset if v else 0 for v in wm[1:]]
    seen = [(int(m.group(1)), int(m.group(2))) for m in (re.match(r"WM(\d+) (\d+) \(", l) for l in g) if m]
    expected = list(enumerate(wm))
    check("i915_pri_wm_latency = served latencies", seen == expected, "debugfs=%s expected=%s" % (seen, expected))
check("kms after resume", "flip=delivered" in (line("kms again:") or ""))
bad = [r for r in res if not r[1]]
for n, ok, d in res:
    print("%-4s %s %s" % ("ok" if ok else "FAIL", n, d))
print("G2CHECK: %s (%d/%d, psr=%s)" % ("PASS" if not bad else "FAIL", len(res) - len(bad), len(res), expect_psr))
sys.exit(1 if bad else 0)
