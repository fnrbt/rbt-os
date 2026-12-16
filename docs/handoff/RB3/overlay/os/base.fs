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
        kWr64 (kptrOf (int64 (addr + i))) 0<bytes> 0L
        i <- i + 8

// ============================================================================
// Spinlock primitives (defined early so pageAlloc can use them)
// ============================================================================

// Lock addresses are 0 until perCpuInit() sets them.
// spinLock/spinUnlock are no-ops when lockAddr = 0 (before SMP init).
let mutable pageAllocLock = 0
let mutable schedLock = 0

let spinLock (lockAddr: int) =
    if lockAddr <> 0 then
        while kXchg64 (kptrOf (int64 lockAddr)) 0<bytes> 1L <> 0L do
            cpuPause ()

let spinUnlock (lockAddr: int) =
    if lockAddr <> 0 then
        kWr64 (kptrOf (int64 lockAddr)) 0<bytes> 0L
        cpuMfence ()

// ============================================================================
// Raw base block: the console/log lock words, the SMP log line buffers, the
// first log ring and the keyboard queue. fsc kept these in static int[] arrays
// reached through objAddr + 16, which is fsc's array layout (rbt arrays differ,
// and a heap array belongs to one heap). They live in raw pages instead, carved
// from the block kernel.fs hands putcLineInit (after the page allocator, before
// the APs start). Until then baseRaw = kptrNull: only the BSP runs, so the locks
// are skipped, log bytes are not kept (the serial line still has them) and key
// events are dropped.
// ============================================================================
let baseRawOffLogRingLock = 0         // 8 bytes
let baseRawOffPutcLineLock = 128      // [0] flag, [8] owner tag, [16] open slot + 1
let baseRawOffInputLock = 192         // 8 bytes
let baseRawOffInputQueue = 1024       // 256 x 8 bytes
let baseRawOffLogLineLen = 4096       // 256 CPUs x 8
let baseRawOffLogLineBuf = 8192       // 256 CPUs x 256 bytes
let baseRawOffLogRing = 73728         // the first log ring, 8 KiB (page.fs may move it)
let baseRawPages = 20
let mutable baseRaw = kptrNull
let baseRawAt (off: int) : KPtr = if baseRaw = kptrNull then kptrNull else kAdd baseRaw (off * 1<bytes>)

// ============================================================================
// UART serial driver: the console UART is hw.fs uartConsole (a 16550); its
// register offsets other than THR/LSR (hw.fs) are here.
// ============================================================================

let uartIer = 1<regoff>
let uartFcr = 2<regoff>
let uartLcr = 3<regoff>
let uartMcr = 4<regoff>
let uartDll = 0<regoff>
let uartDlm = 1<regoff>
// Local APIC register window (xAPIC MMIO; the LAPIC ID is at +0x20).
let lapicMmio : MmioBase = mmioOf 0xFEE00000L

let uartInit () =
    // Disable interrupts
    ioWr8 uartConsole uartIer 0x00
    // Enable DLAB (set baud rate divisor)
    ioWr8 uartConsole uartLcr 0x80
    // Set divisor = 1 (115200 baud): low byte, high byte
    ioWr8 uartConsole uartDll 0x01
    ioWr8 uartConsole uartDlm 0x00
    // 8 bits, no parity, one stop bit (8N1), disable DLAB
    ioWr8 uartConsole uartLcr 0x03
    // Enable FIFO, clear, 14-byte threshold
    ioWr8 uartConsole uartFcr 0xC7
    // Set RTS/DSR
    ioWr8 uartConsole uartMcr 0x03

let serialWait () =
    let mutable spins = 1024
    while spins > 0 && not (uartTxReady ()) do
        spins <- spins - 1

/// One byte on the console UART (after serialWait).
let serialOut (c: int) = ioWr8 uartConsole uartThr c

