#!/usr/bin/env python3
"""Judge a fakebt Linux oracle run (serial.log + model.log in RUNDIR).

checks:
  dmesg-strict  no Bluetooth/btusb/btintel/btmtk/usb/xhci errors or warnings
                (by log level <= 4 or by wording), no kernel splats
  probe         btusb bound and the vendor setup ran to the end
                (ax211: firmware found, loaded, booted, DDC applied, timestamp;
                 mt7922: HW/SW version + device setup time)
  deadlines     the VM and each guest step finished before its deadline
  hci           successful raw Read Local Version Command Complete from hci0
  guest steps   the guest's OK lines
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
# btusb sets this quirk unconditionally on MT7922; hci_sync reports the
# unsupported command even for real hardware.
MTK_SYNC_QUIRK = "Bluetooth: hci0: HCI Enhanced Setup Synchronous Connection command is advertised, but not supported."
# Unbinding btusb while the interface is up: usbcore disables the endpoints
# first, so btusb's resubmit gets -ENOENT from usb_submit_urb() (no endpoint in
# the host's own tables; the device is not involved).  Accepted only between
# the markers the guest writes to /dev/kmsg around its own unbinds.
UNBIND_RESUBMIT = re.compile(r"Bluetooth: hci0: urb \S+ failed to resubmit \(2\)")
MANUFACTURER = {"ax211": 2, "mt7922": 70}

EXPECT = {
    "ax211": [r"Bluetooth: hci0: Bootloader timestamp 2019\.40 buildtype 1 build 38",
              r"Bluetooth: hci0: Found device firmware: intel/ibt-0040-0041\.sfi",
              r"Bluetooth: hci0: Firmware loaded in \d+ usecs",
              r"Bluetooth: hci0: Device booted in \d+ usecs",
              r"Bluetooth: hci0: Found Intel DDC parameters: intel/ibt-0040-0041\.ddc",
              r"Bluetooth: hci0: Applying Intel DDC parameters completed"],
    "mt7922": [r"Bluetooth: hci0: HW/SW Version: 0x008a008a, Build Time: \d+",
               r"Bluetooth: hci0: Device setup in \d+ usecs"],
}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir"); ap.add_argument("--profile", default="ax211", choices=MANUFACTURER)
    ap.add_argument("--tests", default="setup power cycle"); ap.add_argument("--json")
    a = ap.parse_args()
    serial = open(f"{a.rundir}/serial.log", errors="replace").read()
    m = re.search(r"\[probe\] dmesg-begin\r?\n(.*?)\[probe\] dmesg-end", serial, re.S)
    dm = m.group(1) if m else ""
    items = []
    add = lambda n, ok, d: items.append({"check": n, "ok": bool(ok), "detail": d})
    probs = []
    unbinding = False
    for ln in dm.splitlines():
        mm = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", ln)
        lvl, txt = (int(mm.group(1)) & 7, mm.group(2)) if mm else (None, ln.strip())
        if "fakebt-oracle: unbind " in txt:
            unbinding = txt.endswith("begin")
            continue
        if unbinding and UNBIND_RESUBMIT.fullmatch(txt):
            continue
        if a.profile == "mt7922" and txt == MTK_SYNC_QUIRK:
            continue
        if lvl is not None and lvl <= 4 and re.search(r"Bluetooth|btusb|btintel|btmtk|usb \d|xhci", txt):
            probs.append(f"<{lvl}> {txt}"); continue
        for pat, what in BAD:
            if re.search(pat, txt):
                probs.append(f"{what}: {txt}"); break
    add("dmesg-strict", dm and not probs, "; ".join(probs[:10]) or ("clean" if dm else "no dmesg"))
    miss = [p for p in EXPECT.get(a.profile, []) if not re.search(p, dm)]
    if a.profile == "ax211":
        # The operational firmware must report the build that was downloaded:
        # file version NN-WW.YY -> "timestamp 20YY.WW" and build low byte NN.
        fw = re.search(r"hci0: Firmware Version: (\d+)-(\d+)\.(\d+)", dm)
        ts = re.search(r"hci0: Firmware timestamp (\d+)\.(\d+) buildtype 1 build (\d+)", dm)
        if not (fw and ts and (int(ts[1]) - 2000, int(ts[2]), int(ts[3]) & 0xFF) == (int(fw[3]), int(fw[2]), int(fw[1]))):
            miss.append(f"running firmware ({ts and ts[0]}) is not the downloaded one ({fw and fw[0]})")
    bound = re.search(r"usbcore: registered new interface driver btusb", dm)
    add("probe", bound and not miss, "missing: " + "; ".join(miss) if miss else "vendor setup complete")
    try:
        wd = open(f"{a.rundir}/watchdog.txt").read().strip()
    except FileNotFoundError:
        wd = ""
    add("deadlines", not wd, wd or "every step within its deadline")
    # hcitool prints the real HCI event followed by its payload. 0x0e is
    # Command Complete: Num_HCI_Command_Packets, opcode 0x1001, status, version.
    event = re.search(
        r"^\[bt\] hci: > HCI Event: 0x0e plen 12[ \t]*\r?\n"
        r"^\[bt\] hci: +((?:[0-9a-f]{2} +){11}[0-9a-f]{2})[ \t]*\r?$",
        serial, re.I | re.M,
    )
    payload = bytes.fromhex(event[1]) if event else b""
    hci = payload[1:4] == b"\x01\x10\x00" and int.from_bytes(payload[8:10], "little") == MANUFACTURER[a.profile]
    add("hci", hci, f"Read Local Version Command Complete: {payload.hex(' ')}" if payload else "no Read Local Version Command Complete")
    for t in a.tests.split():
        step = re.escape(t)
        ok = re.search(rf"^\[bt\] OK {step}\b", serial, re.M)
        fail = re.findall(rf"^\[bt\] FAIL {step}\b.*", serial, re.M)
        add(t, ok and not fail, fail[0] if fail else ("ok" if ok else "no result"))
    try:
        ml = open(f"{a.rundir}/model.log", errors="replace").read()
    except OSError:
        ml = ""
    lint = [l for l in ml.splitlines() if "HWLINT" in l]
    fin = re.findall(r"\[fakebt\] (PASS|FAIL) (.*)", ml)
    add("model", fin and fin[-1][0] == "PASS" and not lint, (lint[0] if lint else (fin[-1][1] if fin else "no final line")))
    if "hid" in a.tests.split():
        hid = fin and re.search(r"peer\[fakebt-peer paired=1 reuse=[1-9]\d* echo=\d+ hid=14 voice=\d+\]", fin[-1][1])
        add("hid-reconnect", hid, "one bond, key reused, fourteen transmitted HID reports" if hid else
            "peer did not observe bonded HID traffic on both connections")
    if "audio" in a.tests.split():
        voice = fin and re.search(r" voice=[34]\]", fin[-1][1])
        add("audio-peer", voice, "peer received at least three SCO frames" if voice else
            "peer did not observe the expected SCO traffic")
    for it in items:
        print(f"{'PASS' if it['ok'] else 'FAIL'}  {it['check']:<13} {it['detail']}")
    ok = all(i["ok"] for i in items)
    print(f"VERDICT: {'PASS' if ok else 'FAIL'}")
    if a.json:
        json.dump({"ok": ok, "items": items}, open(a.json, "w"), indent=1)
    sys.exit(0 if ok else 1)


main()
