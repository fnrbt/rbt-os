#!/usr/bin/env python3
"""Strict Linux verdict for the fakefch AMD FCH run (multi hook amdfch).

Usage: verdict_fch.py --guest-log FILE --dmesg FILE --model-log FILE [--json OUT]

Checks (all must pass):
  gpio        AMDI0030:00 bound to amd_gpio (pinctrl-amd), a gpiochip with
              256 lines labelled AMDI0030:00
  i2c         every AMDI0010 controller bound to i2c_designware, one
              "Synopsys DesignWare I2C adapter" per controller
  i2c-client  the ACPI touchpad child (PNP0C50) bound to i2c_hid_acpi
  hid         hid-multitouch bound the HID device (I2C HID v1.00)
  input       a "<name> Touchpad" evdev node with POINTER + BUTTONPAD and the
              descriptor's ABS_MT ranges
  irq         the touchpad interrupt is amd_gpio pin 9 and fired; the
              controller's line (pinctrl_amd) is an IO-APIC line and fired
  rebind      two unbind/bind cycles of the touchpad's controller: the
              HID device goes away and comes back on hid-multitouch, and a
              new Touchpad evdev node appears each time
  dmesg       no pinctrl-amd / i2c-designware / i2c-hid / hid-multitouch errors,
              no IRQ storms, no ACPI errors, no splats naming these drivers
  model       no HWLINT findings from the device model, model PASS line
  gestures    every scripted frame was sent by the device and reproduced in the
              evdev stream (same checks as models/hid/harness/verdict.py)
"""
import argparse
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "..", "fakehid", "harness"))
from verdict import parse_frames, evdev_frames, read  # noqa: E402  (track T's helpers)

BAD = [
    (r"(pinctrl.amd|amd_gpio|AMDI0030).*(fail|error|Failed|Couldn't|invalid)", "pinctrl-amd error"),
    (r"(i2c_designware|AMDI0010).*(timed out|timeout|error|lost arbitration|abort|terminated early|spurious|controller active|Unknown Synopsys|unsupported|too old|fail)", "i2c-designware error"),
    (r"i2c_hid(_acpi)?.*(failed|error|did not ack|incomplete|instead of|unexpected|weird|Could not register|doesn't have)", "i2c-hid error"),
    (r"hid-multitouch.*(failed|error|did not match|out of range)", "hid-multitouch error"),
    (r"irq \d+: nobody cared|Disabling IRQ #", "irq storm"),
    (r"WARNING:|BUG:|Oops|Call Trace|general protection", "kernel splat"),
    (r"ACPI (BIOS )?Error|ACPI Exception", "ACPI error"),
]
MINE = re.compile(r"pinctrl.amd|amd_gpio|AMDI00[13]0|i2c.designware|i2c_dw|i2c.hid|hid.multitouch|SYNA7E7E|TPD0|I2C[AB]"
                  r"|amd_pmc|AMDI000[56]|amd_node|smn|s2idle|PEP")
# amd_pmc (only checked with --pmc): SMU mailbox, LPS0 and residency failures
PMC_BAD = [
    (r"failed to talk to SMU|SMU response timed out|SMU cmd (unknown|failed)|SMU not ready", "SMU mailbox"),
    (r"amd_pmc.*(suspend|resume) failed|error writing to STB|failed to write data in stb", "amd_pmc s2idle"),
    (r"Last suspend didn't reach deepest state", "S0i3 not reached"),
    (r"failed to register LPS0 sleep handler", "no LPS0 device"),
    (r"amd_pmc.*(error reading|probe with driver amd_pmc failed)|Failed to reserve config space", "amd_pmc probe"),
]


