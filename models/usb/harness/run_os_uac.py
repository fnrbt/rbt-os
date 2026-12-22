#!/usr/bin/env python3
"""Boot the pinned EFI with a dock-audio model under a b run / b vm slot."""

import argparse
import json
import os
from pathlib import Path
import re
import selectors
import shutil
import socket
import subprocess
import sys
import time


PLAY_FRAMES = 96256
DONE = re.compile(rb"\[UAC\] TEST (PASS|FAIL)\b")
JACK = re.compile(rb"@@headset-ctl (jack (?:none|headset))\b")


def control(sockname, jack):
    with socket.socket(socket.AF_UNIX) as qmp:
        qmp.settimeout(3)
        qmp.connect(sockname)
        with qmp.makefile("rwb", buffering=0) as stream:
            def response():
                while line := stream.readline():
                    message = json.loads(line)
                    if "event" not in message:
                        return message
                raise RuntimeError("QMP closed before response")

            def command(name, **args):
                stream.write((json.dumps({"execute": name, "arguments": args}) + "\n").encode())
                reply = response()
                if "error" in reply:
                    raise RuntimeError(f"QMP {name}: {reply['error']}")

            response()
            command("qmp_capabilities")
            command("qom-set", path="/machine/peripheral/dockaudio", property="ctl", value=jack)


def guest_verdict(proc, serial, limit):
    deadline = time.monotonic() + limit
    partial = b""
    jacks = []
    with selectors.DefaultSelector() as sel:
        sel.register(proc.stdout, selectors.EVENT_READ)
        while sel.select(max(0, deadline - time.monotonic())):
            chunk = os.read(proc.stdout.fileno(), 65536)
            if not chunk:
                break
            serial.write(chunk)
            serial.flush()
            *lines, partial = (partial + chunk).split(b"\n")
            for line in lines:
                if b"[UAC]" in line:
                    print(line.rstrip(b"\r").decode(errors="replace"), flush=True)
                if any(marker in line for marker in (b"KERNEL PANIC", b"[PANIC]", b"*** system halted")):
                    raise RuntimeError("guest panicked")
                if match := JACK.search(line):
                    jack = match[1].decode("ascii")
                    control("qmp.sock", jack)
                    jacks.append(jack)
                if match := DONE.search(line):
                    if match[1] != b"PASS":
                        raise RuntimeError("guest USB audio self-test failed")
                    if jacks != ["jack none", "jack headset"]:
                        raise RuntimeError(f"incomplete jack test: {jacks}")
                    return
            if time.monotonic() >= deadline:
                break
    raise RuntimeError("guest did not report a USB audio verdict")


def serial_verdict(log):
    text = log.read_bytes()
    results = DONE.findall(text)
    if results != [b"PASS"]:
        raise RuntimeError(f"expected a passing guest USB audio self-test, got {results}")
    capture = re.findall(rb"\[UAC\] duplex capture checked=(\d+) bad=0 periods=47 returned=8/8 src=(\d+)", text)
    if [rate for _, rate in capture] != [b"24000", b"44100"] or any(int(n) < 46 * 1024 for n, _ in capture):
        raise RuntimeError(f"guest did not check microphone PCM and buffer return before and after restart: {capture}")
    if JACK.findall(text) != [b"jack none", b"jack headset"]:
        raise RuntimeError("guest did not exercise both jack transitions")
    if b"[HDA] duplex" in text:
        hda = re.findall(rb"\[HDA\] clock-start us=(\d+)", text)
        usb = re.findall(rb"\[UAC\] clock-start us=(\d+)", text)
        if len(hda) != 1 or len(usb) != 1 or abs(int(hda[0]) - int(usb[0])) > 5000:
            raise RuntimeError(f"native start timestamps differ by more than 5 ms: HDA {hda}, USB {usb}")
        print(f"HDA/USB playback armed {abs(int(hda[0]) - int(usb[0]))} us apart")
    print(next(line.decode() for line in text.splitlines() if DONE.search(line)))

