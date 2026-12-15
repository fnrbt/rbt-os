import sys
d = sys.argv[1]
p = d + '/os/usermode.fs'; s = open(p).read()
def rep(a, b):
    global s
    assert s.count(a) == 1, a[:100]
    s = s.replace(a, b)

rep("""let icbFaultCr2 = 1192
""", """let icbFaultCr2 = 1192
// 1200..1263: ring handles 0..7 (ring addresses, 0 = unset). Ring 3 names
// rings only by these small ints, never by address. The rings stay owned by
// whoever made them (the ICB only borrows them).
let icbHandles = 1200
let umHandleMax = 8
""")

# --- ring syscalls (no nested if/elif: one test per function) ---
rep("""let umDispatchOther () : unit =
    let rax = ptrRead64 (umAddr umOff_LastSyscall)
    if rax = 0x61 then umSleepSyscall ()
    else umDispatchPutcOrDrain ()

let umDispatch () : unit =
    let rax = ptrRead64 (umAddr umOff_LastSyscall)
    if rax = 0x60 then
        umYield ()
    else
        umDispatchOther ()
    // Non-yield syscalls return here; yield never does.
    ptrWrite64 (umAddr umOff_SyscallReturn) 0
""", """// Ring syscalls. rdi = handle | (value << 8):
//   0x62 ring write: rax = 1 if queued, 0 if full or a bad handle
//   0x63 ring read:  rax = the value, or -1 if empty or a bad handle
let umHandleRing (h: int) : int =
    if h >= 0 && h < umHandleMax then icbGet (icbHandles + h * 8) else 0

let umRingWriteSys () : unit =
    let arg = ptrRead64 (umAddr umOff_LastArg)
    let rb = umHandleRing (arg &&& 0xFF)
    let v = (arg >>> 8) &&& 0x7FFFFFFF
    let r = if rb = 0 then 0 else ringTryWrite rb v
    ptrWrite64 (umAddr umOff_SyscallReturn) r

let umRingReadSys () : unit =
    let arg = ptrRead64 (umAddr umOff_LastArg)
    let rb = umHandleRing arg
    let r = if rb = 0 then -1 else ringTryRead rb
    ptrWrite64 (umAddr umOff_SyscallReturn) r

let umDispatchRing2 (rax: int) : unit =
    if rax = 0x63 then umRingReadSys ()
    else umDispatchPutcOrDrain ()

let umDispatchRing (rax: int) : unit =
    if rax = 0x62 then umRingWriteSys ()
    else umDispatchRing2 rax

let umDispatchOther () : unit =
    let rax = ptrRead64 (umAddr umOff_LastSyscall)
    if rax = 0x61 then umSleepSyscall ()
    else umDispatchRing rax

let umDispatch () : unit =
    // default result; a handler may overwrite it (yield never returns here)
    ptrWrite64 (umAddr umOff_SyscallReturn) 0
    let rax = ptrRead64 (umAddr umOff_LastSyscall)
    if rax = 0x60 then
        umYield ()
    else
        umDispatchOther ()
""")

# --- ICB from an ELF already in pages (adopted: freed after loading) ---
rep("""let umIcbLoadElf (elf: int[]) (elfLen: int) =
    let elfBuf = umMaterializeElf elf elfLen
""", """let umIcbLoadElf (elfBuf: int) (elfLen: int) =
""")
rep("""let umIcbNew (elf: int[]) (elfLen: int) (seed: int) : int =""",
    """let umIcbNewBuf (elfBuf: int) (elfLen: int) (seed: int) : int =""")
rep("""        umIcbLoadElf elf elfLen
""", """        umIcbLoadElf elfBuf elfLen
""")
rep("""// Initial register state + trampoline slot of icb, then spawn its host proc""",
"""// Spawn an isolated proc from an ELF image held in pages at elfBuf (the
// buffer is adopted: freed once loaded) with rings h0 / h1 as its handles 0
// and 1 (0 = none). Callable from any native proc. Returns the host pid, or
// 0. The rings are borrowed: the caller keeps owning them.
let umSpawnElf (elfBuf: int) (elfLen: int) (h0: int) (h1: int) : int =
    let icb = umIcbNewBuf elfBuf elfLen 0
    if icb = 0 then 0
    else
        ptrWrite64 (icb + icbHandles) h0
        ptrWrite64 (icb + icbHandles + 8) h1
        umSpawnIcb icb

// Initial register state + trampoline slot of icb, then spawn its host proc""")
# umSpawnElf needs umSpawnIcb: move it after umSpawnIcb's definition instead
i = s.index("// Spawn an isolated proc from an ELF image held in pages")
j = s.index("// Initial register state + trampoline slot of icb, then spawn its host proc")
blk = s[i:j]; s = s[:i] + s[j:]
k = s.index("let umSpawnIcb (icb: int) : int =")
k2 = s.index("\n\n", k) + 2
s = s[:k2] + blk + s[k2:]
rep("""let umStartOne (elf: int[]) (elfLen: int) (seed: int) : int =
    let icb = umIcbNew elf elfLen seed""", """let umIcbNew (elf: int[]) (elfLen: int) (seed: int) : int =
    umIcbNewBuf (umMaterializeElf elf elfLen) elfLen seed

let umStartOne (elf: int[]) (elfLen: int) (seed: int) : int =
    let icb = umIcbNew elf elfLen seed""")

