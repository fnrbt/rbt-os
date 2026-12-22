#!/usr/bin/env python3
"""Check Linux initialization, IB execution and fence completion per bind."""
import argparse
import json
from pathlib import Path
import re

MILESTONES = (
    ("vbios", r"Fetched VBIOS from VFCT"),
    ("vram", r"VRAM: \d+M 0x[0-9A-F]+ - 0x[0-9A-F]+ \(\d+M used\)"),
    ("gart", r"amdgpu: \d+M of GTT memory ready|GART: num cpu pages"),
    ("init", r"\[drm\] Initialized amdgpu"),
    ("cu", r"SE \d+, SH per SE \d+, CU per SH \d+, active_cu_number \d+"),
)
BAD = re.compile(
    r"\*ERROR\*|\bfailed\b|\bfail\b|timeout|timed out|\bhang\b|not responding|"
    r"Fatal|BUG:|WARNING:|Call Trace|Oops|Unable to locate|\bfini\b|"
    r"error -\d+|returned -\d+", re.I)
BENIGN = re.compile(
    r"amdgpu: (Topology|Virtual CRAT table created)|"
    r"ACPI VFCT table present but broken \(too short #2\)")  # other GPU's entry

FENCE = re.compile(
    r"--- ring \d+ \((\S+)\) ---\s*\n"
    r"Last signaled fence\s+0x([0-9a-f]+)\s*\nLast emitted\s+0x([0-9a-f]+)")


def check_bind(phase, bdf, dmesg, guest, bad):
    milestones = {name: bool(re.search(pattern, dmesg)) for name, pattern in MILESTONES}
    for name, reached in milestones.items():
        if not reached:
            bad.append(f"{phase}: missing {name} milestone")
    if f"AMD {phase} driver: amdgpu" not in guest:
        bad.append(f"{phase}: amdgpu not bound")
    ib = f"AMD {phase} test_ib: ib ring tests passed." in guest
    if not ib:
        bad.append(f"{phase}: amdgpu_test_ib did not pass")
    fences = "\n".join(l.removeprefix(f"AMD {phase} fence: ")
                       for l in guest if l.startswith(f"AMD {phase} fence: "))
    rings = set()
    for ring, signaled, emitted in FENCE.findall(fences):
        rings.add(ring)
        if int(signaled, 16) != int(emitted, 16):
            bad.append(f"{phase}: {ring}: emitted fences never signaled")
    expected = set(re.findall(rf"amdgpu {re.escape(bdf)}: ring (\S+) uses VM inv eng\b", dmesg))
    if not expected or rings != expected or len(rings) != len(re.findall(r"^--- ring ", fences, re.M)):
        bad.append(f"{phase}: incomplete fence report (missing {sorted(expected - rings)})")
    return {"milestones": milestones, "test_ib": ib, "fence_rings": sorted(rings)}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dmesg", type=Path, required=True)
    ap.add_argument("--model-log", type=Path, required=True)
    ap.add_argument("--guest-log", type=Path, required=True)
    ap.add_argument("--bdf", required=True)
    ap.add_argument("--chip", default="raven")
    ap.add_argument("--rebind", choices=("0", "1"), required=True)
    ap.add_argument("--json", type=Path)
    a = ap.parse_args()
    try:
        dmesg = a.dmesg.read_text(errors="replace").splitlines()
        model = a.model_log.read_text(errors="replace").splitlines()
        guest = a.guest_log.read_text(errors="replace").splitlines()
    except OSError as e:
        print(f"amdgpu FAIL: {e}")
        return 1

    bdf = a.bdf.lower()
    mine = [l for l in dmesg if bdf in l.lower() or "[drm]" in l or "amdgpu" in l.lower()]
    bad = [l.strip() for l in mine if BAD.search(l) and not BENIGN.search(l)]
    if "AMD acpi VFCT: present" not in guest:
        bad.append("guest: ACPI VFCT missing")
    if "@@multi end vega rc=0" not in guest:
        bad.append("guest: test script did not complete successfully")

    marker = f"fakeamd {bdf}: unbind/rebind"
    boundaries = [i for i, l in enumerate(mine) if l.endswith(marker)]
    unbound = [i for i, l in enumerate(mine) if l.endswith(f"fakeamd {bdf}: unbound")]
    if a.rebind == "1" and (len(boundaries) != 1 or len(unbound) != 1 or unbound[0] <= boundaries[0]):
        bad.append("guest: expected one unbind before rebind")
    if a.rebind == "0" and (boundaries or unbound):
        bad.append("guest: unexpected unbind in first-bind-only run")

    split = boundaries[0] if boundaries else len(mine)
    first = check_bind("first", bdf, "\n".join(mine[:split]), guest, bad)
    phases = {"first": first}
    if a.rebind == "1":
        start = unbound[0] if unbound else split
        rebound = check_bind("rebind", bdf, "\n".join(mine[start:]), guest, bad)
        phases["rebind"] = rebound
        if first["fence_rings"] != rebound["fence_rings"]:
            bad.append("rebind: different set of rings reported")

    hwlint = [l for l in model if re.search(r"HWLINT \w+:", l) and not l.endswith("[info]")]
    bad.extend(l for l in model if " FAIL " in l)
    if not any(" PASS " in l and "HWLINT 0 (" in l for l in model):
        bad.append("model: missing clean completion summary")
    for phase, outcome in phases.items():
        print(f"  {phase}: test_ib {'passed' if outcome['test_ib'] else 'not passed'}, "
              f"{len(outcome['fence_rings'])} rings with fence reports")
    for l in bad[:40]:
        print("  BAD:", l)
    for l in hwlint[:40]:
        print("  LINT:", l)
    if a.json:
        a.json.write_text(json.dumps({"phases": phases, "bad": bad, "hwlint": hwlint}, indent=2) + "\n")
    ok = not bad and not hwlint
    print(f"amdgpu {'PASS' if ok else 'FAIL'}: {a.chip}, {' + '.join(phases)}, HWLINT {len(hwlint)}")
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
