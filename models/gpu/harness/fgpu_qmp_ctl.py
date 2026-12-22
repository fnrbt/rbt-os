#!/usr/bin/env python3
"""Send fakegpu control commands over QMP (qom-set <dev> ctl <cmd>).

  fgpu_qmp_ctl.py SOCKET DEVID CMD...      one command per argument
  fgpu_qmp_ctl.py SOCKET DEVID -           commands from stdin, one per line

Prints "<cmd> -> ok" / "<cmd> -> error <qmp error>" per command; exit 1 if any failed.
The QEMU side (fsc-intel-gpu "ctl" property, ABI draft 5) hands the string to
the model's fakegpu_control export; syntax as models/gpu/Core/Control.fs.
"""
import json, socket, sys, time


class Qmp:
    def __init__(self, path, wait=30.0):
        t0 = time.time()
        while True:
            try:
                self.s = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
                self.s.connect(path)
                break
            except OSError:
                if time.time() - t0 > wait:
                    raise
                time.sleep(0.2)
        self.f = self.s.makefile("rwb", buffering=0)
        self._read()                                   # greeting
        self.cmd("qmp_capabilities")

    def _read(self):
        while True:
            line = self.f.readline()
            if not line:
                raise EOFError("QMP closed")
            msg = json.loads(line)
            if "event" not in msg:
                return msg

    def cmd(self, name, **args):
        self.f.write((json.dumps({"execute": name, "arguments": args}) + "\n").encode())
        return self._read()


def main():
    if len(sys.argv) < 4:
        print(__doc__)
        return 2
    sock, dev = sys.argv[1], sys.argv[2]
    cmds = [l.strip() for l in sys.stdin] if sys.argv[3] == "-" else sys.argv[3:]
    q = Qmp(sock)
    bad = 0
    path = dev if dev.startswith("/") else "/machine/peripheral/" + dev
    for c in cmds:
        if not c or c.startswith("#"):
            continue
        r = q.cmd("qom-set", path=path, property="ctl", value=c)
        if "error" in r:
            bad = 1
            print(c, "-> error", r["error"].get("desc", r["error"]), flush=True)
        else:
            print(c, "-> ok", flush=True)
    return bad


if __name__ == "__main__":
    sys.exit(main())
