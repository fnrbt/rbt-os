#!/usr/bin/env python3
"""Strict verdict of the xHCI Linux oracle (run_oracle.sh).

Usage: oracle_verdict.py RUNDIR --kver VERSION [--tests "..."] [--json FILE]

Reads serial.log (guest result lines + raw dmesg) and model.log.  A missing
result is a failure; so is any warning or error of the USB stack in dmesg, any
HWLINT of the model, and any played audio frame the device saw damaged.
"""
import argparse
import json
import os
import re
import sys

# guest result lines each test must print
EXPECT = {"pci": {"pci": 1}, "probe": {"probe": 1}, "roothub": {"roothub": 1}, "enum": {"enum": 3},
          "irq": {"irq": 1}, "rw": {"rw": 2}, "audio": {"play": 2, "usbmon": 2, "capture": 2}, "hid": {"hid": 1}, "soak": {"soak": 1},
          "hotplug": {"hotplug": 2}, "reload": {"reload": 1}}
SPLAT = r"WARNING:|BUG:|Oops|Call Trace|general protection|Kernel panic|hung_task|soft lockup|rcu.*stall|nobody cared|Disabling IRQ"
USB = r"xhci|usb|hub \d|\bsd[a-z]?\b|scsi|uas|snd|hid"
TROUBLE = r"WARN|ERROR|[Tt]imed? ?out|died|not responding|not accepting|can't|cannot|unable|[Ff]ail|over-current|reset .*USB device|error"


def read_text(path):
    try:
        with open(path, "rb") as f:
            return f.read().decode("utf-8", "replace").replace("\r", "")
    except OSError:
        return ""


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--kver", required=True)
    ap.add_argument("--tests", default="pci probe roothub enum irq rw audio hid hotplug reload")
    ap.add_argument("--json")
    args = ap.parse_args()
    serial = read_text(os.path.join(args.rundir, "serial.log"))
    model = read_text(os.path.join(args.rundir, "model.log"))
    res = {}

    def check(name, ok, detail=""):
        res[name] = {"verdict": "PASS" if ok else "FAIL", "detail": detail}

    check("kernel", f"[xhci] start {args.kver}\n" in serial, args.kver)

    m = re.search(r"\[probe\] dmesg-begin\n(.*?)\[probe\] dmesg-end", serial, re.S)
    bad, n = [], 0
    for raw in (m.group(1) if m else "").splitlines():
        mm = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", raw)
        if not mm:
            continue
        n += 1
        lvl, msg = int(mm.group(1)) & 7, mm.group(2)
        if re.search(SPLAT, msg) or (re.search(USB, msg) and (lvl <= 3 or re.search(TROUBLE, msg))):
            bad.append(msg)
    check("dmesg", bool(m) and n > 100 and not bad, f"{len(bad)} lines: " + "; ".join(bad[:10]) if bad else f"{n} lines")

    seen = {}
    for g in re.finditer(r"^\[t\] (\S+) (OK|FAIL)(.*)$", serial, re.M):
        seen.setdefault(g.group(1), []).append((g.group(2), g.group(3).strip()))
    for test in args.tests.split():
        for name, count in EXPECT[test].items():
            got = seen.get(name, [])
            ok = len(got) == count and all(v == "OK" for v, _ in got)
            check(name, ok, " | ".join(d for _, d in got) or "no result line")
    others = [f"{k} {d}" for k, v in seen.items() for r, d in v if r == "FAIL" and k not in res]
    check("guest-finished", "done" in seen and not others, "; ".join(others))

    if "audio" in args.tests.split():
        # what the guest played, against what the device received
        want = [tuple(map(int, d.split()[:3])) for v, d in seen.get("play", []) if v == "OK"]
        got = [tuple(map(int, g)) for g in re.findall(
            r"uac2: playback seq \d+ if \d+ alt \d+ rate (\d+) bits (\d+) ch 2 frames (\d+) pattern ok (\d+) bad (\d+) .*? irregular (\d+) ", model)]
        ok = bool(want) and len(got) == len(want) and all(
            (rate, bits, okf, bad_, irr) == (w[1], w[2], w[0], 0, 0) for w, (rate, bits, _, okf, bad_, irr) in zip(want, got))
        check("play-at-device", ok, f"(rate, bits, frames, ok, bad, irregular) {got}")
        # every byte usbmon saw Linux submit was completed cleanly and reached the device
        mon = [tuple(map(int, re.findall(r"\d+", d))) for _, d in seen.get("usbmon", [])]
        dev = [frames * bits // 8 * 2 for _, bits, frames, *_ in got]
        ok = bool(mon) and all(len(x) == 7 and x[:3] == x[3:6] and x[6] == 0 for x in mon) and [x[2] for x in mon] == dev
        check("urbs-at-device", ok, f"submitted {[x[2] for x in mon]} bytes, device got {dev}")

    lint = [l for l in model.splitlines() if "HWLINT" in l]
    end = re.findall(r"\b(PASS|FAIL) (commands=.*)", model)
    check("model", not lint and bool(end) and end[-1][0] == "PASS",
          "; ".join(lint[:5]) or (end[-1][1] if end else "no summary line"))

    failed = [k for k, v in res.items() if v["verdict"] == "FAIL"]
    for k, v in res.items():
        print(f"{v['verdict']:4s} {k}" + (f" ({v['detail']})" if v["detail"] else ""))
    print(f"Summary: {len(res) - len(failed)} passed, {len(failed)} failed")
    if args.json:
        with open(args.json, "w", encoding="utf-8") as f:
            json.dump(res, f, indent=2)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
