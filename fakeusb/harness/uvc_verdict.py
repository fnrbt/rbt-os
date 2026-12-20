#!/usr/bin/env python3
"""Judge a fakeusb UVC run (run_uvc.sh RUNDIR): Linux is the oracle.

  uvc_verdict.py RUNDIR [--profile c270|b751] [--hc xhci|ehci] [--tests "..."] [--json F]

Checks:
  enum           camera enumerated with capture node(s), right speed; for the
                 internal port of the integrated camera removable=fixed and
                 connect_type=hardwired, for the external one removable
  dmesg-strict   no USB/uvcvideo/xhci errors or warnings (lines listed below
                 are problems whatever their log level), no kernel splats;
                 unplug-related disconnect lines are expected
  bind           uvcvideo "Found UVC x.yy device" for each video function
  formats        v4l2-ctl --list-formats-ext == the model's descriptors
                 (formats, frame sizes, intervals; parsed from the profile's
                 lsusb-derived descriptor bytes, via uvc_desc.py)
  compliance     v4l2-compliance -s: 0 failed per node
  capture        every uvccap run PASS (pattern bit-exact / PSNR, no drops,
                 dups, torn frames, timestamps on the interval)
  controls       round-trip OK (+ privacy shutter for b751)
  unplug, suspend, audio   the guest's OK line
  model          model log ends PASS (no lint)
Exit 0 iff every judged check passes.
"""
import argparse
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import uvc_desc  # noqa: E402

BAD = [
    (r"usb \S+: (device descriptor read|device not accepting address|unable to enumerate|can't set config|"
     r"string descriptor 0 read error|config \d+ has an invalid|config \d+ interface \d+ altsetting \d+ (has|endpoint)|"
     r"Duplicate descriptor|invalid descriptor|descriptor type mismatch|parse error)", "usb core descriptor/enum"),
    (r"usb \S+: .*(error|Error|failed|Failed)", "usb device error"),
    (r"uvcvideo.*(Failed|failed|error|Error|invalid|Invalid|not supported|Unknown|unknown|"
     r"Dropping payload|Frame complete \(overflow\)|non-zero status|Buffer underrun|too short|truncated)", "uvcvideo"),
    (r"xhci_hcd.*(ERROR|WARN|error|Transfer error|Babble|Stall|underrun|overrun|Missed service)", "xhci"),
    (r"ehci.*(error|ERROR|fatal|dead)", "ehci"),
    (r"(usb_audio|snd-usb-audio|snd_usb_audio).*(cannot|error|failed|invalid)", "snd-usb-audio"),
    (r"(BUG|WARNING|Oops|general protection|Call Trace|kernel panic|RIP:|hung_task)", "kernel splat"),
]
# expected in an unplug test: the disconnect itself and the canceled streams
UNPLUG_OK = [
    r"USB disconnect, device number", r"uvcvideo .*Non-zero status \(-(71|108|19|32|2)\)",
    r"usb \S+: Failed to (query|set) .* \(-(19|71|110|32)\)",
    r"uvcvideo .*Failed to (resubmit|submit) .*\(-(19|1)\)",
]
# expected at any STREAMOFF, by design of the driver (Linux v7.0):
#  * drivers/media/usb/uvc/uvc_video.c:1849-1864 uvc_video_stop_transfer()
#    poisons the URBs "to ensure that even after the completion handler
#    returns, any asynchronous workqueues will be prevented from
#    resubmitting the URBs", then flushes async_wq;
#  * a copy work queued by the last completion (uvc_video_copy_data_work,
#    uvc_video.c:1292-1311) then resubmits, usb_submit_urb() returns -EPERM
#    for a poisoned URB (drivers/usb/core/urb.c:785, usb_block_urb /
#    usb_poison_urb doc) and the work logs dev_err "Failed to resubmit video
#    URB (-1)". Timing-dependent (SMP guests); real cameras log it as well.
#    Only -1 (EPERM) is accepted.
STOP_OK = [r"uvcvideo .*Failed to resubmit video URB \(-1\)"]


