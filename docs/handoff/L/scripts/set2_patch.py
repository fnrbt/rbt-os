import sys
d = sys.argv[1]
p = d + '/os/usermode.fs'; s = open(p).read()
def rep(a, b):
    global s
    assert s.count(a) == 1, a[:100]
    s = s.replace(a, b)

# --- ICB fault fields ---
rep("let icbIndex = 1152\n", """let icbIndex = 1152
// 1160: last counter value (the r3multi monitor)
let icbFaultVec = 1168     // 1 + vector of the CPU exception that killed it (0 = none)
let icbFaultErr = 1176
let icbFaultRip = 1184
let icbFaultCr2 = 1192
""")

# --- user PML4: PML4[0] supervisor-only ---
rep("""    let e0 = ptrRead64 kernelPml4
    ptrWrite64 newPml4 e0
""", """    // U/S cleared: ring 3 can't reach kernel memory through it (the CPU
    // ANDs U/S over all levels, so one supervisor entry covers the subtree)
    let e0 = ptrRead64 kernelPml4
    ptrWrite64 newPml4 (e0 &&& ~~~0x4)
""")

# --- exception common stub: kill ring-3 faults instead of panicking ---
rep("""let umEmitExcCommon (closure: int) =
    let c = umExcPage + umExcCommonOff
""", """// A CPU exception from ring 3 (saved CS = 0x23) kills only that isolated
// proc. NMI (the panic stop signal), #DF and #MC still panic. At the common
// stub [rsp] = vector, +8 error code, +16 the CPU frame (RIP, CS, ...):
//   cmp qword [rsp+0x18], 0x23 ; jne kern ; cmp qword [rsp], 2/8/18 ; je kern
//   push rax ; push rcx ; rax = umCurTable[LAPIC id] (this CPU's ICB)
//   ICB.FaultVec = vector+1, .FaultErr, .FaultRip, .FaultCr2 = CR2
//   then drop vector + error code and enter the ICB's timer stub as if the
//   timer had preempted ring 3: it saves the state, switches to the kernel
//   stack/CR3/ctx and switches to the host proc, which sees FaultVec <> 0.
let umExcStoreRcx (p: int) (off: int) : int =
    umEmit p [| 0x48; 0x89; 0x88 |]                 // mov [rax+disp32], rcx
    ptrWrite32 (p + 3) off
    p + 7

let umExcEmitRing3Kill (p0: int) : int =
    umEmit p0 [| 0x48; 0x83; 0x7C; 0x24; 0x18; 0x23; 0x0F; 0x85; 0; 0; 0; 0;
                 0x48; 0x83; 0x3C; 0x24; 0x02; 0x0F; 0x84; 0; 0; 0; 0;
                 0x48; 0x83; 0x3C; 0x24; 0x08; 0x0F; 0x84; 0; 0; 0; 0;
                 0x48; 0x83; 0x3C; 0x24; 0x12; 0x0F; 0x84; 0; 0; 0; 0;
                 0x50; 0x51; 0x48; 0xB8 |]
    let mutable p = p0 + 47
    umEmitImm64 p (lapicBase + 0x20); p <- p + 8
    umEmit p [| 0x8B; 0x00; 0xC1; 0xE8; 0x18; 0x48; 0xB9 |]; p <- p + 7
    umEmitImm64 p umCurTable; p <- p + 8
    umEmit p [| 0x48; 0x8B; 0x04; 0xC1;               // mov rax, [rcx+rax*8]
                0x48; 0x8B; 0x4C; 0x24; 0x10;         // mov rcx, [rsp+16] (vector)
                0x48; 0xFF; 0xC1 |]; p <- p + 12      // inc rcx
    p <- umExcStoreRcx p icbFaultVec
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x18 |]; p <- p + 5
    p <- umExcStoreRcx p icbFaultErr
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x20 |]; p <- p + 5
    p <- umExcStoreRcx p icbFaultRip
    umEmit p [| 0x0F; 0x20; 0xD1 |]; p <- p + 3       // mov rcx, cr2
    p <- umExcStoreRcx p icbFaultCr2
    umEmit p [| 0x48; 0x05 |]; ptrWrite32 (p + 2) umOff_TimerStub; p <- p + 6
    umEmit p [| 0x48; 0x89; 0x44; 0x24; 0x18;         // mov [rsp+24], rax (target)
                0x59; 0x58;                           // pop rcx ; pop rax
                0x48; 0x83; 0xC4; 0x08;               // add rsp, 8 (vector)
                0xC3 |]; p <- p + 12                  // ret: target, rsp = CPU frame
    ptrWrite32 (p0 + 8) (p - (p0 + 12))
    ptrWrite32 (p0 + 19) (p - (p0 + 23))
    ptrWrite32 (p0 + 30) (p - (p0 + 34))
    ptrWrite32 (p0 + 41) (p - (p0 + 45))
    p

let umEmitExcCommon (closure: int) =
    let c0 = umExcPage + umExcCommonOff
    let c = if umCurTable <> 0 then umExcEmitRing3Kill c0 else c0
""")

