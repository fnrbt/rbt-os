#!/usr/bin/env python3
"""Strict Linux rtw89_pci/rtw89_8852ae verdict parser for fakertw89.

Usage: oracle_verdict.py RUNDIR [--tests "pci probe reload"] [--mac MAC] [--json FILE]
"""
import argparse
import json
import os
import re
import sys

DRV = r"(rtw89|rtw89_pci|rtw89_core|rtw89_8852a|rtw89_8852ae|ieee80211|cfg80211)"
DRIVER_EFUSE_BAD = re.compile(r"rtw89.*(failed to .*(efuse|phycap))")
KERNEL_BAD = [
    (r"WARNING:|BUG:|Oops|Call Trace|general protection|kernel panic|hung_task|soft lockup|rcu.*stall", "kernel-splat"),
    (r"irq \d+: nobody cared|Disabling IRQ", "irq-storm"),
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


def mac_problem(mac, expected):
    """Why `mac` is not an acceptable EFUSE MAC, or None."""
    if not re.fullmatch(r"([0-9a-f]{2}:){5}[0-9a-f]{2}", mac):
        return "malformed"
    first = int(mac[:2], 16)
    if mac == "ff:ff:ff:ff:ff:ff" or first & 1:
        return "not unicast"
    if not first & 2:
        return "not locally administered"
    if expected and mac != expected.lower():
        return f"expected {expected.lower()}"
    return None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--tests", default="pci probe reload")
    ap.add_argument("--mac", help="MAC provisioned in the model EFUSE")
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
            if re.search(pat, msg):
                splats.append(f"{tag}: {msg}")
        if lvl is not None and lvl <= 3 and re.search(DRV, msg):
            splats.append(f"err-level: {msg}")
    check("dmesg-strict", not splats, "; ".join(splats[:10]))

    seen = {}
    for m in re.finditer(r"^\[t\] (\S+) (\S+)(.*)$", serial, re.M):
        seen.setdefault(m.group(1), []).append((m.group(2), m.group(3).strip()))

    for name in ("pci", "probe", "reload"):
        if name not in tests:
            res[name] = {"verdict": "SKIP", "detail": ""}
            continue
        entries = seen.get(name, [])
        ok = bool(entries) and all(v == "OK" for v, _ in entries)
        check(name, ok, " | ".join(d for _, d in entries) if entries else "no result line")

    # Every driver load must read the EFUSE: one netdev MAC and one RFE type each.
    loads = [(t, n) for t, n in (("probe", "netdev"), ("reload", "netdev-reload")) if t in tests]
    for _, name in loads:
        entries = seen.get(name, [])
        problems = [] if entries else ["no wireless netdev"]
        for verdict, detail in entries:
            m = re.search(r"\bmac=(\S*)", detail)
            why = mac_problem(m.group(1) if m else "", args.mac)
            if verdict != "OK" or why:
                problems.append(why or verdict)
        check(name, not problems, " | ".join([d for _, d in entries] + problems))

    if loads:
        rfe = [int(m.group(1)) for _, msg in lines
               for m in [re.search(r"rtw89_8852ae .*chip info .*\bRFE: (\d+)", msg)] if m]
        check("efuse-rfe", len(rfe) == len(loads) and all(0 < r < 255 for r in rfe),
              f"rfe={rfe} expected-loads={len(loads)}")
        bad = [msg for _, msg in lines if DRIVER_EFUSE_BAD.search(msg)]
        check("efuse-autoload", have and not bad, "; ".join(bad))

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