def split_dmesg(serial):
    m = re.search(r"\[probe\] dmesg-begin\r?\n(.*?)\[probe\] dmesg-end", serial, re.S)
    return m.group(1) if m else ""


def dmesg_lines(text):
    out = []
    for ln in text.splitlines():
        m = re.match(r"<(\d+)>\[\s*[\d.]+\]\s?(.*)", ln)
        if m:
            out.append((int(m.group(1)) & 7, m.group(2)))
        elif ln.strip():
            out.append((None, ln.strip()))
    return out


class V:
    def __init__(self):
        self.items = []

    def add(self, name, ok, detail):
        self.items.append({"check": name, "ok": bool(ok), "detail": detail})


def parse_formats(txt):
    """v4l2-ctl --list-formats-ext -> [(fourcc, [(w, h, [interval_s, ...])])]"""
    fmts = []
    for ln in txt.splitlines():
        m = re.match(r"\s*\[\d+\]: '(\S+)'", ln)
        if m:
            fmts.append((m.group(1), []))
            continue
        m = re.match(r"\s*Size: Discrete (\d+)x(\d+)", ln)
        if m and fmts:
            fmts[-1][1].append((int(m.group(1)), int(m.group(2)), []))
            continue
        m = re.match(r"\s*Interval: Discrete ([\d.]+)s", ln)
        if m and fmts and fmts[-1][1]:
            fmts[-1][1][-1][2].append(round(float(m.group(1)), 3))
    return fmts


VIDPID = {"c270": "046d:0825", "b751": "04f2:b751"}


