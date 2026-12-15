import sys
d = sys.argv[1]
p = d + '/os/usermode.fs'; s = open(p).read()
def rep(a, b):
    global s
    assert s.count(a) == 1, a[:100]
    s = s.replace(a, b)

# --- feature detection + per-CPU enable ---
rep("""let umFxInit () =""", """// ----------------------------------------------------------------------------
// Hardening: EFER.NXE (user data/stack mapped no-execute), CR4.SMEP (the
// kernel never executes user pages) and CR4.SMAP (nor reads/writes them:
// the kernel reaches ring-3 memory only through its own supervisor
// identity mapping of the physical pages, so no STAC/CLAC is needed).
// Detected once on the BSP (raw CPUID stubs, the intrinsic can't set the
// subleaf / return EBX), applied on every CPU in umSyscallMsrs.
// ----------------------------------------------------------------------------
let mutable umNxBit = 0          // PTE bit 63 when EFER.NXE is on, else 0
let mutable umCr4Harden = 0      // SMEP (bit 20) | SMAP (bit 21), as supported
let mutable umNxOk = 0

// closure-shaped raw stub: push rbx ; mov eax, leaf ; xor ecx,ecx ; cpuid ;
// mov eax, <ebx|edx> ; pop rbx ; ret
let umCpuidStub (leaf: int) (movEax: int) : int =
    let pg = pageAllocContiguous 1
    if pg <> 0 then
        ptrWrite64 pg 0
        ptrWrite64 (pg + 8) (pg + 16)
        umEmit (pg + 16) [| 0x53; 0xB8; 0; 0; 0; 0; 0x31; 0xC9; 0x0F; 0xA2;
                            0x89; movEax; 0x5B; 0xC3 |]
        ptrWrite32 (pg + 18) leaf
    pg

let umHardenDetect () =
    let ext = umCpuidStub 0x80000000 0xC0
    let maxExt = if ext <> 0 then callClosure1 ext 0 &&& 0xFFFFFFFF else 0
    let s81 = umCpuidStub 0x80000001 0xD0
    let edx81 = if s81 <> 0 && maxExt >= 0x80000001 then callClosure1 s81 0 else 0
    umNxOk <- (edx81 >>> 20) &&& 1
    let s7 = umCpuidStub 7 0xD8
    let ebx7 = if s7 <> 0 then callClosure1 s7 0 else 0
    let smep = (ebx7 >>> 7) &&& 1
    let smap = (ebx7 >>> 20) &&& 1
    let off = fwcfgFind "opt/fsc/nohardening"
    if off = 0 then
        umCr4Harden <- (smep <<< 20) ||| (smap <<< 21)
        if umNxOk = 1 then umNxBit <- 1 <<< 63
    putS "[UM] hardening: nx="
    putd ((umNxBit >>> 63) &&& 1)
    putS " smep="
    putd ((umCr4Harden >>> 20) &&& 1)
    putS " smap="
    putd ((umCr4Harden >>> 21) &&& 1)
    nl ()

let umHardenCpu () =
    if umNxBit <> 0 then
        let efer = cpuReadMsr 0xC0000080
        cpuWriteMsr 0xC0000080 (efer ||| 0x800)
    if umCr4Harden <> 0 then cpuWriteCr4 (cpuReadCr4 () ||| umCr4Harden)

let umFxInit () =""")
rep("""        umFxInit ()
        umBuildIretStub ()""", """        umFxInit ()
        umHardenDetect ()
        umBuildIretStub ()""")
rep("""    let efer = cpuReadMsr IA32_EFER_UM
    cpuWriteMsr IA32_EFER_UM (efer ||| EFER_SCE_BIT)
""", """    let efer = cpuReadMsr IA32_EFER_UM
    cpuWriteMsr IA32_EFER_UM (efer ||| EFER_SCE_BIT)
    umHardenCpu ()
""")

