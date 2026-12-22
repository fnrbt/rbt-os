#!/usr/bin/env python3
"""Strict Linux nvme/nvme-core verdict parser for fakenvme.

Usage: oracle_verdict.py RUNDIR [--tests "pci probe rw reload"] [--json FILE]
"""
import argparse
import json
import os
import re
import sys

DRV = r"(nvme|nvme-core|nvme_core|nvme0|blk_update_request|I/O error.*nvme)"
KERNEL_BAD = [
    (r"WARNING:|BUG:|Oops|Call Trace|general protection|kernel panic|hung_task|soft lockup|rcu.*stall", "kernel-splat"),
    (r"irq \d+: nobody cared|Disabling IRQ", "irq-storm"),
    (r"I/O Cmd.*timeout|Admin Cmd.*timeout|aborting|resetting controller|Removing after probe failure", "nvme-timeout"),
]


def read_text(path):
    try:
        with open(path, "rb") as f:
            return f.read().decode("utf-8", "replace")
    except OSError:
        return ""


def dmesg_lines(serial):
    m = re.search(r"\[probe\] dmesg-begin\r?\n(.*?)\[probe\] dmesg-end", serial, re.S)
    out = []
    for raw in (m.group(1) if m else "").splitlines():
        raw = raw.rstrip("\r")
        mm = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", raw)
        if mm:
            out.append((int(mm.group(1)) & 7, mm.group(2)))
        elif raw.strip():
            out.append((None, raw))
    return out, bool(m)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--tests", default="pci probe rw reload")
    ap.add_argument("--json")
    args = ap.parse_args()

    serial = read_text(os.path.join(args.rundir, "serial.log"))
    tests = args.tests.split()
    res = {}

    def check(name, ok, detail=""):
        res[name] = {"verdict": "PASS" if ok else "FAIL", "detail": detail}

    lines, have = dmesg_lines(serial)
    check("dmesg-captured", have)

    splats = []
    for lvl, msg in lines:
        for pat, tag in KERNEL_BAD:
            if re.search(pat, msg, re.I if tag == "nvme-timeout" else 0):
                splats.append(f"{tag}: {msg}")
        if lvl is not None and lvl <= 3 and re.search(DRV, msg):
            splats.append(f"err-level: {msg}")
    check("dmesg-strict", not splats, "; ".join(splats[:10]))

    seen = {}
    for m in re.finditer(r"^\[t\] (\S+) (\S+)(.*)$", serial, re.M):
        seen.setdefault(m.group(1), []).append((m.group(2), m.group(3).strip()))

    for name in ("pci", "probe", "rw", "reload"):
        if name not in tests:
            res[name] = {"verdict": "SKIP", "detail": ""}
            continue
        entries = seen.get(name, [])
        ok = bool(entries) and all(v == "OK" for v, _ in entries)
        check(name, ok, " | ".join(d for _, d in entries) if entries else "no result line")

    if "ns" in seen:
        entries = seen["ns"]
        check("ns", all(v == "OK" for v, _ in entries), " | ".join(d for _, d in entries))

    failed = sum(1 for v in res.values() if v["verdict"] == "FAIL")
    passed = sum(1 for v in res.values() if v["verdict"] == "PASS")
    for k, v in res.items():
        suffix = f" ({v['detail']})" if v["detail"] else ""
        print(f"{v['verdict']:4s} {k}{suffix}")
    print(f"Summary: {passed} passed, {failed} failed")

    if args.json:
        with open(args.json, "w", encoding="utf-8") as f:
            json.dump(res, f, indent=2)
    sys.exit(0 if failed == 0 else 1)


if __name__ == "__main__":
    main()
