#!/usr/bin/env python3
"""Linux verdict for the fakehid ELAN touchpad (ElanI2c.fs, elan_i2c driver).

Usage: elan_verdict.py --guest-log F --dmesg F --model-log F [--irq apic|gpio] [--json OUT]

Checks (all must pass):
  lpss        idma64 probed (intel-lpss bound the controller)
  i2c-client  the ACPI ELAN0634 I2C child is bound to elan_i2c (not i2c_hid)
  probe       dmesg "Elan Touchpad: Module ID: 0x0074, Firmware: 0x0003,
              Sample: 0x0005, IAP: 0x0001"
  input       "Elan Touchpad" evdev node, vendor 04f3, POINTER+BUTTONPAD,
              ABS_MT X 0..3200 Y 0..2198 res 35, 5 slots
  irq         the ELAN0634 interrupt fired through the expected irqchip
  resume      an s2idle suspend/resume cycle ran: the driver put the pad in
              low power (POWER off; SLEEP if the I2C client is a wakeup
              source) and brought it back (power on / reset / absolute
              mode / wake), with no elan_i2c errors
  dmesg       no elan_i2c / i2c-designware / intel-lpss / idma64 errors, no
              splats, no ACPI errors
  model       no HWLINT, model PASS line
  gestures    every scripted frame was sent, and evdev reproduces each one
              (active contacts and positions, BTN_LEFT, BTN_TOUCH) in order,
              with the device's frame pacing
"""
import argparse
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from verdict import evdev_frames, parse_contacts, read, stick_events  # noqa: E402

BAD = [
    (r"i2c_designware.*(timed out|timeout|error|lost arbitration|abort|terminated early|spurious|controller active|Unknown Synopsys|unsupported|too old)", "i2c-designware error"),
    (r"elan_i2c.*(fail|error|invalid|unexpected|cannot|wrong|over max|not a supported)", "elan_i2c error"),
    (r"i2c_hid", "i2c-hid touched the ELAN device"),
    (r"(intel-lpss|intel_lpss).*(fail|error|Failed)", "intel-lpss error"),
    (r"idma64.*(fail|error)", "idma64 error"),
    (r"(pinctrl|INTC1055|gpio).*(fail|error|cannot be used as IRQ|not owned|Failed)", "pinctrl/gpio error"),
    (r"irq \d+: nobody cared|Disabling IRQ #", "irq storm"),
    (r"WARNING:|BUG:|Oops|Call Trace|general protection", "kernel splat"),
    (r"ACPI (BIOS )?Error|ACPI Exception", "ACPI error"),
    (r"PM: .*(failed|error)", "PM error"),
]
MINE = re.compile(r"pinctrl|INTC1055|gpio|i2c.designware|i2c_dw|elan|ELAN|intel.lpss|idma64|TPD0|SA8|PM:")


