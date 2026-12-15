import sys
p = sys.argv[1]; s = open(p).read()
def rep(a, b):
    global s
    assert s.count(a) == 1, (p, a[:80])
    s = s.replace(a, b)
rep("""        putcSerial arg
""", """        putcSerial arg
        let ml = if arg = 10 then 0 else 1
        ptrWrite64 (umAddr umOff_MidLine) ml
""")
rep("""let umHostReport0 (before: int) =""", """// The ring-3 proc's output is mid-line (umOff_MidLine): the host stays quiet
// then, so its own lines don't split the proc's (os-kvm matches the hello
// line; KVM preempts in the middle of it).
let umHostReport1 (before: int) =""")
i = s.index("let umHostReport1 (before: int) =")
j = s.index("\n\n", i)
s = s[:j] + """

let umHostReport0 (before: int) =
    if ptrRead64 (umAddr umOff_MidLine) = 0 then umHostReport1 before""" + s[j:]
# slot definition next to umOff_SyscallReturn
rep("""let umOff_SyscallReturn   = 360
""", """let umOff_SyscallReturn   = 360
let umOff_MidLine = 1264        // 1 = ring 3's last putc wasn't a newline
""")
open(p, 'w').write(s)
print("ok", p)
