import socket, sys, time
path, delay, out = sys.argv[1], float(sys.argv[2]), sys.argv[3]
t0 = time.time()
s = None
while time.time() - t0 < 1800:
    try:
        s = socket.socket(socket.AF_UNIX); s.connect(path); break
    except Exception:
        s = None; time.sleep(2)
if s is None: sys.exit(1)
time.sleep(delay)
s.settimeout(5)
def cmd(c):
    s.sendall((c + "\n").encode()); time.sleep(3)
    buf = b""
    try:
        while True:
            d = s.recv(65536)
            if not d: break
            buf += d
    except Exception: pass
    return buf.decode(errors="replace")
with open(out, "w") as f:
    f.write(cmd("info registers -a"))
    f.write(cmd("info cpus"))
    f.write(cmd("x/16i $pc"))
