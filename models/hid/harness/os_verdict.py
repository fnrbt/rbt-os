#!/usr/bin/env python3
"""OS-mode verdict for the fakehid touchpad: the fsc OS driver
(drivers/input/{lpss_i2c,i2c_hid,elan_i2c}.fs and services/input/touchpad.fs) must bring the touchpad up and
every frame the device sent must come out of the OS input rings as an
[INPUT] line with the same contacts (id:tip:x:y, report order) and button.

--pad ptp (default): the I2C-HID Precision Touchpad ([TPD] lines).
--pad elan: the ELAN touchpad on its native protocol ([ELAN] lines; contact
ids are the pad's finger slots, lifts at the last position).

--family spt|cnp|adl: also check the LPSS PCI ID, the timing the OS programmed
and, with --irq gpio, the PCH GPIO controller family and pin.

--nack-input: the model NACKed one input read; require exactly that fault in
the model log and in the driver's counters (otherwise aborts must be 0).

Usage: os_verdict.py SERIAL_LOG MODEL_LOG [--pad ptp|elan] [--nack-input] [--json OUT]
                     [--family spt|cnp|adl] [--irq apic|gpio]
"""
import argparse
import json
import re
import sys

sys.path.insert(0, __import__("os").path.dirname(__file__))
from verdict import FAMILIES, model_family, nack_fault, parse_contacts, parse_frames, read, stick_events  # noqa: E402