# --- echo service test: opt/fsc/r3ring ---
rep("""// Start the isolated procs. Default""", """// Ring handoff test (opt/fsc/r3ring): a native echo service makes a request
// and a reply ring, spawns ringEchoElf from a page buffer with them as
// handles 0 / 1, and answers each request v with 3v until v = 0. The client
// checks every reply, then that unset (7) and out-of-range (200) handles
// read as -1, and prints "D" (or "E" / "B").
let rec umRingPut (rb: int) (v: int) =
    if ringTryWrite rb v = 0 then
        yield_ ()
        umRingPut rb v

let rec umEchoServe (req: int) (resp: int) (n: int) =
    let v = ringTryRead req
    if v = -1 then
        yield_ ()
        umEchoServe req resp n
    else umEchoServe2 req resp n v

and umEchoServe2 (req: int) (resp: int) (n: int) (v: int) =
    if v = 0 then
        putS "[R3R] echo done n="
        putd n
        nl ()
    else
        umRingPut resp (v * 3)
        umEchoServe req resp (n + 1)

let umEchoStart () =
    let req = ringCreate 64
    let resp = ringCreate 64
    let buf = umMaterializeElf ringEchoElf ringEchoElfLen
    let pid = if req <> 0 && resp <> 0 && buf <> 0 then umSpawnElf buf ringEchoElfLen req resp else 0
    putS "[R3R] echo client host pid="
    putd pid
    nl ()
    if pid > 0 then umEchoServe req resp 0

// Start the isolated procs. Default""")
rep("""    let faults = umKnobDigit "opt/fsc/r3fault"
    if umXmmTest > 0 then umStartXmm ()""", """    let faults = umKnobDigit "opt/fsc/r3fault"
    if fwcfgFind "opt/fsc/r3ring" <> 0 then spawn (fun () -> umEchoStart ())
    elif umXmmTest > 0 then umStartXmm ()""")
open(p, 'w').write(s)

# generator: ringEchoElf
g = d + '/scripts/gen_r3_blobs.py'; t = open(g).read()
t = t.replace('''def elf(code''', '''def ring_echo_code():
    c = bytearray(); e = c.extend
    def putc_imm(ch): e(b'\\xBF' + struct.pack('<I', ch) + b'\\xB8\\x55\\x00\\x00\\x00\\x0F\\x05')
    def sys_(n): e(b'\\xB8' + struct.pack('<I', n) + b'\\x0F\\x05')
    def jcc(op):            # 0F op rel32, returns patch offset
        e(bytes([0x0F, op])); o = len(c); e(b'\\0\\0\\0\\0'); return o
    def jmp_to(target): e(b'\\xE9' + struct.pack('<i', target - (len(c) + 5)))
    def patch(o, target): c[o:o+4] = struct.pack('<i', target - (o + 4))
    e(b'\\x41\\xBC\\x01\\x00\\x00\\x00')                 # mov r12d, 1
    loop = len(c)
    send = len(c)
    e(b'\\x4C\\x89\\xE7\\x48\\xC1\\xE7\\x08')              # mov rdi, r12 ; shl rdi, 8 (handle 0)
    sys_(0x62)
    e(b'\\x48\\x85\\xC0'); o_sent = jcc(0x85)          # test rax,rax ; jnz sent
    sys_(0x60); jmp_to(send)                         # full: yield, retry
    sent = len(c); patch(o_sent, sent)
    recv = len(c)
    e(b'\\xBF\\x01\\x00\\x00\\x00'); sys_(0x63)          # read handle 1
    e(b'\\x48\\x83\\xF8\\xFF'); o_got = jcc(0x85)      # cmp rax,-1 ; jne got
    sys_(0x60); jmp_to(recv)
    got = len(c); patch(o_got, got)
    e(b'\\x4B\\x8D\\x0C\\x64')                          # lea rcx, [r12+r12*2]
    e(b'\\x48\\x39\\xC8'); o_err = jcc(0x85)           # cmp rax, rcx ; jne err
    e(b'\\x49\\xFF\\xC4')                              # inc r12
    e(b'\\x49\\x81\\xFC' + struct.pack('<I', 1001))    # cmp r12, 1001
    o_loop = jcc(0x85); patch(o_loop, loop)
    e(b'\\xBF\\x07\\x00\\x00\\x00'); sys_(0x63)          # unset handle 7
    e(b'\\x48\\x83\\xF8\\xFF'); o_b1 = jcc(0x85)
    e(b'\\xBF\\xC8\\x00\\x00\\x00'); sys_(0x63)          # handle 200
    e(b'\\x48\\x83\\xF8\\xFF'); o_b2 = jcc(0x85)
    e(b'\\x31\\xFF'); sys_(0x62)                        # send 0: done
    putc_imm(ord('D')); putc_imm(10)
    spin = len(c); sys_(0x60); jmp_to(spin)
    err = len(c); patch(o_err, err)
    putc_imm(ord('E')); putc_imm(10); jmp_to(spin)
    bad = len(c); patch(o_b1, bad); patch(o_b2, bad)
    putc_imm(ord('B')); putc_imm(10); jmp_to(spin)
    return bytes(c)

def elf(code''')
t = t.replace('''  faultElf    - prints''', '''  ringEchoElf - ring handoff client: sends 1..1000 on handle 0, expects 3v
                back on handle 1, checks bad handles read -1, sends 0;
                "D" done, "E" wrong reply, "B" bad handle not refused.
  faultElf    - prints''')
t += "sys.stdout.write(fs('ringEchoElf', 'Ring-3 ring-handoff client (opt/fsc/r3ring): echo over handles 0/1, \"D\" when done.', elf(ring_echo_code())))\n"
open(g, 'w').write(t)
print("ok")