def model_verdict(log):
    text = log.read_text(errors="replace")
    playback = re.findall(
        r"uac2: playback .*? rate (\d+) bits (\d+) ch (\d+) "
        r"frames (\d+) pattern ok (\d+) bad (\d+) tail (\d+) lead-zero (\d+) "
        r"packets \d+ irregular \d+ measured-rate \d+ first-frame (\d+)", text
    )
    want = (48000, 16, 2, PLAY_FRAMES, PLAY_FRAMES, 0, 0, 0, 0)
    if [tuple(map(int, row)) for row in playback] != [want, want]:
        raise RuntimeError(f"model playback did not receive {PLAY_FRAMES} exact frames in each run: {playback}")
    capture = re.findall(r"uac2: capture .*? rate 48000 bits 16 ch 1 frames (\d+)", text)
    if len(capture) != 2 or any(int(n) < 47 * 1024 for n in capture):
        raise RuntimeError(f"model did not stream enough mono S16 capture at 48 kHz: {capture}")
    if "HWLINT" in text or re.search(r"\bFAIL ctrl=", text) or not re.search(r"\bPASS ctrl=", text):
        raise RuntimeError("missing or failed final model verdict")


def main():
    root = Path(__file__).absolute().parents[2]
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--workdir", type=Path, help="new directory for logs and a small ESP")
    mode.add_argument("--check", nargs=2, type=Path, metavar=("SERIAL", "MODEL"), help="check a completed run")
    parser.add_argument("--efi", type=Path, help="override the pinned EFI")
    parser.add_argument("--limit", type=float, default=60, help="seconds allowed after the VM starts")
    args = parser.parse_args()
    if args.check:
        serial_verdict(args.check[0])
        model_verdict(args.check[1])
        return
    if args.efi is None:
        if os.environ.get("B_PIN_EFI_COMPILER") != "rbt" or not os.environ.get("B_PIN_EFI"):
            parser.error("expected a pinned RBT EFI or --efi")
        args.efi = Path(os.environ["B_PIN_EFI"])
    model = Path(os.environ.get("UAC_SO", root / "models/usb/Native/out/libfakeusb_model.so")).resolve()
    qemu = Path(os.environ.get("QEMU_BIN", root / "models/gpu/qemu/prefix/bin/qemu-system-x86_64")).resolve()
    if "OVMF_CODE" not in os.environ:
        parser.error("run under b run with a pinned EFI and OVMF, or supply --efi and OVMF_CODE")
    efi = args.efi.resolve()
    firmware = Path(os.environ["OVMF_CODE"]).resolve()
    for artifact in (model, qemu, efi, firmware):
        if not artifact.is_file():
            parser.error(f"missing artifact: {artifact}")
    args.workdir.mkdir(parents=True)
    os.chdir(args.workdir)
    Path("esp/EFI/BOOT").mkdir(parents=True)
    shutil.copyfile(efi, "esp/EFI/BOOT/BOOTX64.EFI")
    device = json.dumps({
        "driver": "fsc-usb-model", "id": "dockaudio", "bus": "usb.0", "port": "1",
        "model": str(model), "log": "model.log", "args": "--profile dock-audio --jack headset",
    })
    cmd = [str(qemu), "-machine", "q35,accel=kvm:tcg", "-m", "512", "-smp", "1",
           "-display", "none", "-monitor", "none", "-serial", "stdio", "-no-reboot", "-nic", "none",
           "-drive", f"if=pflash,readonly=on,format=raw,file={firmware}",
           "-drive", "format=raw,file=fat:rw:esp", "-qmp", "unix:qmp.sock,server=on,wait=off",
           "-device", "qemu-xhci,id=usb,p2=4,p3=4", "-device", device,
           "-fw_cfg", "name=opt/fsc/uactest,string=1"]
    with Path("qemu.log").open("wb") as err, Path("serial.log").open("wb") as serial:
        with subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=err) as proc:
            try:
                guest_verdict(proc, serial, args.limit)
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    try:
                        proc.wait(5)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait()
    serial_verdict(Path("serial.log"))
    model_verdict(Path("model.log"))
    print(f"PASS: OS UAC2 full duplex and restart, {PLAY_FRAMES} exact mixed frames per run, buffer return and jack notifications")


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError) as error:
        print(f"FAIL: {error}", file=sys.stderr)
        sys.exit(1)
