#!/usr/bin/env python3
"""Judge a fakebt Linux oracle run (serial.log + model.log in RUNDIR).

checks:
  dmesg-strict  no Bluetooth/btusb/btintel/btmtk/usb/xhci errors or warnings
                (by log level <= 4 or by wording), no kernel splats
  probe         btusb bound and the vendor setup ran to the end
                (ax211: firmware found, loaded, booted, DDC applied, timestamp;
                 mt7922: HW/SW version + device setup time)
  setup/power/cycle   the guest's OK lines
  model         model log ends with PASS (no HWLINT)
Exit 0 iff every check passes.
"""
import argparse, json, re, sys

BAD = [
    (r"(Bluetooth|btusb|btintel|btmtk).*(fail|Fail|error|Error|timeout|timed out|Malformed|Unsupported|unexpected|"
     r"Unknown|unknown|mismatch|Invalid|invalid|too short|Bad flag|corrupted|unresponded)", "bluetooth"),
    (r"usb \S+: (device descriptor read|device not accepting address|unable to enumerate|can't set config|"
     r"config \d+ has an invalid|invalid descriptor|descriptor type mismatch|parse error)", "usb enum"),
    (r"xhci_hcd.*(ERROR|WARN|error|Transfer error|Babble|underrun|overrun)", "xhci"),
    (r"(BUG|WARNING|Oops|general protection|Call Trace|kernel panic|RIP:|hung_task)", "kernel splat"),
]
# Warnings real hardware also produces: the driver itself sets the quirk and
# hci_sync prints the whole quirk table unconditionally.
ALLOW = {
    # btusb.c: every BTUSB_MEDIATEK device gets HCI_QUIRK_BROKEN_ENHANCED_SETUP_SYNC_CONN
    "mt7922": [r"Bluetooth: hci0: HCI Enhanced Setup Synchronous Connection command is advertised, but not supported\."],
}
EXPECT = {
    "ax211": [r"Bluetooth: hci0: Bootloader timestamp 2019\.40 buildtype 1 build 38",
              r"Bluetooth: hci0: Found device firmware: intel/ibt-0040-0041\.sfi",
              r"Bluetooth: hci0: Firmware loaded in \d+ usecs",
              r"Bluetooth: hci0: Device booted in \d+ usecs",
              r"Bluetooth: hci0: Found Intel DDC parameters: intel/ibt-0040-0041\.ddc",
              r"Bluetooth: hci0: Applying Intel DDC parameters completed",
              r"Bluetooth: hci0: Firmware timestamp 2026\.5 buildtype 1 build \d+"],
    "mt7922": [r"Bluetooth: hci0: HW/SW Version: 0x008a008a, Build Time: \d+",
               r"Bluetooth: hci0: Device setup in \d+ usecs"],
}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir"); ap.add_argument("--profile", default="ax211")
    ap.add_argument("--tests", default="setup power cycle"); ap.add_argument("--json")
    a = ap.parse_args()
    serial = open(f"{a.rundir}/serial.log", errors="replace").read()
    m = re.search(r"\[probe\] dmesg-begin\r?\n(.*?)\[probe\] dmesg-end", serial, re.S)
    dm = m.group(1) if m else ""
    items = []
    add = lambda n, ok, d: items.append({"check": n, "ok": bool(ok), "detail": d})
    probs = []
    allow = [re.compile(p) for p in ALLOW.get(a.profile, [])]
    for ln in dm.splitlines():
        if any(p.search(ln) for p in allow):
            continue
        mm = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", ln)
        lvl, txt = (int(mm.group(1)) & 7, mm.group(2)) if mm else (None, ln.strip())
        if lvl is not None and lvl <= 4 and re.search(r"Bluetooth|btusb|btintel|btmtk|usb \d|xhci", txt):
            probs.append(f"<{lvl}> {txt}"); continue
        for pat, what in BAD:
            if re.search(pat, txt):
                probs.append(f"{what}: {txt}"); break
    add("dmesg-strict", dm and not probs, "; ".join(probs[:10]) or ("clean" if dm else "no dmesg"))
    miss = [p for p in EXPECT.get(a.profile, []) if not re.search(p, dm)]
    bound = re.search(r"usbcore: registered new interface driver btusb", dm)
    add("probe", bound and not miss, "missing: " + "; ".join(miss) if miss else "vendor setup complete")
    try:
        wd = open(f"{a.rundir}/watchdog.txt").read().strip()
    except OSError:
        wd = ""
    wstep = re.search(r"step=(\S+)", wd).group(1) if wd else None
    add("deadlines", not wd, wd or "every step within its deadline")
    for t in a.tests.split():
        if t == wstep:
            add(t, False, wd); continue
        ok = re.search(rf"\[bt\] OK {t}\b", serial)
        fail = re.findall(rf"\[bt\] FAIL {t}\b.*", serial)
        add(t, ok and not fail, fail[0] if fail else ("ok" if ok else "no result"))
    try:
        ml = open(f"{a.rundir}/model.log", errors="replace").read()
    except OSError:
        ml = ""
    lint = [l for l in ml.splitlines() if "HWLINT" in l]
    fin = re.findall(r"\[fakebt\] (PASS|FAIL) (.*)", ml)
    add("model", fin and fin[-1][0] == "PASS" and not lint, (lint[0] if lint else (fin[-1][1] if fin else "no final line")))
    for it in items:
        print(f"{'PASS' if it['ok'] else 'FAIL'}  {it['check']:<13} {it['detail']}")
    ok = all(i["ok"] for i in items)
    print(f"VERDICT: {'PASS' if ok else 'FAIL'}")
    if a.json:
        json.dump({"ok": ok, "items": items}, open(a.json, "w"), indent=1)
    sys.exit(0 if ok else 1)


main()