# lpssTimingFor in drivers/input/lpss_i2c.fs (the SPT LCNT is one above Linux's)
OS_TIMING = {"spt": (105, 192, 28), "cnp": (191, 345, 50), "adl": (117, 212, 28)}
OS_GPIO_FAMILY = {"adl": 0, "spt": 1, "cnp": 2}  # gpioFam* in drivers/platform/pch_gpio.fs


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("serial")
    ap.add_argument("model")
    ap.add_argument("--json")
    ap.add_argument("--pad", choices=("ptp", "elan"), default="ptp")
    ap.add_argument("--nack-input", action="store_true")
    ap.add_argument("--family", choices=sorted(FAMILIES))
    ap.add_argument("--irq", choices=("apic", "gpio"), default="apic")
    a = ap.parse_args()
    serial, model = read(a.serial), read(a.model)
    full_model = model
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
    pad_tag = "ELAN" if a.pad == "elan" else "TPD"
    registered = re.search(rf"\[{pad_tag}\] [^\n]*(touchpad registered as input device ([1-9]\d*)\b.*)", serial)
    device = int(registered.group(2)) if registered else None
    if a.pad == "elan":
        rs = re.search(r"\[ELAN\] reset: (.*)", serial)
        ds = re.search(r"\[ELAN\] descriptors: (.*)", serial)
        ids = re.search(r"\[ELAN\] (Module ID: .*)", serial)
        geo = re.search(r"\[ELAN\] geometry: (.*)", serial)
        reg = re.search(r"\[ELAN\] absolute mode=(.*)", serial)
        ok = (rs and "ack=ok" in rs.group(1) and "irq=0" not in rs.group(1) and ds and "device=ok vendor=04f3" in ds.group(1)
              and " read" in ds.group(1) and ids and ids.group(1).startswith("Module ID: 0x0074 Firmware: 0x0003 Sample: 0x0005 IAP: 0x0001")
              and geo and "x-max=3200 y-max=2198" in geo.group(1) and "res=35" in geo.group(1) and reg and reg.group(1).startswith("0 wake=0")
              and registered)
        check("elan", ok, " | ".join(m.group(1) for m in (rs, ds, ids, geo, reg) if m) or "no [ELAN] lines")
    else:
        hd = re.search(r"\[TPD\] (HID descriptor .*)", serial)
        rs = re.search(r"\[TPD\] reset: (.*)", serial)
        rl = re.search(r"\[TPD\] report: (.*)", serial)
        ok = hd and rs and "sentinel=ok" in rs.group(1) and "irq=0" not in rs.group(1) and rl and registered
        check("hid", ok, " | ".join(m.group(1) for m in (hd, rs, rl, registered) if m) or "no [TPD] HID lines")
    irq = re.search(r"\[TPD\] irq: (.*)", serial)
    check("irq", irq and "routed" in irq.group(1) and "NOT" not in irq.group(1), irq.group(1) if irq else "no [TPD] irq line")
    if a.family:
        fam = FAMILIES[a.family]
        ok, detail = model_family(a.family, full_model, OS_TIMING[a.family])
        pci = re.search(r"\[I2C\] LPSS 8086:([0-9A-Fa-f]{4})\b", serial)
        ok = ok and pci and int(pci.group(1), 16) == fam["pci"]
        detail += "; OS id=%s" % (pci.group(1) if pci else "none")
        if a.irq == "gpio":
            gpio = re.search(r"\[GPIO\] ACPI: controller=1 family=(\d+) windows=(\d+) .*\bpin=(\d+)", serial)
            want = (OS_GPIO_FAMILY[a.family], fam["windows"], fam["pin"])
            ok = (ok and gpio and tuple(map(int, gpio.groups())) == want
                  and irq and "PCH GPIO controller" in irq.group(1))
            detail += "; " + (gpio.group(0) if gpio else "no [GPIO] controller line")
        check("family", ok, detail)
        # The OS falls back to the first LPSS controller when the ACPI one is
        # unresolved, so a bad ctrl-devfn (decimal) still binds: compare it with
        # the function actually bound (bus:slot in hex).
        cd = re.search(r"\bctrl-devfn=(-?\d+)", acpi.group(1)) if acpi else None
        bdf = re.search(r"\[I2C\] LPSS 8086:[0-9A-Fa-f]{4} at ([0-9A-Fa-f]{2}):([0-9A-Fa-f]{2})\.([0-7]) bar-hi=", serial)
        got_devfn = int(cd.group(1)) if cd else None
        want_devfn = int(bdf.group(2), 16) << 3 | int(bdf.group(3)) if bdf else None
        check("ctrl-devfn", cd and bdf and got_devfn > 0 and got_devfn == want_devfn,
              "ACPI ctrl-devfn=%s; bound LPSS %s" % (
                  got_devfn if cd else "none",
                  "%s:%s.%s devfn=%d" % (*bdf.groups(), want_devfn) if bdf else "none (no [I2C] LPSS ... at BDF line)"))
    lint = [l for l in model.splitlines() if "HWLINT" in l]
    passed = None
    # fakehid's own end line, or the fakefch model's (same fakehid devices inside)
    for passed in re.finditer(r"(?:\[fakehid\]|fakefch:) (PASS|FAIL) (.*)", model):
        pass
    check("model", not lint and passed and passed.group(1) == "PASS",
          (passed.group(0) if passed else "no PASS/FAIL line (model still running?)") + ("; " + " | ".join(lint[:4]) if lint else ""))

    script, sent = parse_frames(model)
    got = [dict(dev=int(m.group(1)), c=parse_contacts(m.group(2)), btn=int(m.group(3)))
           for m in re.finditer(r"\[INPUT\] dev=(\d+) n=\d+ contacts=(\S*) btn=(\d)", serial)]
    problems = []
    if not script:
        problems.append("no gesture script in model log")
    if [f["n"] for f in sent] != [f["n"] for f in script]:
        problems.append("sent reports do not match scripted frame sequence (%d sent, %d scripted)" % (len(sent), len(script)))
    ndrop = model.count("queue full, dropped report bytes=")
    if ndrop:
        problems.append("device queue dropped %d reports" % ndrop)
    foreign = sorted({g["dev"] for g in got if g["dev"] != device})
    if foreign:
        problems.append("touchpad monitor logged other input devices: %s (touchpad: %s)" % (foreign, device))
    if len(got) != len(sent):
        problems.append("OS logged %d input frames for %d sent reports" % (len(got), len(sent)))
    mism = 0
    for f, g in zip(sent, got):
        if f["c"] != g["c"] or f["btn"] != g["btn"]:
            mism += 1
            if mism <= 3:
                problems.append("frame %d (%s): OS %s btn=%d, device %s btn=%d" % (f["n"], f["g"], g["c"], g["btn"], f["c"], f["btn"]))
    gest = sorted(set(f["g"] for f in sent), key=lambda s: int(s.split("#")[1]) if "#" in s else 0)
    check("gestures", not problems, ("%d frames (%s) delivered through the OS input queue exactly" % (len(got), ", ".join(gest)))
          if not problems else "; ".join(problems))
    if "script stick " in model:
        expected = stick_events(model)
        actual = [(1, 272 + int(code), int(val)) if kind == "btn" else (2, int(code), int(val))
                  for kind, code, val in re.findall(r"\[PTR\] (btn|rel) dev=7 code=(\d+) value=(-?\d+)", serial)]
        check("trackpoint", actual == expected,
              f"{len(actual)} matching button edges and signed deltas" if actual == expected
              else f"expected={expected} got={actual}")
    st = re.search(rf"\[{pad_tag}\] status: (.*)", serial)
    if a.nack_input:
        check("nack", *nack_fault(model))
        counters = dict(re.findall(r"(\S+)=(\d+)", st.group(1))) if st else {}
        want = {"aborts": "1", "input-errors": "1", "timeouts": "0", "dropped": "0"}
        driver_ok = all(counters.get(k) == v for k, v in want.items())
    else:
        driver_ok = st and " aborts=0 " in st.group(1) + " " and "timeouts=0" in st.group(1) and "dropped=0" in st.group(1)
    check("driver", driver_ok,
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
