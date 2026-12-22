#!/usr/bin/env python3
"""Verdict for the fakenic Linux oracle (run_oracle.sh).

Adds the oracle's own checks (exact guest kernel, untainted modules, PCI ID,
MAC, ring traffic, interrupt mode and delivery) to the strict per-driver judge:
rtl8125/harness/r8169_verdict.py or harness/igc_verdict.py.  A missing result
line is a failure.

Usage: oracle_verdict.py RUNDIR --chip rtl8125|i225|i226 --kver V --mac M
                         [--irq msix|msi|intx] [--machine pc|q35] [--tests "..."] [--json FILE]
"""
import argparse
import importlib.util
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
GUEST_CHECKS = ("pci", "bind", "taint", "mac", "carrier", "ping", "rings", "irq-mode", "irq-delivery")


def load(relpath):
    sys.dont_write_bytecode = True
    spec = importlib.util.spec_from_file_location("nic_judge", os.path.join(HERE, relpath))
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def oracle_checks(serial, dmesg, kver, mac):
    """-> [(name, ok, detail)]"""
    out = []
    m = re.search(r"^\[t-info\] kernel (\S+)", serial, re.M)
    banner = re.search(r"Linux version (\S+)", dmesg)
    out.append(("kernel", bool(m and banner and m[1] == banner[1] == kver),
                f"uname={m and m[1]} banner={banner and banner[1]} want={kver}"))
    seen = {}
    for name, status, detail in re.findall(r"^\[t\] (\S+) (OK|FAIL)([^\r\n]*)", serial, re.M):
        seen.setdefault(name, []).append((status == "OK", detail.strip()))
    for name in GUEST_CHECKS + tuple(k for k in seen if k not in GUEST_CHECKS):
        got = seen.get(name, [])
        out.append((name, bool(got) and all(ok for ok, _ in got),
                    " | ".join(d for _, d in got) or "no result line"))
    out.append(("mac-dmesg", mac.lower() in dmesg.lower(), f"driver's probe message names {mac}"))
    out.append(("guest-done", re.search(r"^\[(r8125|igc)\] guest-done", serial, re.M) is not None,
                "acceptance steps ran to the end"))
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--chip", choices=("rtl8125", "i225", "i226"), required=True)
    ap.add_argument("--kver", required=True)
    ap.add_argument("--mac", required=True)
    ap.add_argument("--irq", choices=("msix", "msi", "intx"), default="msix")
    ap.add_argument("--machine", choices=("pc", "q35"), default="pc")
    ap.add_argument("--tests", default="")
    ap.add_argument("--json")
    a = ap.parse_args()

    rtl = a.chip == "rtl8125"
    judge = load("rtl8125/harness/r8169_verdict.py" if rtl else "harness/igc_verdict.py")
    text = {n: judge.read(os.path.join(a.rundir, n))
            for n in ("serial.log", "bulk_peer.log", "model.log", "hostctl.log", "cmdline.txt")}
    serial = text["serial.log"]
    dmesg = judge.split_dmesg(serial)
    speeds = re.findall(r"--link-speed[ =]+(\d+)", text["cmdline.txt"].replace("\\ ", " "))
    speed = int(speeds[-1]) if speeds else 2500
    tests = set(a.tests.split())
    if rtl:
        v = judge.judge(serial, dmesg, text["bulk_peer.log"], text["model.log"], text["hostctl.log"],
                        tests, speed, a.irq, a.machine)
    else:
        v = judge.judge(serial, dmesg, text["bulk_peer.log"], text["model.log"], tests, speed, irq=a.irq)
    checks = [{"check": "oracle:" + n, "status": "PASS" if ok else "FAIL", "detail": d}
              for n, ok, d in oracle_checks(serial, dmesg, a.kver, a.mac)] + v.checks

    for c in checks:
        print(f"{c['status']:4}  {c['check']:20} {c['detail']}")
    n = {s: sum(c["status"] == s for c in checks) for s in ("PASS", "FAIL", "SKIP")}
    ok = n["FAIL"] == 0
    print(f"VERDICT: {'PASS' if ok else 'FAIL'} ({n['FAIL']} failed, {n['PASS']} passed, {n['SKIP']} skipped)")
    if a.json:
        with open(a.json, "w", encoding="utf-8") as f:
            json.dump({"pass": ok, "checks": checks}, f, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
