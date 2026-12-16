#!/usr/bin/env python3
"""Guest -> model control bridge for the MT7922 harness.

  mt7922_ctl.py SERIAL_LOG MONITOR_SOCK DEVID CTL_LOG

Follows the guest serial log; each line "[ctl] <cmd>" is handed to the model
through the HMP monitor (qom-set /machine/peripheral/DEVID ctl "<cmd>", which
calls the model's fakegpu_control export).  Every command and its outcome go to
CTL_LOG.  Exits when the serial log stops growing after QEMU is gone (the
harness kills it).
"""
import os, re, socket, sys, time

serial, mon, devid, out = sys.argv[1:5]


def connect():
    t0 = time.time()
    while True:
        try:
            s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            s.connect(mon)
            s.settimeout(5)
            return s
        except OSError:
            if time.time() - t0 > 120:
                raise
            time.sleep(0.2)


def drain(s):
    buf = b""
    try:
        while True:
            d = s.recv(4096)
            if not d:
                break
            buf += d
            if buf.rstrip().endswith(b"(qemu)"):
                break
    except socket.timeout:
        pass
    return buf.decode("utf-8", "replace")


s = connect()
drain(s)
log = open(out, "a", buffering=1)
pos = 0
pat = re.compile(r"^\[ctl\] (.+?)\r?$")
while True:
    try:
        size = os.path.getsize(serial)
    except OSError:
        size = 0
    if size > pos:
        with open(serial, "rb") as f:
            f.seek(pos)
            chunk = f.read(size - pos)
        last_nl = chunk.rfind(b"\n")
        if last_nl < 0:
            time.sleep(0.1)
            continue
        pos += last_nl + 1
        for line in chunk[: last_nl + 1].decode("utf-8", "replace").splitlines():
            m = pat.match(line)
            if not m:
                continue
            cmd = m.group(1).replace('"', "")
            s.sendall(f'qom-set /machine/peripheral/{devid} ctl "{cmd}"\n'.encode())
            raw = re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", drain(s))
            reply = " | ".join(l.strip() for l in raw.splitlines()
                               if "fsc-pci-model" in l or l.startswith("Error"))
            log.write(f"{time.strftime('%H:%M:%S')} {cmd} -> {reply or 'ok'}\n")
    else:
        time.sleep(0.2)