def judge(rundir, profile, hc, tests, guest_log=None, dmesg_file=None, model_log=None, want_caps=None, hostctl=True):
    if guest_log:
        # multi hook: guest output and dmesg are separate files
        serial = open(guest_log, errors="replace").read()
        serial += "\n[probe] dmesg-begin\n" + open(dmesg_file, errors="replace").read() + "\n[probe] dmesg-end\n"
    else:
        serial = open(os.path.join(rundir, "serial.log"), errors="replace").read()
        if "[probe] dmesg-begin" in serial and "[probe] dmesg-end" not in serial:
            serial += "\n[probe] dmesg-end\n"     # console output cut by the reboot
    model = ""
    mp = model_log or os.path.join(rundir, "model.log")
    if os.path.exists(mp):
        model = open(mp, errors="replace").read()
    guest = [ln for ln in serial.splitlines() if ln.startswith("[uvc]") or ln.startswith("UVCCAP")]
    dmesg = split_dmesg(serial)
    lines = dmesg_lines(dmesg)
    v = V()
    tests = tests.split()

    # ---- enum
    dev = next((ln for ln in guest if ln.startswith("[uvc] device ")), "")
    port = next((ln for ln in guest if ln.startswith("[uvc] port ")), "")
    nodes = [ln for ln in guest if ln.startswith("[uvc] node ")]
    want_nodes = 2 if profile == "b751" else 1
    sp = re.search(r"speed=(\S+)", dev)
    rem = re.search(r"removable=(\S*)", dev)
    ct = re.search(r"connect_type=(\S*)", port)
    ok = bool(dev) and len(nodes) == want_nodes and sp and sp.group(1) == "480"
    detail = f"{len(nodes)} node(s), speed {sp.group(1) if sp else '?'}"
    if profile == "b751":
        want = ("fixed", "hardwired")
    else:
        want = ("removable", "hotplug")
    if hc == "xhci":
        ok = ok and rem and rem.group(1) == want[0] and ct and ct.group(1) == want[1]
        detail += f", removable={rem.group(1) if rem else '?'} connect_type={ct.group(1) if ct else '?'} (want {want[0]}/{want[1]})"
    if "FAIL enum" in serial:
        ok = False
    v.add("enum", ok, detail)

    # ---- dmesg
    unplugging = "unplug" in tests
    problems = []
    for lvl, msg in lines:
        if unplugging and any(re.search(rx, msg) for rx in UNPLUG_OK):
            continue
        if any(re.search(rx, msg) for rx in STOP_OK):
            continue
        for rx, cat in BAD:
            if re.search(rx, msg):
                problems.append(f"{cat}: {msg[:160]}")
                break
        else:
            if lvl is not None and lvl <= 4 and re.search(r"usb|uvc|xhci|ehci|video|snd|hid", msg, re.I):
                problems.append(f"level {lvl}: {msg[:160]}")
    if not lines:
        problems.append("no dmesg captured (guest did not finish)")
    v.add("dmesg-strict", not problems, "; ".join(problems[:8]) or "clean")

    # ---- bind
    found = [f for f in re.findall(r"uvcvideo \S+: Found UVC (\d\.\d\d) device (.*?) \((\w{4}):(\w{4})\)", dmesg)
             if f"{f[2]}:{f[3]}" == VIDPID[profile]]
    found = sorted(set(found))      # re-enumeration after the unplug test repeats them
    want_found = 2 if profile == "b751" else 1
    v.add("bind", len(found) == want_found, f"{[(f[0], f[1]) for f in found]}")

    # ---- formats vs descriptors
    if "formats" in tests:
        blocks = re.findall(r"\[uvc\] formats-begin (\S+)\r?\n(.*?)\[uvc\] formats-end", serial, re.S)
        exp = uvc_desc.expected_formats(profile)
        oks, det = True, []
        if len(blocks) != len(exp):
            oks = False
            det.append(f"{len(blocks)} listings for {len(exp)} VS interfaces")
        for (node, txt), e in zip(blocks, exp):
            got = parse_formats(txt)
            if got != e:
                oks = False
                det.append(f"{node}: got {[(f, len(s)) for f, s in got]} want {[(f, len(s)) for f, s in e]}")
                for (gf, gs), (ef, es) in zip(got, e):
                    if gs != es:
                        diff = [x for x in es if x not in gs][:2] + [("extra",) + x for x in gs if x not in es][:2]
                        det.append(f"{ef}: {diff}")
            else:
                det.append(f"{node}: " + ", ".join(f"{f} {len(s)} sizes" for f, s in got))
        v.add("formats", oks, "; ".join(det))

    # ---- compliance
    if "compliance" in tests:
        blocks = re.findall(r"\[uvc\] compliance-begin (\S+)\r?\n(.*?)\[uvc\] compliance-end \S+ rc=(\d+)", serial, re.S)
        oks, det = bool(blocks), []
        for node, txt, rc in blocks:
            m = re.search(r"Total(?: for \S+ device \S+)?: (\d+), Succeeded: (\d+), Failed: (\d+), Warnings: (\d+)", txt)
            fails = [ln.strip() for ln in txt.splitlines() if "FAIL" in ln][:4]
            nfail = int(m.group(3)) if m else -1
            # Known Linux-side mismatch, not a device property:
            #  * include/uapi/linux/uvcvideo.h:43-44 puts the UVC 1.5 ROI controls
            #    at V4L2_CID_USER_UVC_BASE+1/+2 (0x00981ae1/2), i.e. in the
            #    driver-private part of the user class;
            #  * uvcvideo (drivers/media/usb/uvc/uvc_ctrl.c, uvc_query_v4l2_ctrl)
            #    implements QUERYCTRL itself, without the v4l2-ctrls framework, so
            #    the legacy V4L2_CID_PRIVATE_BASE + i enumeration finds nothing;
            #  * v4l-utils 1.32 utils/v4l2-compliance/v4l2-test-controls.cpp:325
            #    (testQueryExtControls) requires both counts to match:
            #    "expected N private controls, got 0".
            # So every camera whose camera terminal advertises Region of Interest
            # fails this one test under uvcvideo; the B751 reference does
            # (refs/laptop_ir_lsusb.txt: CT bmControls 0x0024000e, bit 21).
            # Accepted only when it is the sole failure and ROI controls exist.
            known = re.findall(r"fail: v4l2-test-controls\.cpp\(\d+\): expected \d+ private controls, got 0",
                               re.sub(r"\x1b\[[0-9;]*m", "", txt))
            roi = "region_of_interest" in serial
            if known and roi and nfail == 1:
                nfail = 0
                fails = ["known uvcvideo ROI private-control mismatch (accepted)"]
            if not m or nfail != 0:
                oks = False
            det.append(f"{node}: " + (f"{m.group(2)}/{m.group(1)} ok, {m.group(3)} failed, {m.group(4)} warnings" if m else "no total")
                       + (f" {fails}" if fails else ""))
        v.add("compliance", oks, "; ".join(det) or "no output")

    # ---- capture
    if "capture" in tests:
        caps = [ln for ln in serial.splitlines() if ln.startswith("UVCCAP") and "RESULT" in ln]
        # only the runs from the capture test (before the controls section)
        cut = serial.find("[uvc] ctl ")
        if cut > 0:
            pre = serial[:cut]
            caps = [ln for ln in pre.splitlines() if ln.startswith("UVCCAP") and "RESULT" in ln]
        bad = [c for c in caps if not c.endswith("RESULT PASS")]
        want = want_caps if want_caps else (8 if profile == "c270" else 7)
        v.add("capture", caps and not bad and len(caps) == want,
              f"{len(caps) - len(bad)}/{len(caps)} runs pass (want {want})" + (f"; {bad[:3]}" if bad else "")
              + "; " + "; ".join(re.sub(r"^UVCCAP \S+ (.*?) frames.*?dt_avg=(\S+).*?psnr_min=(\S+).*", r"\1 dt=\2 psnr=\3", c)
                                  for c in caps))

    for t, key in (("controls", "controls"), ("unplug", "unplug"), ("suspend", "runtime suspend"), ("audio", "audio")):
        if t not in tests or (t == "audio" and profile != "c270"):
            continue
        oklines = [ln for ln in guest if ln.startswith(f"[uvc] OK {key}")]
        bad = [ln for ln in guest if ln.startswith(f"[uvc] FAIL {key.split()[0]}") or
               (t == "controls" and ln.startswith("[uvc] FAIL privacy"))]
        # the privacy shutter is toggled through host control (run_uvc.sh);
        # a boot without it (the multi hook) can't exercise it
        if t == "unplug":
            cycles = re.findall(r"^\[uvc\] OK unplug cycle=(\d+) dev=(\d+)->(\d+) ", serial, re.M)
            okc = (not bad and [c[0] for c in cycles] == ["1", "2"] and
                   cycles[0][2] == cycles[1][1] and all(old != new for _, old, new in cycles))
            v.add(t, okc, "; ".join(x[6:] for x in oklines + bad) or "no unplug cycles")
            continue
        if t == "controls" and profile == "b751" and hostctl:
            oklines += [ln for ln in guest if ln.startswith("[uvc] OK privacy")]
            okc = len(oklines) == 2 and not bad
        else:
            okc = bool(oklines) and not bad
        v.add(t, okc, "; ".join(x[6:] for x in oklines + bad) or "no result line")

    m = re.findall(r"\[fakeusb\].*?(PASS|FAIL).*", model)
    v.add("model", bool(m) and m[-1] == "PASS", (re.findall(r"\[fakeusb\].*(?:PASS|FAIL).*", model) or ["no model verdict"])[-1][:200])
    return v


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rundir")
    ap.add_argument("--profile", default="c270")
    ap.add_argument("--hc", default="xhci")
    ap.add_argument("--tests", default="enum formats compliance capture controls unplug suspend audio")
    ap.add_argument("--json")
    ap.add_argument("--guest-log")
    ap.add_argument("--dmesg")
    ap.add_argument("--model-log")
    ap.add_argument("--want-caps", type=int)
    ap.add_argument("--no-hostctl", action="store_true", help="no host control channel: skip the privacy shutter requirement")
    a = ap.parse_args()
    v = judge(a.rundir, a.profile, a.hc, a.tests, a.guest_log, a.dmesg, a.model_log, a.want_caps, not a.no_hostctl)
    ok = all(i["ok"] for i in v.items)
    for i in v.items:
        print(f"{'PASS' if i['ok'] else 'FAIL'}  {i['check']:<13} {i['detail']}")
    print(f"VERDICT: {'PASS' if ok else 'FAIL'}")
    if a.json:
        with open(a.json, "w") as f:
            json.dump({"pass": ok, "checks": v.items}, f, indent=1)
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
