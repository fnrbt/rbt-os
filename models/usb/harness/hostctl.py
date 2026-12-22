#!/usr/bin/env python3
"""Follow the guest serial log; for every "@@HOST ctl <cmd>" line send
`qom-set <qom path> ctl "<cmd>"` to QEMU's HMP monitor (unix socket).
Runs until QEMU's monitor goes away.  usage: hostctl.py SERIAL_LOG MON_SOCK QOM_PATH LOG
"""
import os
import socket
import sys
import time

serial, mon, path, logf = sys.argv[1:5]
log = open(logf, "a")


def hmp(cmd):
    s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    s.settimeout(10)
    s.connect(mon)
    buf = b""
    while b"(qemu)" not in buf:
        buf += s.recv(4096)
    s.sendall(cmd.encode() + b"\n")
    out = b""
    t = time.time()
    while time.time() - t < 5:
        try:
            d = s.recv(4096)
        except socket.timeout:
            break
        if not d:
            break
        out += d
        if out.rstrip().endswith(b"(qemu)"):
            break
    s.close()
    return out.decode(errors="replace")


for _ in range(600):
    if os.path.exists(serial) and os.path.exists(mon):
        break
    time.sleep(0.2)
pos = 0
while True:
    if not os.path.exists(mon):
        break
    try:
        with open(serial, "rb") as f:
            f.seek(pos)
            data = f.read()
    except OSError:
        break
    nl = data.rfind(b"\n")
    if nl >= 0:
        for line in data[: nl + 1].decode(errors="replace").splitlines():
            i = line.find("@@HOST ctl ")
            if i >= 0:
                cmd = line[i + len("@@HOST ctl "):].strip()
                try:
                    r = hmp(f'qom-set {path} ctl "{cmd}"')
                except OSError as e:
                    r = f"error {e}"
                print(f"{time.strftime('%H:%M:%S')} ctl {cmd!r} -> {r.strip()!r}", file=log, flush=True)
        pos += nl + 1
    time.sleep(0.2)
