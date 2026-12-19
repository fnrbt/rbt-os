#!/usr/bin/env python3
"""Exercise independent native Bluetooth input and narrowband audio ports."""
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import time


DEVICES = {
    "ax211": ("8087:0033", "0002", "00143F7A2B31"),
    "mt7922": ("13D3:3584", "0046", "000C223F7A5C"),
}
READY = re.compile(r"^\[BT\] ready slot=(\d+) usb=(....:....) hci=(..) mfr=(....) addr=(............)$", re.M)
DETACH = re.compile(r"^\[BT\] detached slot=(\d+) cancelled=(\d+)$", re.M)
HID = re.compile(r"^\[BT\] (bonded|reconnected) HID slot=(\d+) input=(\d+)$", re.M)
INPUT = re.compile(r"^\[BT-INPUT\] (\d+) (\d+) (\d+) (-?\d+)$", re.M)
AUDIO = re.compile(r"^\[BT-AUDIO\] (\d+) (\d+)$", re.M)
AUDIO_RETIRED = re.compile(r"^\[BT\] audio retired slot=(\d+) generation=(\d+) cancelled=(\d+)$", re.M)
ERROR = re.compile(r"panic|\[BT\] (?:init failed|invalid HCI endpoints)|\[BUF\].*(?:denied|violation)", re.I)
PLAIN = os.environ.get("BT_PLAIN") == "1"
NO_PEER = os.environ.get("BT_NO_PEER") == "1"


def check_serial():
    text = Path("serial.log").read_text(errors="replace")
    if bad := ERROR.search(text):
        raise RuntimeError(f"guest error: {text[bad.start():].splitlines()[0]}")
    return text


def await_guest(proc, finding, description, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"QEMU exited ({proc.returncode}) waiting for {description}")
        if result := finding(check_serial()):
            return result
        time.sleep(0.02)
    raise RuntimeError(f"timed out waiting for {description}")


def ready_slots(text):
    found = READY.findall(text)
    if len(found) < len(DEVICES):
        return None
    expected = {(usb, "0C", mfr, addr) for usb, mfr, addr in DEVICES.values()}
    if len(found) != 2 or len({slot for slot, *_ in found}) != 2:
        raise RuntimeError(f"not exactly two distinct HCI controllers: {found}")
    if {tuple(value.upper() for value in observed) for _, *observed in found} != expected:
        raise RuntimeError(f"wrong HCI versions, manufacturers or BD_ADDRs: {found}")
    return {usb.upper(): slot for slot, usb, *_ in found}


def model_verdict(profile):
    text = Path(f"{profile}.log").read_text(errors="replace")
    if re.search(r"HWLINT|\b(?:WARN|FAIL)\b|\bfailed:", text):
        raise RuntimeError(f"{profile} model logged a protocol error")
    mode = (r"intel mode=operational fw .* ddc=[1-9]\d*" if profile == "ax211"
            else r"mtk func=True sections=2\b")
    activity = (r"aclOut=0 aclIn=0 pages=0 auth=0" if PLAIN else
                r"aclOut=[1-9]\d* aclIn=[1-9]\d* pages=3 auth=3")
    peer = (r"" if NO_PEER else
            (r"peer\[fakebt-peer paired=0 reuse=0 echo=0 hid=0 voice=0\]" if PLAIN
             else r"peer\[fakebt-peer paired=1 reuse=2 echo=3 hid=18 voice=4\]"))
    if not re.search(rf"\bPASS {profile} cmds=[1-9]\d{{3,}} events=[1-9]\d* {activity} .*{mode}.*{peer}.*\blint=0\b", text):
        raise RuntimeError(f"{profile} did not confirm firmware, expected peer traffic and lint=0")