def pmc_checks(profile, guest, model, check):
    """amd_pmc as Linux sees the SoC: identity, probe, SMU version, s2idle
    cycles with residency, the LPS0 _DSM / SMU hint order and the STB."""
    pep, root = {"picasso": ("AMDI0005:00", "0x15d0"), "cezanne": ("AMDI0006:00", "0x1630")}[profile]
    r = re.search(r"\[fakefch\] pmc root vendor=(\S+) device=(\S+) class=(\S+)", guest)
    check("pmc-root", r and r.group(1) == "0x1022" and r.group(2) == root and r.group(3).startswith("0x0600"),
          ("00:00.0 %s:%s class %s" % r.groups()) if r else "no root line (no uPEP device in ACPI?)")
    b = re.search(r"\[fakefch\] pmc acpi (\S+) status=\S* driver=(\S*)", guest)
    check("pmc-bind", b and b.group(1) == pep and b.group(2) == "amd_pmc",
          ("%s -> %s" % b.groups()) if b else "%s absent" % pep)
    v = re.search(r"\[fakefch\] pmc smu_fw_version=(\S+) smu_program=(\S+)", guest)
    if profile == "cezanne":
        ok = v and v.group(1) == "64.45.0" and v.group(2) == "0"
    else:   # Picasso has no version message: amd_pmc hides the attributes
        ok = v and v.group(1) == "absent" and v.group(2) == "absent"
    check("pmc-version", ok, ("smu_fw_version=%s smu_program=%s" % v.groups()) if v else "no version line")
    cyc = re.findall(r"\[fakefch\] pmc s2idle (\d+) rc=(\d+) success=(\d+)->(\d+) "
                     r"last_hw_sleep=(\d+|absent) total_hw_sleep=(\d+|absent) max_hw_sleep=(\d+|absent)$",
                     guest, re.M)
    ids = [c[0] for c in cyc]
    bad = [] if ids == ["1", "2"] else ["expected cycles 1, 2; got " + ", ".join(ids)]
    for c, rc, before, after, *_ in cyc:
        if rc != "0" or int(after) != int(before) + 1:
            bad.append(f"cycle {c} rc={rc} success {before}->{after}")
        events = re.findall(rf"^\[fakefch\] pmc {c} suspend: .*PM: suspend (entry \(s2idle\)|exit)$",
                            guest, re.M)
        if events != ["entry (s2idle)", "exit"]:
            bad.append(f"cycle {c} kernel suspend trace: {events}")
    if len(cyc) == 2 and cyc[1][2] != cyc[0][3]:
        bad.append("success count changed between cycles")
    check("pmc-s2idle", not bad, "; ".join(bad) or "two kernel s2idle entry/exit pairs and success increments")

    # Check the +5 s alarm in guest boottime independently of the SMU. A
    # wrong RTC clock can make both residency readings agree on a 45–90 s sleep.
    # RTC second granularity and suspend/resume overhead allow some slack.
    rtc, times = [], {}
    for c in ("1", "2"):
        alarm = re.search(rf"^\[fakefch\] pmc {c} rtc alarm=([1-9]\d*)$", guest, re.M)
        sl = re.search(rf"^\[fakefch\] pmc {c} slept uptime (\d+\.\d+) -> (\d+\.\d+)$", guest, re.M)
        slept = round((float(sl.group(2)) - float(sl.group(1))) * 1e6) if sl else None
        if alarm is None or slept is None or not 3_000_000 <= slept <= 8_000_000:
            rtc.append(f"cycle {c}: {'no' if alarm is None else '+5 s'} alarm, elapsed {slept} us")
        if slept is not None:
            times[c] = slept
    check("pmc-rtc", not rtc, "; ".join(rtc) or f"+5 s RTC alarms; guest elapsed {times['1']} / {times['2']} us")

    # The S0i3 timestamps and SMU metrics must describe the same hint window,
    # nested inside the guest's observed suspend interval.
    prob, det, smu = [], [], {}
    for c in ("1", "2"):
        rs = re.search(rf"^\[fakefch\] pmc {c} s0ix_stats: Residency Time: (\d+)", guest, re.M)
        res = int(rs.group(1)) if rs else -1
        slept = times.get(c)
        det.append(f"cycle {c} s0ix {res} us of {slept} us elapsed")
        if slept is None or not (2_000_000 <= res and slept - 2_000_000 <= res <= slept + 20_000):
            prob.append(det[-1])
        if profile == "cezanne":
            st = re.search(r"\[fakefch\] pmc %s smu_fw_info: Last S0i3 Status: (\S+)" % c, guest)
            ti = re.search(r"\[fakefch\] pmc %s smu_fw_info: Time \(in us\) in S0i3: (\d+)" % c, guest)
            hc = re.search(r"\[fakefch\] pmc %s smu_fw_info: Hint Count: (\d+)" % c, guest)
            t = int(ti.group(1)) if ti else -1
            smu[c] = t
            det.append("smu %s %d us hints %s" % (st.group(1) if st else "?", t, hc.group(1) if hc else "?"))
            if not (st and st.group(1) == "Success") or abs(t - res) > max(1000, res // 100):
                prob.append("cycle %s smu_fw_info status=%s s0i3=%d us vs s0ix %d" % (c, st and st.group(1), t, res))
            if not (hc and hc.group(1) == "2"):
                prob.append("cycle %s hint count %s (want 2: entry + exit)" % (c, hc and hc.group(1)))
    # Linux hides these files unless the FADT advertises LOW_POWER_S0 (bit 21).
    # On a capable platform the counters must match the SMU, or stay zero on
    # Picasso, which has no logging messages.
    flags = re.search(r"^\[fakefch\] pmc fadt-flags=([0-9a-fA-F]{8})$", guest, re.M)
    if flags is None:
        prob.append("missing FADT flags; cannot establish whether *_hw_sleep should exist")
    else:
        lps0 = bool(int(flags.group(1), 16) & (1 << 21))
        det.append(f"FADT LOW_POWER_S0 {'set' if lps0 else 'clear'}")
        prev_total, prev_max = None, None
        for c, _, _, _, *values in cyc:
            if not lps0:
                if values != ["absent"] * 3:
                    prob.append(f"cycle {c}: *_hw_sleep exposed with LOW_POWER_S0 clear: {values}")
                continue
            if "absent" in values:
                prob.append(f"cycle {c}: missing *_hw_sleep with LOW_POWER_S0 set: {values}")
                continue
            last, total, maximum = map(int, values)
            want = smu.get(c, -1) if profile == "cezanne" else 0
            if last != want:
                prob.append(f"cycle {c} last_hw_sleep {last} want {want}")
            if not 0 <= last <= maximum <= total:
                prob.append(f"cycle {c}: inconsistent *_hw_sleep: {values}")
            if prev_total is not None and (total != prev_total + last or maximum != max(prev_max, last)):
                prob.append(f"cycle {c}: cumulative *_hw_sleep disagrees with last_hw_sleep {last}")
            prev_total, prev_max = total, maximum
    check("pmc-residency", not prob and ids == ["1", "2"], "; ".join(prob or det))
    # model side: per cycle LPS0 screen off, entry, SMU hint entry ... hint exit, LPS0 exit, screen on
    seq = re.findall(r"(lps0: screen off|lps0: entry|os hint entry|os hint exit|lps0: exit|lps0: screen on)", model)
    want = ["lps0: screen off", "lps0: entry", "os hint entry", "os hint exit", "lps0: exit", "lps0: screen on"] * 2
    sw = re.search(r"fakefch: host bridge switch True -> 0", model)
    check("pmc-sequence", sw and seq == want,
          ("host bridge switched; " if sw else "host bridge NOT switched; ") +
          ("LPS0/SMU order ok x2" if seq == want else "got " + " > ".join(seq[:14])))
    st = re.search(r"\[fakefch\] pmc stb prepare=(\d+) restore=(\d+) check=(\d+)", guest)
    check("pmc-stb", st and int(st.group(1)) == 2 and int(st.group(2)) == 2 and int(st.group(3)) >= 2,
          ("STB markers prepare=%s restore=%s check=%s" % st.groups()) if st else "no stb line")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--guest-log", required=True)
    ap.add_argument("--dmesg", required=True)
    ap.add_argument("--model-log", required=True)
    ap.add_argument("--json")
    ap.add_argument("--i2c-count", type=int, default=2)
    ap.add_argument("--tp-pin", type=int, default=9)
    ap.add_argument("--lines", choices=["shared", "separate"], default="shared")
    ap.add_argument("--pmc", choices=["none", "picasso", "cezanne"], default="none")
    a = ap.parse_args()
    guest, dmesg, model = read(a.guest_log), read(a.dmesg), read(a.model_log)
    checks = []

    def check(name, ok, detail):
        checks.append(dict(name=name, ok=bool(ok), detail=detail))

    acpi = dict(re.findall(r"\[fakefch\] acpi (\S+) status=\S* driver=(\S*)", guest))
    chips = re.findall(r"\[fakefch\] gpiochip (\S+) label=(\S*) ngpio=(\d*) dev=(\S*)", guest)
    amdchip = [c for c in chips if c[1] == "AMDI0030:00"]
    check("gpio", acpi.get("AMDI0030:00") == "amd_gpio" and amdchip and amdchip[0][2] == "256",
          "AMDI0030:00->%s chip=%s" % (acpi.get("AMDI0030:00", "absent"),
                                         ("%s ngpio=%s" % (amdchip[0][0], amdchip[0][2])) if amdchip else "none"))

    want = ["AMDI0010:%02d" % k for k in range(a.i2c_count)]
    adapters = re.findall(r"\[fakefch\] i2c (i2c-\d+) name=Synopsys DesignWare I2C adapter", guest)
    bound = [w for w in want if acpi.get(w) == "i2c_designware"]
    check("i2c", len(bound) == len(want) and len(adapters) >= len(want),
          "bound %s of %s; %d DesignWare adapters" % (",".join(bound) or "none", ",".join(want), len(adapters)))

    cl = re.findall(r"\[fakefch\] i2c (i2c-[A-Z0-9]+:\d+) name=(\S+) driver=(\S*)", guest)
    hidcl = [c for c in cl if c[2] == "i2c_hid_acpi"]
    check("i2c-client", hidcl, "; ".join("%s(%s)->%s" % c for c in cl) or "no I2C clients")
    hidd = re.findall(r"\[fakefch\] hid (\S+) driver=(\S*)", guest)
    mt = re.search(r"hid-multitouch \S+: input,hidraw\d+: I2C HID v1\.00 \S+ \[([^\]]+)\] on (\S+)", dmesg)
    check("hid", any(dv == "hid-multitouch" for _, dv in hidd) and mt,
          ("%s on %s" % (mt.group(1), mt.group(2)) if mt else "no hid-multitouch line") +
          "; " + ", ".join("%s->%s" % h for h in hidd))

    devs = re.findall(r'EVCAP dev (\S+) name="([^"]*)" .*? props=(\S*) ev=', guest)
    tp = [dv for dv in devs if dv[1].endswith("Touchpad")]
    detail, ok = "no Touchpad evdev node", False
    if tp:
        path, name, props = tp[0]
        absr = {int(c): (int(mn), int(mx), int(res)) for (p, c, mn, mx, res) in
                re.findall(r"EVCAP abs (\S+) code=(\d+) min=(-?\d+) max=(-?\d+) fuzz=\S+ flat=\S+ res=(\d+)", guest)
                if p == path}
        pr = set(int(x) for x in props.split(",") if x)
        wantabs = {53: (0, 1216, 12), 54: (0, 680, 12), 47: (0, 4, 0)}
        bad = ["abs %d=%s want %s" % (c, absr.get(c), w) for c, w in wantabs.items() if absr.get(c) != w]
        if not {0, 2} <= pr:
            bad.append("props=%s want POINTER(0)+BUTTONPAD(2)" % sorted(pr))
        ok = not bad
        detail = '%s "%s" props=%s X=%s Y=%s%s' % (path, name, sorted(pr), absr.get(53), absr.get(54),
                                                  ("; " + "; ".join(bad)) if bad else "")
    check("input", ok, detail)

    def irq_line(rx):
        for line in guest.splitlines():
            m = re.match(r"\s*(\d+):((?:\s+\d+)+)\s+(.*)$", line)
            if m and re.search(rx, m.group(3)):
                return int(m.group(1)), sum(int(x) for x in m.group(2).split()), m.group(3).strip()
        return None
    tpl = irq_line(r"SYNA7E7E|i2c_hid|TPD0")
    ctl = irq_line(r"pinctrl_amd")
    ok = (tpl is not None and re.search(r"amd_gpio\s+%d\b" % a.tp_pin, tpl[2]) is not None and tpl[1] > 0
          and ctl is not None and "IO-APIC" in ctl[2] and ctl[1] > 0)
    extra = ""
    if a.lines == "separate":
        # real DSDT flags: GPIO level (fasteoi) on its own line, each I2C
        # controller edge-triggered on its own line, the touchpad's controller fired
        i2cl = [irq_line(r"AMDI0010:%02d\b" % k) for k in range(a.i2c_count)]
        bad = []
        if ctl and ("fasteoi" not in ctl[2] or "AMDI0010" in ctl[2]):
            bad.append("pinctrl_amd not alone on a level line [%s]" % ctl[2])
        for k, l in enumerate(i2cl):
            if l is None or "edge" not in l[2] or "pinctrl_amd" in l[2]:
                bad.append("AMDI0010:%02d %s" % (k, ("[%s]" % l[2]) if l else "no line"))
        if len({l[0] for l in i2cl if l} | ({ctl[0]} if ctl else set())) != a.i2c_count + 1:
            bad.append("lines not distinct")
        if not any(l and l[1] > 0 for l in i2cl):
            bad.append("no I2C controller interrupt fired")
        ok = ok and not bad
        extra = "; i2c " + ", ".join(("irq %d count %d" % l[:2]) if l else "-" for l in i2cl) + \
                ("; " + "; ".join(bad) if bad else "")
    check("irq", ok, "touchpad %s; controller %s%s" % (
        ("irq %d count %d [%s]" % tpl) if tpl else "no /proc/interrupts line",
        ("irq %d count %d [%s]" % ctl) if ctl else "no pinctrl_amd line", extra))

    rb = re.findall(r"\[fakefch\] rebind (\d+) ctl=(\S*) driver=(\S*) hid-while-unbound=(\d+) hid=(\S*)", guest)
    tps = [dv for dv in devs if dv[1].endswith("Touchpad")]
    bad = ["cycle %s: %s driver=%s unbound-hid=%s hid=%s" % r for r in rb
           if r[2] != "i2c_designware" or r[3] != "0" or "hid-multitouch" not in r[4]]
    check("rebind", len(rb) == 2 and not bad and len(tps) >= 2,
          ("%d unbind/bind cycles of %s, Touchpad evdev nodes seen %d" % (len(rb), rb[0][1] if rb else "?", len(tps)))
          + ("; " + "; ".join(bad) if bad else ""))

    if a.pmc != "none":
        pmc_checks(a.pmc, guest, model, check)

    hits = []
    bad = BAD + (PMC_BAD if a.pmc != "none" else [])
    for line in dmesg.splitlines():
        for pat, what in bad:
            if what == "kernel splat" and not MINE.search(line):
                continue
            if re.search(pat, line):
                hits.append("%s: %s" % (what, line.strip()))
                break
    check("dmesg", dmesg and not hits, ("%d lines clean" % len(dmesg.splitlines())) if not hits else " | ".join(hits[:6]))

    runs = model.split("fakefch: host ext size=")
    if len(runs) > 2:
        model = "fakefch: host ext size=" + runs[-1]
    lint = [l for l in model.splitlines() if "HWLINT" in l]
    passed = None
    for passed in re.finditer(r"fakefch: (PASS|FAIL) (.*)", model):
        pass
    check("model", not lint and passed and passed.group(1) == "PASS",
          (passed.group(0) if passed else "no PASS/FAIL line") + ("; " + " | ".join(lint[:4]) if lint else ""))

    script, sent = parse_frames(model)
    ev = evdev_frames(guest)
    if not script:
        check("gestures", False, "no gesture script in model log")
    else:
        problems = []
        if len(sent) != len(script):
            problems.append("device sent %d of %d scripted frames" % (len(sent), len(script)))
        if len(ev) != len(sent):
            problems.append("evdev has %d frames for %d sent reports" % (len(ev), len(sent)))
        mism = 0
        for f, e in zip(sent, ev):
            want = sorted((x, y) for (_, tip, x, y) in f["c"] if tip)
            if e["active"] != want or e["left"] != f["btn"] or e["touch"] != (1 if want else 0):
                mism += 1
                if mism <= 3:
                    problems.append("frame %d (%s): evdev active=%s left=%d, device sent %s btn=%d" %
                                    (f["n"], f["g"], e["active"], e["left"], want, f["btn"]))
        check("gestures", not problems, ("%d frames reproduced exactly" % len(ev)) if not problems else "; ".join(problems))

    width = max(len(c["name"]) for c in checks)
    for c in checks:
        print("%-*s  %s  %s" % (width, c["name"], "PASS" if c["ok"] else "FAIL", c["detail"]))
    ok = all(c["ok"] for c in checks)
    print("VERDICT: %s" % ("PASS" if ok else "FAIL"))
    if a.json:
        with open(a.json, "w") as f:
            json.dump(dict(pass_=ok, checks=checks), f, indent=1)
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
