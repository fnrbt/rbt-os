#!/usr/bin/env python3
"""Strict Linux-mt7921e verdict for the fakewifi MT7922 model.

Usage: mt7922_verdict.py RUNDIR [--tests "..."] [--json FILE]

RUNDIR (from run_mt7922.sh) holds serial.log (guest "[t] ..." result lines and
raw dmesg between "[probe] dmesg-begin/-end") and model.log.
Each check is PASS / FAIL / SKIP.  Any FAIL -> exit 1.
"""
import argparse, json, os, re, sys

DRV = r"(mt7921e|mt7921|mt76|mt792x|ieee80211 phy\d+|phy\d+:|wlan\d|cfg80211)"
BAD = [
    (r"Message [0-9a-f]+ \(seq \d+\) timeout", "mcu-timeout"),
    (r"Timeout for (driver own|initializing firmware)|driver own failed|firmware own failed", "own-timeout"),
    (r"hardware init failed|Failed to (get patch semaphore|start patch|send patch|send firmware|start WM firmware|release patch semaphore)|Download request failed|Invalid firmware", "fw-load"),
    (r"chip reset|Chip reset|coredump|fw_assert|Firmware assert", "chip-reset"),
    (r"Access currently unsupported address", "bad-address"),
    (r"register device failed|register debugfs failed|thermal init failed", "register"),
    (r"failed|Failed|error|Error|timeout|Timeout|timed out", "driver-error"),
]
KERNEL_BAD = [
    (r"WARNING:|BUG:|Oops|Call Trace|general protection|kernel panic|hung_task|soft lockup|rcu.*stall", "kernel-splat"),
    (r"irq \d+: nobody cared|Disabling IRQ", "irq-storm"),
]
# Lines that are fine on any machine (no regulatory db signature check in the initrd, etc.)
ADVISORY = [
    r"cfg80211: Loading compiled-in X\.509 certificates",
    r"cfg80211: loaded regulatory\.db",
    r"failed to load regulatory\.db",
    r"Direct firmware load for regulatory\.db",
    r"ASPM: ",
]
EXPECT = [
    (r"ASIC revision: 7922", "asic-revision"),
    (r"HW/SW Version: 0x[0-9a-f]+, Build Time:", "patch-loaded"),
    (r"WM Firmware Version: .*Build Time:", "wm-loaded"),
]