// ---------------------------------------------------------------------------
// Log ring: every byte putc emits is also kept in memory, for the panic
// screen (last lines) and, once page.fs moves it into a fixed reserved
// region, for the next boot after a warm reset. Starts in the raw base block's
// 8 KiB (sizes are powers of two). No locks, no allocation.
// ---------------------------------------------------------------------------
let mutable logRingBase = 0      // data address; 0 = not set up yet (bytes not kept)
let mutable logRingSize = 8192
let mutable logRingPos = 0       // total bytes ever written (monotonic)
let mutable logRingPosSlot = 0   // persistent copy of logRingPos (0 = none)

let logRingPutRaw (c: int) =
    if logRingBase <> 0 then
        kWr8 (kptrOf (int64 logRingBase)) ((logRingPos &&& (logRingSize - 1)) * 1<bytes>) c
        logRingPos <- logRingPos + 1
        if logRingPosSlot <> 0 then kWr64 (kptrOf (int64 logRingPosSlot)) 0<bytes> (int64 logRingPos)

// SMP: each CPU collects its bytes in its own 256-byte line buffer and
// appends the whole line to the ring under logRingLock at '\n' (or when the
// buffer fills), so ring lines never interleave even if the console line
// lock times out. Single-CPU (logRingSmp = 0): bytes go straight in.
// (Line buffers and the lock: the raw base block.)
let mutable logRingSmp = 0

let logRingCommit (b: KPtr) (n: int) =
    let lk = baseRawAt baseRawOffLogRingLock
    let mutable spins = 0
    while kXchg64 lk 0<bytes> 1L <> 0L && spins < 50000000 do
        cpuPause ()
        spins <- spins + 1
    let mutable i = 0
    while i < n do
        logRingPutRaw (kRd8 b (i * 1<bytes>))
        i <- i + 1
    kWr64 lk 0<bytes> 0L

let logLineCpu () = ((mmioRd32 lapicMmio 0x20) >>> 24) &&& 255

// Push this CPU's unfinished line (panic path, before going single-CPU).
let logRingFlushMine () =
    if baseRaw <> kptrNull then
        let cpu = logLineCpu ()
        let lenA = baseRawAt (baseRawOffLogLineLen + cpu * 8)
        let n = int (kRd64 lenA 0<bytes>)
        if n > 0 then
            logRingCommit (baseRawAt (baseRawOffLogLineBuf + cpu * 256)) n
            kWr64 lenA 0<bytes> 0L

let logRingPut (c: int) =
    if logRingSmp = 0 || baseRaw = kptrNull then logRingPutRaw c
    else
        let cpu = logLineCpu ()
        let b = baseRawAt (baseRawOffLogLineBuf + cpu * 256)
        let lenA = baseRawAt (baseRawOffLogLineLen + cpu * 8)
        let n = int (kRd64 lenA 0<bytes>)
        kWr8 b (n * 1<bytes>) c
        if c = 10 || n + 1 >= 256 then
            logRingCommit b (n + 1)
            kWr64 lenA 0<bytes> 0L
        else kWr64 lenA 0<bytes> (int64 (n + 1))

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

let kernelPanic (msg: string) =
    panicHook msg
    cpuCli ()
    while 1 = 1 do
        cpuHlt ()

// Console lock owner tag: LAPIC ID + 1 (0 = free).
let putcCpuTag () = ((mmioRd32 lapicMmio 0x20) >>> 24) + 1

// SMP: whole lines, not single bytes, are atomic. Once APs run (bootAPs sets
// putcSmp), a CPU takes the line lock ([0] = test-and-set flag, [1] = owner
// tag) at its first byte and drops it after the 10 that ends the line. The
// owner (incl. its ISRs and procs switched in on it) prints freely. A waiter
// gives up after a bounded spin and prints anyway, so a CPU that leaves a
// line unfinished (e.g. its proc migrated mid-line) can't stall the others.
let mutable putcSmp = 0
// The line lock (raw base block): [0] = lock flag, [8] = owner tag, [16] =
// line-atomic mode: the slot whose unfinished line is on the wire (0 = the wire
// is at a line start). putcSmp is only set after baseRaw is up.
let putcLineAcquire () =
    let lk = baseRawAt baseRawOffPutcLineLock
    let me = int64 (putcCpuTag ())
    if lk <> kptrNull && kRd64 lk 8<bytes> <> me then
        let mutable spins = 0
        while kXchg64 lk 0<bytes> 1L <> 0L && spins < 20000000 do
            cpuPause ()
            spins <- spins + 1
        kWr64 lk 8<bytes> me

