#!/usr/bin/env python3
"""Strict Linux verdict for the fakehid touchpad run.

Usage: verdict.py RUNDIR [--json OUT] [--guest-log FILE --dmesg FILE --model-log FILE]
                  [--family spt|cnp|adl]

Checks (all must pass):
  boot        guest init ran to the end, every insmod succeeded
  lpss        intel-lpss-pci bound the controller, idma64 probed
  i2c-client  the ACPI I2C child (PNP0C50) is bound to i2c_hid_acpi
  hid         hid-multitouch bound the HID device (I2C HID v1.00)
  input       a "<name> Touchpad" evdev node with INPUT_PROP_POINTER +
              BUTTONPAD and the descriptor's ABS_MT ranges/resolutions
  dmesg       no i2c-designware / i2c-hid / hid-multitouch / intel-lpss /
              idma64 errors or timeouts, no WARN/BUG/Oops/IRQ storms, no
              ACPI errors
  irq         the touchpad's interrupt fired through the expected irqchip (gpio:
              the family's controller and pin; adl without --family)
  family      (--family only) sysfs PCI driver and ID, the model's ID, and the
              DesignWare fast-mode timing Linux programmed
  model       no HWLINT findings from the device model, model PASS line
  gestures    every scripted frame was sent by the device, and the evdev
              stream reproduces each frame (active contacts and positions,
              BTN_LEFT) in order; frame pacing matches the device's
  nack        only with --nack-input: the model injected exactly one input
              address NACK and the controller aborted for it and nothing else
"""
import argparse
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from gen_ssdt import FAMILIES, fast_counts  # noqa: E402

BAD = [
    (r"i2c_designware.*(timed out|timeout|error|lost arbitration|abort|terminated early|spurious|controller active|Unknown Synopsys|unsupported|too old)", "i2c-designware error"),
    (r"i2c_dw_|i2c-designware", None),  # context only
    (r"i2c_hid(_acpi)?.*(failed|error|did not ack|incomplete|instead of|unexpected|weird|Could not register|doesn't have)", "i2c-hid error"),
    (r"hid-multitouch.*(failed|error|did not match|out of range)", "hid-multitouch error"),
    (r"(intel-lpss|intel_lpss).*(fail|error|Failed)", "intel-lpss error"),
    (r"idma64.*(fail|error)", "idma64 error"),
    (r"(pinctrl|INTC1055|INT34|gpio).*(fail|error|cannot be used as IRQ|not owned|Failed)", "pinctrl/gpio error"),
    (r"irq \d+: nobody cared|Disabling IRQ #", "irq storm"),
    (r"WARNING:|BUG:|Oops|Call Trace|general protection", "kernel splat"),
    (r"ACPI (BIOS )?Error|ACPI Exception", "ACPI error"),
]


