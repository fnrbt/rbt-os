#!/usr/bin/env python3
"""Linux verdict for the UAC2 dock audio (fakeusb dock-audio, multi hook
`headset`): snd-usb-audio on the ThinkPad USB-C Dock Gen2 USB Audio.

  uac2_verdict.py --guest-log F --dmesg F --model-log F [--ctl-log F] [--json F]

Checks (one OK/FAIL line each, then "VERDICT PASS|FAIL"):
  enum      usbcore enumerated 17ef:30d1 at full speed with its product string
  bind      snd-usb-audio made an ALSA card for it (guest found /proc/asound)
  dmesg     no usb / snd-usb-audio error, warning or failed request in dmesg
  play-*    every aplay stream reached the device frame-exact (model log:
            pattern ok == frames sent, bad 0, no irregular packet, the
            rate/format the guest asked for)
  capture   the mic captures at 48 and 44.1 kHz are frame-exact (guest uac2pat)
  jack      headset -> headphone -> none -> headset reached the ALSA jack
            controls through the interrupt endpoint (guest), relayed over QMP
  model     the model saw no protocol violation (no HWLINT) and passed
  guest     the guest script finished
"""
import argparse
import json
import re
import sys

PLAYS = [(96000, 48000, 16), (96000, 96000, 24), (88200, 44100, 16)]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--guest-log", required=True)
    ap.add_argument("--dmesg", required=True)
    ap.add_argument("--model-log", required=True)
    ap.add_argument("--ctl-log")
    ap.add_argument("--json")
    a = ap.parse_args()

    def rd(p):
        try:
            return open(p, errors="replace").read().replace("\r", "")
        except OSError:
            return ""

    guest, dmesg, model = rd(a.guest_log), rd(a.dmesg), rd(a.model_log)
    ctl = rd(a.ctl_log) if a.ctl_log else ""
    g = [l for l in guest.splitlines() if l.startswith("MULTI-HEADSET")]
    res = []

    def chk(name, ok, msg):
        res.append({"check": name, "ok": bool(ok), "msg": msg})
        print(("OK   " if ok else "FAIL ") + f"{name}: {msg}")

    # enum
    m = re.search(r"usb (\S+): new full-speed USB device number \d+ using xhci_hcd", dmesg)
    ids = "idVendor=17ef, idProduct=30d1" in dmesg
    prod = "Product: ThinkPad USB-C Dock Gen2 USB Audio" in dmesg
    chk("enum", m and ids and prod,
        f"full speed {'yes' if m else 'no'}, 17ef:30d1 {'yes' if ids else 'no'}, product string {'yes' if prod else 'no'}")
    # bind
    card = next((l for l in g if " OK card " in l), None)
    chk("bind", card is not None, card.split("OK ", 1)[1] if card else "no ALSA card for 17ef:30d1")
    # dmesg: usb / snd-usb-audio problems
    bad = [l for l in dmesg.splitlines()
           if re.search(r"usb|snd|xhci", l, re.I)
           and re.search(r"error|fail|cannot|unable|timeout|bogus|invalid|not valid|warn|unexpected|reset", l, re.I)
           and not re.search(r"reset (full|high)-speed USB device|registered new|USB hub found", l)]
    chk("dmesg", not bad, f"{len(bad)} problem line(s)" + (": " + bad[0].strip()[:160] if bad else ""))
    # playback at the device
    lines = [l for l in model.splitlines() if "uac2: playback" in l]
    for frames, rate, bits in PLAYS:
        hit = None
        for l in lines:
            r = re.search(r"rate (\d+) bits (\d+) ch (\d+) frames (\d+) pattern ok (\d+) bad (\d+) tail (\d+) "
                          r"lead-zero (\d+) packets (\d+) irregular (\d+) measured-rate (\d+) first-frame (-?\d+)", l)
            if r and int(r.group(1)) == rate and int(r.group(2)) == bits:
                hit = r
                if int(r.group(5)) == frames:
                    break
        if hit is None:
            chk(f"play-{rate}-{bits}", False, "no stream at the device")
            continue
        okf, badf, irr = int(hit.group(5)), int(hit.group(6)), int(hit.group(10))
        meas = int(hit.group(11))
        first = int(hit.group(12))
        chk(f"play-{rate}-{bits}", okf == frames and badf == 0 and irr == 0 and first == 0 and int(hit.group(3)) == 2,
            f"pattern ok {okf}/{frames} from frame {first} bad {badf}, {irr} irregular packet(s), measured {meas} Hz "
            f"(tail {hit.group(7)} lead-zero {hit.group(8)})")
    # capture
    for rate in (48000, 44100):
        l = next((x for x in g if f"capture mic {rate} Hz" in x), None)
        chk(f"capture-{rate}", l is not None and " OK " in l, l.split(" ", 2)[2] if l else "no capture")
    # jack
    want = ["jack controls", "headset plugged at boot", "jack headphone", "no mic: capture is silence",
            "jack none", "jack headset"]
    for w in want:
        l = next((x for x in g if w in x and (" OK " in x or " FAIL " in x)), None)
        chk(f"jack: {w}", l is not None and " OK " in l, l.split(" ", 2)[2] if l else "not run")
    relays = [l for l in ctl.splitlines() if l.strip()]
    chk("ctl relay", len(relays) == 4 and all("-> ok" in l for l in relays),
        f"{len(relays)} ctl relay(s): " + "; ".join(l.split(" ", 1)[1] for l in relays)[:200])
    # model
    lint = [l for l in model.splitlines() if "HWLINT" in l]
    fin = [l for l in model.splitlines() if re.search(r"\] (PASS|FAIL) ctrl=", l)]
    chk("model", not lint and (not fin or "PASS" in fin[-1]),
        (lint[0].strip() if lint else (fin[-1].split("] ", 1)[1] if fin else "no final summary (still running)"))[:200])
    for l in g:
        if " FAIL " in l:
            print("INFO guest " + l)
    hid = next((l for l in g if "HID buttons" in l), None)
    chk("hid", hid is not None and " OK " in hid, hid.split(" ", 2)[2] if hid else "not run")
    chk("guest", any(l.endswith("OK done") for l in g), "finished" if any(l.endswith("OK done") for l in g) else "did not finish")
    okall = all(r["ok"] for r in res)
    print(f"VERDICT {'PASS' if okall else 'FAIL'} ({sum(r['ok'] for r in res)}/{len(res)} checks)")
    if a.json:
        json.dump({"pass": okall, "checks": res}, open(a.json, "w"), indent=1)
    return 0 if okall else 1


if __name__ == "__main__":
    sys.exit(main())
