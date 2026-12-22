#!/usr/bin/env python3
"""Strict verdict for a fakehid Linux oracle run (see run_oracle.sh).

Usage: oracle_verdict.py RUNDIR --kver V --tests "..." --qemu-rc N
                         --base-rc N|skip [--json FILE]

Adds to the base judge (hook/check.log, exit status --base-rc):
  kernel        the guest really ran the requested kernel
  dmesg-strict  complete dmesg, and across the whole run (first probe, reload,
                suspend) no err-level line from any subsystem in the path,
                no splat, no interrupt storm
  probe, reload, suspend   the guest's own result lines
"""
import argparse
import json
import os
import re
import sys

SPLAT = re.compile(r"WARNING:|BUG:|Oops|Call Trace|general protection|[Kk]ernel panic|hung_task|soft lockup|rcu.*stall|"
                   r"nobody cared|Disabling IRQ")
OURS = re.compile(r"i2c|hid|elan|lpss|idma64|pinctrl|gpio|INTC1055|ACPI|\bEC\b|battery|video|button|input|PM:|irq", re.I)


def read(path):
    try:
        with open(path, errors="replace") as f:
            return f.read()
    except OSError:
        return ""


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--kver", required=True)
    ap.add_argument("--tests", required=True)
    ap.add_argument("--qemu-rc", type=int, required=True)
    ap.add_argument("--base-rc", required=True)
    ap.add_argument("--json")
    a = ap.parse_args()
    serial = read(os.path.join(a.rundir, "serial.log"))
    raw = read(os.path.join(a.rundir, "dmesg.raw"))
    res = []

    def check(name, ok, detail):
        res.append({"name": name, "ok": bool(ok), "detail": detail})

    check("qemu", a.qemu_rc == 0, "exit status %d%s" % (a.qemu_rc, " (timeout)" if a.qemu_rc == 124 else ""))
    m = re.search(r"^\[oracle\] start (\S+)", serial, re.M)
    check("kernel", m and m[1] == a.kver and "Linux version %s " % a.kver in raw,
          "guest runs %s" % (m[1] if m else "nothing"))

    bad = []
    for line in raw.splitlines():
        mm = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", line)
        level, text = (int(mm[1]) & 7, mm[2]) if mm else (6, line)
        if SPLAT.search(text) or (level <= 3 and OURS.search(text)):
            bad.append("<%d> %s" % (level, text))
    complete = "[probe] dmesg-end" in serial and "Linux version" in raw
    check("dmesg-strict", complete and not bad,
          " | ".join(bad[:8]) or ("%d lines" % len(raw.splitlines()) if complete else "incomplete dmesg"))

    lines = {}
    for name, verdict, detail in re.findall(r"^\[t\] (\S+) (OK|FAIL) ?(.*)$", serial, re.M):
        lines.setdefault(name, []).append((verdict, detail))
    for name in ["probe"] + a.tests.split() + ["end"]:
        got = lines.get(name, [])
        check(name, got and all(v == "OK" for v, _ in got),
              "; ".join(d for _, d in got if d) or ("done" if got else "no result line"))
    if "insmod" in lines:
        check("insmod", False, "; ".join(d for _, d in lines["insmod"]))
    if a.base_rc != "skip":
        text = read(os.path.join(a.rundir, "hook", "check.log")).rstrip().splitlines()
        for line in text:
            print("  base| " + line)
        check("base-judge", a.base_rc == "0", text[-1] if text else "no output")

    for r in res:
        print("%s %-13s %s" % ("PASS" if r["ok"] else "FAIL", r["name"], r["detail"]))
    ok = all(r["ok"] for r in res)
    print("VERDICT: %s (%d checks, %d failed)" % ("PASS" if ok else "FAIL", len(res), sum(not r["ok"] for r in res)))
    if a.json:
        with open(a.json, "w") as f:
            json.dump({"pass": ok, "checks": res}, f, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
