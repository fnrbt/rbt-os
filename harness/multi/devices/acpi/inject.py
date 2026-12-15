#!/usr/bin/env python3
"""Wait for a marker in the serial log, then press the ACPI power button
through QMP (system_powerdown). usage: inject.py SOCK LOGDIR MARKER"""
import glob
import json
import socket
import sys
import time

sock, logdir, marker = sys.argv[1], sys.argv[2], sys.argv[3].encode()
end = time.time() + 400
while time.time() < end:
    hit = False
    for f in glob.glob(logdir + '/serial.*'):
        try:
            if marker in open(f, 'rb').read():
                hit = True
        except OSError:
            pass
    if hit:
        break
    time.sleep(0.5)
else:
    print('marker not seen'); sys.exit(1)
time.sleep(1.0)
s = None
for _ in range(60):
    try:
        s = socket.socket(socket.AF_UNIX)
        s.connect(sock)
        break
    except OSError as e:
        print('connect:', e); s = None; time.sleep(0.5)
if s is None:
    sys.exit(1)
f = s.makefile('rw')
f.readline()
for cmd in ('qmp_capabilities', 'system_powerdown'):
    f.write(json.dumps({'execute': cmd}) + '\n'); f.flush()
    print(cmd, f.readline().strip())