def input_sessions(text, slots, modes, held=False):
    records = HID.findall(text)
    events = [tuple(map(int, event)) for event in INPUT.findall(text)]
    complete = True
    for profile, links_expected in modes.items():
        usb = DEVICES[profile][0]
        links = [(mode, int(dev)) for mode, slot, dev in records if slot == slots[usb]]
        if len(links) > len(links_expected) or [mode for mode, _ in links] != links_expected[:len(links)]:
            raise RuntimeError(f"wrong HID reconnect sequence for {profile}: {links}")
        if len(links) < len(links_expected):
            complete = False
            continue
        dev = 7 if profile == "ax211" else 8
        if any(observed != dev for _, observed in links):
            raise RuntimeError(f"reports escaped input port {dev} for {profile}: {links}")
        usage = 4 if profile == "ax211" else 5
        down = [(1, 225, 1), (1, usage, 1), (5, 0, 0),
                (3, 0, 1), (2, 0, 6), (2, 1, -4), (2, 8, 1), (5, 0, 0),
                (1, 0xCE9, 1), (5, 0, 0)]
        up = [(1, 225, 0), (1, usage, 0), (5, 0, 0),
              (3, 0, 0), (5, 0, 0), (1, 0xCE9, 0), (5, 0, 0)]
        expected = down if held else (down + up) * len(links_expected)
        actual = [event[1:] for event in events if event[0] == dev]
        if actual != expected[:len(actual)]:
            raise RuntimeError(f"wrong input service events for {profile}: {actual}")
        if actual != expected:
            complete = False
    return complete

def audio_sessions(text, expected):
    for device, count in expected.items():
        actual = [int(generation) for dev, generation in AUDIO.findall(text) if int(dev) == device]
        wanted = list(range(1, count + 1))
        if actual != wanted[:len(actual)]:
            raise RuntimeError(f"wrong audio generations on channel {device}: {actual}")
        if actual != wanted:
            return False
    return True

def drive(proc):
    slots = await_guest(proc, ready_slots, "both HCI controller identities", 75)
    if not PLAIN:
        await_guest(proc, lambda s: input_sessions(s, slots, {p: ["bonded"] for p in DEVICES}, held=True)
                    and audio_sessions(s, {7: 1, 8: 1}), "held composite HID reports and both SCO streams", 45)
    with socket.socket(socket.AF_UNIX) as qmp:
        qmp.settimeout(4)
        qmp.connect("qmp.sock")
        with qmp.makefile("rwb", buffering=0) as io:
            def reply():
                for line in io:
                    msg = json.loads(line)
                    if "event" not in msg:
                        return msg
                raise RuntimeError("QMP closed before replying")

            def command(name, **args):
                io.write(json.dumps({"execute": name, "arguments": args}).encode() + b"\n")
                msg = reply()
                if "return" not in msg:
                    raise RuntimeError(f"QMP {name}: {msg}")

            if "QMP" not in reply():
                raise RuntimeError("missing QMP greeting")
            command("qmp_capabilities")
            if not PLAIN:
                for i, profile in enumerate(DEVICES, 7):
                    command("qom-set", path=f"/machine/peripheral/{profile}", property="ctl", value="drop-peer")
                    await_guest(proc, lambda s: input_sessions(s, slots, {profile: ["bonded", "reconnected"]})
                                and audio_sessions(s, {i: 3}), f"{profile} radio reconnect and SCO cancel/reopen", 25)
                    retired = [(int(gen), int(n)) for slot, gen, n in AUDIO_RETIRED.findall(check_serial())
                               if slot == slots[DEVICES[profile][0]]]
                    # TDs that finish before teardown are settled, not
                    # cancelled. Both old generations must retire once.
                    if [gen for gen, _ in retired] != [1, 2] or any(n > 4 for _, n in retired):
                        raise RuntimeError(f"{profile}: wrong audio retirement sequence: {retired}")
                before_reset = len(check_serial())
                command("system_reset")
                def new_boot(text):
                    tail = text[before_reset:]
                    # FSC prints the tail of its persistent serial log on boot.
                    if "\n[LOG] ---- previous boot " in tail:
                        return tail.partition("\n[LOG] ---- end of previous boot ----\n")[2]
                    return tail
                slots = await_guest(proc, lambda s: ready_slots(new_boot(s)),
                                    "both HCI controllers after reboot", 75)
                await_guest(proc, lambda s: input_sessions(new_boot(s), slots, {p: ["reconnected"] for p in DEVICES})
                            and audio_sessions(new_boot(s), {7: 1, 8: 1}),
                            "persisted link keys and independent input/audio after reboot", 45)
            detached = []
            for profile in ("mt7922", "ax211"):
                command("device_del", id=profile)
                slot = slots[DEVICES[profile][0]]
                detached.append(slot)
                observed = await_guest(proc, lambda s: (r if len(r := DETACH.findall(s)) >= len(detached) else None),
                                       f"{profile} disconnect and reclaimed requests", 10)
                expected = range(4, 5) if PLAIN else range(9, 13)
                if [slot for slot, _ in observed] != detached or any(int(n) not in expected for _, n in observed):
                    raise RuntimeError(f"wrong detach/cancellation sequence: {observed}, slots {detached}")
            command("quit")
    if proc.wait(5) != 0:
        raise RuntimeError(f"QEMU exited ({proc.returncode})")
    serial = check_serial()
    if PLAIN and (HID.search(serial) or INPUT.search(serial) or AUDIO.search(serial)):
        raise RuntimeError("plain attachment initiated a peer exchange")
    for profile in DEVICES:
        model_verdict(profile)


