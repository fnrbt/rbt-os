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

let memzero (addr: KPtr) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        kWr64 addr i 0L
        i <- i + 8

// ============================================================================
// Spinlock primitives (defined early so pageAlloc can use them)
// ============================================================================

// Lock addresses are 0 until perCpuInit() sets them.
// spinLock/spinUnlock are no-ops when lockAddr = 0 (before SMP init).
let mutable pageAllocLock = kptrNull
let mutable schedLock = kptrNull

let spinLock (lockAddr: KPtr) =
    if lockAddr <> kptrNull then
        let mutable old = 1L
        while old <> 0L do
            old <- kXchg64 lockAddr 0 1L
            if old <> 0L then cpuPause ()

let spinUnlock (lockAddr: KPtr) =
    if lockAddr <> kptrNull then
        kWr64 lockAddr 0 0L
        cpuMfence ()

// ============================================================================
// Raw base block (port to rbt): the lock words and SMP line buffers that the
// fsc build kept in static int[] arrays and reached via objAddr + 16. That only
// works with fsc's array layout (16-byte header, 8-byte elements); under rbt an
// int[] has 4-byte elements and another header. So they live in raw memory that
// kernel.fs hands over once the page allocator is up (baseRawInit). Until then
// baseRaw = kptrNull and the users skip the locks/line buffers: only the BSP runs
// (putcSmp = logRingSmp = 0, no screen hook, no producers).
// ============================================================================
let baseRawOffLogRingLock = 0         // 8 bytes
let baseRawOffPutcHookLock = 64       // [0] flag, [8] owner tag
let baseRawOffPutcLineLock = 128      // [0] flag, [8] owner tag, [16] open slot + 1
let baseRawOffInputLock = 192         // 8 bytes
let baseRawOffLogLineLen = 4096       // 256 CPUs x 8
let baseRawOffLogLineBuf = 8192       // 256 CPUs x 256 bytes
let baseRawPages = (8192 + 256 * 256) / 4096
let mutable baseRaw = kptrNull

// kernel.fs, after the page allocator: baseRawInit (pageAllocContiguousK baseRawPages)
let baseRawInit (block: KPtr) =
    if block <> kptrNull then
        memzero block (baseRawPages * 4096)
        baseRaw <- block

let baseRawAt (off: int) : KPtr = if baseRaw = kptrNull then kptrNull else kAdd baseRaw off

// ============================================================================
// UART serial driver (COM1 at 0x3F8)
// ============================================================================

let com1 = 0x3F8
// Local APIC register window (xAPIC MMIO; the LAPIC ID is at +0x20).
let lapicMmio : MmioBase = mmioOf 0xFEE00000L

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
// (port: the static ring is a byte[] written by index, not by address: no
// dependence on the array layout. logRingBase <> kptrNull = page.fs moved it.)
let logRingStatic : byte[] = Array.zeroCreate 8192
let mutable logRingBase = kptrNull   // raw ring; kptrNull = still the static array
let mutable logRingSize = 8192
let mutable logRingPos = 0       // total bytes ever written (monotonic)
let mutable logRingPosSlot = kptrNull   // persistent copy of logRingPos (null = none)

let logRingPutRaw (c: int) =
    let i = logRingPos &&& (logRingSize - 1)
    if logRingBase = kptrNull then logRingStatic.[i] <- byte c
    else kWr8 logRingBase i c
    logRingPos <- logRingPos + 1
    if logRingPosSlot <> kptrNull then kWr64 logRingPosSlot 0 (int64 logRingPos)

// SMP: each CPU collects its bytes in its own 256-byte line buffer and
// appends the whole line to the ring under logRingLock at '\n' (or when the
// buffer fills), so ring lines never interleave even if the console line
// lock times out. Single-CPU (logRingSmp = 0): bytes go straight in.
let mutable logRingSmp = 0
// (port: logLineBuf / logLineLen / logRingLock are in the raw base block.)
let logRingCommit (b: KPtr) (n: int) =
    let lk = baseRawAt baseRawOffLogRingLock
    let mutable spins = 0
    while kXchg64 lk 0 1L <> 0L && spins < 50000000 do
        cpuPause ()
        spins <- spins + 1
    let mutable i = 0
    while i < n do
        logRingPutRaw (kRd8 b i)
        i <- i + 1
    kWr64 lk 0 0L

let logLineCpu () = ((mmioRd32 lapicMmio 0x20) >>> 24) &&& 255

