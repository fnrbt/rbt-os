"""Headless serial + QMP verdict for test_power_suspend.sh (never wakes QEMU)."""

import json
import os
import re
import secrets
import selectors
import socket
import subprocess
import sys
import time


def nonce():
    return str(10_000_000 + secrets.randbelow(90_000_000)).encode()


def send_keys(monitor, digits):
    events = [{"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": digit}}}
              for digit in digits for down in (True, False)]
    monitor.sendall(json.dumps({"execute": "input-send-event", "arguments": {"events": events},
                               "id": "keyboard"}).encode() + b"\n")


def read_lines(stream):
    pending = stream[1] + os.read(stream[0], 65536)
    if len(pending) == len(stream[1]):
        raise ValueError("QEMU closed its output before the verdict")
    *lines, stream[1] = pending.split(b"\n")
    return lines


def verify(vm, monitor, kind):
    identities = [nonce(), nonce()]
    challenges = [nonce(), nonce()]
    steps = []
    live = kind != "native"
    keys = {}
    key_codes = iter(secrets.SystemRandom().sample(range(100, 1000), 4))

    def io_steps(prefix, phase):
        if not live:
            return
        # New press/release pairs in every phase. The guest cannot obtain
        # these digits from UART, the disk image or the previous key queue.
        digits = str(next(key_codes))
        ready = prefix + phase + b" input ready"
        keys[ready] = digits
        steps.extend([(prefix + phase + b" disk=ok", None), (ready, None),
                      (prefix + phase + b" input=" + digits.encode(), None),
                      (prefix + phase + b" ap=3", None)])

    for index, (identity, challenge) in enumerate(zip(identities, challenges), 1):
        prefix = f"[S3] cycle={index} ".encode()
        steps.append((prefix + b"ready", identity))
        io_steps(prefix, b"pre")
        steps.append((prefix + b"enter", None))
        io_steps(prefix, b"post")
        steps.extend([(prefix + b"resume identity=" + identity, challenge),
                      (prefix + b"uart=" + challenge, None)])
    steps.append((b"[S3] pass", None))
    linux_pm = [b"PM: suspend entry (deep)", b"PM: suspend exit"] * 2 if kind == "linux" else []
    native_boot = [b"[RBT] Ready.", b"[RBT] dispatch", b"[RT] proc block ok"] if kind == "native" else []
    native_disk = kind == "native"
    events = []
    armed = False
    qmp_ready = False
    pending_keys = 0
    serial = [vm.stdout.fileno(), b""]
    qmp = [monitor.fileno(), b""]
    deadline = time.monotonic() + 45
    with selectors.DefaultSelector() as sel:
        sel.register(serial[0], selectors.EVENT_READ, serial)
        sel.register(qmp[0], selectors.EVENT_READ, qmp)
        while steps or native_boot or native_disk or linux_pm or len(events) < 4 or not qmp_ready or pending_keys:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise ValueError(f"timed out: serial={steps[:1]}, Linux PM={linux_pm[:1]}, "
                                 f"native boot={native_boot[:1]}, pending ATA IDENTIFY={native_disk}, "
                                 f"QMP ready={qmp_ready}, events={events}")
            ready = sel.select(remaining)
            for key, _ in ready:
                for line in read_lines(key.data):
                    if key.data is qmp:
                        msg = json.loads(line)
                        if "QMP" in msg:
                            monitor.sendall(b'{"execute":"qmp_capabilities"}\n')
                        elif "return" in msg:
                            if msg.get("id") == "keyboard":
                                pending_keys -= 1
                            else:
                                qmp_ready = True
                        elif "error" in msg:
                            raise ValueError(f"QMP: {msg['error']}")
                        elif msg.get("event") in ("SUSPEND", "WAKEUP"):
                            event = msg["event"]
                            expected = "SUSPEND" if len(events) % 2 == 0 else "WAKEUP"
                            if len(events) == 4 or event != expected:
                                raise ValueError(f"unexpected QMP {event}: {events}")
                            stamp = msg["timestamp"]
                            at = stamp["seconds"] + stamp["microseconds"] / 1_000_000
                            if event == "WAKEUP":
                                elapsed = at - events[-1][1]
                                if not 1.5 <= elapsed <= 5.0:
                                    raise ValueError(f"QMP S3 interval outside RTC window: {elapsed:.3f}s")
                            print(f"[power-suspend QMP] {event}", flush=True)
                            events.append((event, at))
                        elif msg.get("event") == "RESET" and (armed or events):
                            raise ValueError(f"machine reset rather than resumed: {msg}")
                        continue
                    line = line.rstrip(b"\r")
                    print(line.decode(errors="replace"), flush=True)
                    if re.search(rb"Kernel panic|KERNEL PANIC|\[PANIC\]|\*\*\* system halted", line):
                        raise ValueError("guest fault")
                    if linux_pm and line.endswith(linux_pm[0]):
                        linux_pm.pop(0)
                    if not steps and native_boot and line == native_boot[0]:
                        native_boot.pop(0)
                    if not steps and native_disk and re.fullmatch(
                            rb'\[AHCI[0-9]+ p1\] model="[^"]+" sn="FSC-S3" lba48=1 0x0000000000000800 x 512B', line):
                        native_disk = False
                    if not line.startswith(b"[S3]"):
                        continue
                    if not steps or line != steps[0][0]:
                        raise ValueError(f"unexpected guest marker {line!r}; next={steps[:1]}")
                    _, reply = steps.pop(0)
                    if line in keys:
                        if not qmp_ready:
                            raise ValueError("keyboard witness before QMP negotiation")
                        send_keys(monitor, keys[line])
                        pending_keys += 1
                    if reply is not None:
                        armed = True
                        vm.stdin.write(reply + b"\n")
                        vm.stdin.flush()


def main():
    kind, *command = sys.argv[1:]
    monitor, peer = socket.socketpair()
    with monitor, peer:
        command += ["-chardev", f"socket,id=s3_qmp,fd={peer.fileno()}",
                    "-object", "monitor-qmp,id=s3_mon,chardev=s3_qmp"]
        with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, pass_fds=(peer.fileno(),)) as vm:
            peer.close()
            try:
                verify(vm, monitor, kind)
            finally:
                vm.terminate()
                try:
                    vm.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    vm.kill()
                    vm.wait()
    devices = "UART/AHCI/PS2 I/O and three APs" if kind != "native" else "UART and subsequent AHCI probe"
    print(f"PASS: {kind} two ACPI S3 RTC resumes with execution identity and {devices}", flush=True)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError) as exc:
        sys.exit(f"FAIL: {exc}")
