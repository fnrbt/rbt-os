// Claim kernel for scripts/test_rbt_div_trap.sh (track RB2): the real OS exception path under rbt.
// The layer files (rbt_prelude .. hw, stubs, rt_str, rt_boot, rt) plus the page/console stand-in
// (scripts/rbt_div_trap_standin.fs) and this main. The kernel: pages, an IDT and an executable
// stub arena; stubsInit + lidt; excStubsInstall (rt.fs: vectors 0..31 -> onCpuException on this,
// the kernel's heap). Then two native procs through spawnWith: the control "ctlproc" divides
// 1000 by 1 and must return its quotient; "divproc" divides 1000 by 0 (both operands read from
// memory the kernel wrote: nothing to fold). Under the F# front end that throws
// DivideByZeroException; nothing catches it, the AOT throw path is a ud2, and rt's
// onCpuException prints "[PANIC] #UD (vector 6) err=... rip=... in proc divproc (pid N)".
module DivTrapMain

/// A proc's body: x / z from args, the quotient back at +24, +32 = returned.
let divWorker (args: int64) : unit =
    let x = int (Raw.rd64 args)
    let z = int (Raw.rd64 (args + 8L))
    Raw.wr64 (args + 16L) 1L
    let q = x / z
    Raw.wr64 (args + 24L) (int64 q)
    Raw.wr64 (args + 32L) 1L

let runProc (name: string) (x: int64) (z: int64) : int64 =
    let args = pageAlloc ()
    Raw.wr64 args x
    Raw.wr64 (args + 8L) z
    let pid = spawnWith name 0 (heapSize 1048576L<bytes>) 0L<bytes> args divWorker
    if int pid = 0 then
        putS "[DIVTRAP] FAIL: spawnWith "
        putS name
        nl ()
        Raw.cli ()
        while true do Raw.hlt ()
    putS "[DIVTRAP] spawned "
    putS name
    putS " (pid "
    putd (int pid)
    putS "): x / z with x = "
    putd (int x)
    putS ", z = "
    putd (int z)
    nl ()
    switchFromIdle 0 pid
    args

let main () : int64 =
    putS "[DIVTRAP] rbt kernel up (layer: stubs.fs excStubsInstall, rt.fs onCpuException)\n"
    pageInit ()
    let idt = pageAlloc ()
    let arena = pageAllocContiguous 4
    let idtr = pageAlloc ()
    stubsInit (kptrOf idt) (cpuReadCS ()) (mmioOf 0xFEE000B0L) (kptrOf arena) 16384<bytes>
    excStubsInstall ()
    Raw.wr16 idtr (256 * 16 - 1)
    Raw.wr64 (idtr + 2L) idt
    Raw.lidt idtr
    putS "[DIVTRAP] exception stubs installed (vectors 0..31)\n"
    let c = runProc "ctlproc" 1000L 1L
    if Raw.rd64 (c + 32L) = 1L then
        putS "[DIVTRAP] control: ctlproc 1000 / 1 = "
        putd (int (Raw.rd64 (c + 24L)))
        nl ()
    else
        putS "[DIVTRAP] FAIL: ctlproc did not return its quotient\n"
    let d = runProc "divproc" 1000L 0L
    putS "[DIVTRAP] FAIL: x / 0 returned "
    putd (int (Raw.rd64 (d + 24L)))
    putS " in divproc (started="
    putd (int (Raw.rd64 (d + 16L)))
    putS "): no exception, no trap\n"
    Raw.cli ()
    while true do Raw.hlt ()
    0L
