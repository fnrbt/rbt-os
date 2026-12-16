import sys,struct,os,math,collections
def ent(b):
    c=collections.Counter(b);n=len(b) or 1
    return -sum(v/n*math.log2(v/n) for v in c.values())
for p in sys.argv[1:]:
    d=open(p,'rb').read(); uoff=struct.unpack_from('<I',d,24)[0]; usz=struct.unpack_from('<I',d,20)[0]
    h=d[uoff:uoff+256]
    magic=h[0x10:0x14]; body=struct.unpack_from('<I',h,0x14)[0]
    enc=struct.unpack_from('<I',h,0x18)[0]; signed=struct.unpack_from('<I',h,0x30)[0]
    fp=h[0x38:0x48].hex()[:12]; comp=struct.unpack_from('<I',h,0x48)[0]
    ver=struct.unpack_from('<I',h,0x60)[0]
    pay=d[uoff+256:uoff+usz]
    print(f'{os.path.basename(p):26s} magic={magic!r:12s} body={body:#8x} enc={enc} signed={signed} comp={comp} fp={fp} ver={ver:#010x} payload_entropy={ent(pay):.2f}')