let putcLineRelease () =
    let lk = baseRawAt baseRawOffPutcLineLock
    if lk <> kptrNull && kRd64 lk 8<bytes> = int64 (putcCpuTag ()) then
        kWr64 lk 8<bytes> 0L
        kWr64 lk 0<bytes> 0L

let putcSerialDirect (c: int) =
    if putcSmp = 1 then putcLineAcquire ()
    serialWait ()
    serialOut c
    logRingPut c
    if putcSmp = 1 && c = 10 then putcLineRelease ()

let putcDirect (c: int) =
    if putcSmp = 1 then putcLineAcquire ()
    serialWait ()
    serialOut c
    logRingPut c
    if putcSmp = 1 && c = 10 then putcLineRelease ()

// ---------------------------------------------------------------------------
// Line-atomic console (track Z). After putcLineInit, putc/putcSerial do not
// write the wire: each proc collects its line in its own out-of-heap slot
// (one per PID for kernel-side output, one per PID for its ring-3 output,
// one per CPU for PID-0 scheduler/idle/kernel context) and the whole line
// goes out under the console lock on '\n', when the slot is full
// (putcLineCap bytes) or on putFlush. The lock is held only while one line
// is written, never across lines, so a proc that stops mid-line (yields,
// migrates, sleeps) blocks nobody. A flushed partial line stays "open" on
// the wire: if another slot writes before it is continued, a line break goes
// out first, so fragments never glue onto other lines.
// Unbuffered (immediate) output: before putcLineInit, after a panic
// (panicActive) and putcNow (exception/ISR paths).
// No heap: no closures, tuples or mutable locals here (PID 0 / AP idle
// contexts run these with a frozen kernel heap).
let putcLineCap = 248                 // line bytes per 256-byte slot (+8: length)
let putcLinePids = 64                 // = proc.fs maxProcs
let putcLineSlots = 2 * 64 + 256      // kernel-side + ring-3 slot per PID, one per LAPIC ID
let putcLinePages = putcLineSlots * 256 / 4096 + baseRawPages   // + the raw base block
let mutable putcLineBufs : KPtr = kptrNull   // null = not up: direct output
let mutable putcPerCpu : KPtr = kptrNull     // proc.fs perCpuTable: currentPid at +0, 64 B per LAPIC ID

// Slot number s (an index) lives at putcLineBufs + s * 256: 64-bit length at +0,
// line bytes from +8.
let putcSlotPtr (slot: int) : KPtr = kAdd putcLineBufs (slot * 256<bytes>)

// The slot of the running context (ring3 = 1: its ring-3 output).
let putcSlot (ring3: int) : int =
    let cpu = ((mmioRd32 lapicMmio 0x20) >>> 24) &&& 255
    let pid = if putcPerCpu = kptrNull then 0 else int (kRd64 putcPerCpu (cpu * 64<bytes>))
    if pid > 0 && pid < putcLinePids then pid + ring3 * putcLinePids
    else 2 * putcLinePids + cpu

// logRingLock for one whole line (bounded like logRingCommit; recursion,
// not a mutable counter: no heap in PID-0 contexts).
let rec logRingTake (lk: KPtr) (spins: int) =
    if kXchg64 lk 0<bytes> 1L <> 0L && spins < 50000000 then
        cpuPause ()
        logRingTake lk (spins + 1)

let putcWire (c: int) =
    serialWait ()
    serialOut c
    logRingPutRaw c

let rec putcWireFrom (p: KPtr) (i: int) (len: int) =
    if i < len then
        putcWire (kRd8 p (i * 1<bytes>))
        putcWireFrom p (i + 1) len

