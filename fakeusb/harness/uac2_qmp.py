#!/usr/bin/env python3
"""qom-set over QMP for the headset hook's ctl relay (fakeusb dock-audio).

  uac2_qmp.py SOCKET PATH PROPERTY VALUE
Prints "PROPERTY=VALUE -> ok" or "-> error ..."; exit 1 on error.
"""
import json, socket, sys, time


def main():
    if len(sys.argv) != 5:
        print(__doc__)
        return 2
    sock, path, prop, val = sys.argv[1:]
    t0 = time.time()
    while True:
        try:
            s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            s.connect(sock)
            break
        except OSError:
            if time.time() - t0 > 30:
                raise
            time.sleep(0.2)
    f = s.makefile("rwb", buffering=0)

    def read():
        while True:
            line = f.readline()
            if not line:
                raise EOFError("QMP closed")
            m = json.loads(line)
            if "event" not in m:
                return m

    def cmd(name, **a):
        f.write((json.dumps({"execute": name, "arguments": a}) + "\n").encode())
        return read()

    read()
    cmd("qmp_capabilities")
    r = cmd("qom-set", path=path, property=prop, value=val)
    if "error" in r:
        print(f"{prop}={val} -> error {r['error'].get('desc', r['error'])}")
        return 1
    print(f"{prop}={val} -> ok")
    return 0


if __name__ == "__main__":
    sys.exit(main())
