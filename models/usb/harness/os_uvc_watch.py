#!/usr/bin/env python3
"""Watch the native stream client and exercise cable removal through QEMU HMP."""
import argparse
import os
from pathlib import Path
import re
import signal
import socket
import time


def monitor(path, command):
    with socket.socket(socket.AF_UNIX) as peer:
        peer.settimeout(5)
        peer.connect(str(path))

        def prompt():
            output = bytearray()
            while not output.rstrip().endswith(b"(qemu)"):
                part = peer.recv(4096)
                if not part:
                    raise RuntimeError("QEMU monitor closed")
                output.extend(part)
            return output.decode(errors="replace")

        prompt()
        peer.sendall(command.encode() + b"\n")
        result = prompt()
        if any(word in result for word in ("Error", "not found", "unknown command")):
            raise RuntimeError(f"{command}: {result}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("workdir", type=Path)
    parser.add_argument("monitor", type=Path)
    parser.add_argument("--cut", type=int)
    parser.add_argument("--inventory", choices=["open", "closed"])
    parser.add_argument("cams", nargs="+")
    args = parser.parse_args()
    required = set()
    denied = set()
    ports = {}
    inventory = set()
    for i, cam in enumerate(args.cams):
        profile, port, *transport = cam.split(":")
        if args.inventory:
            for iface in ([1, 3] if profile == "b751" else [1]):
                inventory.add((int(port), iface, transport[0] if transport else "iso",
                               args.inventory if profile == "b751" else "unsupported"))
        port = int(port)
        ports[i] = port
        primary = 1
        denied.add((port, primary))
        raw = "160x120" if profile == "c270" else "320x180"
        required.update(((port, primary, "56595559", raw, 333333), (port, primary, "47504a4d", "640x480", 333333)))
        if profile == "b751":
            denied.add((port, 3))
            required.update(((port, 3, "59455247", "640x360", 666666), (port, 3, "59455247", "640x360", 333333)))
    cut_port = ports.get(args.cut)
    if args.cut is not None and cut_port is None:
        parser.error("--cut must name the index of a camera")
    qom = f"/machine/peripheral/cam{args.cut}"
    serial = args.workdir / "fsc-fakegpu-vfio-qemu.log"
    pidfile = args.workdir / "qemu.pid"
    seen = set()
    cycles = 2 if cut_port is not None else 0
    reconnected = 0
    armed = gone = retired = unplugged = detached = False
    idle = set()
    continued = cut_port is None or len(ports) == 1
    test = re.compile(
        r"\[UVC\] TEST (\w+) port=(\d+)(?: if=(\d+))?"
        r"(?: fourcc=(?:0x)?([0-9a-fA-F]{8}) size=(\d+x\d+) interval=(\d+))?"
    )
    gone_frames = re.compile(r" frames=(\d+)")
    detach = re.compile(r"\[XHCI\] Detached slot=\d+ parent=0 port=(\d+)")
    while not serial.is_file() or not args.monitor.is_socket():
        time.sleep(0.05)
    with serial.open("rb") as log:
        while True:
            pos = log.tell()
            data = log.readline()
            if not data.endswith(b"\n"):
                log.seek(pos)
                time.sleep(0.02)
                continue
            line = data.decode(errors="replace")
            if "[UVC] TEST FAIL" in line or "KERNEL PANIC" in line:
                raise RuntimeError(line.strip())
            if args.inventory:
                if "[UVC] STREAM" in line or "[UVC] TEST" in line:
                    raise RuntimeError(f"unexpected capture on ordinary boot: {line.strip()}")
                camera = re.search(r"\[UVC\] CAMERA port=(\d+) if=(\d+) modes=[1-9]\d* (bulk|iso) privacy=(\w+)", line)
                if camera:
                    port, iface, transport, shutter = camera.groups()
                    inventory.remove((int(port), int(iface), transport, shutter))
                    if not inventory:
                        (args.workdir / "uvc-proof.txt").write_text(
                            "PASS: normal boot UVC modes, transport and shutter status\n")
                        os.kill(int(pidfile.read_text()), signal.SIGTERM)
                        return
                continue
            event = detach.search(line)
            if event:
                port = int(event.group(1))
                if port in ports.values():
                    if port != cut_port or not unplugged or detached:
                        os.kill(int(pidfile.read_text()), signal.SIGTERM)
                        raise RuntimeError(f"unexpected camera detach: {line.strip()}")
                    detached = True
            if cut_port is not None and f"[UVC] RETIRED port={cut_port} outstanding=0" in line:
                retired = True
            idle_match = re.search(r"\[UVC\] IDLE port=(\d+)", line)
            if idle_match:
                idle.add(int(idle_match.group(1)))
            match = test.search(line)
            if match:
                kind, port, iface, fourcc, size, interval = match.groups()
                port = int(port)
                iface = int(iface) if iface else -1
                if kind == "DENIED":
                    denied.discard((port, iface))
                elif kind == "ARMED" and port == cut_port:
                    if armed or unplugged or reconnected >= cycles:
                        raise RuntimeError("unexpected capture arm")
                    armed = True
                elif kind == "STALE" and port == cut_port:
                    if not unplugged or not (gone and retired and detached):
                        raise RuntimeError("stale ticket checked without a complete disconnect")
                    reconnected += 1
                    armed = gone = retired = unplugged = detached = False
                elif kind == "ACTIVE" and port == cut_port and armed and not unplugged:
                    monitor(args.monitor, f'qom-set {qom} ctl "unplug"')
                    unplugged = True
                    print(f"removed camera on port {port} after its first verified frame", flush=True)
                elif kind == "GONE" and port == cut_port and unplugged:
                    count = gone_frames.search(line)
                    if not count or not 0 < int(count.group(1)) < 120:
                        raise RuntimeError(f"disconnect not observed during capture: {line.strip()}")
                    gone = True
                elif kind == "PASS":
                    if port != cut_port or reconnected == cycles:
                        seen.add((port, iface, fourcc.lower(), size, int(interval)))
                    if (unplugged or reconnected) and port != cut_port:
                        continued = True
            # The worker, the bus and the consumer can print in any order.
            # Do not start a new generation until all three have finished.
            if armed and gone and retired and detached:
                armed = False
                idle.discard(cut_port)
                denied.update(item[:2] for item in required if item[0] == cut_port)
                monitor(args.monitor, f'qom-set {qom} ctl "plug"')
                print(f"reconnected camera on port {cut_port}, cycle {reconnected + 1}", flush=True)
            complete = required <= seen and not denied and set(ports.values()) <= idle
            recovered = reconnected == cycles and continued
            if complete and recovered:
                (args.workdir / "uvc-proof.txt").write_text(
                    f"PASS: {len(required)} negotiated streams, mode denial on every endpoint"
                    + (f", {cycles} in-flight disconnects, stale ticket denials and replugs" if cycles else "")
                    + "\n"
                )
                # Use QEMU's normal signal shutdown so all models emit their
                # final verdict. pidfile belongs exclusively to this invocation.
                os.kill(int(pidfile.read_text()), signal.SIGTERM)
                return


if __name__ == "__main__":
    main()