# --- ELF: honour segment flags, refuse W+X ---
rep("""                // pFlags = pRead32 (ph + 0x04); 1=X, 2=W, 4=R. We always grant
                // R/W since per-page protection isn't separated here yet; X
                // is always allowed too (kernel x86 has no NX in our flags).
""", """                // p_flags 1=X, 2=W, 4=R: writable only if W, executable
                // only if X (else NX), never both (W+X is refused)
                let pFlags = ptrRead32 (ph + 0x04)
                let wBit = if pFlags &&& 2 <> 0 then 0x2 else 0
                let nx = if pFlags &&& 1 <> 0 then 0 else umNxBit
                let leaf = 0x5 ||| wBit ||| nx
                if pFlags &&& 3 = 3 then
                    umLog "[ELF] W+X segment refused\\n"
                    ok <- 0
""")
rep("""                while curVa < segVaEnd do
                    let phys = pageAllocContiguous 1""", """                while curVa < segVaEnd && ok = 1 do
                    let phys = pageAllocContiguous 1""")
rep("""                        umMapUserVa pml4 curVa phys 0x7  // P | R/W | U/S""",
    """                        umMapUserVa pml4 curVa phys leaf""")
rep("""    umMapUserVa (icbGet icbUserPml4) userStackVa pg 0x7""", """    let leaf = 0x7 ||| umNxBit
    umMapUserVa (icbGet icbUserPml4) userStackVa pg leaf""")
rep("""        umMapUserVa (icbGet icbUserPml4) umIpcSharedVa pg 0x7""", """        let leaf = 0x7 ||| umNxBit
        umMapUserVa (icbGet icbUserPml4) umIpcSharedVa pg leaf""")

# --- churn: kinds 7 (write own code) and 8 (execute the stack) ---
rep("""// kinds 1..6 per round (see faultElf)""", """// kinds 1..umFaultKinds per round (see faultElf)""")
rep("""        while kind <= 6 do""", """        while kind <= umFaultKinds do""")
rep("""let umFaultWait (k: int) =""", """let umFaultKinds = 8

let umFaultWait (k: int) =""")
open(p, 'w').write(s)

# generator + blobs
g = d + '/scripts/gen_r3_blobs.py'; t = open(g).read()
t = t.replace("""        6: b'\\xB8\\x00\\x00\\x10\\x00\\xFF\\xE0',                            # jmp 0x100000
    }""", """        6: b'\\xB8\\x00\\x00\\x10\\x00\\xFF\\xE0',                            # jmp 0x100000
        7: b'\\x48\\x8D\\x05\\x00\\x00\\x00\\x00\\xC6\\x00\\xC3',                # write own code (W^X)
        8: b'\\x48\\x8D\\x44\\x24\\xC0\\xC6\\x00\\xC3\\xFF\\xD0',                # run a RET on the stack (NX)
    }""")
t = t.replace("""4 UD2, 5 divide by zero, 6 jump into kernel code; prints""", """4 UD2, 5 divide by zero, 6 jump into kernel code, 7 write its own
                code, 8 execute its stack; prints""")
t = t.replace("[1-6]", "[1-8]")
assert "7: b'" in t
open(g, 'w').write(t)
f = d + '/scripts/test_os_r3_fault.sh'; u = open(f).read()
u = u.replace("expect = {1: 14, 2: 14, 3: 13, 4: 6, 5: 0, 6: 14}", "expect = {1: 14, 2: 14, 3: 13, 4: 6, 5: 0, 6: 14, 7: 14, 8: 14}")
u = u.replace("[1-6]", "[1-8]")
u = u.replace("""# (#GP), 4 UD2 (#UD), 5 divide by zero (#DE), 6 jump into kernel code (#PF).""", """# (#GP), 4 UD2 (#UD), 5 divide by zero (#DE), 6 jump into kernel code (#PF),
# 7 write its own code (#PF: code is mapped read-only), 8 execute its stack
# (#PF: user data/stack are no-execute).""")
u = u.replace("kinds 1..6 per round", "kinds 1..8 per round")
open(f, 'w').write(u)
print("ok")
