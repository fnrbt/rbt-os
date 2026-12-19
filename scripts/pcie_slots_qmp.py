"""Run the same Q35 slot sequence against the Linux and native guests."""
import json
from pathlib import Path
import re
import subprocess
import sys
import time

mode, work, *command = sys.argv[1:]
work = Path(work)
serial = work / "serial.log"
left = "52:54:00:12:34:01"
right = "52:54:00:12:34:02"
replacement = "52:54:00:12:34:03"


def log():
    return serial.read_bytes().replace(b"\r", b"") if serial.exists() else b""


with (work / "qemu.log").open("w") as errors, (work / "qmp.log").open("w") as transcript:
    vm = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=errors, text=True)
    events = set()

    def until(condition, description, seconds=8):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            data = log()
            if any(marker in data for marker in (b"KERNEL PANIC", b"[PANIC]", b"Kernel panic")):
                raise RuntimeError(f"guest panic while waiting for {description}")
            if condition(data):
                return
            if vm.poll() is not None:
                raise RuntimeError(f"guest exited while waiting for {description}")
            time.sleep(0.05)
        raise RuntimeError(f"missing {description}")

    def receive():
        while True:
            line = vm.stdout.readline()
            if not line:
                raise RuntimeError("QMP disconnected")
            print("<", line, end="", file=transcript, flush=True)
            reply = json.loads(line)
            if "event" not in reply:
                return reply
            if reply["event"] == "DEVICE_DELETED":
                events.add(reply["data"].get("device"))

    def qmp(execute, **arguments):
        line = json.dumps(dict(execute=execute, arguments=arguments))
        print(">", line, file=transcript, flush=True)
        vm.stdin.write(line + "\n")
        vm.stdin.flush()
        reply = receive()
        if "return" not in reply:
            raise RuntimeError(f"QMP {execute}: {reply}")
        return reply["return"]

    def add(ident, port, mac):
        qmp("device_add", driver="e1000e", id=ident, bus=port, addr="0", mac=mac)

    def deleted(ident):
        def check(_):
            qmp("query-pci")  # Drain events before deciding the unplug completed.
            return ident in events
        until(check, f"QEMU DEVICE_DELETED for {ident}")

    def linux_cards(l, r):
        token = f"[LINUX SLOT] left={l} right={r}".encode()
        until(lambda data: token in data, token.decode())

    def native_card(port, mac, generation, action="attach"):
        token = f"[PCIE SLOT] port={port} {action} generation={generation} mac={mac}".encode()
        until(lambda data: token in data, token.decode())

    try:
        if "QMP" not in receive():
            raise RuntimeError("missing QMP greeting")
        qmp("qmp_capabilities")
        if mode == "linux":
            until(lambda data: b"[LINUX SLOT] ready" in data and b"[LINUX SLOT] tree " in data,
                  "Linux native slots and nested xHCI", 24)
        else:
            until(lambda data: all(token in data for token in
                  (b"[PCIE SLOT] port=2 ready", b"[PCIE SLOT] port=3 ready", b"cl=0c.03 dev=4:1.0")),
                  "native root slots and nested xHCI", 24)
        add("left", "hp1", left)
        if mode == "linux":
            linux_cards(left, "empty")
        else:
            native_card(2, left, 1)
        add("right", "hp2", right)
        if mode == "linux":
            linux_cards(left, right)
        else:
            native_card(3, right, 1)
        def inject(port, status):
            reply = qmp("human-monitor-command", **{"command-line": f"pcie_aer_inject_error {port} {status}"})
            if not reply.startswith(f"OK id: {port} "):
                raise RuntimeError(f"QEMU AER injection: {reply!r}")
        inject("hp1", "BAD_DLLP")
        if mode == "linux":
            until(lambda data: re.search(rb"pcieport 0000:00:02\.0: .*severity=Correctable", data),
                  "Linux corrected AER on hp1")
        else:
            native_card(2, left, 1, "AER corrected")
            add("ungranted", "passive", "52:54:00:12:34:04")
        # Unsupported Request is non-fatal under Q35's default severity mask.
        inject("hp1", "0x100000")
        if mode == "linux":
            until(lambda data: re.search(rb"pcieport 0000:00:02\.0: .*severity=Uncorrectable \(Non-Fatal\)", data)
                  and b"pcieport 0000:00:02.0: AER: device recovery successful" in data,
                  "Linux non-fatal AER on hp1")
        else:
            native_card(2, left, 1, "AER recovered")
        qmp("device_del", id="left")
        if mode == "linux":
            linux_cards("empty", right)
        else:
            until(lambda data: b"[PCIE SLOT] port=2 detach generation=1" in data,
                  "native release of removed endpoint")
        deleted("left")
        add("left2", "hp1", replacement)
        if mode == "linux":
            linux_cards(replacement, right)
        else:
            native_card(2, replacement, 2)
            inject("hp1", "BAD_DLLP")
            native_card(2, replacement, 2, "AER corrected")
            inject("hp2", "BAD_DLLP")
            native_card(3, right, 1, "AER corrected")
        qmp("device_del", id="right")
        if mode == "linux":
            linux_cards(replacement, "empty")
        else:
            native_card(3, right, 1, "detach")
        deleted("right")
        if mode == "native":
            data = log()
            if b"[PCIE SLOT] port=5 " in data or data.count(b"[PCIE SLOT] port=2 attach ") != 2 \
                    or data.count(b"[PCIE SLOT] port=3 attach ") != 1:
                raise RuntimeError("slot grants leaked or a peer was unexpectedly rebound")
            passive = next(d for bus in qmp("query-pci") for d in bus["devices"] if d.get("qdev_id") == "passive")
            endpoint = next(d for d in passive["pci_bridge"]["devices"] if d.get("qdev_id") == "ungranted")
            if any(bar["address"] != -1 for bar in endpoint["regions"]):
                raise RuntimeError("ungranted endpoint unexpectedly decoded BARs")
        qmp("quit")
        if vm.wait() != 0:
            raise RuntimeError("guest did not stop cleanly")
    finally:
        if vm.poll() is None:
            try:
                qmp("quit")
            except (BrokenPipeError, RuntimeError):
                vm.terminate()
            vm.wait()
print(f"PASS: {mode} Q35 bridge discovery, AER, hotplug and independent slots")