# --- reclaim + kill ---
rep("""let rec umHostLoop (icb: int) =
    umHostSleep icb
    umSyncKernelHigh (icbRead icb icbUserPml4)
    umHostDispatchOnce icb
    yield_ ()
    umHostLoop icb
""", """let umPteAddr (e: int) : int = e &&& ~~~0xFFF &&& ((1 <<< 52) - 1)

// free a page table's present leaves, then the table; returns pages freed
let umFreePt (pt: int) : int =
    let mutable n = 0
    let mutable i = 0
    while i < 512 do
        let e = ptrRead64 (pt + i * 8)
        if e &&& 1 = 1 then
            pageFree (umPteAddr e)
            n <- n + 1
        i <- i + 1
    pageFree pt
    n + 1

let umFreePd (pd: int) : int =
    let mutable n = 0
    let mutable i = 0
    while i < 512 do
        let e = ptrRead64 (pd + i * 8)
        if e &&& 0x81 = 1 then n <- n + umFreePt (umPteAddr e)
        i <- i + 1
    pageFree pd
    n + 1

// the user window's PDPT (PML4[1]): only its U/S entries are the proc's own
// (the rest mirror the kernel, supervisor-only)
let umFreeUserPdpt (pdpt: int) : int =
    let mutable n = 0
    let mutable j = 0
    while j < 512 do
        let e = ptrRead64 (pdpt + j * 8)
        if e &&& 0x85 = 5 then n <- n + umFreePd (umPteAddr e)
        j <- j + 1
    pageFree pdpt
    n + 1

// forget icb in the per-CPU and monitor tables
let umIcbUnlink (icb: int) =
    let mutable i = 0
    while i < 512 do
        if ptrRead64 (umCurTable + i * 8) = icb then ptrWrite64 (umCurTable + i * 8) 0
        if ptrRead64 (umIcbList + i * 8) = icb then ptrWrite64 (umIcbList + i * 8) 0
        i <- i + 1
    if umFirstIcb = icb then umFirstIcb <- 0

// Give back every page of a dead isolated proc: user pages + its page
// tables, XSAVE area, kernel stack (+ guard), trampoline page, the ICB.
let umIcbFree (icb: int) : int =
    umIcbUnlink icb
    let pml4 = icbRead icb icbUserPml4
    let mutable n = 0
    if pml4 <> 0 then
        let e1 = ptrRead64 (pml4 + 8)
        if e1 &&& 1 = 1 then n <- umFreeUserPdpt (umPteAddr e1)
        pageFree pml4
        n <- n + 1
    let fx = ptrRead64 (icb + umOff_FxArea)
    let fxPages = (umFxSize + 4095) / 4096
    if fx <> 0 then umPagesFree fx fxPages
    let g = icbRead icb icbKStackGuard
    if g <> 0 then umPagesFree g (umKStackPages + 1)
    let tp = icbRead icb icbTrampPage
    if tp <> 0 then pageFree tp
    pageFree icb
    let fxN = if fx <> 0 then fxPages else 0
    let gN = if g <> 0 then umKStackPages + 1 else 0
    let tN = if tp <> 0 then 1 else 0
    n + fxN + gN + tN + 1

let mutable umKilled = 0

let umKill (icb: int) =
    putS "[UM] isolated proc #"
    putd (icbRead icb icbIndex)
    putS " killed: vector="
    putd (icbRead icb icbFaultVec - 1)
    putS " err="
    putx (icbRead icb icbFaultErr)
    putS " rip="
    putx (icbRead icb icbFaultRip)
    putS " cr2="
    putx (icbRead icb icbFaultCr2)
    nl ()
    let n = umIcbFree icb
    putS "[UM] reclaimed pages="
    putd n
    nl ()
    umKilled <- umKilled + 1

// Host proc of one isolated proc. Any CPU: each turn binds the ICB to the
// CPU it runs on. A CPU exception in ring 3 ends it: the pages go back and
// the host returns (spawn's wrapper then calls processExit).
let rec umHostLoop (icb: int) =
    umHostSleep icb
    umSyncKernelHigh (icbRead icb icbUserPml4)
    umHostDispatchOnce icb
    if icbRead icb icbFaultVec <> 0 then umKill icb
    else
        yield_ ()
        umHostLoop icb
""")
rep("""// Host proc of one isolated proc. Any CPU: each turn binds the ICB to the
// CPU it runs on.
let umPteAddr""", "let umPteAddr")

