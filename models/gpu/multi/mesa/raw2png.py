#!/usr/bin/env python3
# raw2png.py DUMP OUT.png: glprobe dump (name\0 + 128x128 RGBA per scene) -> contact sheet (6 per row).
import sys, zlib, struct
W=H=128
def load(p):
    d=open(p,'rb').read(); out=[]; i=0
    while i < len(d):
        j=d.index(b'\0', i); name=d[i:j].decode(); img=d[j+1:j+1+W*H*4]; out.append((name,img)); i=j+1+W*H*4
    return out
def png(path, w, h, rows):
    raw=b''.join(b'\0'+r for r in rows)
    def ch(t,b): return struct.pack('>I',len(b))+t+b+struct.pack('>I',zlib.crc32(t+b)&0xffffffff)
    open(path,'wb').write(b'\x89PNG\r\n\x1a\n'+ch(b'IHDR',struct.pack('>IIBBBBB',w,h,8,6,0,0,0))+ch(b'IDAT',zlib.compress(raw))+ch(b'IEND',b''))
scenes=load(sys.argv[1]); cols=6; n=len(scenes); rws=(n+cols-1)//cols
gw, gh = cols*(W+4), rws*(H+4)
rows=[]
for gy in range(gh):
    r=bytearray(gw*4)
    ty, yy = divmod(gy, H+4)
    if yy < H:
        for tx in range(cols):
            k=ty*cols+tx
            if k<n:
                img=scenes[k][1]; sy=H-1-yy   # GL origin bottom-left
                r[tx*(W+4)*4:tx*(W+4)*4+W*4]=img[sy*W*4:(sy+1)*W*4]
    rows.append(bytes(r))
png(sys.argv[2], gw, gh, rows)
print(' '.join(s[0] for s in scenes))