// Under the console lock (lk: [0] flag, [8] owner tag, [16] slot index + 1
// whose unfinished line is on the wire, 0 = the wire is at a line start):
// break another slot's open line, write this slot's bytes, remember whether
// this slot's line is left open.
let putcEmitLocked (lk: KPtr) (slot: int) (len: int) =
    let rl = baseRawAt baseRawOffLogRingLock
    if logRingSmp = 1 then logRingTake rl 0
    let p = putcSlotPtr slot
    let op = int (kRd64 lk 16<bytes>)
    if op <> 0 && op <> slot + 1 then
        putcWire 13
        putcWire 10
    putcWireFrom (kAdd p 8<bytes>) 0 len
    if kRd8 p ((7 + len) * 1<bytes>) = 10 then kWr64 lk 16<bytes> 0L
    else kWr64 lk 16<bytes> (int64 (slot + 1))
    kWr64 p 0<bytes> 0L
    if logRingSmp = 1 then kWr64 rl 0<bytes> 0L

let putcEmit (slot: int) (len: int) =
    let lk = baseRawAt baseRawOffPutcLineLock
    let me = int64 (putcCpuTag ())
    if kRd64 lk 8<bytes> = me then putcEmitLocked lk slot len   // re-entered on this CPU
    else
        while kXchg64 lk 0<bytes> 1L <> 0L && panicActive = 0 do
            cpuPause ()
        kWr64 lk 8<bytes> me
        putcEmitLocked lk slot len
        kWr64 lk 8<bytes> 0L
        kWr64 lk 0<bytes> 0L

let putcBuffered (c: int) (ring3: int) =
    let slot = putcSlot ring3
    let p = putcSlotPtr slot
    let len = int (kRd64 p 0<bytes>)
    kWr8 p ((8 + len) * 1<bytes>) c
    if c = 10 || len + 1 >= putcLineCap then putcEmit slot (len + 1)
    else kWr64 p 0<bytes> (int64 (len + 1))

let putcFlushSlot (slot: int) =
    let len = int (kRd64 (putcSlotPtr slot) 0<bytes>)
    if len > 0 then putcEmit slot len

// Push the running context's unfinished line (and its ring-3 one) out now:
// explicit flush, processExit, panic.
let putFlush () =
    if putcLineBufs <> kptrNull && panicActive = 0 then
        putcFlushSlot (putcSlot 0)
        let slot = putcSlot 1
        if slot <> putcSlot 0 then putcFlushSlot slot

// proc.fs, when a proc yields or blocks: push its ring-3 output only. For an
// isolated proc's host that is the end of every ring-3 turn, so partial
// ring-3 lines (heartbeat dots) stream at least once per turn/sleep. The
// proc's own kernel-side line stays buffered across the switch, so a line
// built around a yield still comes out whole.
let putFlushRing3 () =
    if putcLineBufs <> kptrNull && panicActive = 0 then
        let slot = putcSlot 1
        if slot <> putcSlot 0 then putcFlushSlot slot

// spawn: a reused PID starts with empty slots.
let putcLineReset (pid: int) =
    if putcLineBufs <> kptrNull && pid > 0 && pid < putcLinePids then
        kWr64 (putcSlotPtr pid) 0<bytes> 0L
        kWr64 (putcSlotPtr (pid + putcLinePids)) 0<bytes> 0L

let rec putcZero (p: KPtr) (off: int) (len: int) =
    if off < len then
        kWr64 p (off * 1<bytes>) 0L
        putcZero p (off + 8) len

// kernel.fs, once the page allocator and the per-CPU table are up:
// putcLineInit (kptrOf (int64 perCpuTable)) (pageAllocContiguousK putcLinePages).
// The block's last baseRawPages pages become the raw base block (and its log
// ring takes over unless page.fs already moved the ring).
let putcLineInit (perCpu: KPtr) (bufs: KPtr) =
    if bufs <> kptrNull then
        putcZero bufs 0 (putcLinePages * 4096)
        baseRaw <- kAdd bufs ((putcLineSlots * 256) * 1<bytes>)
        if logRingBase = 0 then
            logRingSize <- 8192
            logRingBase <- int (int64 (baseRawAt baseRawOffLogRing))
        putcPerCpu <- perCpu
        putcLineBufs <- bufs

