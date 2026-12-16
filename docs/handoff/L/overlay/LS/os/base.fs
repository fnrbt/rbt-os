[<AutoOpen>]
module Base

// fsc bare-metal kernel
// Runs as a UEFI application on x86-64. All hardware access via compiler intrinsics.
// No C, no assembly — pure F# compiled to native code.

// ============================================================================
// Context offsets (must match RtContext.CtxOff)
// ============================================================================

[<Literal>]
let ctxAllocPtr = 0
[<Literal>]
let ctxAllocEnd = 8
[<Literal>]
let ctxYoungFromBase = 16
[<Literal>]
let ctxYoungToBase = 24
[<Literal>]
let ctxYoungSize = 32
[<Literal>]
let ctxMemoryMapBase = 40
[<Literal>]
let ctxMemoryMapCount = 48
[<Literal>]
let ctxMemoryMapDescSize = 56
[<Literal>]
let ctxGcTrampoline = 72
[<Literal>]
let ctxTypeDescTable = 80
[<Literal>]
let ctxTypeDescCount = 88
[<Literal>]
let ctxStackMapTable = 96
[<Literal>]
let ctxStackMapCount = 104
[<Literal>]
let ctxFuncTableBase = 112
[<Literal>]
let ctxFuncTableCount = 120
[<Literal>]
let ctxBuiltinTableBase = 144
[<Literal>]
let ctxBuiltinTableCount = 152
[<Literal>]
let ctxFuncGcInfoBase = 176
[<Literal>]
let ctxFuncGcInfoCount = 184
[<Literal>]
let ctxCodeBaseAddr = 192
[<Literal>]
let ctxCleanerTableBase = 200
[<Literal>]
let ctxCleanerTableCount = 208
[<Literal>]
let ctxCleanerTableCap = 216

// ============================================================================
// Utility
// ============================================================================

let memzero (addr: int) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite64 (addr + i) 0
        i <- i + 8

// ============================================================================
// Spinlock primitives (defined early so pageAlloc can use them)
// ============================================================================

// Lock addresses are 0 until perCpuInit() sets them.
// spinLock/spinUnlock are no-ops when lockAddr = 0 (before SMP init).
let mutable pageAllocLock = 0
let mutable schedLock = 0

// Allocation-free (no `let mutable`: fsc boxes mutable locals on the heap,
// and kernel/AP scheduler contexts have no collector).
//
// Self-deadlock detection: each CPU records the locks it holds (spinHeld, 8
// slots per LAPIC ID). A CPU that has to wait for a lock it already holds
// would spin forever (the locks are not reentrant), and the other CPUs then
// pile up behind it: instead it panics at once, naming the lock (the report
// shows the call chain). A lock is taken and released on the same CPU (the
// scheduler lock hand-over stays on one CPU), so the record stays exact.
let spinHeld : int[] = Array.zeroCreate 2048
let mutable spinDeadlockAddr = 0
let spinCpuBase () = (((ptrRead32 ((0xFEE <<< 20) + 0x20)) >>> 24) &&& 255) * 8

let rec spinHeldFind (b: int) (v: int) (i: int) =
    if i >= 8 then -1
    elif spinHeld.[b + i] = v then i
    else spinHeldFind b v (i + 1)

let spinHeldAdd (lockAddr: int) =
    let b = spinCpuBase ()
    let i = spinHeldFind b 0 0
    if i >= 0 then spinHeld.[b + i] <- lockAddr

let spinHeldDel (lockAddr: int) =
    let b = spinCpuBase ()
    let i = spinHeldFind b lockAddr 0
    if i >= 0 then spinHeld.[b + i] <- 0

// kernelPanic is defined below: the wait path calls it through this hook
let mutable spinDeadlockHook : string -> unit = fun _ -> ()