// Push this CPU's unfinished line (panic path, before going single-CPU).
let logRingFlushMine () =
    if baseRaw <> kptrNull then
        let cpu = logLineCpu ()
        let lenA = baseRawAt (baseRawOffLogLineLen + cpu * 8)
        let n = int (kRd64 lenA 0)
        if n > 0 then
            logRingCommit (baseRawAt (baseRawOffLogLineBuf + cpu * 256)) n
            kWr64 lenA 0 0L

let logRingPut (c: int) =
    if logRingSmp = 0 || baseRaw = kptrNull then logRingPutRaw c
    else
        let cpu = logLineCpu ()
        let b = baseRawAt (baseRawOffLogLineBuf + cpu * 256)
        let lenA = baseRawAt (baseRawOffLogLineLen + cpu * 8)
        let n = int (kRd64 lenA 0)
        kWr8 b n c
        if c = 10 || n + 1 >= 256 then
            logRingCommit b (n + 1)
            kWr64 lenA 0 0L
        else kWr64 lenA 0 (int64 (n + 1))

// Kernel panic entry for software-detected failures (asserts, stack
// canaries). ap.fs installs the real handler (serial report + crash screen,
// never returns); before that this just halts.
let mutable panicHook : string -> unit = fun _ -> ()
let mutable panicActive = 0

// The image's real collector (K's $rt_cheneyCollect, the kernel ctx[72] as
// the UEFI stub set it). panicInit saves it here, then points the kernel's
// own ctx[72] at a UD2 stub (PID 0 keeps heap addresses in raw memory and
// must never collect). spawn (track M) wires processes to it.
let mutable gcRealCollector = 0L   // a raw code address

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
// (port: the lock words are in the raw base block; before baseRawInit the
// hook runs unlocked, guarded by putcHookBusy as on one CPU.)
let putcCpuTag () = ((mmioRd32 lapicMmio 0x20) >>> 24) + 1

let putcRunHookLocked (lk: KPtr) (c: int) (me: int) =
    while kXchg64 lk 0 1L <> 0L do
        cpuPause ()
    kWr64 lk 8 (int64 me)
    putcHookBusy <- 1
    putcHook c
    putcHookBusy <- 0
    kWr64 lk 8 0L
    kWr64 lk 0 0L

let putcRunHook (c: int) =
    let lk = baseRawAt baseRawOffPutcHookLock
    if lk = kptrNull then
        if putcHookBusy = 0 then
            putcHookBusy <- 1
            putcHook c
            putcHookBusy <- 0
    else
        let me = putcCpuTag ()
        if kRd64 lk 8 <> int64 me then putcRunHookLocked lk c me

// SMP: whole lines, not single bytes, are atomic. Once APs run (bootAPs sets
// putcSmp), a CPU takes the line lock ([0] = test-and-set flag, [1] = owner
// tag) at its first byte and drops it after the 10 that ends the line. The
// owner (incl. its ISRs and procs switched in on it) prints freely. A waiter
// gives up after a bounded spin and prints anyway, so a CPU that leaves a
// line unfinished (e.g. its proc migrated mid-line) can't stall the others.
let mutable putcSmp = 0
// putcLineLock (raw base block): [0] = lock flag, [8] = owner tag, [16] = line-atomic
// mode: the slot whose unfinished line is on the wire (0 = the wire is at a line start).
// putcSmp is only set (bootAPs) after baseRawInit.
let putcLineAcquire () =
    let lk = baseRawAt baseRawOffPutcLineLock
    let me = int64 (putcCpuTag ())
    if kRd64 lk 8 <> me then
        let mutable spins = 0
        while kXchg64 lk 0 1L <> 0L && spins < 20000000 do
            cpuPause ()
            spins <- spins + 1
        kWr64 lk 8 me

let putcLineRelease () =
    let lk = baseRawAt baseRawOffPutcLineLock
    if kRd64 lk 8 = int64 (putcCpuTag ()) then
        kWr64 lk 8 0L
        kWr64 lk 0 0L

let putcSerialDirect (c: int) =
    if putcSmp = 1 then putcLineAcquire ()
    serialWait ()
    portOut8 com1 c
    logRingPut c
    if putcSmp = 1 && c = 10 then putcLineRelease ()

let putcDirect (c: int) =
    if putcSmp = 1 then putcLineAcquire ()
    serialWait ()
    portOut8 com1 c
    logRingPut c
    if putcHookActive = 1 then putcRunHook c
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
let putcLinePages = putcLineSlots * 256 / 4096
let mutable putcLineBufs : KPtr = kptrNull   // null = not up: direct output
let mutable putcPerCpu : KPtr = kptrNull     // proc.fs perCpuTable: currentPid at +0, 64 B per LAPIC ID