def main():
    work, qemu, model, accel = sys.argv[1:]
    os.chdir(work)
    cmd = [qemu, "-machine", "q35", "-accel", accel, "-smp", "1", "-m", "512",
           "-display", "none", "-vga", "none", "-monitor", "none", "-nic", "none",
           "-rtc", "base=utc,clock=vm", "-serial", "file:serial.log", "-qmp", "unix:qmp.sock,server=on,wait=off",
           "-drive", f"if=pflash,readonly=on,format=raw,file={os.environ['OVMF_CODE']}",
           "-drive", "if=pflash,format=raw,file=vars.fd",
           "-drive", "if=none,id=esp,format=raw,file=fat:rw:esp", "-device", "ide-hd,drive=esp,bus=ide.0,bootindex=0",
           "-drive", "if=none,id=firmware,format=raw,file=fw.img", "-device", "ide-hd,drive=firmware,bus=ide.3",
           "-device", "qemu-xhci,id=usb,p2=4,p3=0,addr=14.0"]
    if not PLAIN:
        cmd.extend(("-fw_cfg", "name=opt/fsc/bt_peer_test,string=1",
                    "-fw_cfg", "name=opt/fsc/bt_sco_test,string=1",
                    "-fw_cfg", "name=opt/fsc/bt-controller,string=00:14.0"))
    for port, profile in enumerate(DEVICES, 1):
        cmd.extend(("-device", json.dumps({"driver": "fsc-usb-model", "id": profile, "bus": "usb.0",
                                          "port": str(port), "model": model, "log": f"{profile}.log",
                                          "args": f"--profile {profile} --env " +
                                          ("none" if NO_PEER else "default" if PLAIN else "hid-hold")})))
    Path("serial.log").touch()
    with Path("qemu.log").open("wb") as out:
        with subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=out, stderr=out) as proc:
            try:
                drive(proc)
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(4)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait()
    print("PASS: cold AX211 and MT7922 firmware, " +
          ("plain attachment without peer activity" if PLAIN else
           "persisted bonds, composite HID, byte-exact SCO, denied stale/ungranted playback and radio/reboot reconnects") +
          ", and disconnect cancellations")


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError, ValueError, subprocess.TimeoutExpired) as exc:
        sys.exit(f"FAIL: {exc}")