def parse_frames(model):
    script, sent = [], []
    for line in model.splitlines():
        m = re.search(r"script frame n=(\d+) t_ms=([\d.]+) gesture=(\S+) contacts=(\S*) btn=(\d)", line)
        if m:
            script.append(dict(n=int(m.group(1)), t=float(m.group(2)), g=m.group(3), c=parse_contacts(m.group(4)), btn=int(m.group(5))))
            continue
        m = re.search(r"frame n=(\d+) t_ns=(\d+) gesture=(\S+) mode=abs contacts=(\S*) btn=(\d)", line)
        if m:
            sent.append(dict(n=int(m.group(1)), t=int(m.group(2)) / 1e9, g=m.group(3), c=parse_contacts(m.group(4)), btn=int(m.group(5))))
    return script, sent


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--guest-log", required=True)
    ap.add_argument("--dmesg", required=True)
    ap.add_argument("--model-log", required=True)
    ap.add_argument("--irq", choices=("apic", "gpio"), default="apic")
    ap.add_argument("--json")
    a = ap.parse_args()
    guest, dmesg, model = read(a.guest_log), read(a.dmesg), read(a.model_log)
    runs = model.split("host ext size=")
    if len(runs) > 2:
        model = "host ext size=" + runs[-1]
    checks = []

    def check(name, ok, detail):
        checks.append(dict(name=name, ok=bool(ok), detail=detail))

    lp = "Found Intel integrated DMA 64-bit" in dmesg
    check("lpss", lp, "idma64 probed" if lp else "no idma64 probe line")
    cl = re.findall(r"\[fakehid\] i2c (i2c-[A-Z0-9]+:\d+) name=(\S+) driver=(\S*) wakeup=(\S*)", guest)
    el = [c for c in cl if c[0].startswith("i2c-ELAN") and c[2] == "elan_i2c"]
    check("i2c-client", el, "; ".join("%s(%s)->%s wakeup=%s" % c for c in cl) or "no I2C clients")
    pm = re.search(r"Elan Touchpad: Module ID: (0x[0-9a-f]+), Firmware: (0x[0-9a-f]+), Sample: (0x[0-9a-f]+), IAP: (0x[0-9a-f]+)", dmesg)
    want = ("0x0074", "0x0003", "0x0005", "0x0001")
    check("probe", pm and pm.groups() == want, pm.group(0) if pm else "no 'Elan Touchpad: Module ID' line")

    devs = re.findall(r'EVCAP dev (\S+) name="([^"]*)" .*?vendor=(\w+) product=(\w+) .*?props=(\S*) ev=', guest)
    tp = [d for d in devs if d[1] == "Elan Touchpad"]
    ok, detail = False, "no 'Elan Touchpad' evdev node"
    if tp:
        path, name, ven, prod, props = tp[0]
        absr = {int(c): (int(mn), int(mx), int(res)) for (p, c, mn, mx, res) in
                re.findall(r"EVCAP abs (\S+) code=(\d+) min=(-?\d+) max=(-?\d+) fuzz=\S+ flat=\S+ res=(\d+)", guest) if p == path}
        pr = set(int(x) for x in props.split(",") if x)
        bad = ["abs %d=%s want %s" % (c, absr.get(c), w) for c, w in
               {53: (0, 3200, 35), 54: (0, 2198, 35), 47: (0, 4, 0)}.items() if absr.get(c) != w]
        if ven != "04f3":
            bad.append("vendor %s want 04f3" % ven)
        if not {0, 2} <= pr:
            bad.append("props=%s want POINTER(0)+BUTTONPAD(2)" % sorted(pr))
        ok = not bad
        detail = '%s "%s" %s:%s props=%s X=%s Y=%s slots=%s%s' % (path, name, ven, prod, sorted(pr), absr.get(53), absr.get(54),
                                                               absr.get(47), ("; " + "; ".join(bad)) if bad else "")
    check("input", ok, detail)

    if "script stick " in model:
        expected = stick_events(model)
        actual = [(int(t), int(c), int(v)) for t, c, v in
                  re.findall(r"STICK E [\d.]+ (\d+) (\d+) (-?\d+)", guest) if t != "0"]
        stick = any(d[1] == "Elan TrackPoint" and d[2] == "04f3" and
                    {"0", "5"} <= set(d[4].split(",")) for d in devs)
        check("trackpoint", stick and actual == expected,
              f"{len(actual)} matching button edges and signed deltas" if stick and actual == expected
              else f"POINTING_STICK={stick} expected={expected} got={actual}")

    irq = None
    for line in guest.splitlines():
        m = re.match(r"\s*(\d+):((?:\s+\d+)+)\s+(.*)$", line)
        if m and "ELAN0634" in m.group(3):
            irq = (int(m.group(1)), sum(int(x) for x in m.group(2).split()), m.group(3).strip())
    chip = "intel-gpio" if a.irq == "gpio" else "IO-APIC"
    check("irq", irq and chip in irq[2] and irq[1] > 0,
          ("%s: irq %d count %d [%s]" % ((a.irq,) + irq)) if irq else "no ELAN0634 line in /proc/interrupts")

    # suspend/resume: guest ran it; the model saw low power then the re-init
    sus = re.search(r"\[fakehid\] suspend done rc=(\d+)", guest)
    ev = [m.group(1) for m in re.finditer(r"elan@[0-9a-f]+: ((?:power (?:off|on)|sleep|wake|reset|mode)[^\n]*)", model)]
    wake = el[0][3] == "enabled" if el else False
    low = "sleep" if wake else "power off"
    idx = next((i for i, e in enumerate(ev) if e == low), None)
    after = ev[idx + 1:] if idx is not None else []
    back = idx is not None and any(e == "reset" for e in after) and any(e.startswith("mode") and "absolute=1" in e for e in after) \
        and (wake or "power on" in after)
    errs = [l for l in dmesg.splitlines() if re.search(r"elan_i2c.*(resum|suspend|power)", l) and re.search(r"fail|error", l)]
    check("resume", sus and sus.group(1) == "0" and back and not errs,
          "guest rc=%s wakeup=%s; device: %s%s" % (sus.group(1) if sus else "none", "enabled" if wake else "no",
                                                 " > ".join(ev) or "no power/mode events",
                                         ("; " + " | ".join(errs[:2])) if errs else ""))

    hits = []
    for line in dmesg.splitlines():
        for pat, what in BAD:
            if what == "kernel splat" and not MINE.search(line):
                continue
            if re.search(pat, line):
                hits.append("%s: %s" % (what, line.strip()))
                break
    check("dmesg", dmesg and not hits, ("%d lines clean" % len(dmesg.splitlines())) if not hits else " | ".join(hits[:6]))

    lint = [l for l in model.splitlines() if "HWLINT" in l]
    passed = None
    for passed in re.finditer(r"\[fakehid\] (PASS|FAIL) (.*)", model):
        pass
    check("model", not lint and passed and passed.group(1) == "PASS",
          (passed.group(0) if passed else "no PASS/FAIL line") + ("; " + " | ".join(lint[:4]) if lint else ""))

    script, sent = parse_frames(model)
    evf = evdev_frames(guest)
    gest = {}
    if not script:
        check("gestures", False, "no gesture script in model log")
    else:
        problems = []
        if len(sent) != len(script):
            problems.append("device sent %d of %d scripted frames" % (len(sent), len(script)))
        for s, f in zip(script, sent):
            if s["c"] != f["c"] or s["btn"] != f["btn"]:
                problems.append("frame %d sent %s btn=%d, script %s btn=%d" % (s["n"], f["c"], f["btn"], s["c"], s["btn"]))
                break
        if len(evf) != len(sent):
            problems.append("evdev has %d frames for %d sent reports" % (len(evf), len(sent)))
        mism, dts = 0, []
        for i, (f, e) in enumerate(zip(sent, evf)):
            want = sorted((x, y) for (_, tip, x, y) in f["c"] if tip)
            if e["active"] != want or e["left"] != f["btn"] or e["touch"] != (1 if want else 0):
                mism += 1
                if mism <= 3:
                    problems.append("frame %d (%s): evdev active=%s left=%d touch=%d, device sent %s btn=%d" %
                                    (f["n"], f["g"], e["active"], e["left"], e["touch"], want, f["btn"]))
            if i > 0:
                dts.append(abs((e["t"] - evf[i - 1]["t"]) - (f["t"] - sent[i - 1]["t"])))
            g = gest.setdefault(f["g"], dict(frames=0, max_contacts=0))
            g["frames"] += 1
            g["max_contacts"] = max(g["max_contacts"], len(e["active"]))
        jitter = max(dts) * 1000 if dts else 0.0
        if jitter > 4.0:
            problems.append("frame pacing differs from the device by up to %.2f ms" % jitter)
        check("gestures", not problems,
              ("%d frames, %d gestures reproduced exactly; pacing jitter max %.2f ms" % (len(evf), len(gest), jitter))
              if not problems else "; ".join(problems))

    width = max(len(c["name"]) for c in checks)
    for c in checks:
        print("%-*s  %s  %s" % (width, c["name"], "PASS" if c["ok"] else "FAIL", c["detail"]))
    for name, g in gest.items():
        print("  gesture %-10s frames=%-3d contacts<=%d" % (name, g["frames"], g["max_contacts"]))
    ok = all(c["ok"] for c in checks)
    print("VERDICT: %s" % ("PASS" if ok else "FAIL"))
    if a.json:
        with open(a.json, "w") as fo:
            json.dump(dict(pass_=ok, checks=checks, gestures=gest), fo, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