# --- monitor list gets its own count (faulters are not listed) ---
rep("""let umStartOne (elf: int[]) (elfLen: int) (seed: int) : int =
    let icb = umIcbNew elf elfLen seed
    if icb <> 0 && umIcbCount <= 512 then ptrWrite64 (umIcbList + (umIcbCount - 1) * 8) icb
    umSpawnIcb icb
""", """let mutable umListCount = 0

let umStartOne (elf: int[]) (elfLen: int) (seed: int) : int =
    let icb = umIcbNew elf elfLen seed
    if icb <> 0 && umListCount < 512 then
        ptrWrite64 (umIcbList + umListCount * 8) icb
        umListCount <- umListCount + 1
    umSpawnIcb icb
""")
rep("""let umR3Delta (i: int) : int =
    let icb = ptrRead64 (umIcbList + i * 8)
    let c = ptrRead64 (icbRead icb icbIpcPhys + 256)
    let d = c - icbRead icb 1160
    ptrWrite64 (icb + 1160) c
    d
""", """let umR3Delta (i: int) : int =
    let icb = ptrRead64 (umIcbList + i * 8)
    if icb = 0 then 0
    else
        let c = ptrRead64 (icbRead icb icbIpcPhys + 256)
        let d = c - icbRead icb 1160
        ptrWrite64 (icb + 1160) c
        d
""")
rep("""    while i < umIcbCount do
        putS " "
        putd (umR3Delta i)""", """    while i < umListCount do
        putS " "
        putd (umR3Delta i)""")

# --- fault churn: opt/fsc/r3fault=<rounds> ---
rep("""// Start the isolated procs. Default""", """// Fault churn (opt/fsc/r3fault=<rounds>): 2 counter procs + monitor keep
// running while a native proc starts faulting isolated procs one at a time,
// kinds 1..6 per round (see faultElf), each killed + reclaimed before the
// next. "[R3F] round=<r> free=<free pages>" after each round: a leak shows as
// a falling free count.
let umFaultWait (k: int) =
    while umKilled < k do
        let _ = sync Never (tscPerUs * 1000)
        ()

let rec umFaultChurn (r: int) (rounds: int) =
    if r < rounds then
        let mutable kind = 1
        while kind <= 6 do
            let want = umKilled + 1
            let _ = umSpawnIcb (umIcbNew faultElf faultElfLen kind)
            umFaultWait want
            kind <- kind + 1
        putS "[R3F] round="
        putd (r + 1)
        putS " free="
        putd freePages
        nl ()
        umFaultChurn (r + 1) rounds

let umStartFault (rounds: int) : int =
    let first = umStartMulti 2
    let _ = spawn (fun () -> umFaultChurn 0 rounds)
    putS "[R3F] fault churn: rounds="
    putd rounds
    nl ()
    first

// Start the isolated procs. Default""")
rep("""    let multi = umKnobDigit "opt/fsc/r3multi"
    if umXmmTest > 0 then umStartXmm ()
    elif multi > 0 then umStartMulti multi
""", """    let multi = umKnobDigit "opt/fsc/r3multi"
    let faults = umKnobDigit "opt/fsc/r3fault"
    if umXmmTest > 0 then umStartXmm ()
    elif faults > 0 then umStartFault faults
    elif multi > 0 then umStartMulti multi
""")
# monitor list + its count must precede umIcbUnlink
rep("""let mutable umIcbList = 0      // page: ICB addresses in creation order
""", "")
rep("""let mutable umListCount = 0

let umStartOne""", "let umStartOne")
rep("""let mutable umIcbCount = 0
""", """let mutable umIcbCount = 0
let mutable umIcbList = 0      // page: monitored ICBs (umStartOne), in creation order
let mutable umListCount = 0
""")
open(p, 'w').write(s)
print("patched", p)