// Slot number s (an index) lives at putcLineBufs + s * 256: 64-bit length at +0,
// line bytes from +8.
let putcSlotPtr (slot: int) : KPtr = kAdd putcLineBufs (slot * 256)

// The slot of the running context (ring3 = 1: its ring-3 output).
let putcSlot (ring3: int) : int =
    let cpu = ((mmioRd32 lapicMmio 0x20) >>> 24) &&& 255
    let pid = if putcPerCpu = kptrNull then 0 else int (kRd64 putcPerCpu (cpu * 64))
    if pid > 0 && pid < putcLinePids then pid + ring3 * putcLinePids
    else 2 * putcLinePids + cpu

// logRingLock for one whole line (bounded like logRingCommit; recursion,
// not a mutable counter: no heap in PID-0 contexts).
let rec logRingTake (lk: KPtr) (spins: int) =
    if kXchg64 lk 0 1L <> 0L && spins < 50000000 then
        cpuPause ()
        logRingTake lk (spins + 1)

let putcWire (c: int) (hook: int) =
    serialWait ()
    portOut8 com1 c
    logRingPutRaw c
    if hook = 1 && putcHookActive = 1 then putcRunHook c

let rec putcWireFrom (p: KPtr) (i: int) (len: int) (hook: int) =
    if i < len then
        putcWire (kRd8 p i) hook
        putcWireFrom p (i + 1) len hook

// Under the console lock (lk: [0] flag, [8] owner tag, [16] slot index + 1
// whose unfinished line is on the wire, 0 = the wire is at a line start):
// break another slot's open line, write this slot's bytes, remember whether
// this slot's line is left open.
let putcEmitLocked (lk: KPtr) (slot: int) (len: int) (hook: int) =
    let rl = baseRawAt baseRawOffLogRingLock
    if logRingSmp = 1 then logRingTake rl 0
    let p = putcSlotPtr slot
    let op = int (kRd64 lk 16)
    if op <> 0 && op <> slot + 1 then
        putcWire 13 hook
        putcWire 10 hook
    putcWireFrom (kAdd p 8) 0 len hook
    if kRd8 p (7 + len) = 10 then kWr64 lk 16 0L
    else kWr64 lk 16 (int64 (slot + 1))
    kWr64 p 0 0L
    if logRingSmp = 1 then kWr64 rl 0 0L

let putcEmit (slot: int) (len: int) (hook: int) =
    let lk = baseRawAt baseRawOffPutcLineLock
    let me = int64 (putcCpuTag ())
    if kRd64 lk 8 = me then putcEmitLocked lk slot len hook   // re-entered on this CPU
    else
        while kXchg64 lk 0 1L <> 0L && panicActive = 0 do
            cpuPause ()
        kWr64 lk 8 me
        putcEmitLocked lk slot len hook
        kWr64 lk 8 0L
        kWr64 lk 0 0L

let putcBuffered (c: int) (ring3: int) =
    let slot = putcSlot ring3
    let p = putcSlotPtr slot
    let len = int (kRd64 p 0)
    kWr8 p (8 + len) c
    if c = 10 || len + 1 >= putcLineCap then putcEmit slot (len + 1) (1 - ring3)
    else kWr64 p 0 (int64 (len + 1))

let putcFlushSlot (slot: int) (hook: int) =
    let len = int (kRd64 (putcSlotPtr slot) 0)
    if len > 0 then putcEmit slot len hook

// Push the running context's unfinished line (and its ring-3 one) out now:
// explicit flush, processExit, panic.
let putFlush () =
    if putcLineBufs <> kptrNull && panicActive = 0 then
        putcFlushSlot (putcSlot 0) 1
        let slot = putcSlot 1
        if slot <> putcSlot 0 then putcFlushSlot slot 0

// proc.fs, when a proc yields or blocks: push its ring-3 output only. For an
// isolated proc's host that is the end of every ring-3 turn, so partial
// ring-3 lines (heartbeat dots) stream at least once per turn/sleep. The
// proc's own kernel-side line stays buffered across the switch, so a line
// built around a yield still comes out whole.
let putFlushRing3 () =
    if putcLineBufs <> kptrNull && panicActive = 0 then
        let slot = putcSlot 1
        if slot <> putcSlot 0 then putcFlushSlot slot 0

// spawn: a reused PID starts with empty slots.
let putcLineReset (pid: int) =
    if putcLineBufs <> kptrNull && pid > 0 && pid < putcLinePids then
        kWr64 (putcSlotPtr pid) 0 0L
        kWr64 (putcSlotPtr (pid + putcLinePids)) 0 0L

let rec putcZero (p: KPtr) (off: int) (len: int) =
    if off < len then
        kWr64 p off 0L
        putcZero p (off + 8) len

