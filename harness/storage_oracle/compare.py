#!/usr/bin/env python3
"""Compare independently verified Linux and native block-I/O outcomes.

The workloads differ, so compare semantic outcomes, not command counts, LBAs,
DMA addresses, or payload hashes.  Native-only injected faults are reported
separately; they are not evidence of matching Linux fault behavior.
"""
import argparse
import json
from pathlib import Path
import re
import sys


def require(condition, message):
    if not condition:
        raise ValueError(message)


def text(path):
    return path.read_text(encoding="utf-8", errors="replace")


def compare(device, model, linux, native, recovery):
    profile = "recovery" if recovery else {"intel": "vtd", "amd": "amdvi"}[model]
    require(native.name == f"q35-{device}-{profile}", "native case does not match requested device and model")
    reference = text(linux / "result.txt")
    trace = text(linux / "qemu.trace")
    serial = text(linux / "serial.log")
    result = text(native.parent / (native.name + ".result"))
    verified = text(native / "verify.txt")
    native_serial = text(native / "serial.txt")
    require(re.search(rf"^IOMMU PASS {model} {device}: byte-exact 4096-byte write/read SHA256=[0-9a-f]{{64}}; zero Linux/QEMU translation faults$", reference, re.M),
            "Linux oracle did not verify its disk and translated I/O")
    require("IOMMU-GUEST-EXIT 0" in serial.splitlines(), "Linux guest did not complete")
    for op in ("write", "read"):
        require(re.search(rf"^IOMMU-DMA {op} .* LBA=2048 bytes=4096 ", reference, re.M),
                f"Linux missing verified {op}")
        event = (rf"pci_nvme_{op}\b" if device == "nvme" else
                 rf"execute_ncq_command_{op}\b")
        require(re.search(event, trace), f"Linux QEMU trace missing {op}")
    require(re.search(rf"^{re.escape(native.name)}: PASS$", result, re.M),
            "native harness did not pass")
    for line in ("PASS four raw workers completed 128 I/Os each",
                 "PASS FSCTEST-RAW: byte-exact raw workload",
                 "PASS OS self-test verdict PASS",
                 "PASS storage manager completed", "RESULT PASS"):
        require(line in verified.splitlines(), f"native verification missing: {line}")
    require("[STOR] DONE" in native_serial.splitlines(), "native guest did not complete")
    faults = []
    if recovery:
        line = f"PASS {device}: one timed-out write and reset before all raw workers"
        require(line in verified.splitlines(), "native timeout/reset evidence missing")
        faults.append({"scenario": "stalled write", "native": "timeout, reset, subsequent I/O succeeded",
                       "linux": "not exercised", "comparison": "not compared"})
    else:
        # The native runner independently verifies the negative-control trace,
        # including the denied access and subsequent remap and disk I/O.
        dma_verified = (("translated" in result and "denied" in result) if device == "nvme"
                        else "permission and stale mapping faults" in result)
        require(dma_verified, "native DMA fault verifier did not pass")
        faults.append({"scenario": "DMA permission denial and remap", "native": "verified",
                       "linux": "not exercised", "comparison": "not compared"})
    return {"device": device, "linux_model": model,
            "operations": {"write": "both succeeded with independently verified media data",
                           "read": "both succeeded with independently verified data"},
            "faults": faults, "linux_run": str(linux), "native_run": str(native)}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("device", choices=("nvme", "ahci"))
    p.add_argument("model", choices=("intel", "amd"))
    p.add_argument("linux", type=Path)
    p.add_argument("native", type=Path)
    p.add_argument("--recovery", action="store_true")
    args = p.parse_args()
    try:
        print(json.dumps(compare(args.device, args.model, args.linux, args.native, args.recovery), indent=2))
    except (OSError, ValueError) as exc:
        print(f"comparison FAIL: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