let spinLockWait (lockAddr: int) =
    if spinHeldFind (spinCpuBase ()) lockAddr 0 >= 0 then
        spinDeadlockAddr <- lockAddr
        spinDeadlockHook "spinlock self-deadlock: this CPU already holds the lock"
    while cpuXchg64 lockAddr 1 <> 0 do
        cpuPause ()

let spinLock (lockAddr: int) =
    if lockAddr <> 0 then
        if cpuXchg64 lockAddr 1 <> 0 then spinLockWait lockAddr
        spinHeldAdd lockAddr


let spinUnlock (lockAddr: int) =
    if lockAddr <> 0 then
        spinHeldDel lockAddr
        ptrWrite64 lockAddr 0
        cpuMfence ()

// ============================================================================
// UART serial driver (COM1 at 0x3F8)
// ============================================================================

let com1 = 0x3F8

let uartInit () =
    // Disable interrupts
    portOut8 (com1 + 1) 0x00
    // Enable DLAB (set baud rate divisor)
    portOut8 (com1 + 3) 0x80
    // Set divisor = 1 (115200 baud): low byte, high byte
    portOut8 com1 0x01
    portOut8 (com1 + 1) 0x00
    // 8 bits, no parity, one stop bit (8N1), disable DLAB
    portOut8 (com1 + 3) 0x03
    // Enable FIFO, clear, 14-byte threshold
    portOut8 (com1 + 2) 0xC7
    // Set RTS/DSR
    portOut8 (com1 + 4) 0x03

let serialWait () =
    let mutable spins = 1024
    let mutable ready = 0
    while ready = 0 && spins > 0 do
        ready <- portIn8 (com1 + 5) &&& 0x20
        spins <- spins - 1

// Console mirror hook: every byte putc sends to COM1 is also handed to
// putcHook while putcHookActive = 1 (gfx.fs's screen console sets both once
// the GPU is bound; until then this is a no-op). putcHookBusy stops
// re-entrancy: output printed from inside the hook goes to serial only.
// The hook sees the raw byte stream, including the 13 that precedes each 10.
let mutable putcHook : int -> unit = fun _ -> ()
let mutable putcHookActive = 0
let mutable putcHookBusy = 0

// ---------------------------------------------------------------------------
// Log ring: every byte putc emits is also kept in memory, for the panic
// screen (last lines) and, once page.fs moves it into a fixed reserved
// region, for the next boot after a warm reset. Starts in this static 8 KiB
// array (sizes are powers of two). No locks, no allocation.
// ---------------------------------------------------------------------------
let logRingStatic : int[] = Array.zeroCreate 1024
let mutable logRingBase = 0      // data address; 0 = not set up yet (static)
let mutable logRingSize = 8192
let mutable logRingPos = 0       // total bytes ever written (monotonic)
let mutable logRingPosSlot = 0   // persistent copy of logRingPos (0 = none)

let logRingPutRaw (c: int) =
    if logRingBase = 0 then logRingBase <- objAddr logRingStatic + 16
    ptrWrite8 (logRingBase + (logRingPos &&& (logRingSize - 1))) c
    logRingPos <- logRingPos + 1
    if logRingPosSlot <> 0 then ptrWrite64 logRingPosSlot logRingPos

// SMP: each CPU collects its bytes in its own 256-byte line buffer and
// appends the whole line to the ring under logRingLock at '\n' (or when the
// buffer fills), so ring lines never interleave even if the console line
// lock times out. Single-CPU (logRingSmp = 0): bytes go straight in.
let mutable logRingSmp = 0
let logLineBuf : int[] = Array.zeroCreate (256 * 32)   // 256 CPUs x 256 bytes
let logLineLen : int[] = Array.zeroCreate 256
let logRingLock : int[] = Array.zeroCreate 1

let logRingCommit (b: int) (n: int) =
    let lk = objAddr logRingLock + 16
    let mutable spins = 0
    while cpuXchg64 lk 1 <> 0 && spins < 50000000 do
        cpuPause ()
        spins <- spins + 1
    let mutable i = 0
    while i < n do
        logRingPutRaw (ptrRead8 (b + i))
        i <- i + 1
    ptrWrite64 lk 0

