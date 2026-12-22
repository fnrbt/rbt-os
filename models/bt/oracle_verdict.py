#!/usr/bin/env python3
"""Verdict for a fakebt Linux oracle run (see run_oracle.sh).

Usage: oracle_verdict.py RUNDIR --profile P --kver V --base-rc N [--json FILE]

harness/bt_verdict.py has already judged the functional tests, the strict
dmesg and the model log; its result is --base-rc.  This adds: the guest ran
the requested kernel, and the identity, reload, replug and USB autosuspend steps of oracle_guest.sh.
"""
import argparse
import json
import re
import sys

STEPS = ("identity", "reload", "replug", "reload-again", "autosuspend")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--profile", required=True)
    ap.add_argument("--kver", required=True)
    ap.add_argument("--base-rc", type=int, required=True)
    ap.add_argument("--json")
    a = ap.parse_args()
    with open(f"{a.rundir}/serial.log", errors="replace") as f:
        serial = f.read().replace("\r", "")
    res = []

    def check(name, ok, detail):
        res.append({"name": name, "ok": bool(ok), "detail": detail})

    m = re.search(r"^\[bt\] start (\S+)", serial, re.M)
    check("kernel", m and m[1] == a.kver and f"Linux version {a.kver} " in serial,
          f"guest runs {m[1] if m else 'nothing'}")
    lines = re.findall(r"^\[t\] (\S+) (OK|FAIL) ?(.*)$", serial, re.M)
    for name in STEPS:
        got = [(v, d) for n, v, d in lines if n == name]
        check(name, len(got) == 1 and got[0][0] == "OK", got[0][1] if got else "no result line")
    check("functional", a.base_rc == 0, f"bt_verdict exit status {a.base_rc}")
    for r in res:
        print(f"{'PASS' if r['ok'] else 'FAIL'}  {r['name']:<13} {r['detail']}")
    ok = all(r["ok"] for r in res)
    print(f"ORACLE VERDICT: {'PASS' if ok else 'FAIL'} ({a.profile}, {len(res)} checks)")
    if a.json:
        with open(a.json, "w") as f:
            json.dump({"pass": ok, "checks": res}, f, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
