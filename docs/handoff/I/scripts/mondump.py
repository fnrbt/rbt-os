import socket,sys,time,re
# usage: mondump.py sock out ncpu  -- per CPU: lapic, registers, RBP chain (12 frames)
s=socket.socket(socket.AF_UNIX);s.connect(sys.argv[1]);s.settimeout(1)
def cmd(c):
    s.sendall((c+"\n").encode());time.sleep(0.4)
    out=b""
    try:
        while True:
            d=s.recv(65536)
            if not d: break
            out+=d
    except Exception: pass
    return out.decode(errors='replace')
cmd("")
res=[]
for c in range(int(sys.argv[3])):
    res.append(f"== cpu {c}\n"); cmd(f"cpu {c}")
    res.append(cmd("info lapic")); r=cmd("info registers"); res.append(r)
    m=re.search(r'RBP=([0-9a-f]{16})',r); bp=int(m.group(1),16) if m else 0
    for i in range(16):
        if bp==0 or bp>0x100000000: break
        o=cmd(f"xp /2gx {bp:#x}")
        m=re.search(r':\s+0x([0-9a-f]{16})\s+0x([0-9a-f]{16})',o)
        if not m: break
        nbp=int(m.group(1),16); ret=int(m.group(2),16)
        res.append(f"FRAME bp={bp:#x} ret={ret:#x}\n"); bp=nbp
open(sys.argv[2],"w").write("".join(res))