def read(path):
    try:
        with open(path, errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def dmesg_of(serial):
    m = re.search(r"\[fakehid\] dmesg-begin\n(.*?)\[fakehid\] dmesg-end", serial, re.S)
    return m.group(1) if m else ""


def parse_frames(model_log):
    script, sent = [], []
    for line in model_log.splitlines():
        m = re.search(r"script frame n=(\d+) t_ms=([\d.]+) gesture=(\S+) contacts=(\S*) btn=(\d)", line)
        if m:
            script.append(dict(n=int(m.group(1)), t=float(m.group(2)), g=m.group(3),
                               c=parse_contacts(m.group(4)), btn=int(m.group(5))))
            continue
        m = re.search(r"frame n=(\d+) t_ns=(\d+) gesture=(\S+) mode=(?:ptp|abs) contacts=(\S*) btn=(\d)", line)
        if m:
            sent.append(dict(n=int(m.group(1)), t=int(m.group(2)) / 1e9, g=m.group(3),
                             c=parse_contacts(m.group(4)), btn=int(m.group(5))))
    return script, sent


def parse_contacts(s):
    out = []
    for part in filter(None, s.split(",")):
        i, tip, x, y = (int(v) for v in part.split(":"))
        out.append((i, tip, x, y))
    return out


def model_family(name, log, want):
    """The model's PCI ID and every DesignWare timing its last instance logged,
    against want = (HCNT, LCNT, SDA hold).  Returns (ok, detail)."""
    fam = FAMILIES[name]
    log = log.split("host ext size=")[-1]
    ids = set(re.findall(r"fakehid: LPSS I2C 8086:([0-9a-f]{4})", log))
    got = {tuple(map(int, t)) for t in
           re.findall(r"timing: clock=(\d+) hcnt=(\d+) lcnt=(\d+) hold=(\d+)", log)}
    exp = (int(fam["clk"] * 1e6), *want)
    return (ids == {"%04x" % fam["pci"]} and got == {exp},
            "%s: model id=%s timing=%s want %s" % (name, ",".join(sorted(ids)) or "none", sorted(got) or "none", exp))


def nack_fault(model):
    """--nack-input: (ok, detail); exactly one injected NACK and its one abort."""
    faults = model.count("fault: input address NACK")
    aborts = re.findall(r"dw-i2c: TX_ABRT[^\n]*", model)
    ok = (faults == 1 and len(aborts) == 1
          and re.match(r"dw-i2c: TX_ABRT src=0x1 addr=0x2c(?!\S)", aborts[0]))
    return bool(ok), "input address NACKs=%d (want 1), aborts=%d (want 1): %s" % (
        faults, len(aborts), " | ".join(aborts[:4]) or "none")


def stick_events(model):
    """Expected evdev edges and relative deltas, from the script, not the wire bytes."""
    held = 0
    events = []
    for dx, dy, buttons in re.findall(r"script stick n=\d+ dx=(-?\d+) dy=(-?\d+) buttons=(\d+)", model):
        buttons = int(buttons)
        for bit in range(3):
            if (buttons ^ held) & (1 << bit):
                events.append((1, 272 + bit, (buttons >> bit) & 1))
        held = buttons
        for code, delta in enumerate((int(dx), int(dy))):
            if delta:
                events.append((2, code, delta))
    return events


def evdev_frames(guest):
    """Replay the captured evdev stream; one state snapshot per SYN_REPORT."""
    frames = []
    slots = {}
    cur = 0
    keys = {}
    t = None
    for line in guest.splitlines():
        m = re.match(r"EVCAP E (\d+\.\d+) (\d+) (\d+) (-?\d+)", line)
        if not m:
            continue
        ts, typ, code, val = float(m.group(1)), int(m.group(2)), int(m.group(3)), int(m.group(4))
        t = ts
        if typ == 3:  # EV_ABS
            if code == 47:
                cur = val
            elif code == 57:
                slots.setdefault(cur, {})["tid"] = val
            elif code == 53:
                slots.setdefault(cur, {})["x"] = val
            elif code == 54:
                slots.setdefault(cur, {})["y"] = val
        elif typ == 1:  # EV_KEY
            keys[code] = val
        elif typ == 0 and code == 0:  # SYN_REPORT
            active = sorted((s.get("x"), s.get("y")) for s in slots.values() if s.get("tid", -1) >= 0)
            frames.append(dict(t=t, active=active, left=keys.get(272, 0), touch=keys.get(330, 0),
                               tools=[k for k in (325, 333, 334, 335, 328) if keys.get(k, 0)]))
    return frames


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--json")
    ap.add_argument("--guest-log", help="guest output (default RUNDIR/serial.log)")
    ap.add_argument("--dmesg", help="dmesg text (default: section of the serial log)")
    ap.add_argument("--model-log", help="default RUNDIR/model.log")
    ap.add_argument("--no-boot-check", action="store_true")
    ap.add_argument("--nack-input", action="store_true", help="the model ran with --nack-input: require exactly that fault")
    ap.add_argument("--family", choices=sorted(FAMILIES))
    a = ap.parse_args()
    fam = FAMILIES[a.family or "adl"]
    d = a.rundir
    guest = read(a.guest_log or os.path.join(d, "serial.log"))
    dmesg = read(a.dmesg) if a.dmesg else dmesg_of(guest)
    model = read(a.model_log or os.path.join(d, "model.log"))
    checks = []

    def check(name, ok, detail):
        checks.append(dict(name=name, ok=bool(ok), detail=detail))

    if not a.no_boot_check:
        fails = re.findall(r"\[fakehid\] insmod (\S+) FAILED", guest)
        check("boot", "[fakehid] guest done" in guest and not fails and dmesg,
              "init finished" if not fails else "insmod failed: " + ", ".join(fails))
        lp = re.search(r"\[fakehid\] lpss driver=(\S*)", guest)
        check("lpss", lp and lp.group(1) == "intel-lpss" and "Found Intel integrated DMA 64-bit" in dmesg,
              "driver=%s idma64=%s" % (lp.group(1) if lp else "?", "Found Intel integrated DMA 64-bit" in dmesg))
    else:
        lp_ok = "Found Intel integrated DMA 64-bit" in dmesg
        check("lpss", lp_ok, "idma64 probed" if lp_ok else "no idma64 probe line")

    cl = re.findall(r"i2c (i2c-[A-Z0-9]+:\d+) name=(\S+) driver=(\S*)", guest)
    hidcl = [c for c in cl if c[2] == "i2c_hid_acpi"]
    check("i2c-client", hidcl, "; ".join("%s(%s)->%s" % c for c in cl) or "no I2C clients")
    hidd = re.findall(r"\[fakehid\] hid (\S+) driver=(\S*)", guest)
    mt = re.search(r"hid-multitouch \S+: input,hidraw\d+: I2C HID v1\.00 \S+ \[([^\]]+)\] on (\S+)", dmesg)
    check("hid", any(dv == "hid-multitouch" for _, dv in hidd) and mt,
          ("%s on %s" % (mt.group(1), mt.group(2)) if mt else "no hid-multitouch line") +
          "; " + ", ".join("%s->%s" % h for h in hidd))

    devs = re.findall(r'EVCAP dev (\S+) name="([^"]*)" .*? props=(\S*) ev=', guest)
    tp = [dv for dv in devs if dv[1].endswith("Touchpad")]
    detail, ok = "no Touchpad evdev node", False
    if tp:
        path, name, props = tp[0]
        absr = {int(c): (int(mn), int(mx), int(res)) for (p, c, mn, mx, res) in
                re.findall(r"EVCAP abs (\S+) code=(\d+) min=(-?\d+) max=(-?\d+) fuzz=\S+ flat=\S+ res=(\d+)", guest)
                if p == path}
        pr = set(int(x) for x in props.split(",") if x)
        want = {53: (0, 1216, 12), 54: (0, 680, 12), 47: (0, 4, 0)}
        bad = ["abs %d=%s want %s" % (c, absr.get(c), w) for c, w in want.items() if absr.get(c) != w]
        if not {0, 2} <= pr:
            bad.append("props=%s want POINTER(0)+BUTTONPAD(2)" % sorted(pr))
        ok = not bad
        detail = '%s "%s" props=%s X=%s Y=%s slots=%s%s' % (path, name, sorted(pr), absr.get(53), absr.get(54),
                                                          absr.get(47), ("; " + "; ".join(bad)) if bad else "")
    check("input", ok, detail)

    # Interrupt path: which irqchip delivers the touchpad's interrupt, and did it fire.
    mode = re.search(r"irqmode=(apic|gpio)", guest)
    mode = mode.group(1) if mode else "apic"

    def irq_line(rx):
        for line in guest.splitlines():
            m = re.match(r"\s*(\d+):((?:\s+\d+)+)\s+(.*)$", line)
            if m and re.search(rx, m.group(3)):
                return int(m.group(1)), sum(int(x) for x in m.group(2).split()), m.group(3).strip()
        return None
    tp = irq_line(r"DLL075B")
    if mode == "gpio":
        ctl = irq_line(fam["gpio"])
        chips = re.findall(r"\[fakehid\] gpiochip (\S+) dev=(\S+)", guest)
        ok = (tp is not None and re.search(r"intel-gpio\s+%d\b" % fam["pin"], tp[2]) is not None and tp[1] > 0
              and ctl is not None and "IO-APIC" in ctl[2] and ctl[1] > 0 and any(d.startswith(fam["gpio"]) for _, d in chips))
        check("irq", ok, "gpio: touchpad %s; controller %s; gpiochips %s" % (
            ("irq %d count %d [%s]" % tp) if tp else "no /proc/interrupts line",
            ("irq %d count %d [%s]" % ctl) if ctl else "no %s line" % fam["gpio"], ",".join("%s@%s" % c for c in chips) or "none"))
    else:
        ok = tp is not None and "IO-APIC" in tp[2] and tp[1] > 0
        check("irq", ok, "apic: touchpad %s" % (("irq %d count %d [%s]" % tp) if tp else "no /proc/interrupts line"))

    hits = []
    mine = re.compile(r"pinctrl|INTC1055|INT34|gpio|i2c.designware|i2c_dw|i2c.hid|hid.multitouch|intel.lpss|idma64|DLL075B|TPD0|SA8")
    for line in dmesg.splitlines():
        for pat, what in BAD:
            if what == "kernel splat" and a.no_boot_check and not mine.search(line):
                continue  # shared multi-device boot: other devices' splats are kcheck's business
            if what and re.search(pat, line):
                hits.append("%s: %s" % (what, line.strip()))
                break
    check("dmesg", dmesg and not hits, ("%d lines clean" % len(dmesg.splitlines())) if not hits else " | ".join(hits[:6]))

    if a.family:
        pci = re.search(r"\[fakehid\] lpss driver=(\S*) runtime=\S* id=(\S+)", guest)
        ok, detail = model_family(a.family, model, fast_counts(fam["clk"], fam["hold_ns"]))
        check("family", ok and pci and pci.groups() == ("intel-lpss", "0x8086:0x%04x" % fam["pci"]),
              "%s; sysfs %s" % (detail, "driver=%s id=%s" % pci.groups() if pci else "no PCI id line"))
    runs = model.split("host ext size=")
    if len(runs) > 2:
        model = "host ext size=" + runs[-1]  # the log is per device instance; judge the last instance
    lint = [l for l in model.splitlines() if "HWLINT" in l]
    passed = None
    for passed in re.finditer(r"\[fakehid\] (PASS|FAIL) (.*)", model):
        pass
    check("model", not lint and passed and passed.group(1) == "PASS",
          (passed.group(0) if passed else "no PASS/FAIL line") + ("; " + " | ".join(lint[:4]) if lint else ""))

    if a.nack_input:
        check("nack", *nack_fault(model))

    script, sent = parse_frames(model)
    ev = evdev_frames(guest)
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
        if len(ev) != len(sent):
            problems.append("evdev has %d frames for %d sent reports" % (len(ev), len(sent)))
        mism = 0
        dts = []
        for i, (f, e) in enumerate(zip(sent, ev)):
            want = sorted((x, y) for (_, tip, x, y) in f["c"] if tip)
            if e["active"] != want or e["left"] != f["btn"] or e["touch"] != (1 if want else 0):
                mism += 1
                if mism <= 3:
                    problems.append("frame %d (%s): evdev active=%s left=%d touch=%d, device sent %s btn=%d" %
                                    (f["n"], f["g"], e["active"], e["left"], e["touch"], want, f["btn"]))
            if i > 0:
                dts.append(abs((e["t"] - ev[i - 1]["t"]) - (f["t"] - sent[i - 1]["t"])))
            g = gest.setdefault(f["g"], dict(frames=0, max_contacts=0, first=None, last=None, left=0))
            g["frames"] += 1
            g["max_contacts"] = max(g["max_contacts"], len(e["active"]))
            if e["active"]:
                g["first"] = g["first"] or e["active"]
                g["last"] = e["active"]
            g["left"] = max(g["left"], e["left"])
        jitter = max(dts) * 1000 if dts else 0.0
        if jitter > 4.0:
            problems.append("frame pacing differs from the device by up to %.2f ms" % jitter)
        check("gestures", not problems,
              ("%d frames, %d gestures reproduced exactly; pacing jitter max %.2f ms" % (len(ev), len(gest), jitter))
              if not problems else "; ".join(problems))

    width = max(len(c["name"]) for c in checks)
    for c in checks:
        print("%-*s  %s  %s" % (width, c["name"], "PASS" if c["ok"] else "FAIL", c["detail"]))
    for name, g in gest.items():
        print("  gesture %-10s frames=%-3d contacts<=%d left=%d first=%s last=%s" %
              (name, g["frames"], g["max_contacts"], g["left"], g["first"], g["last"]))
    ok = all(c["ok"] for c in checks)
    print("VERDICT: %s" % ("PASS" if ok else "FAIL"))
    if a.json:
        with open(a.json, "w") as f:
            json.dump(dict(pass_=ok, checks=checks, gestures=gest), f, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
