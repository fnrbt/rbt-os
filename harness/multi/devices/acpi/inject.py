#!/usr/bin/env python3
"""Press the ACPI power button after a serial marker (SOCK LOGDIR MARKER),
or subscribe to QMP without injecting an event (SOCK).
--check-shutdown LOG verifies a guest poweroff in the recorded QMP events.
"""
import glob
import json
import socket
import sys
import time

if sys.argv[1] == '--check-shutdown':
    with open(sys.argv[2]) as log:
        for line in log:
            event = json.loads(line)
            if event.get('event') == 'SHUTDOWN':
                data = event['data']
                if data.get('guest') is True and data.get('reason') == 'guest-shutdown':
                    sys.exit(0)
    sys.exit(1)

sock = sys.argv[1]
inject_button = len(sys.argv) > 2
if inject_button:
    logdir, marker = sys.argv[2], sys.argv[3].encode()
    end = time.monotonic() + 400
    while time.monotonic() < end:
        hit = False
        for f in glob.glob(logdir + '/serial.*'):
            try:
                with open(f, 'rb') as serial:
                    if marker in serial.read():
                        hit = True
                        break
            except OSError:
                pass
        if hit:
            break
        time.sleep(0.5)
    else:
        sys.exit('marker not seen')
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
for cmd in ('qmp_capabilities', 'system_powerdown') if inject_button else ('qmp_capabilities',):
    f.write(json.dumps({'execute': cmd}) + '\n')
    f.flush()
    print(cmd, f.readline().strip())
if not inject_button:
    for line in f:
        print(line.rstrip())