def read(p):
    try:
        with open(p, "rb") as f:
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


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--tests", default="probe up reload")
    ap.add_argument("--json")
    a = ap.parse_args()
    serial = read(os.path.join(a.rundir, "serial.log"))
    model = read(os.path.join(a.rundir, "model.log"))
    tests = a.tests.split()
    res = {}
    notes = []

    def check(name, ok, detail=""):
        res[name] = {"verdict": "PASS" if ok else "FAIL", "detail": detail}

    lines, have = dmesg_lines(serial)
    check("dmesg-captured", have)
    # The roam test powers an AP off on purpose; mac80211 may still try it from a
    # cached scan result before the next scan, and that auth must time out.  Only
    # the AP the guest announced is excused, nothing else.
    gone = [re.escape(b) for b in re.findall(r"\[t\] roam-ap-off ([0-9a-f:]{17})", serial)]
    expected = [rf"authentication with {b} timed out" for b in gone]
    problems = []
    for lvl, msg in lines:
        if any(re.search(p, msg) for p in ADVISORY + expected):
            continue
        for pat, tag in KERNEL_BAD:
            if re.search(pat, msg):
                problems.append(f"{tag}: {msg}")
        if re.search(DRV, msg) or (lvl is not None and lvl <= 3 and re.search(r"mt79|wlan|phy", msg)):
            for pat, tag in BAD:
                if re.search(pat, msg):
                    problems.append(f"{tag}: {msg}")
                    break
            else:
                if lvl is not None and lvl <= 3:
                    problems.append(f"err-level: {msg}")
    check("dmesg-strict", not problems, "; ".join(problems[:12]))
    text = "\n".join(m for _, m in lines)
    for pat, tag in EXPECT:
        check(tag, re.search(pat, text) is not None)

    t = {}
    for m in re.finditer(r"^\[t\] (\S+) (\S+)(.*)$", serial, re.M):
        t.setdefault(m.group(1), []).append((m.group(2), m.group(3).strip()))
    for name in ["probe", "up", "scan", "scan6g", "psc", "connect", "dhcp", "ping", "wpa2", "wpa3", "auth-recovery", "roam", "ps", "rfkill", "wowlan", "apdeauth", "apdisassoc", "reload", "rmmod"]:
        key = name
        if name == "rmmod":
            if "reload" not in tests:
                continue
        elif name not in tests and not (name in ("dhcp", "ping") and any(x in tests for x in ("connect", "wpa2", "wpa3"))):
            res[name] = {"verdict": "SKIP", "detail": ""}
            continue
        r = t.get(key, [])
        ok = bool(r) and all(v == "OK" for v, _ in r)
        check(name, ok, " | ".join(d for _, d in r) if r else "no result line")
    if "scan" in tests and res.get("scan", {}).get("verdict") == "PASS":
        m = re.search(r"\[t\] scan OK bss=(\d+)", serial)
        if m and int(m.group(1)) == 0:
            res["scan"] = {"verdict": "FAIL", "detail": "no BSS found"}

    if "scan6g" in tests and res.get("scan6g", {}).get("verdict") == "PASS":
        if not re.search(r"\[t\] scan6g OK .*freq: ?6135", serial):
            res["scan6g"] = {"verdict": "FAIL", "detail": "6 GHz AP (6g:37, 6135 MHz) not in the scan"}

    if "psc" in tests and res.get("psc", {}).get("verdict") == "PASS":
        # the firmware must have been handed PSC-only 6 GHz lists (co-located / plain scan) and a
        # non-PSC channel only on request, which it scanned passively (no probe requests there)
        six = re.findall(r"scan \d+: 6 GHz channels \[[^\]]*\] \((\d+) PSC, (\d+) non-PSC\)", model)
        psc_only = any(int(a) > 0 and int(b) == 0 for a, b in six)
        nonpsc = any(int(b) > 0 for a, b in six)
        st = [l for l in model.splitlines() if "status: " in l and "passive6g=" in l]
        m = re.search(r"probes6g=(\d+) passive6g=(\d+)", st[-1]) if st else None
        why = []
        if not psc_only:
            why.append("no PSC-only 6 GHz scan request reached the firmware")
        if not nonpsc:
            why.append("the requested non-PSC channel never reached the firmware")
        if not m or int(m.group(2)) == 0:
            why.append("no passive non-PSC 6 GHz channel visit")
        if why:
            res["psc"] = {"verdict": "FAIL", "detail": "; ".join(why)}
        else:
            res["psc"]["detail"] += f" [fw 6 GHz probes={m.group(1)} (PSC only), passive non-PSC visits={m.group(2)}]"
    if "wowlan" in tests and res.get("wowlan", {}).get("verdict") == "PASS":
        # the firmware side of WoWLAN, from the model log, in order
        ctl = read(os.path.join(a.rundir, "ctl.log"))
        steps = [
            (r"WoW start: triggers 0x[0-9a-f]+ \([^)]*magic[^)]*disconnect[^)]*\), wakeup via HIF 2", "WoW armed for magic+disconnect over PCIe"),
            (r"OFFLOAD bss \d+: ARP offload on \(suspend\)", "ARP offload enabled for suspend"),
            (r"HIF suspended: WoW armed", "host interface suspended with WoW armed"),
            (r"WoW wake: magic packet; PME# asserted", "magic packet woke the host (PME#)"),
            (r"HIF resumed", "host interface resumed"),
            (r"WoW stop", "WoW stopped after resume"),
            (r"OFFLOAD bss \d+: ARP offload off \(resume\)", "ARP offload back to runtime"),
        ]
        pos, missing = 0, []
        for pat, what in steps:
            m = re.compile(pat).search(model, pos)
            if not m:
                missing.append(what)
            else:
                pos = m.end()
        if "PME relay" not in ctl:
            missing.append("PME# was not relayed to the platform")
        st = [l for l in model.splitlines() if "status: " in l and "wow starts=" in l]
        held = re.search(r"rx_held=(\d+)", st[-1]) if st else None
        arpw = re.search(r"fw_arp_wow=(\d+)", st[-1]) if st else None
        if not arpw or int(arpw.group(1)) == 0:
            missing.append("the firmware did not answer ARP while the host slept")
        if not held or int(held.group(1)) == 0:
            missing.append("no frame was held back by the firmware during suspend")
        wirq = re.search(r"\[wowlan\] resumed rc=\w+ wakeup_irq=(\S+)", serial)
        if wirq and wirq.group(1) not in ("1", "?"):
            missing.append(f"the system woke from IRQ {wirq.group(1)}, not the relayed PME# (i8042 IRQ 1)")
        if missing:
            res["wowlan"] = {"verdict": "FAIL", "detail": "; ".join(missing)}
        else:
            res["wowlan"]["detail"] += f" [fw: magic-packet wake with PME#, ARP offload in suspend, {held.group(1)} frame(s) held back]"
    for kick in ("apdeauth", "apdisassoc"):
        if kick in tests and res.get(kick, {}).get("verdict") == "PASS":
            # the WPA3 run's frame is a CCMP-protected robust management frame: the hardware
            # decrypts it (mt76 then checks its PN in the management PN space)
            st = [l for l in model.splitlines() if "status: " in l and "rx_dec_mgmt=" in l]
            m = re.search(r"rx_dec_mgmt=(\d+)", st[-1]) if st else None
            if not m or int(m.group(1)) == 0:
                res[kick] = {"verdict": "FAIL", "detail": "no protected management frame decrypted by the firmware/hardware"}
            else:
                res[kick]["detail"] += f" [hw-decrypted mgmt frames={m.group(1)}]"
    if "ps" in tests and res.get("ps", {}).get("verdict") == "PASS":
        st = [l for l in model.splitlines() if "status: " in l and "ps dozes=" in l]
        kv = {}
        if st:
            for k, v in re.findall(r"(\w+)=(\S+)", st[-1].split(" ps ", 1)[-1]):
                kv.setdefault(k, v)
        def n(k):
            try:
                return int(kv.get(k, "0"))
            except ValueError:
                return 0
        wired = re.search(r"wired arp=(\d+)/(\d+) ping=(\d+)/(\d+)", st[-1]) if st else None
        ping_rx = int(wired.group(4)) if wired else 0
        detail = (f" [fw dozes={n('dozes')} wakes={n('wakes')} tim_wakes={n('tim_wakes')}"
                  f" dtim_listens={n('dtim_listens')} fw_arp={n('fw_arp')} inbound_ping={ping_rx}]")
        why = []
        if n("dozes") == 0:
            why.append("firmware never dozed")
        if n("tim_wakes") == 0:
            why.append("no TIM wake for inbound unicast")
        if n("fw_arp") == 0:
            why.append("firmware ARP offload never answered")
        if ping_rx == 0:
            why.append("no echo reply to the inbound pings")
        if why:
            res["ps"] = {"verdict": "FAIL", "detail": "; ".join(why) + detail}
        else:
            res["ps"]["detail"] += detail
    if "roam" in tests and res.get("roam", {}).get("verdict") == "PASS":
        if not re.search(r"beacon loss on bss", model):
            notes.append("roam: no firmware beacon-loss event (mac80211 detected the loss itself)")
    # model self-check
    msum = re.findall(r"(PASS|FAIL) fw=.*", model)
    perr = re.findall(r"MCU protocol: .*", model)
    check("model-protocol", not perr, "; ".join(perr[:6]))
    unh = sorted(set(re.findall(r"unhandled (?:CE|EXT|UNI) \S+", model)))
    check("model-commands", not unh, ", ".join(unh))
    # model faults (exceptions in a handler, DMA fetch failures): the device itself broke
    merr = re.findall(r"\] error: (.{0,160})", model)
    check("model-errors", not merr, f"{len(merr)} error lines, first: {merr[0]}" if merr else "")
    lints = re.findall(r"hw-lint: .*", model)
    if lints:
        notes.append(f"{len(lints)} hw-lint lines, first: {lints[0]}")
    unk = re.findall(r"(unhandled \S+ \S+|unmodelled register 0x[0-9a-f]+|unknown tag \d+|legacy \S+ is not a RAM-firmware command)", model)
    if unk:
        notes.append("model unknowns: " + ", ".join(sorted(set(unk))[:20]))

    fail = [k for k, v in res.items() if v["verdict"] == "FAIL"]
    for k, v in res.items():
        print(f"{v['verdict']:4} {k:16} {v['detail'][:400]}")
    for n in notes:
        print("NOTE", n)
    print("VERDICT:", "FAIL" if fail else "PASS")
    if a.json:
        with open(a.json, "w") as f:
            json.dump({"checks": res, "notes": notes, "fail": fail}, f, indent=1)
    return 1 if fail else 0


if __name__ == "__main__":
    sys.exit(main())
