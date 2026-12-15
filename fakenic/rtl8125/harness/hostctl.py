#!/usr/bin/env python3
"""Host side of the r8125 harness: follows the guest serial log and serves
"[r8125-host] <cmd>" requests over QMP.  Commands: "link off|on" (QEMU
set_link on the netdev, i.e. a cable pull at the far end of the wire) and
"pulse N" (link off N seconds from now, back on one second later) and
"key N" (QMP send-key N seconds from now): wake events for a guest that is
about to sleep and cannot ask any more.
Usage: hostctl.py SERIAL_LOG QMP_SOCKET NETDEV LOG"""
import json, os, socket, sys, threading, time

serial, qmp_path, netdev, logpath = sys.argv[1:5]
log = open(logpath, "a", buffering=1)

def qmp_connect():
    # the VM may wait a long time for a host VM slot: keep trying (the runner
    # kills this helper when it exits)
    while True:
        try:
            s = socket.socket(socket.AF_UNIX)
            s.connect(qmp_path)
            f = s.makefile("rw")
            f.readline()                               # greeting
            f.write(json.dumps({"execute": "qmp_capabilities"}) + "\n"); f.flush()
            f.readline()
            return f
        except OSError:
            time.sleep(0.2)

q = qmp_connect()
if q is None:
    log.write("no QMP\n"); sys.exit(1)
log.write("qmp connected\n")

def cmd(c, args):
    q.write(json.dumps({"execute": c, "arguments": args}) + "\n"); q.flush()
    while True:
        r = q.readline()
        if not r:
            return None
        j = json.loads(r)
        if "return" in j or "error" in j:
            return j

qlock = threading.Lock()
pos = 0
while True:
    try:
        with open(serial, "rb") as f:
            f.seek(pos)
            data = f.read()
    except OSError:
        data = b""
    if data:
        nl = data.rfind(b"\n")
        if nl >= 0:
            chunk = data[: nl + 1]
            pos += nl + 1
            for line in chunk.decode("utf-8", "replace").splitlines():
                i = line.find("[r8125-host] ")
                if i < 0:
                    continue
                req = line[i + 13 :].strip().split()
                if req[:1] == ["link"] and len(req) == 2:
                    with qlock:
                        r = cmd("set_link", {"name": netdev, "up": req[1] == "on"})
                    log.write(f"{time.time():.1f} set_link {netdev} {req[1]} -> {r}\n")
                    if r is None:
                        sys.exit(0)
                elif req[:1] == ["pulse"] and len(req) == 2:
                    delay = float(req[1])
                    def pulse(delay=delay):
                        time.sleep(delay)
                        for up in (False, True):
                            with qlock:
                                r = cmd("set_link", {"name": netdev, "up": up})
                            log.write(f"{time.time():.1f} pulse set_link {netdev} {'on' if up else 'off'} -> {r}\n")
                            time.sleep(1.0)
                    threading.Thread(target=pulse, daemon=True).start()
                elif req[:1] == ["key"] and len(req) == 2:
                    delay = float(req[1])
                    def key(delay=delay):
                        time.sleep(delay)
                        with qlock:
                            r = cmd("send-key", {"keys": [{"type": "qcode", "data": "shift"}]})
                        log.write(f"{time.time():.1f} send-key shift -> {r}\n")
                    threading.Thread(target=key, daemon=True).start()
                else:
                    log.write(f"unknown request {req}\n")
    time.sleep(0.05)
