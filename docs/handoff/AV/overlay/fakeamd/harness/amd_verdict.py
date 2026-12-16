#!/usr/bin/env python3
"""Strict Linux amdgpu verdict for the fakeamd model.

PASS needs: amdgpu bound to the device, "[drm] Initialized amdgpu", every
milestone of --stage reached, and no amdgpu/drm error, warning or splat (any
line at KERN_ERR/WARN level from amdgpu, "*ERROR*", "failed", "timeout",
"hang", ring/IB test failures, call traces).  Lines are matched on the
device's BDF or the "[drm]" / "amdgpu:" prefixes.  The last line printed is
the summary.
"""
import argparse, json, re, sys

# Milestones in amdgpu init order (dmesg text from Linux v7.0 amdgpu).
MILESTONES = [
    ("vbios", r"Fetched VBIOS from VFCT"),
    ("vram", r"VRAM: \d+M 0x[0-9A-F]+ - 0x[0-9A-F]+ \(\d+M used\)"),
    ("gart", r"amdgpu: \d+M of GTT memory ready|GART: num cpu pages"),
    ("init", r"\[drm\] Initialized amdgpu"),
    ("cu", r"SE \d+, SH per SE \d+, CU per SH \d+, active_cu_number \d+"),
]

BAD = re.compile(
    r"\*ERROR\*|\bfailed\b|\bfail\b|timeout|timed out|\bhang\b|not responding|"
    r"Fatal|BUG:|WARNING:|Call Trace|Oops|ring \S+ test failed|ib test failed|"
    r"Unable to locate|\bfini\b|probe of .* failed|error -\d+|returned -\d+", re.I)
# Known-benign lines that contain a BAD word but are not failures.
BENIGN = [
    re.compile(r"amdgpu: (Topology|Virtual CRAT table created)"),
    re.compile(r"ACPI VFCT table present but broken \(too short #2\)"),  # other GPU's entry
    re.compile(r"amdgpu [0-9a-f:.]+: finishing device\.$"),        # the guest's own unbind
]

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dmesg", required=True)
    ap.add_argument("--model-log")
    ap.add_argument("--guest-log")
    ap.add_argument("--bdf", required=True)
    ap.add_argument("--chip", default="raven")
    ap.add_argument("--stage", default="init", help="last milestone that must be reached")
    ap.add_argument("--json")
    a = ap.parse_args()
    try:
        lines = open(a.dmesg, errors="replace").read().splitlines()
    except OSError as e:
        print(f"amd_verdict: FAIL no dmesg ({e.strerror}: {a.dmesg})")
        return 1
    bdf = a.bdf.lower()
    mine = [l for l in lines if bdf in l.lower() or "[drm]" in l or "amdgpu" in l.lower()]
    res = {"milestones": {}, "bad": [], "model_unclaimed": 0}
    for name, rx in MILESTONES:
        res["milestones"][name] = any(re.search(rx, l) for l in mine)
    for l in mine:
        if BAD.search(l) and not any(b.search(l) for b in BENIGN):
            res["bad"].append(l.strip())
    # Guest-side behavioural checks (multi/vega/guest.sh output).
    res["guest"] = {}
    if a.guest_log:
        try:
            gl = open(a.guest_log, errors="replace").read().splitlines()
        except OSError:
            gl = []
        g = res["guest"]
        g["bound"] = any(l.startswith("AMD driver: amdgpu") for l in gl)
        g["vfct"] = any(l == "AMD acpi VFCT: present" for l in gl)
        tib = [l for l in gl if l.startswith("AMD test_ib:")]
        g["test_ib"] = ("passed" if any("ib ring tests passed" in l for l in tib)
                        else "failed" if tib else "not run")
        # amdgpu_fence_info: per ring "Last signaled fence 0x..", "Last emitted 0x.."
        ring, sig, unsig, pending = None, {}, [], None
        for l in gl:
            m = re.match(r"AMD fence: --- ring \d+ \((\S+)\) ---", l)
            if m:
                ring = m.group(1)
            m = re.match(r"AMD fence: Last signaled fence\s+0x([0-9a-f]+)", l)
            if m and ring:
                sig[ring] = int(m.group(1), 16)
                pending = ring
                continue
            m = re.match(r"AMD fence: Last emitted\s+0x([0-9a-f]+)", l)
            # only the "Last emitted" right after "Last signaled fence" (the
            # second one pairs with the trailing fence)
            if m and pending and sig.get(pending) != int(m.group(1), 16):
                unsig.append(pending)
            pending = None
        g["fence_rings"] = sorted(sig)
        if any(l.startswith("AMD rebind: unbound") for l in gl):
            g["rebind"] = any(l.startswith("AMD rebind driver: amdgpu") for l in gl)
            rt = [l for l in gl if l.startswith("AMD rebind test_ib:")]
            g["rebind_test_ib"] = ("passed" if any("ib ring tests passed" in l for l in rt)
                                   else "failed" if rt else "not run")
            if not g["rebind"]:
                res["bad"].append("guest: amdgpu did not rebind after unbind")
            elif g["rebind_test_ib"] != "passed":
                res["bad"].append("guest: amdgpu_test_ib after rebind: " + g["rebind_test_ib"])
        g["unsignalled"] = unsig
        if g["test_ib"] == "failed":
            res["bad"].append("guest: amdgpu_test_ib reported failure: " + " | ".join(t[13:] for t in tib)[:300])
        for r_ in unsig:
            res["bad"].append(f"guest: ring {r_}: emitted fences never signalled")
    if a.model_log:
        try:
            ml = open(a.model_log, errors="replace").read().splitlines()
            res["model_unclaimed"] = sum(1 for l in ml if "HWLINT unmodelled_" in l)
            res["hwlint"] = [l.strip() for l in ml if re.search(r"HWLINT \w+:", l) and not l.rstrip().endswith("[info]")]
            res["model_fail"] = [l for l in ml if " FAIL " in l] + res["hwlint"]
        except OSError:
            pass
    stages = [n for n, _ in MILESTONES]
    need = stages[: stages.index(a.stage) + 1] if a.stage in stages else stages
    missing = [n for n in need if not res["milestones"][n]]
    ok = not missing and not res["bad"] and not res.get("model_fail")
    for n in stages:
        print(f"  {n:8s} {'ok' if res['milestones'][n] else '--'}")
    for k, v in res["guest"].items():
        print(f"  guest {k}: {v}")
    for l in res["bad"][:40]:
        print("  BAD:", l)
    for l in res.get("hwlint", [])[:40]:
        print("  LINT:", l[l.find("HWLINT"):][:200])
    if a.json:
        json.dump(res, open(a.json, "w"), indent=1)
    reached = [n for n in stages if res["milestones"][n]]
    print(("amdgpu PASS" if ok else "amdgpu FAIL") +
          f": {a.chip} reached {reached[-1] if reached else 'nothing'}"
          + (f", missing {','.join(missing)}" if missing else "")
          + (f", {len(res['bad'])} bad lines" if res["bad"] else "")
          + f", HWLINT {len(res.get('hwlint', []))} (unmodelled {res['model_unclaimed']})"
          + (f", test_ib {res['guest'].get('test_ib')}" if res["guest"] else ""))
    return 0 if ok else 1

if __name__ == "__main__":
    sys.exit(main())
