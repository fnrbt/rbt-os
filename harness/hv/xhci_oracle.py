#!/usr/bin/env python3
import json
from pathlib import Path
import socket
import subprocess
import sys
import time


def inject():
    with socket.socket(socket.AF_UNIX) as qmp:
        qmp.settimeout(3)
        qmp.connect("qmp")
        with qmp.makefile("rb") as wire:
            if "QMP" not in json.loads(wire.readline()):
                raise RuntimeError("missing QMP greeting")

            def command(name, **args):
                qmp.sendall(json.dumps({"execute": name, "arguments": args}).encode() + b"\n")
                while True:
                    result = json.loads(wire.readline())
                    if "return" in result:
                        return
                    if "error" in result:
                        raise RuntimeError(result["error"])

            command("qmp_capabilities")
            command("send-key", keys=[{"type": "qcode", "data": "a"}], **{"hold-time": 100})


def main():
    qemu, kernel, *firmware = sys.argv[1:]
    nested = bool(firmware)
    enumerate_only = nested and firmware[1] == "enumerate"
    common = [qemu, "-machine", "q35,accel=kvm", "-cpu", "host", "-m", "2048" if nested else "512",
              "-smp", "1", "-no-reboot", "-display", "none", "-monitor", "none", "-nic", "none",
              "-serial", "file:serial.log"]
    if nested:
        args = [
            "-vga", "none", "-drive", f"if=pflash,format=raw,readonly=on,file={firmware[0]}",
            "-drive", "format=raw,file=fat:rw:esp",
            "-fw_cfg", "name=opt/fsc/hv,string=linux",
            "-fw_cfg", "name=opt/fsc/hv/pci,string=1",
            "-fw_cfg", "name=opt/fsc/hv/cmdline,string=loglevel=5" + (" hvxhci=enumerate" if enumerate_only else ""),
            "-fw_cfg", f"name=opt/fsc/hv/kernel,file={kernel}",
            "-fw_cfg", "name=opt/fsc/hv/initrd,file=initrd.gz",
        ]
        if not enumerate_only:
            args += ["-fw_cfg", "name=opt/fsc/hv/xhci-test,string=1"]
    else:
        args = [
            "-nodefaults", "-qmp", "unix:qmp,server=on,wait=off",
            "-device", "qemu-xhci,id=xhci,p2=1,p3=0,addr=07.0,msi=on,msix=off",
            "-device", "usb-kbd,bus=xhci.0", "-kernel", kernel, "-initrd", "initrd.gz",
            "-append", "console=ttyS0 rdinit=/init panic=-1",
        ]
    with open("qemu.log", "wb") as log:
        vm = subprocess.Popen(common + args, stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + (100 if nested else 45)
            ready = False
            serial = Path("serial.log")
            while time.monotonic() < deadline:
                text = serial.read_text(errors="replace") if serial.exists() else ""
                if any(x in text for x in ("HV-XHCI-FAIL", "Kernel panic", "[PANIC]")):
                    break
                if "HV-XHCI-READY" in text and not ready:
                    print(next(line for line in text.splitlines() if "HV-XHCI-READY" in line))
                    if not nested:
                        inject()
                    ready = True
                if enumerate_only and "HV-XHCI-ENUM-OK" in text and ready:
                    print(next(line for line in text.splitlines() if "HV-XHCI-ENUM-OK" in line))
                    return 0
                if not enumerate_only and "HV-XHCI-INPUT-OK" in text and "HV-XHCI-MSI-OK" in text and ready:
                    for line in text.splitlines():
                        if "HV-XHCI-INPUT-OK" in line or "HV-XHCI-MSI-OK" in line:
                            print(line)
                    return 0
                if vm.poll() is not None:
                    break
                time.sleep(0.05)
            print("Linux xHCI failed; see serial.log and qemu.log", file=sys.stderr)
            return 1
        finally:
            if vm.poll() is None:
                vm.terminate()
                try:
                    vm.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    vm.kill()
                    vm.wait()


if __name__ == "__main__":
    sys.exit(main())