// Immediate output for exception/ISR paths: never buffered, never waits.
let putcNow (c: int) =
    serialWait ()
    serialOut c
    logRingPut c

// Ring-3 putc/drain syscalls: their own slot (see putFlushRing3).
let putcSerial (c: int) =
    if putcLineBufs = kptrNull || panicActive = 1 then putcSerialDirect c
    else putcBuffered c 1

let putc (c: int) =
    if putcLineBufs = kptrNull || panicActive = 1 then putcDirect c
    else putcBuffered c 0

let puts (arr: int[]) =
    let mutable i = 0
    while i < Array.length arr do
        let c = arr.[i]
        if c = 10 then putc 13  // \n -> \r\n
        putc c
        i <- i + 1

// The text through rt_str.fs (the only reader of string storage).
let putS (str: string) =
    let byteLen = int (strByteLen str)
    let mutable i = 0
    while i < byteLen do
        let c = strByteAt str i
        if c = 10 then putc 13
        putc c
        i <- i + 1

// Decimal output without heap allocation; this is used in early and panic paths.
// Literal divisors only: under rbt a variable divisor has a DivideByZeroException
// path (an allocation), which [<NoAlloc>] callers may not reach.
let rec putdU (n: int64) =
    if n >= 10L then putdU (n / 10L)
    putc (48 + int (n % 10L))

let putd (v: int) =
    if v < 0 then
        putc 45
        // Split off the last digit first so the most-negative value is printable.
        let n = int64 v
        let q = -(n / 10L)
        if q > 0L then putdU q
        putc (48 + int (-(n % 10L)))
    else putdU (int64 v)

// Hex output. No per-call digit table: PID 0's heap never collects, so an
// array literal here leaked 16 words on every call. putxFrom recurses
// instead of looping on a mutable (no boxed locals either).
let putxDigit (n: int) = if n < 10 then 48 + n else 87 + n

let rec putxFrom (v: int) (i: int) =
    if i >= 0 then
        putc (putxDigit ((v >>> i) &&& 0xF))
        putxFrom v (i - 4)

let putx (v: int) =
    putc 48  // '0'
    putc 120 // 'x'
    putxFrom v 60

let putx32 (v: int) =
    putc 48
    putc 120
    putxFrom v 28

let putx16 (v: int) = putxFrom v 12

let putx8 (v: int) = putxFrom v 4

let nl () = putc 13; putc 10

// Helper to avoid the printfn-no-args bug
let ioWait () =
    ioRd8 (ioPortOf 0x80) 0<regoff> |> ignore

// ============================================================================
// Keyboard input queue: one path for every keyboard (PS/2 in xhci.fs, USB
// HID reports via usbKbdReportToInput). Event = HID usage ||| (1 <<< 8 if
// pressed). Single consumer (the console proc); producers run in procs, so
// pushes are serialized by a small lock.
// ============================================================================
// The queue (256 x 8 bytes) and its lock are in the raw base block; before it
// is up there is no keyboard producer (events are dropped).
let mutable inputHead = 0     // next write
let mutable inputTail = 0     // next read

let inputKeyPush (usage: int) (pressed: int) =
    let lk = baseRawAt baseRawOffInputLock
    if lk <> kptrNull then
        while kXchg64 lk 0<bytes> 1L <> 0L do
            cpuPause ()
        if inputHead - inputTail < 256 then
            kWr64 (baseRawAt baseRawOffInputQueue) ((inputHead &&& 255) * 8<bytes>) (int64 ((usage &&& 0xFF) ||| ((pressed &&& 1) <<< 8)))
            inputHead <- inputHead + 1
        kWr64 lk 0<bytes> 0L

let inputKeyPop () =
    if inputTail = inputHead || baseRaw = kptrNull then -1
    else
        let ev = int (kRd64 (baseRawAt baseRawOffInputQueue) ((inputTail &&& 255) * 8<bytes>))
        inputTail <- inputTail + 1
        ev

