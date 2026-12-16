#!/usr/bin/env python3
"""OS-mode verdict for the fakehid touchpad: the fsc OS driver
(os/{lpss_i2c,i2c_hid,elan_i2c,touchpad}.fs) must bring the touchpad up and
every frame the device sent must come out of the OS input rings as an
[INPUT] line with the same contacts (id:tip:x:y, report order) and button.

--pad ptp (default): the I2C-HID Precision Touchpad ([TPD] lines).
--pad elan: the ELAN touchpad on its native protocol ([ELAN] lines; contact
ids are the pad's finger slots, lifts at the last position).

Usage: os_verdict.py SERIAL_LOG MODEL_LOG [--pad ptp|elan] [--json OUT]
"""
import argparse
import json
import re
import sys

sys.path.insert(0, __import__("os").path.dirname(__file__))
from verdict import parse_frames, read  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("serial")
    ap.add_argument("model")
    ap.add_argument("--json")
    ap.add_argument("--pad", choices=("ptp", "elan"), default="ptp")
    a = ap.parse_args()
    serial, model = read(a.serial), read(a.model)
    runs = model.split("host ext size=")
    if len(runs) > 2:
        model = "host ext size=" + runs[-1]
    checks = []

    def check(name, ok, detail):
        checks.append(dict(name=name, ok=bool(ok), detail=detail))

    acpi = re.search(r"\[TPD\] ACPI: (.*)", serial)
    want = "(ELAN protocol)" if a.pad == "elan" else "PNP0C50"
    check("discover", acpi and "i2c=0x" in acpi.group(1) and want in acpi.group(1), acpi.group(1) if acpi else "no [TPD] ACPI line")
    # the controller: Intel LPSS (PCI) or AMD AMDI0010 (ACPI platform device)
    i2c = re.search(r"\[I2C\] ((?:LPSS|AMD AMDI0010) .*)", serial)
    check("lpss", i2c, i2c.group(1) if i2c else "no [I2C] LPSS/AMD controller line: " +
          "; ".join(re.findall(r"\[I2C\] (.*)", serial)[:2]))
    if a.pad == "elan":
        rs = re.search(r"\[ELAN\] reset: (.*)", serial)
        ds = re.search(r"\[ELAN\] descriptors: (.*)", serial)
        ids = re.search(r"\[ELAN\] (Module ID: .*)", serial)
        geo = re.search(r"\[ELAN\] geometry: (.*)", serial)
        reg = re.search(r"\[ELAN\] absolute mode=(.*)", serial)
        ok = (rs and "ack=ok" in rs.group(1) and "irq=0" not in rs.group(1) and ds and "device=ok vendor=04f3" in ds.group(1)
              and " read" in ds.group(1) and ids and ids.group(1).startswith("Module ID: 0x0074 Firmware: 0x0003 Sample: 0x0005 IAP: 0x0001")
              and geo and "x-max=3200 y-max=2198" in geo.group(1) and "res=35" in geo.group(1) and reg and reg.group(1).startswith("0 wake=0"))
        check("elan", ok, " | ".join(m.group(1) for m in (rs, ds, ids, geo, reg) if m) or "no [ELAN] lines")
    else:
        hd = re.search(r"\[TPD\] (HID descriptor .*)", serial)
        rs = re.search(r"\[TPD\] reset: (.*)", serial)
        rl = re.search(r"\[TPD\] report: (.*)", serial)
        reg = re.search(r"\[TPD\] touchpad registered (.*)", serial)
        ok = hd and rs and "sentinel=ok" in rs.group(1) and "irq=0" not in rs.group(1) and rl and reg
        check("hid", ok, " | ".join(m.group(1) for m in (hd, rs, rl, reg) if m) or "no [TPD] HID lines")
    irq = re.search(r"\[TPD\] irq: (.*)", serial)
    check("irq", irq and "routed" in irq.group(1) and "NOT" not in irq.group(1), irq.group(1) if irq else "no [TPD] irq line")
    lint = [l for l in model.splitlines() if "HWLINT" in l]
    passed = None
    # fakehid's own end line, or the fakefch model's (same fakehid devices inside)
    for passed in re.finditer(r"(?:\[fakehid\]|fakefch:) (PASS|FAIL) (.*)", model):
        pass
    check("model", not lint and passed and passed.group(1) == "PASS",
          (passed.group(0) if passed else "no PASS/FAIL line (model still running?)") + ("; " + " | ".join(lint[:4]) if lint else ""))

    script, sent = parse_frames(model)
    got = [dict(c=[tuple(int(v) for v in p.split(":")) for p in filter(None, m.group(1).split(","))], btn=int(m.group(2)))
           for m in re.finditer(r"\[INPUT\] dev=\d+ n=\d+ contacts=(\S*) btn=(\d)", serial)]
    # reports the device dropped because the host read too slowly (queue
    # overflow) never reached the OS: judge the ones it transmitted
    dropped = set(re.findall(r"queue full, dropped report bytes=([0-9A-F]+)", model))
    bymodel = {m.group(1): m.group(2) for m in re.finditer(r"(?:ptp|elan): frame n=(\d+) .*? bytes=([0-9A-F]+)", model)}
    ndrop = sum(1 for n, b in bymodel.items() if b in dropped)
    sent_all = sent
    sent = [f for f in sent if bymodel.get(str(f["n"])) not in dropped]
    problems = []
    if not script:
        problems.append("no gesture script in model log")
    if len(sent_all) != len(script):
        problems.append("device sent %d of %d scripted frames" % (len(sent_all), len(script)))
    if len(got) != len(sent):
        problems.append("OS logged %d input frames for %d sent reports" % (len(got), len(sent)))
    mism = 0
    for f, g in zip(sent, got):
        if [tuple(c) for c in f["c"]] != g["c"] or f["btn"] != g["btn"]:
            mism += 1
            if mism <= 3:
                problems.append("frame %d (%s): OS %s btn=%d, device %s btn=%d" % (f["n"], f["g"], g["c"], g["btn"], f["c"], f["btn"]))
    gest = sorted(set(f["g"] for f in sent), key=lambda s: int(s.split("#")[1]) if "#" in s else 0)
    note = "" if not ndrop else "; %d reports dropped by the device (host read latency > queue depth)" % ndrop
    check("gestures", not problems, ("%d frames (%s) delivered through the OS input queue exactly%s" % (len(got), ", ".join(gest), note))
          if not problems else "; ".join(problems))
    st = re.search(r"\[%s\] status: (.*)" % ("ELAN" if a.pad == "elan" else "TPD"), serial)
    check("driver", st and " aborts=0 " in st.group(1) + " " and "timeouts=0" in st.group(1) and "dropped=0" in st.group(1),
          st.group(1) if st else "no status line (driver still running or crashed)")

    width = max(len(c["name"]) for c in checks)
    for c in checks:
        print("%-*s  %s  %s" % (width, c["name"], "PASS" if c["ok"] else "FAIL", c["detail"]))
    ok = all(c["ok"] for c in checks)
    print("VERDICT: %s" % ("PASS" if ok else "FAIL"))
    if a.json:
        with open(a.json, "w") as fo:
            json.dump(dict(pass_=ok, checks=checks), fo, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
