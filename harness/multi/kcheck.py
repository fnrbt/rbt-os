#!/usr/bin/env python3
"""Boot-wide check for a combined (multi-device) boot.

    kcheck.py linux RUNDIR/linux [DEV=REGEX ...]
    kcheck.py os    RUNDIR/os

linux: the guest init finished ("[probe] done"), the dmesg dump is complete,
no insmod failed, every WARN / BUG / Oops / panic / Call Trace is claimed by
a device (its hook's DEV_KSITE regex matches the splat line; that device's
own check judges it), and QEMU printed no errors.
os: PCI scan and native dispatch completed, no fatal errors or denied buffer transfers.
Prints findings; the last line is the summary.  Exit 0 = PASS, 1 = FAIL.
"""
import os
import re
import sys

TS = re.compile(r"^\[\s*(\d+\.\d+)\]\s?(.*)$")
SPLAT = re.compile(r"WARNING: |\bBUG:|Oops|Kernel panic|general protection fault|^Call Trace:|blocked for more than")


def read(p):
    try:
        return open(p, errors="replace").read().splitlines()
    except FileNotFoundError:
        return None


def qemu_errors(d, fails, notes):
    for l in read(os.path.join(d, "qemu-stderr.log")) or []:
        # info_report lines ("[qemu-system-x86_64: ]info: ...") are informational
        body = re.sub(r"^qemu-system-x86_64: (-\S+ \S+: )?", "", l.strip())
        if body.startswith("info: ") or ": info: " in l or "terminating on signal" in l:
            continue
        if not (l.startswith("qemu-system-x86_64:") or re.match(r"(error|warning): ", body)
                or re.search(r"\bAssertion\b.*failed|\baborted\b", l)):
            continue
        (notes if body.startswith("warning: ") or ": warning: " in l else fails).append("qemu: " + l.strip()[:160])


def linux(d, claims):
    fails, notes = [], []
    serial = read(os.path.join(d, "serial.log")) or []
    if not any(l.startswith("[probe] done") for l in serial):
        fails.append("guest init did not finish (QEMU timeout or guest crash)")
    for l in serial:
        if l.startswith("[multi] insmod") and l.rstrip().endswith("failed"):
            fails.append(l.strip())
    dm = read(os.path.join(d, "dmesg.txt"))
    if dm is None:
        fails.append("no dmesg dump")
        dm = []
    body = []
    for l in dm:
        m = TS.match(l)
        if m:
            body.append((float(m.group(1)), m.group(2)))
    if body and body[0][0] > 0.0:
        fails.append(f"dmesg incomplete: starts at {body[0][0]:.3f}s")
    rx = [(n, re.compile(r)) for n, r in claims]
    for i, (ts, t) in enumerate(body):
        if not SPLAT.search(t):
            continue
        if t.startswith("Call Trace:"):
            # attribute a bare trace through the lines around it
            ctx = " ".join(x[1] for x in body[max(0, i - 12):i + 12])
        else:
            ctx = t
        owner = next((n for n, r in rx if r.search(ctx)), None)
        if owner:
            notes.append(f"claimed by {owner}: [{ts:.1f}] {t[:140]}")
        elif not t.startswith("Call Trace:") or not any(
                SPLAT.search(x[1]) and not x[1].startswith("Call Trace:") for x in body[max(0, i - 15):i]):
            fails.append(f"unclaimed splat: [{ts:.1f}] {t[:140]}")
    qemu_errors(d, fails, notes)
    return fails, notes


def osboot(d):
    fails, notes = [], []
    serial = read(os.path.join(d, "serial.log")) or []
    for i, l in enumerate(serial):
        if any(marker in l for marker in ("KERNEL PANIC", "[PANIC]", "*** system halted", "[BUFCAP] STRICT denied")):
            fails.append("OS " + " | ".join(x.strip() for x in serial[i:i + 2])[:200])
    if not any("[PCI] Scan done" in l for l in serial):
        fails.append("OS never finished its PCI scan")
    if not any("[RBT] dispatch" in l for l in serial):
        fails.append("OS never reached native dispatch")
    qemu_errors(d, fails, notes)
    return fails, notes


def main():
    mode, d = sys.argv[1], sys.argv[2]
    claims = [a.split("=", 1) for a in sys.argv[3:] if "=" in a]
    fails, notes = linux(d, claims) if mode == "linux" else osboot(d)
    for n in notes:
        print("note:", n)
    for f in fails:
        print("FAIL:", f)
    print(f"{len(fails)} problem(s)" if fails else
          ("ok" + (f", {len(notes)} note(s)" if notes else "")))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
