#!/usr/bin/env python3
# qmp_drive.py SOCK SERIAL OUTDIR STEPS... : drive a running QEMU over QMP
# (track J; os-virtio-desktop test).  Steps, in order:
#   (connecting waits while $QMP_PID lives -- the VM may queue for a slot --
#   else up to QMP_WAIT/10 s)
#   wait:REGEX[:SECS]  wait until the serial log matches (default 120 s);
#                      a timeout prints TIMEOUT and makes the exit code 1
#   sleep:S  shot:NAME (screendump to OUTDIR/NAME.ppm)  keys:TEXT (\n = Enter)
#   key:QCODE  mouse:DX,DY (relative)  click:BUTTON  press:BUTTON
#   release:BUTTON (button down / up alone, e.g. around a drag)  quit
#   shotcheck:NAME:SECS  screendump to OUTDIR/NAME.ppm every 2 s until the
#                      shell command $SHOTCHECK (with {} = the .ppm path)
#                      exits 0; a timeout prints TIMEOUT, exit code 1
import json, os, re, socket, subprocess, sys, time
sock, serial, outdir = sys.argv[1], sys.argv[2], sys.argv[3]
def connect():
    # QMP_PID: the QEMU (or slot wrapper) pid -- wait for the socket as long
    # as it lives (it may queue for a VM slot); else up to QMP_WAIT/10 s.
    pid = os.environ.get("QMP_PID")
    n = 0
    while (pid and os.path.exists(f"/proc/{pid}")) or (not pid and n < int(os.environ.get("QMP_WAIT", "36000"))):
        try:
            s = socket.socket(socket.AF_UNIX); s.connect(sock); return s
        except OSError: time.sleep(0.1)
        n += 1
    sys.exit("qmp: no socket (QEMU gone or never started)")
s = connect(); f = s.makefile("rw")
def rd():
    while True:
        m = json.loads(f.readline())
        if "event" not in m: return m
def cmd(c, **a):
    f.write(json.dumps({"execute": c, "arguments": a} if a else {"execute": c}) + "\n"); f.flush()
    r = rd()
    if "error" in r: print("qmp error", c, r["error"], flush=True)
    return r
rd(); cmd("qmp_capabilities")
QC = {" ": "spc", "\n": "ret", "-": "minus", ".": "dot", "/": "slash", "=": "equal", ",": "comma"}
def keyev(q, down): return {"type": "key", "data": {"down": down, "key": {"type": "qcode", "data": q}}}
def tap(q):
    cmd("input-send-event", events=[keyev(q, True)]); time.sleep(0.05)
    cmd("input-send-event", events=[keyev(q, False)]); time.sleep(0.05)
def serial_text():
    try: return open(serial, "rb").read().decode("latin-1")
    except OSError: return ""
failed = 0
for st in sys.argv[4:]:
    k, _, v = st.partition(":")
    if k == "wait":
        pat, _, secs = v.rpartition(":")
        if not pat or not re.fullmatch(r"[0-9.]+", secs): pat, secs = v, ""
        t = float(secs) if secs else 120.0; t0 = time.time()
        while not re.search(pat, serial_text()) and time.time() - t0 < t: time.sleep(0.2)
        ok = re.search(pat, serial_text()) is not None
        if not ok: failed = 1
        print(f"wait {pat!r}: {'ok' if ok else 'TIMEOUT'} {time.time()-t0:.1f}s", flush=True)
    elif k == "sleep": time.sleep(float(v))
    elif k == "shot":
        cmd("screendump", filename=os.path.join(outdir, v + ".ppm")); print("shot", v, flush=True)
    elif k == "shotcheck":
        name, _, secs = v.partition(":")
        path = os.path.join(outdir, name + ".ppm")
        t0 = time.time(); ok = False
        while True:
            cmd("screendump", filename=path); time.sleep(0.5)
            ok = subprocess.run(os.environ["SHOTCHECK"].replace("{}", path), shell=True).returncode == 0
            if ok or time.time() - t0 > float(secs or 60): break
            time.sleep(1.5)
        if not ok: failed = 1
        print(f"shotcheck {name}: {'ok' if ok else 'TIMEOUT'} {time.time()-t0:.1f}s", flush=True)
    elif k == "keys":
        for ch in v.replace("\\n", "\n"):
            tap(QC.get(ch, ch))
    elif k == "key": tap(v)
    elif k == "mouse":
        dx, dy = (int(x) for x in v.split(","))
        cmd("input-send-event", events=[{"type": "rel", "data": {"axis": "x", "value": dx}}, {"type": "rel", "data": {"axis": "y", "value": dy}}])
    elif k == "click":
        for d in (True, False):
            cmd("input-send-event", events=[{"type": "btn", "data": {"down": d, "button": v}}]); time.sleep(0.1)
    elif k in ("press", "release"):
        cmd("input-send-event", events=[{"type": "btn", "data": {"down": k == "press", "button": v}}]); time.sleep(0.1)
    elif k == "quit":
        cmd("quit"); break
sys.exit(failed)
