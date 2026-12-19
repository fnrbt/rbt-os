#!/usr/bin/env python3
"""Exercise two real stock-Linux /dev/hvc0 sessions on private Unix streams."""
import socket
import struct
import subprocess
import sys
import time
from contextlib import ExitStack
from pathlib import Path

LAUNCH, STATUS, STOP, GRANT, PUT, GET, REVOKE = range(1, 8)
OK, INVALID, DENIED, BUSY, NOT_RUNNING = range(5)
CLIPBOARD, EXCHANGE, README = 1, 2, 3
IN, OUT = 1, 2
MAX_BYTES = 1016


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def pack_token(token):
    return struct.pack("<I", token)


class Port:
    def __init__(self, guest, stream, deadline):
        self.guest, self.stream, self.deadline = guest, stream, deadline
        self.request = 0
        require(self.frame() == b"\0" * 5, f"guest {guest}: invalid readiness frame")

    def receive(self, size):
        data = bytearray()
        while len(data) < size:
            self.stream.settimeout(max(0.001, self.deadline - time.monotonic()))
            part = self.stream.recv(size - len(data))
            require(part, f"guest {self.guest}: port closed")
            data.extend(part)
        return data

    def frame(self):
        size, = struct.unpack("<I", self.receive(4))
        require(5 <= size <= 1029, f"guest {self.guest}: bad frame size {size}")
        return self.receive(size)

    def rpc(self, op, body=b"", *, code=OK, want=b"", split=False):
        self.request += 1
        header = struct.pack("<IBI", 5 + len(body), op, self.request)
        if split:
            self.stream.sendall(header[:1])
            time.sleep(0.02)
            self.stream.sendall(header[1:] + body)
        else:
            self.stream.sendall(header + body)
        reply = self.frame()
        require(len(reply) >= 6, f"guest {self.guest}: short reply")
        require(struct.unpack_from("<BIB", reply) == (op | 0x80, self.request, code),
                f"guest {self.guest}: op {op} request {self.request}: expected status {code}, got {reply[:6].hex()}")
        data = bytes(reply[6:])
        if want is not None:
            require(data == want, f"guest {self.guest}: op {op} response bytes differ")
        return data

    def grant(self, token, slot, direction, bound=MAX_BYTES, **kwargs):
        return self.rpc(GRANT, struct.pack("<IBBH", token, slot, direction, bound), **kwargs)

    def put(self, token, data, **kwargs):
        self.rpc(PUT, pack_token(token) + data, **kwargs)

    def get(self, token, **kwargs):
        self.rpc(GET, pack_token(token), **kwargs)

    def status(self, op=STATUS):
        return struct.unpack("<BIBB", self.rpc(op, want=None))

    def await_progress(self, previous):
        while True:
            state, count, exit_code, reaped = self.status()
            require((state, exit_code, reaped) == (1, 0, 0), f"guest {self.guest}: app not running")
            if count > previous:
                return count
            require(time.monotonic() < self.deadline, f"guest {self.guest}: no app progress")
            time.sleep(0.025)