// kernel.fs, once the page allocator and the per-CPU table are up:
// putcLineInit (kptrOf (int64 perCpuTable)) (pageAllocContiguousK putcLinePages)
let putcLineInit (perCpu: KPtr) (bufs: KPtr) =
    if bufs <> kptrNull then
        putcZero bufs 0 (putcLinePages * 4096)
        putcPerCpu <- perCpu
        putcLineBufs <- bufs

// Immediate output for exception/ISR paths: never buffered, never waits.
let putcNow (c: int) =
    serialWait ()
    portOut8 com1 c
    logRingPut c

// Ring-3 putc/drain syscalls: serial and logRing only (no screen hook).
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

#if RBT
// (port: rbt strings are UTF-16 objects; read them through the string API, not the
// fsc object header. Each code point goes out as UTF-8, as the fsc build's bytes do: a
// surrogate pair as one 4-byte sequence, a lone surrogate as U+FFFD. No buffer: putc's
// per-slot buffering keeps the line atomic.)
let putS (str: string) =
    let n = str.Length
    let mutable i = 0
    while i < n do
        let mutable c = int str.[i]
        if c >= 0xD800 && c < 0xDC00 && i + 1 < n && int str.[i + 1] >= 0xDC00 && int str.[i + 1] < 0xE000 then
            c <- 0x10000 + ((c - 0xD800) <<< 10) + (int str.[i + 1] - 0xDC00)
            i <- i + 1
        elif c >= 0xD800 && c < 0xE000 then
            c <- 0xFFFD
        if c = 10 then putc 13
        if c < 0x80 then
            putc c
        elif c < 0x800 then
            putc (0xC0 ||| (c >>> 6))
            putc (0x80 ||| (c &&& 0x3F))
        elif c < 0x10000 then
            putc (0xE0 ||| (c >>> 12))
            putc (0x80 ||| ((c >>> 6) &&& 0x3F))
            putc (0x80 ||| (c &&& 0x3F))
        else
            putc (0xF0 ||| (c >>> 18))
            putc (0x80 ||| ((c >>> 12) &&& 0x3F))
            putc (0x80 ||| ((c >>> 6) &&& 0x3F))
            putc (0x80 ||| (c &&& 0x3F))
        i <- i + 1
#else
let putS (str: string) =
    let s = kptrOfObj str
    let hdr = kRd64 s 0
    let byteLen = int ((hdr >>> 16) &&& 0xFFFFL)
    let mutable i = 0
    while i < byteLen do
        let c = kRd8 s (16 + i)
        if c = 10 then putc 13
        putc c
        i <- i + 1
#endif

// (strByteLen/strByteAt/strCopyBytes live in os/rt_str.fs, RB7; base.fs compiles after it.)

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

// Hex output. (port: no digit table: a per-call array literal allocates, and
// PID 0's heap never collects. putx prints a 64-bit word, so it takes int64;
// putx32/16/8 take int.)
let hexDigit (n: int) = if n < 10 then 48 + n else 87 + n

let putx (v: int64) =
    putc 48  // '0'
    putc 120 // 'x'
    let mutable i = 60
    while i >= 0 do
        putc (hexDigit (int ((v >>> i) &&& 0xFL)))
        i <- i - 4

let putx32 (v: int) =
    putc 48
    putc 120
    let mutable i = 28
    while i >= 0 do
        putc (hexDigit ((v >>> i) &&& 0xF))
        i <- i - 4

let putx16 (v: int) =
    let mutable i = 12
    while i >= 0 do
        putc (hexDigit ((v >>> i) &&& 0xF))
        i <- i - 4

let putx8 (v: int) =
    putc (hexDigit ((v >>> 4) &&& 0xF))
    putc (hexDigit (v &&& 0xF))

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
let mutable inputHead = 0     // next write
let mutable inputTail = 0     // next read

let inputKeyPush (usage: int) (pressed: int) =
    let lk = baseRawAt baseRawOffInputLock   // (port: raw base block; null = BSP only)
    while lk <> kptrNull && kXchg64 lk 0 1L <> 0L do
        cpuPause ()
    if inputHead - inputTail < 256 then
        inputQueue.[inputHead &&& 255] <- (usage &&& 0xFF) ||| ((pressed &&& 1) <<< 8)
        inputHead <- inputHead + 1
    if lk <> kptrNull then kWr64 lk 0 0L

let inputKeyPop () =
    if inputTail = inputHead then -1
    else
        let ev = inputQueue.[inputTail &&& 255]
        inputTail <- inputTail + 1
        ev

