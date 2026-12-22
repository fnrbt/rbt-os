#!/usr/bin/env python3
"""Strict verdict for a models/wifi/run_oracle.sh run.

Judges the oracle's own checks ("[o]" lines of oracle_guest.sh), then runs the
chip's step verdict (harness/iwl_verdict.py or Mt7922/harness/mt7922_verdict.py),
which covers the acceptance steps, the kernel log and the model log.
"""
import argparse, hashlib, json, pathlib, re, subprocess, sys

HERE = pathlib.Path(__file__).resolve().parent
PATTERN = bytes(((i ^ (i >> 8)) & 0xFF) for i in range(65536))   # wifi_peer.py CSUM_BLOCK
IRQ_CHIP = {"msix": r"PCI-MSIX", "msi": r"PCI-MSI(?!X)", "intx": r"IO-APIC"}


def interrupts(serial):
    """(total count, description) of each /proc/interrupts row the guest printed."""
    for row in re.findall(r"^\[irq\] +\d+: +(.*)$", serial, re.M):
        words = row.split()
        n = next((i for i, w in enumerate(words) if not w.isdigit()), len(words))
        yield sum(map(int, words[:n])), " ".join(words[n:])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir", type=pathlib.Path)
    ap.add_argument("--chip", choices=("iwl", "mt7922"), required=True)
    for name in ("kver", "mac", "pci", "tests"):
        ap.add_argument("--" + name, required=True)
    ap.add_argument("--irq", choices=IRQ_CHIP, required=True)
    ap.add_argument("--firmware", default="")
    ap.add_argument("--qemu-rc", type=int, required=True)
    ap.add_argument("--json")
    a = ap.parse_args()
    serial = (a.rundir / "serial.log").read_text(errors="replace").replace("\r", "")
    res = {}

    def check(name, ok, detail=""):
        res[name] = {"verdict": "PASS" if ok else "FAIL", "detail": detail}

    seen = {m[1]: (m[2], m[3]) for m in re.finditer(r"^\[o\] (\S+) (OK|FAIL) ?(.*)$", serial, re.M)}

    def guest(name, good=lambda d: True):
        st, detail = seen.get(name, ("FAIL", "no result line"))
        check(name, st == "OK" and good(detail), detail)

    check("qemu", a.qemu_rc == 0, f"exit status {a.qemu_rc}" + (" (timeout)" if a.qemu_rc == 124 else ""))
    guest("kernel", lambda d: d == a.kver)
    guest("pci", lambda d: f"id={a.pci} " in d and "class=0x028000" in d)
    guest("bound")
    guest("mac", lambda d: d == a.mac)
    n = re.search(r"bytes=(\d+) ", seen.get("data", ("", ""))[1])
    size = int(n[1]) if n else 0
    want = hashlib.sha256((PATTERN * (size // len(PATTERN) + 1))[:size]).hexdigest()
    guest("data", lambda d: size > 0 and f"sha256={want} " in d and bool(re.search(r" up=00000000[0-9a-f]{8}$", d)))
    irqs = list(interrupts(serial))
    fired = sum(c for c, _ in irqs)
    check("irq", fired > 0 and all(re.search(IRQ_CHIP[a.irq], what) for _, what in irqs),
          f"want {a.irq}: {len(irqs)} vector(s), {fired} interrupts; " + (irqs[0][1] if irqs else "none"))
    guest("done")

    if a.chip == "iwl":
        cmd = [HERE / "harness/iwl_verdict.py", a.rundir, "--firmware", a.firmware]
    else:
        cmd = [HERE / "Mt7922/harness/mt7922_verdict.py", a.rundir]
    p = subprocess.run([sys.executable, "-I", *cmd, "--tests", a.tests], stdout=subprocess.PIPE,
                       stderr=subprocess.STDOUT, text=True)
    check("steps", p.returncode == 0, a.tests)
    # any unsigned, out-of-tree or forced module, warning or oops taints the kernel;
    # 512 (WARN) is accepted only for the one Linux bug the step verdict identified
    known = "known Linux bug, not judged: 1 RF-kill" in p.stdout
    guest("taint", lambda d: d == ("512" if known else "0"))

    for k, v in res.items():
        print(f"{v['verdict']:4} {k:8} {v['detail']}")
    print("---- step verdict\n" + p.stdout.rstrip())
    bad = [k for k, v in res.items() if v["verdict"] == "FAIL"]
    print("ORACLE:", "FAIL " + " ".join(bad) if bad else "PASS")
    if a.json:
        pathlib.Path(a.json).write_text(json.dumps({"checks": res, "fail": bad}, indent=1))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