def exercise(ports):
    for p in ports:
        require(p.status() == (0, 0, 0, 0), f"guest {p.guest}: not initially idle")
        p.rpc(STOP, code=NOT_RUNNING)
        p.rpc(LAUNCH, b"\x02", code=DENIED)
        p.rpc(LAUNCH, b"\x01path", code=INVALID)
        p.rpc(LAUNCH, b"\x01", split=True)
        p.rpc(LAUNCH, b"\x01", code=BUSY)

    # Keep both guests live and both inbox grants active during the cross-use attempts.
    tokens = [100, 200]
    for p, token in zip(ports, tokens):
        p.get(token, code=DENIED)
        p.put(token, b"ungranted", code=DENIED)
        p.grant(token, CLIPBOARD, IN, 32)
        p.grant(token + 1, CLIPBOARD, IN, 32, code=BUSY)
    for p, token, foreign in zip(ports, tokens, reversed(tokens)):
        p.put(foreign, b"foreign", code=DENIED)
        p.get(foreign, code=DENIED)
        p.get(token, code=DENIED)  # An inbound grant confers no export authority.
        p.put(token, b"x" * 33, code=DENIED)
        p.grant(token + 1, CLIPBOARD, OUT)
        p.put(token + 1, b"wrong direction", code=DENIED)
        p.get(token + 1, want=f"agent13-guest-{p.guest}-clipboard\n".encode())
        clipboard = b"\0clip\r\n\x11\x13" + bytes([p.guest])
        p.put(token, clipboard)
        p.put(token, b"replay", code=DENIED)
        p.grant(token, CLIPBOARD, IN, code=DENIED)
        p.grant(token + 2, CLIPBOARD, OUT)
        p.get(token + 2, want=clipboard)
        p.get(token + 2, code=DENIED)
        p.grant(token + 3, EXCHANGE, OUT, MAX_BYTES + 1, code=INVALID)
        p.grant(token + 3, EXCHANGE, OUT)
        p.get(token + 3, want=f"agent13-guest-{p.guest}-file\n".encode())
        p.grant(token + 4, EXCHANGE, IN)
        p.rpc(REVOKE, pack_token(token + 4))
        p.put(token + 4, b"revoked", code=DENIED)
        p.grant(token + 4, EXCHANGE, IN, code=DENIED)
        p.grant(token + 5, EXCHANGE, IN)
        data = bytes((i + p.guest) & 255 for i in range(MAX_BYTES))
        p.put(token + 5, data, split=True)
        p.grant(token + 6, EXCHANGE, OUT, MAX_BYTES - 1)
        p.get(token + 6, code=DENIED)
        p.rpc(REVOKE, pack_token(token + 6))
        p.grant(token + 7, EXCHANGE, OUT)
        p.get(token + 7, want=data)
        p.grant(token + 8, EXCHANGE, IN)
        p.put(token + 8, b"shorter")
        p.grant(token + 9, EXCHANGE, OUT)
        p.get(token + 9, want=b"shorter")

    # Stop with unconsumed grants on both guests, not just used or revoked tokens.
    for p, token in zip(ports, tokens):
        p.grant(token + 10, CLIPBOARD, IN)
        p.grant(token + 11, EXCHANGE, OUT)

    for p, token in zip(ports, tokens):
        observed = p.await_progress(p.await_progress(0))
        stopped = p.status(STOP)
        require(stopped[0] == 2 and stopped[1] >= observed and stopped[2:] == (143, 1),
                f"guest {p.guest}: not terminated and reaped: {stopped}")
        require(p.status() == stopped, f"guest {p.guest}: progress after reap")
        p.rpc(STOP, code=NOT_RUNNING)
        p.put(token + 10, b"stale clipboard", code=DENIED)
        p.get(token + 11, code=DENIED)
        p.grant(token + 11, EXCHANGE, OUT, code=DENIED)
        if p is ports[0]:
            peer = ports[1]
            peer.await_progress(peer.await_progress(0))
            peer.grant(tokens[1] + 12, CLIPBOARD, IN, code=BUSY)
            peer.grant(tokens[1] + 12, EXCHANGE, OUT, code=BUSY)
        p.rpc(LAUNCH, b"\x01")
        p.await_progress(0)
        p.grant(token + 12, CLIPBOARD, IN)
        p.grant(token + 13, EXCHANGE, OUT)
        p.put(token + 12, b"fresh clipboard")
        p.get(token + 13, want=b"shorter")
        require(p.status(STOP)[2:] == (143, 1), f"guest {p.guest}: relaunched child not reaped")
    for p, token in zip(ports, tokens):
        p.grant(token + 14, README + 1, OUT, code=INVALID)
        p.grant(token + 14, README, IN, code=DENIED)
        p.put(token + 14, b"forbidden", code=DENIED)
        p.grant(token + 14, README, OUT)
    for p, token, foreign in zip(ports, tokens, reversed(tokens)):
        p.get(foreign + 14, code=DENIED)
        p.put(token + 14, b"wrong direction", code=DENIED)
        p.get(token + 14, want=f"agent13-guest-{p.guest}-share\n".encode())
        p.get(token + 14, code=DENIED)
        print(f"[AGENT13-ORACLE] guest={p.guest} PASS (app, clipboard, scoped directory, grant lifecycle)")


def exercise_desktop(ports, logs):
    for p in ports:
        token = 100 * (1 + p.guest) + 15
        p.grant(token, CLIPBOARD, IN)
        p.put(token, b"\xff", code=INVALID)  # Invalid text must not consume the grant.
        p.put(token, f"host clipboard λ {p.guest}\n".encode())
        p.grant(token + 1, EXCHANGE, IN)
        p.put(token + 1, f"host file {p.guest}\n".encode())
    for p, log in zip(ports, logs):
        token = 100 * (1 + p.guest) + 15
        marker = f"HV-AGENT-LINUX guest={p.guest} clipboard and directory PASS".encode()
        while True:
            text = log.read_bytes()
            require(b"HV-MANAGED-FAIL" not in text, f"guest {p.guest}: transfer oracle failed (see {log})")
            if marker in text:
                break
            require(time.monotonic() < p.deadline, f"guest {p.guest}: local X11 and directory proof missing (see {log})")
            time.sleep(0.025)
        p.grant(token + 2, CLIPBOARD, OUT, 5)
        p.get(token + 2, code=DENIED)
        p.rpc(REVOKE, pack_token(token + 2))
        p.grant(token + 3, CLIPBOARD, OUT)
        p.get(token + 3, want=f"Linux clipboard π {p.guest}\n".encode())
        p.grant(token + 4, EXCHANGE, OUT)
        p.get(token + 4, want=f"Linux file {p.guest}\n".encode())
        print(f"[AGENT13-ORACLE] guest={p.guest} PASS (real X11 owner and local file reads/writes)")


