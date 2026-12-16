import sys
d=sys.argv[1]
p=d+'/os/hv_virtio.fs'; s=open(p).read()
a='''let vmPutStrAtRaw (h: int) (str: string) : int =
    let p = objAddr str
    let len = (ptrRead64 p >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < len do
        ptrWrite8 (h + i) (ptrRead8 (p + 16 + i))
        i <- i + 1
    len
'''
assert a in s
s=s.replace(a,'''let vmPutStrAtRaw (h: int) (str: string) : int =
    int (strCopyBytes str (kptrOf (int64 h)) (strByteLen str))
''')
b='ptrRead8 (objAddr "fsc-hvbk" + 16 + i)'
assert b in s
s=s.replace(b,'strByteAt "fsc-hvbk" i')
open(p,'w').write(s)
p=d+'/os/hv_vmm.fs'; s=open(p).read()
a='''let mpPutStr (a: int) (s: string) (n: int) =
    let p = objAddr s
    let len = (ptrRead64 p >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < n do
        ptrWrite8 (a + i) (if i < len then ptrRead8 (p + 16 + i) else 32)
        i <- i + 1
'''
assert a in s
s=s.replace(a,'''// s padded with spaces to n bytes
let mpPutStr (a: int) (s: string) (n: int) =
    let mutable i = int (strCopyBytes s (kptrOf (int64 a)) (n * 1<bytes>))
    while i < n do
        ptrWrite8 (a + i) 32
        i <- i + 1
''')
open(p,'w').write(s)
