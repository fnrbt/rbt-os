// TEMPORARY claim kernel: when RB3's excStubsInstall/onCpuException (layer v1 stubs.fsi/rt.fsi)
// land, this claim runs the real OS path, and rbt_div_trap.fs goes.
//
// Claim kernel for scripts/test_rbt_div_trap.sh (track RB2), built by the pinned rbtc --kernel and
// linked by tools/osimg. Self-contained: it declares the intrinsics it uses, so it does not
// follow the OS layer files while they are being ported.
//
// The kernel (proc 0, the boot heap) installs exception handlers for vectors 0..31. Each one is
// a small raw stub. The stub records the faulting R14 (the heap base of whatever was running),
// then enters an F# handler on the kernel heap through a closure thunk (closure_thunk_write ->
// rt_closure_entry) with (vector, frame). The handler names the vector and the RIP, and finds
// the proc by its heap base. It checks that RIP is at a ud2 and halts.
//
// The kernel then spawns native procs on their own heaps (rt_heap_window_init + rt_copy_graph +
// process_switch, as in the S2 gate). Each computes x / z, with x and z read from memory the
// kernel wrote, so nothing can fold them. First the control, proc 1 "ctlproc", with z = 1: it
// must switch back with the quotient, which the kernel prints. Then proc 2 "divproc", with z = 0. Under the F# front
// end that throws DivideByZeroException. No catch frame takes it, so the AOT throw path
// traps (ud2). If the division returned a value instead, divproc switches back and the kernel
// prints a FAIL line.
[<AutoOpen>]
module DivTrap

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()
type HeapEntryAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (addr: int64) : int64 = 0L
[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (addr: int64) (value: int64) : unit = ()
[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (addr: int64) : int = 0
[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (addr: int64) (value: int) : unit = ()
[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (addr: int64) : int = 0
[<CompilerIntrinsic("port_in8")>]
let portIn8 (port: int) : int = 0
[<CompilerIntrinsic("port_out8")>]
let portOut8 (port: int) (value: int) : unit = ()
[<CompilerIntrinsic("cpu_hlt")>]
let cpuHlt () : unit = ()
[<CompilerIntrinsic("cpu_cli")>]
let cpuCli () : unit = ()
[<CompilerIntrinsic("cpu_lidt")>]
let cpuLidt (addr: int64) : unit = ()
[<CompilerIntrinsic("cpu_read_cs")>]
let cpuReadCS () : int = 0
[<CompilerIntrinsic("ctx_self_addr")>]
let ctxSelfAddr () : int64 = 0L
[<CompilerIntrinsic("ctx_read64")>]
let ctxRead64 (offset: int) : int64 = 0L
[<CompilerIntrinsic("process_switch")>]
let processSwitch (saveArea: int64) (loadArea: int64) (newCtx: int64) : unit = ()
[<CompilerIntrinsic("proc_entry_addr")>]
let procEntryAddr () : int64 = 0L
[<CompilerIntrinsic("rt_heap_window_init")>]
let rtHeapWindowInit (start: int64) (total: int64) (permSrc: int64) (permBytes: int64) (cleanerCap: int64) (rootCount: int64) : int64 = 0L
[<CompilerIntrinsic("rt_copy_graph")>]
let rtCopyGraph (f: unit -> unit) (dstCtx: int64) (moduleRec: int64) (slotSet: int64) : int64 = 0L
[<CompilerIntrinsic("heap_entry_slots")>]
let heapEntrySlots (f: unit -> unit) : int64 = 0L
[<CompilerIntrinsic("root_set")>]
let rootSetHandler (index: int64) (f: int64 -> int64 -> int64) : unit = ()
[<CompilerIntrinsic("closure_thunk_write")>]
let closureThunkWrite (dst: int64) (record: int64) : unit = ()

// Native host block (NativeHostLayout.NativeHost), relative to a context.
let hostPermStart = -96
let hostPermEnd = -104
let hostBootInfo = -120

/// The heap base (R14) of the heap whose RuntimeContext is at `ctx`. TEST-ONLY: this mirrors
/// the runtime's private layout (R14 = ctx + RuntimeContext size, 1568). The OS gets it from
/// rt (procOfContext); this is the only place the claim kernel uses the offset.
let heapBaseOfCtx (ctx: int64) = ctx + 1568L

// ---- COM1 ---------------------------------------------------------------------
let putc (c: int) =
    while (portIn8 0x3FD &&& 0x20) = 0 do ()
    portOut8 0x3F8 c

let putS (s: string) =
    for i in 0 .. s.Length - 1 do putc (int s.[i])

let nl () = putc 10

let putx (v: int64) =
    putS "0x"
    for i in 0 .. 15 do
        let d = int ((v >>> (60 - i * 4)) &&& 0xFL)
        putc (if d < 10 then 48 + d else 87 + d)

let putd (v: int) =
    if v = 0 then putc 48
    else
        let mutable p = 1
        while p <= v / 10 do p <- p * 10
        let mutable r = v
        while p > 0 do
            putc (48 + r / p)
            r <- r % p
            p <- p / 10

let halt () =
    cpuCli ()
    while true do cpuHlt ()

// ---- pages from the UEFI memory map (boot info +0x50 map, +0x58 count, +0x60 descriptor size)
let mutable freeNext = 0L
let mutable freeEnd = 0L

let memInit () =
    let bi = ctxRead64 hostBootInfo
    let map = ptrRead64 (bi + 0x50L)
    let count = int (ptrRead64 (bi + 0x58L))
    let dsz = int (ptrRead64 (bi + 0x60L))
    let mutable bestPages = 0L
    for i in 0 .. count - 1 do
        let d = map + int64 (i * dsz)
        let start = ptrRead64 (d + 8L)
        let pages = ptrRead64 (d + 24L)
        if ptrRead32 d = 7 && start >= 0x100000L && pages > bestPages then
            freeNext <- start
            bestPages <- pages
    freeEnd <- freeNext + bestPages * 4096L

let pagesAlloc (n: int) : int64 =
    let bytes = int64 n * 4096L
    if freeNext = 0L || freeNext + bytes > freeEnd then
        putS "[DIVTRAP] FAIL: out of pages\n"
        halt ()
    let p = freeNext
    freeNext <- freeNext + bytes
    for i in 0 .. n * 512 - 1 do ptrWrite64 (p + int64 i * 8L) 0L
    p

// ---- the proc table (the kernel's: heap base -> name) ----------------------------
let procHeap : int64[] = Array.zeroCreate 4
let procName : string[] = [| "kernel"; "ctlproc"; "divproc"; "" |]

// ---- exception handlers -----------------------------------------------------------
/// The faulting R14, written by every stub before it enters the handler.
let mutable faultR14Addr = 0L

let excName (v: int64) =
    match v with
    | 0L -> "#DE"
    | 6L -> "#UD"
    | 8L -> "#DF"
    | 13L -> "#GP"
    | 14L -> "#PF"
    | _ -> "#EXC"

let hasErrorCode (v: int64) =
    v = 8L || (v >= 10L && v <= 14L) || v = 17L || v = 21L || v = 29L || v = 30L

/// The F# side of every exception stub. A native proc that faults is a kernel panic: report
/// and halt.
let onFault (vector: int64) (frame: int64) : int64 =
    let rip = ptrRead64 (if hasErrorCode vector then frame + 8L else frame)
    let r14 = ptrRead64 faultR14Addr
    putS "[DIVTRAP] PANIC: "
    putS (excName vector)
    putS " (vector "
    putd (int vector)
    putS ") rip="
    putx rip
    let mutable pid = -1
    for i in 0 .. procHeap.Length - 1 do
        if procHeap.[i] <> 0L && procHeap.[i] = r14 then pid <- i
    if pid >= 0 then
        putS " in proc "
        putS procName.[pid]
        putS " (pid "
        putd pid
        putS ")"
    else
        putS " in an unknown proc (heap base "
        putx r14
        putS ")"
    if ptrRead8 rip = 0x0F && ptrRead8 (rip + 1L) = 0x0B then putS " at ud2: uncaught exception"
    nl ()
    halt ()
    0L

// Per-vector stub (64-byte slots):
//   48 B8 <faultR14Addr>   mov rax, imm64        +0
//   4C 89 30               mov [rax], r14        +10
//   BF <vector32>          mov edi, imm32        +13
//   48 89 E6               mov rsi, rsp          +18
//   48 83 E4 F0            and rsp, -16          +21
//   FC                     cld                   +25
//   48 B8 <thunk>          mov rax, imm64        +26
//   FF D0                  call rax              +36
//   FA F4 EB FD            cli; hlt; jmp hlt     +38
let stubBytes : int[] =
    [| 0x48; 0xB8; 0; 0; 0; 0; 0; 0; 0; 0
       0x4C; 0x89; 0x30
       0xBF; 0; 0; 0; 0
       0x48; 0x89; 0xE6
       0x48; 0x83; 0xE4; 0xF0
       0xFC
       0x48; 0xB8; 0; 0; 0; 0; 0; 0; 0; 0
       0xFF; 0xD0
       0xFA; 0xF4; 0xEB; 0xFD |]

let installHandlers () =
    let code = pagesAlloc 1          // 32 stubs x 64 bytes, then the thunk at +2048
    let idt = pagesAlloc 1
    let data = pagesAlloc 1          // +0 entry record, +64 IDTR, +128 faulting R14
    faultR14Addr <- data + 128L
    let h : int64 -> int64 -> int64 = onFault
    rootSetHandler 0L h
    ptrWrite64 data (ctxSelfAddr ())
    ptrWrite64 (data + 8L) 0L
    let thunk = code + 2048L
    closureThunkWrite thunk data
    let cs = int64 (cpuReadCS ())
    for v in 0 .. 31 do
        let s = code + int64 (v * 64)
        for i in 0 .. stubBytes.Length - 1 do ptrWrite8 (s + int64 i) stubBytes.[i]
        ptrWrite64 (s + 2L) faultR14Addr
        ptrWrite8 (s + 14L) v
        ptrWrite64 (s + 28L) thunk
        let e = idt + int64 (v * 16)
        ptrWrite64 e ((s &&& 0xFFFFL) ||| (cs <<< 16) ||| (0x8E00L <<< 32) ||| (((s >>> 16) &&& 0xFFFFL) <<< 48))
        ptrWrite64 (e + 8L) (s >>> 32)
    let idtr = data + 64L
    ptrWrite8 idtr 0xFF                // limit 32 * 16 - 1 = 0x1FF
    ptrWrite8 (idtr + 1L) 0x01
    ptrWrite64 (idtr + 2L) idt
    cpuLidt idtr

// ---- the procs ----------------------------------------------------------------------------
/// A proc's body. x and z come from memory the kernel wrote: nothing to fold. After the
/// division it reports the quotient and switches back to the kernel.
let divWorker (args: int64) (areaA: int64) (areaB: int64) (ctxA: int64) () =
    let x = int (ptrRead64 args)
    let z = int (ptrRead64 (args + 8L))
    ptrWrite64 (args + 16L) 1L
    let q = x / z
    ptrWrite64 (args + 24L) (int64 q)
    ptrWrite64 (args + 32L) 1L
    while true do processSwitch areaB areaA ctxA

let copyInto (ctxB: int64) ([<HeapEntry>] f: unit -> unit) : int64 =
    rtCopyGraph f ctxB 0L (heapEntrySlots f)

/// Spawn proc `pid` computing x / z and run it until it switches back (or faults).
/// args: [0] x, [8] z, [16] started, [24] quotient, [32] returned.
let runProc (pid: int) (x: int64) (z: int64) : int64 =
    let ctxA = ctxSelfAddr ()
    let stackB = pagesAlloc 64
    let windowB = pagesAlloc 256
    let areas = pagesAlloc 1          // process_switch save areas: kernel at +0, proc at +32
    let args = pagesAlloc 1
    ptrWrite64 args x
    ptrWrite64 (args + 8L) z
    let permStart = ctxRead64 hostPermStart
    let ctxB = rtHeapWindowInit windowB (256L * 4096L) permStart (ctxRead64 hostPermEnd - permStart) 64L 16L
    if ctxB = 0L then
        putS "[DIVTRAP] FAIL: rt_heap_window_init\n"
        halt ()
    procHeap.[pid] <- heapBaseOfCtx ctxB
    let areaA = areas
    let areaB = areas + 32L
    let wref = copyInto ctxB (divWorker args areaA areaB ctxA)
    if wref = 0L then
        putS "[DIVTRAP] FAIL: rt_copy_graph\n"
        halt ()
    let top = stackB + 64L * 4096L - 64L
    ptrWrite64 top (procEntryAddr ())
    ptrWrite64 (top + 8L) 0L
    ptrWrite64 areaB top
    ptrWrite64 (areaB + 8L) 0L
    ptrWrite64 (areaB + 16L) (heapBaseOfCtx ctxB + wref)
    putS "[DIVTRAP] spawned "
    putS procName.[pid]
    putS " (pid "
    putd pid
    putS "): x / z with x = "
    putd (int x)
    putS ", z = "
    putd (int z)
    nl ()
    processSwitch areaA areaB ctxB
    args

let main () : int64 =
    putS "[DIVTRAP] rbt kernel up\n"
    memInit ()
    installHandlers ()
    putS "[DIVTRAP] exception handlers installed (vectors 0..31)\n"
    procHeap.[0] <- heapBaseOfCtx (ctxSelfAddr ())
    // Control: z = 1 must return the quotient (and must not trap).
    let c = runProc 1 1000L 1L
    if ptrRead64 (c + 32L) = 1L then
        putS "[DIVTRAP] control: ctlproc 1000 / 1 = "
        putd (int (ptrRead64 (c + 24L)))
        nl ()
    else
        putS "[DIVTRAP] FAIL: ctlproc did not return its quotient\n"
        halt ()
    let d = runProc 2 1000L 0L
    // Only reached if divproc switched back: its division returned.
    putS "[DIVTRAP] FAIL: x / 0 returned "
    putd (int (ptrRead64 (d + 24L)))
    putS " in divproc (started="
    putd (int (ptrRead64 (d + 16L)))
    putS "): no exception, no trap\n"
    halt ()
    0L