def reap(vm):
    if vm.poll() is None:
        vm.terminate()
        try:
            vm.wait(timeout=3)
        except subprocess.TimeoutExpired:
            vm.kill()
            vm.wait()


def connect(path, vm, deadline):
    stream = socket.socket(socket.AF_UNIX)
    try:
        while True:
            require(vm.poll() is None, f"QEMU exited with status {vm.returncode}")
            require(time.monotonic() < deadline, f"no QEMU console at {path}")
            try:
                stream.connect(str(path))
                return stream
            except (FileNotFoundError, ConnectionRefusedError):
                time.sleep(0.02)
    except BaseException:
        stream.close()
        raise


def main(qemu, kernel, directory, sockets, timeout, profile="headless"):
    require(profile in ("headless", "desktop"), f"invalid profile: {profile}")
    desktop = profile == "desktop"
    cmdline = "console=ttyS0 rdinit=/init printk.time=0 loglevel=7 hvagent13=1"
    graphics = []
    if desktop:
        cmdline += " hvmanagedx=1 hvboot=1 fbcon=map:9"
        graphics = ["-device", "virtio-gpu-pci,xres=400,yres=300",
                    "-device", "virtio-keyboard-pci", "-device", "virtio-tablet-pci"]
    deadline = time.monotonic() + int(timeout)
    work = Path(directory)
    streams = []
    logs = []
    with ExitStack() as clean:
        for guest, mac in enumerate(("56", "57")):
            path = Path(sockets) / f"agent13-{guest}.sock"
            path.unlink(missing_ok=True)
            clean.callback(path.unlink, missing_ok=True)
            log = work / f"agent13-{guest}.serial"
            logs.append(log)
            qemu_log = clean.enter_context((work / f"agent13-{guest}.qemu").open("wb"))
            vm = subprocess.Popen([
                qemu, "-machine", "q35,accel=kvm", "-cpu", "host", "-m", "768" if desktop else "512", "-smp", "2",
                "-display", "none", "-nodefaults", "-monitor", "none", "-no-reboot",
                "-serial", f"file:{log}", "-kernel", kernel, "-initrd", str(work / "initrd.gz"),
                "-append", cmdline, *graphics,
                "-blockdev", f"driver=file,node-name=dfile,filename={work}/disk{guest}.img",
                "-blockdev", "driver=raw,file=dfile,offset=1048576,size=8388608,node-name=guestdisk",
                "-device", "virtio-blk-pci,drive=guestdisk",
                "-netdev", "hubport,id=net,hubid=0",
                "-device", f"virtio-net-pci,netdev=net,mac=52:54:00:12:34:{mac}",
                "-chardev", f"socket,id=agent,path={path},server=on,wait=off",
                "-device", "virtio-serial-pci,max_ports=1",
                "-device", "virtconsole,chardev=agent",
            ], stdin=subprocess.DEVNULL, stdout=qemu_log, stderr=subprocess.STDOUT)
            clean.callback(reap, vm)
            streams.append(clean.enter_context(connect(path, vm, deadline)))
        ports = [Port(guest, stream, deadline) for guest, stream in enumerate(streams)]
        exercise(ports)
        if desktop:
            exercise_desktop(ports, logs)
        for guest, log in enumerate(logs):
            text = log.read_bytes()
            require(b"HV-MANAGED-FAIL" not in text and b"Kernel panic" not in text,
                    f"guest {guest}: managed init failed (see {log})")
            require(f"HV-MANAGED-READY id={guest} cpus=2".encode() in text,
                    f"guest {guest}: managed init did not finish (see {log})")


if __name__ == "__main__":
    try:
        main(*sys.argv[1:])
    except (OSError, RuntimeError) as error:
        raise SystemExit(f"FAIL: agent13 Linux oracle: {error}") from None
