#!/usr/bin/env python3
"""Strict verdict of the fakeamd Linux oracle (see run_oracle.sh)."""
import argparse
import importlib.util
import json
from pathlib import Path
import re
import sys

HERE = Path(__file__).resolve().parent
_spec = importlib.util.spec_from_file_location("amd_verdict", HERE / "harness/amd_verdict.py")
amd = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(amd)

SPLAT = re.compile(r"WARNING:|BUG:|Oops|Call Trace|general protection|Kernel panic|"
                   r"blocked for more than|soft lockup|rcu.*stall|nobody cared|Disabling IRQ")
IDS = {"raven": "0x1002:0x15dd", "picasso": "0x1002:0x15d8", "navi22": "0x1002:0x73df"}
# Full driver init (all milestones in amd_verdict.py) happens in these phases;
# the others resume an initialised device.
INIT_PHASES = {"probe", "rebind", "reload"}
# What Linux prints while it times out and resets one hung queue.
HANG_LOG = re.compile(r"ring (gfx|comp_\S+) timeout, signaled seq=|Process .* thread|"
                      r"Starting (gfx|comp_\S+) ring reset|Ring (gfx|comp_\S+) reset succeeded|"
                      r"Dumping IP State|AMDGPU device coredump|GPU recovery disabled|\[drm\] AMDGPU device core")
RENDER = [
    "SDMA->GFX9 round=1 blocked copy=1024 sdma_fence=0x51daf00d gfx_fence=0x6f580001",
    "SDMA->GFX9 round=2 blocked copy=1024 sdma_fence=0x51daf00e gfx_fence=0x6f580002",
    "GFX9->SDMA blocked fill+blit 1024x768 pitch=4352 visible-fnv32=0x38a750f0",
    "SDMA subwindow=17x4x2 pitch=48->64 GFX9 L2 copy=8192 padding intact",
    "GFX9 atomic return32/64 CAS miss, SDMA4 ADD64, two-way CAS64 blocked and resumed",
    "GFX9 conditional IB loop=69 chained, WAIT_REG_MEM64 blocked and resumed by SDMA4",
    "SDMA broadcast=4128 guards intact, GFX9 Boolean64/32 polarity, MEC COND_EXEC take/skip/take",
]