let logLineCpu () = (((ptrRead32 ((0xFEE <<< 20) + 0x20)) >>> 24) &&& 255)

// Push this CPU's unfinished line (panic path, before going single-CPU).
let logRingFlushMine () =
    let cpu = logLineCpu ()
    let lenA = objAddr logLineLen + 16 + cpu * 8
    let n = ptrRead64 lenA
    if n > 0 then
        logRingCommit (objAddr logLineBuf + 16 + cpu * 256) n
        ptrWrite64 lenA 0

let logRingPut (c: int) =
    if logRingSmp = 0 then logRingPutRaw c
    else
        let cpu = logLineCpu ()
        let b = objAddr logLineBuf + 16 + cpu * 256
        let lenA = objAddr logLineLen + 16 + cpu * 8
        let n = ptrRead64 lenA
        ptrWrite8 (b + n) c
        if c = 10 || n + 1 >= 256 then
            logRingCommit b (n + 1)
            ptrWrite64 lenA 0
        else ptrWrite64 lenA (n + 1)

// Kernel panic entry for software-detected failures (asserts, stack
// canaries). ap.fs installs the real handler (serial report + crash screen,
// never returns); before that this just halts.
let mutable panicHook : string -> unit = fun _ -> ()
let mutable panicActive = 0

// The image's real collector (K's $rt_cheneyCollect, the kernel ctx[72] as
// the UEFI stub set it). panicInit saves it here, then points the kernel's
// own ctx[72] at a UD2 stub (PID 0 keeps heap addresses in raw memory and
// must never collect). spawn (track M) wires processes to it.
let mutable gcRealCollector = 0
// 1 once kernel init is done: the kernel context's heap (and each AP idle
// context's) is frozen; any later allocation there traps at once (ap.fs)
let mutable kernelHeapFrozen = 0

let kernelPanic (msg: string) =
    panicHook msg
    cpuCli ()
    while 1 = 1 do
        cpuHlt ()

// SMP: the hook (screen console) is not reentrant, so it runs under a lock
// word ([0]) with an owner tag ([1] = LAPIC ID + 1). Another CPU spins; the
// owner re-entering (a print from inside the hook, or an ISR) skips the hook,
// as putcHookBusy did on one CPU. The hook is installed only after lapicInit,
// so reading the LAPIC ID here is safe.
let putcHookLock : int[] = Array.zeroCreate 2
let putcCpuTag () = ((ptrRead32 ((0xFEE <<< 20) + 0x20)) >>> 24) + 1

let putcRunHookLocked (lk: int) (c: int) (me: int) =
    while cpuXchg64 lk 1 <> 0 do
        cpuPause ()
    ptrWrite64 (lk + 8) me
    putcHookBusy <- 1
    putcHook c
    putcHookBusy <- 0
    ptrWrite64 (lk + 8) 0
    ptrWrite64 lk 0

let putcRunHook (c: int) =
    let lk = objAddr putcHookLock + 16
    let me = putcCpuTag ()
    if ptrRead64 (lk + 8) <> me then putcRunHookLocked lk c me

// SMP: whole lines, not single bytes, are atomic. Once APs run (bootAPs sets
// putcSmp), a CPU takes the line lock ([0] = test-and-set flag, [1] = owner
// tag) at its first byte and drops it after the 10 that ends the line. The
// owner (incl. its ISRs and procs switched in on it) prints freely. A waiter
// gives up after a bounded spin and prints anyway, so a CPU that leaves a
// line unfinished (e.g. its proc migrated mid-line) can't stall the others.
let mutable putcSmp = 0
let putcLineLock : int[] = Array.zeroCreate 2

