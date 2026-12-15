import socket, sys, time
s = socket.socket(socket.AF_UNIX); s.connect(sys.argv[1]); s.settimeout(2)
def rd():
    out=b''
    try:
        while True:
            d=s.recv(65536)
            if not d: break
            out+=d
    except Exception: pass
    return out.decode(errors='replace')
rd()
for c in sys.argv[2:]:
    s.sendall((c+'\n').encode()); time.sleep(0.5); print(rd())