def read(path):
    try:
        return path.read_text(errors="replace")
    except OSError:
        return ""


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir", type=Path)
    ap.add_argument("--chip", choices=sorted(IDS), required=True)
    ap.add_argument("--kver", required=True)
    ap.add_argument("--tests", required=True)
    ap.add_argument("--bdf", required=True)
    ap.add_argument("--qemu-rc", type=int, required=True)
    ap.add_argument("--hook-rc", default="skip")
    ap.add_argument("--json", type=Path)
    a = ap.parse_args()
    tests = a.tests.split()
    res = {}

    def check(name, problems, detail=""):
        res[name] = {"verdict": "FAIL" if problems else "PASS",
                     "detail": "; ".join(problems[:12]) if problems else detail}

    guest = read(a.rundir / "guest.log")
    model = read(a.rundir / "hook/model.log").splitlines()
    records = []                                  # (level, message), continuation lines keep level 6
    for raw in read(a.rundir / "dmesg.raw").splitlines():
        m = re.match(r"<(\d+)>\[\s*[\d.]+\] ?(.*)", raw)
        records.append((int(m[1]) & 7, m[2]) if m else (6, raw))

    check("boot", [p for p, bad in (
        (f"QEMU exit status {a.qemu_rc}", a.qemu_rc != 0),
        ("no kernel log dump", not records),
        (f"guest kernel is not {a.kver}", f"[oracle] kernel {a.kver}\n" not in guest),
        ("guest watchdog fired", "[t] watchdog FAIL" in guest),
    ) if bad], a.kver)

    splats = [msg for _, msg in records if SPLAT.search(msg)]
    if a.chip == "navi22":
        # amdgpu is expected to stop early here; the hook's check says where.
        check("dmesg", splats, "no kernel splat")
        check("navi22", [] if a.hook_rc == "0" else [f"hook check exit status {a.hook_rc}, see hook/check.log"],
              read(a.rundir / "hook/check.log").strip().replace("\n", " | "))
    else:
        phases, cur = {}, None
        hung = set()                              # record indices inside the hang phase
        for i, (_, msg) in enumerate(records):
            m = re.fullmatch(r"amdoracle: phase (\S+)", msg)
            if m:
                cur = m[1]
            elif cur:
                phases.setdefault(cur, []).append(msg)
                if cur == "hang":
                    hung.add(i)
        records = [(lvl, msg) for i, (lvl, msg) in enumerate(records)
                   if not (i in hung and HANG_LOG.search(msg))]
        mine = [(lvl, msg) for lvl, msg in records
                if a.bdf in msg or "amdgpu" in msg or "[drm" in msg]
        noise = [msg for lvl, msg in mine
                 if (lvl <= 3 or amd.BAD.search(msg)) and not amd.BENIGN.search(msg)]
        check("dmesg", splats + noise, f"{len(mine)} amdgpu/drm lines, no error, warning or timeout")

        results = {}
        for name, verdict, detail in re.findall(r"^\[t\] (\S+) (OK|FAIL) ?(.*)$", guest, re.M):
            results.setdefault(name, []).append((verdict, detail))

        rings_expected = set()
        for name in tests:
            entry = results.get(name, [])
            problems = [d for v, d in entry if v == "FAIL"] or ([] if entry else ["no result line"])
            if name == "pci":
                if entry and f"id={IDS[a.chip]} " not in entry[0][1]:
                    problems.append(f"wrong PCI id: {entry[0][1]}")
                check(name, problems, entry[0][1] if entry else "")
                continue
            log = "\n".join(phases.get(name, []))
            if name in INIT_PHASES:
                problems += [f"missing {k} milestone" for k, p in amd.MILESTONES if not re.search(p, log)]
            if name == "hang":
                for ring in ("gfx", r"comp_\S+"):
                    if not re.search(rf"Ring {ring} reset succeeded", log):
                        problems.append(f"no successful {ring} queue reset in dmesg")
                if "GPU reset begin" in log:
                    problems.append("queue reset fell back to an ASIC reset")
            # Rings get a VM invalidation engine only in GMC late init.
            rings_expected |= set(re.findall(
                rf"amdgpu {re.escape(a.bdf)}: ring (\S+) uses VM inv eng\b", log))

            def section(tag):
                pre = f"{name} {tag}| "
                return [l[len(pre):] for l in guest.splitlines() if l.startswith(pre)]
            if "ib ring tests passed." not in section("ib"):
                problems.append("amdgpu_test_ib did not pass")
            fences = "\n".join(section("fence"))
            rings = amd.FENCE.findall(fences)
            problems += [f"ring {r}: signalled 0x{s} != emitted 0x{e}" for r, s, e in rings if int(s, 16) != int(e, 16)]
            missing = rings_expected - {r for r, _, _ in rings}
            if not rings_expected or missing:
                problems.append(f"incomplete fence report, missing {sorted(missing)}")
            if section("render") != [f"VEGA-LINUX PASS {l}" for l in RENDER]:
                problems.append("cross-engine submissions incomplete or out of order")
            check(name, problems, f"{len(rings)} rings idle, {len(RENDER)} render checks; {entry[0][1] if entry else ''}")

    lint = [l for l in model if re.search(r"HWLINT \w+:", l) and not l.endswith("[info]")]
    if a.chip == "navi22":
        # The model never claims a full pass (GPU engines are not implemented);
        # report its closing scope statement, fail only on lint findings.
        end = [l for l in model if " FAIL navi22: " in l]
        check("model", lint + ([] if end else ["no completion summary in model.log"]),
              "no HWLINT; stated scope: " + end[-1].split(" FAIL ", 1)[1] if end else "")
    else:
        failed = [l for l in model if " FAIL " in l]
        clean = [l for l in model if " PASS " in l]
        check("model", lint + failed + ([] if clean else ["no clean completion summary in model.log"]),
              clean[-1].split(" PASS ", 1)[1] if clean else "")

    for name, r in res.items():
        print(f"{r['verdict']} {name}" + (f" ({r['detail']})" if r["detail"] else ""))
    bad = sum(r["verdict"] == "FAIL" for r in res.values())
    print(f"Summary: {len(res) - bad} passed, {bad} failed")
    if a.json:
        a.json.write_text(json.dumps(res, indent=2) + "\n")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