let putcLineAcquire () =
    let lk = objAddr putcLineLock + 16
    let me = putcCpuTag ()
    if ptrRead64 (lk + 8) <> me then
        let mutable spins = 0
        while cpuXchg64 lk 1 <> 0 && spins < 20000000 do
            cpuPause ()
            spins <- spins + 1
        ptrWrite64 (lk + 8) me

let putcLineRelease () =
    let lk = objAddr putcLineLock + 16
    if ptrRead64 (lk + 8) = putcCpuTag () then
        ptrWrite64 (lk + 8) 0
        ptrWrite64 lk 0

// Serial only (no screen hook), but line-atomic like putc: for the ring-3
// putc/drain syscalls, which run on the small SYSCALL kernel stack.
let putcSerial (c: int) =
    if putcSmp = 1 then putcLineAcquire ()
    serialWait ()
    portOut8 com1 c
    logRingPut c
    if putcSmp = 1 && c = 10 then putcLineRelease ()

let putc (c: int) =
    if putcSmp = 1 then putcLineAcquire ()
    serialWait ()
    portOut8 com1 c
    logRingPut c
    if putcHookActive = 1 then putcRunHook c
    if putcSmp = 1 && c = 10 then putcLineRelease ()

let puts (arr: int[]) =
    let mutable i = 0
    while i < Array.length arr do
        let c = arr.[i]
        if c = 10 then putc 13  // \n -> \r\n
        putc c
        i <- i + 1

let putS (str: string) =
    let s = objAddr str
    let hdr = ptrRead64 s
    let byteLen = (hdr >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < byteLen do
        let c = ptrRead8 (s + 16 + i)
        if c = 10 then putc 13
        putc c
        i <- i + 1

// Decimal output without heap allocation; this is used in early boot paths.
let putd (v: int) =
    if v = 0 then
        putc 48
    else if v < 0 then
        putc 45
        // Keep the value negative so the most-negative integer is printable.
        let mutable n = v
        let mutable div = -1
        while div >= n / 10 do
            div <- div * 10
        while div < 0 do
            let digit = n / div
            putc (48 + digit)
            n <- n - digit * div
            div <- div / 10
    else
        let mutable n = v
        let mutable div = 1
        while div <= n / 10 do
            div <- div * 10
        while div > 0 do
            let digit = n / div
            putc (48 + digit)
            n <- n - digit * div
            div <- div / 10

// Hex output
let putx (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc 48  // '0'
    putc 120 // 'x'
    let mutable i = 60
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx32 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc 48
    putc 120
    let mutable i = 28
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx16 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    let mutable i = 12
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx8 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc hex.[(v >>> 4) &&& 0xF]
    putc hex.[v &&& 0xF]

let nl () = putc 13; putc 10

// Helper to avoid the printfn-no-args bug
let ioWait () =
    portIn8 0x80 |> ignore

// ============================================================================
// Keyboard input queue: one path for every keyboard (PS/2 in xhci.fs, USB
// HID reports via usbKbdReportToInput). Event = HID usage ||| (1 <<< 8 if
// pressed). Single consumer (the console proc); producers run in procs, so
// pushes are serialized by a small lock.
// ============================================================================
let inputQueue : int[] = Array.zeroCreate 256
let inputLock : int[] = Array.zeroCreate 1
let mutable inputHead = 0     // next write
let mutable inputTail = 0     // next read

let inputKeyPush (usage: int) (pressed: int) =
    let lk = objAddr inputLock + 16
    while cpuXchg64 lk 1 <> 0 do
        cpuPause ()
    if inputHead - inputTail < 256 then
        inputQueue.[inputHead &&& 255] <- (usage &&& 0xFF) ||| ((pressed &&& 1) <<< 8)
        inputHead <- inputHead + 1
    ptrWrite64 lk 0

let inputKeyPop () =
    if inputTail = inputHead then -1
    else
        let ev = inputQueue.[inputTail &&& 255]
        inputTail <- inputTail + 1
        ev

