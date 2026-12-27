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

// PID 0 (the kernel) never collects: it keeps heap addresses in raw memory.
// GcActive (ctx+160) = 1 from the first line of the image on: FSC_GC_TORTURE
// pre-collections are skipped while it is set (track K), and a real
// collection on the kernel ctx is refused. Spawned procs get a zeroed ctx.
[<Literal>]
let ctxGcActiveOff = 160
ctxWrite64 ctxGcActiveOff 1

// ============================================================================
// Utility
// ============================================================================


// ============================================================================
// Raw base block: the console lock, the SMP log line buffers, the first
// log ring and the UART queue. They live in raw pages carved
// from the block kernel.fs hands putcLineInit (after the page allocator, before
// the APs start). Until then baseRaw = kptrNull: only the BSP runs, so the locks
// are skipped and bytes go straight to the UART.
// ============================================================================
let baseRawOffSerial = 0              // async console state (see serialStart)
let baseRawOffPutcLineLock = 128      // flag, owner tag, open slot + 1, saved IF
let baseRawOffResetIdtr = 256         // 10 zero bytes: terminal reset path
let baseRawOffLogLineLen = 4096       // 256 CPUs x 8
let baseRawOffLogLineBuf = 8192       // 256 CPUs x 256 bytes
let baseRawOffLogRing = 73728         // console-only builds without Page.logPersistInit
let private serialCapacity = 65536
let private baseRawOffSerialBytes = baseRawOffLogRing + 65536
let baseRawPages = (baseRawOffSerialBytes + serialCapacity) / 4096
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

let uartInitOn (port: IoPort) =
    // Disable interrupts
    ioWr8 port uartIer 0x00
    // Enable DLAB (set baud rate divisor)
    ioWr8 port uartLcr 0x80
    // Set divisor = 1 (115200 baud): low byte, high byte
    ioWr8 port uartDll 0x01
    ioWr8 port uartDlm 0x00
    // 8 bits, no parity, one stop bit (8N1), disable DLAB
    ioWr8 port uartLcr 0x03
    // Enable FIFO, clear, 14-byte threshold
    ioWr8 port uartFcr 0xC7
    // Set RTS/DSR
    ioWr8 port uartMcr 0x03

let uartInit () = uartInitOn uartConsole

let serialWait () =
    let mutable spins = 1024
    while spins > 0 && not (uartTxReady ()) do
        spins <- spins - 1

/// One byte on the console UART (after serialWait).
let serialOut (c: int) = ioWr8 uartConsole uartThr c

// ---------------------------------------------------------------------------
// Retain the byte stream for panic/console consumers. A separate fixed index
// makes a record addressable without copying/scanning the log on every wake.
// One producer at a time (BSP, line lock, or panic owner). Readers never
// take that lock: the aligned sequence stamp is published last on x86.
// ---------------------------------------------------------------------------
let mutable logRingBase = kptrNull
let mutable logRingSize = 65536
let mutable logRingPos = 0L
let mutable gpuLogTail = 0L
let mutable logRingPosSlot = kptrNull
let mutable logRecordBase = kptrNull
let mutable logRecordCount = 0
let mutable logRecordHead = 0L
let mutable logStartupUs = 0L
let mutable logStartTicks = 0L
let mutable private logLineStart = 0L
let mutable logEarly = kptrNull

let logRecordAt (index: KPtr) (capacity: int) (seq: int64) =
    kAdd index ((int seq &&& (capacity - 1)) * 32<bytes>)

let logCursorCheck (pos: int64) (count: int64) =
    (pos * 0x100000001B3L) ^^^ count ^^^ 0x51AC65AA33CCA55AL

let private logPublish (start: int64) (len: int) (cpu: int) (pid: int) (tag: int) =
    let next = start + int64 len
    if logRecordBase <> kptrNull then
        let seq = logRecordHead
        let recp = logRecordAt logRecordBase logRecordCount seq
        kWr64 recp 0<bytes> 0L
        kWr64 recp 8<bytes> start
        kWr64 recp 16<bytes> (int64 (cycles ()) - logStartTicks)
        kWr32 recp 24<bytes> (len ||| (cpu <<< 16) ||| (pid <<< 24))
        kWr32 recp 28<bytes> tag
        kWr64 recp 0<bytes> (seq + 1L)
    logLineStart <- next
    logRingPos <- next
    if logRecordBase <> kptrNull then logRecordHead <- logRecordHead + 1L
    if logRingPosSlot <> kptrNull then
        kWr64 logRingPosSlot 0<bytes> next
        kWr64 logRingPosSlot 8<bytes> logRecordHead
        kWr64 logRingPosSlot 16<bytes> (logCursorCheck next logRecordHead)

let logRingPutRaw (c: int) =
    let pos = logRingPos
    let off = int pos &&& (logRingSize - 1)
    if logRingBase <> kptrNull then
        kWr8 logRingBase (off * 1<bytes>) c
        let len = int (pos - logLineStart) + 1
        if c = 10 || len = 256 then logPublish logLineStart len 0 0 0
        else logRingPos <- pos + 1L
    elif logEarly <> kptrNull then
        kWr8 logEarly (off * 1<bytes>) c
        logRingPos <- pos + 1L

// Only the BSP writes before the allocator is available. Replay into the
// index, not the UART. Never retain a raw address into a managed object.
let logAdoptEarly () =
    let finish = logRingPos
    let mutable i = max 0L (finish - 65536L)
    logRingPos <- i
    logLineStart <- i
    while i < finish do
        logRingPutRaw (kRd8 logEarly ((int i &&& 65535) * 1<bytes>))
        i <- i + 1L
    if logLineStart < finish then logPublish logLineStart (int (finish - logLineStart)) 0 0 0
    logEarly <- kptrNull

// Immediate ISR output uses per-CPU line buffers on SMP. Normal callers
// have a separate slot per process below. Both commit under the line lock.
let mutable logRingSmp = 0

// Copy a whole record, including any wrap, before publishing the new head.
let private ringAppendBytes (dst: KPtr) (size: int) (pos: int) (src: KPtr) (n: int) =
    let off = pos &&& (size - 1)
    let first = min n (size - off)
    kCopy (kAdd dst (off * 1<bytes>)) src (first * 1<bytes>)
    if first < n then kCopy dst (kAdd src (first * 1<bytes>)) ((n - first) * 1<bytes>)

let private logRingCommit (b: KPtr) (n: int) cpu pid tag =
    let start = logRingPos
    ringAppendBytes logRingBase logRingSize (int start) b n
    logPublish start n cpu pid tag

let logLineCpu () = ((mmioRd32 lapicMmio 0x20) >>> 24) &&& 255

// Push this CPU's unfinished line (panic path, before going single-CPU).
let logRingFlushMine () =
    if baseRaw <> kptrNull then
        let cpu = logLineCpu ()
        let lenA = baseRawAt (baseRawOffLogLineLen + cpu * 8)
        let n = int (kRd64 lenA 0<bytes>)
        if n > 0 then
            logRingCommit (baseRawAt (baseRawOffLogLineBuf + cpu * 256)) n cpu 0 0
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
            logRingCommit b (n + 1) cpu 0 0
            kWr64 lenA 0<bytes> 0L
        else kWr64 lenA 0<bytes> (int64 (n + 1))

// Kernel panic entry for software-detected failures (asserts, stack
// canaries). ap.fs installs the real handler (serial report + crash screen,
// never returns); before that this just halts.
let mutable panicHookCode = kptrNull
let mutable panicHookMsg = kptrNull
let mutable panicActive = 0

// The image's real collector (K's $rt_cheneyCollect, the kernel ctx[72] as
// the UEFI stub set it). panicInit saves it here, then points the kernel's
// own ctx[72] at a UD2 stub (PID 0 keeps heap addresses in raw memory and
// must never collect). spawn (track M) wires processes to it.
// 1 once kernel init is done: the kernel context's heap (and each AP idle
// context's) is frozen; any later allocation there traps at once (ap.fs)
let mutable kernelHeapFrozen = 0

let kernelPanic (msg: string) =
    cpuCli ()
    if panicHookCode <> kptrNull then
        if excClaimPanic () then
            let n = min 512 (int (strByteLen msg))
            let mutable i = 0
            while i < n do
                kWr8 panicHookMsg (i * 1<bytes>) (strByteAt msg i)
                i <- i + 1
            callCode2 (codeOf (int64 panicHookCode)) (int64 panicHookMsg) (int64 n) |> ignore
        while true do cpuHlt ()
    // Native kernels and early boot have no screen hook. Bypass buffers and locks.
    let mutable i = 0
    let n = int (strByteLen msg)
    while i < n do
        serialWait ()
        serialOut (strByteAt msg i)
        i <- i + 1
    serialWait ()
    serialOut 10
    while 1 = 1 do
        cpuHlt ()

// Console lock owner tag: LAPIC ID + 1 (0 = free).
let mutable putcSmp = 0
let private putcCpuTag () = if putcSmp = 0 then 1 else logLineCpu () + 1

// A few guest console writers explicitly bracket multi-part records. Mask
// interrupts BEFORE claiming the lock, including on UP: a local IRQ or a
// preemption poll must never strand an owner or recursively enter a commit.
let putcLineAcquire () =
    let enabled = irqSaveDisable ()
    let lk = baseRawAt baseRawOffPutcLineLock
    let me = int64 (putcCpuTag ())
    if kRd64 lk 8<bytes> = me then kWr64 lk 32<bytes> (kRd64 lk 32<bytes> + 1L)
    else
        while kXchg64 lk 0<bytes> 1L <> 0L do cpuPause ()
        kWr64 lk 24<bytes> (if enabled then 1L else 0L)
        kWr64 lk 8<bytes> me

let putcLineRelease () =
    let lk = baseRawAt baseRawOffPutcLineLock
    let nested = kRd64 lk 32<bytes>
    if nested <> 0L then kWr64 lk 32<bytes> (nested - 1L)
    else
        let enabled = kRd64 lk 24<bytes> <> 0L
        let wake = kRdPtr lk 40<bytes>
        let console = kRdPtr lk 48<bytes>
        // Unlike the GPU console, log viewers each own a cursor. Link
        // their stable wait cells under the publication lock until disarm.
        let mutable viewer = kRdPtr lk 56<bytes>
        while viewer <> kptrNull do
            if kRd64 viewer 56<bytes> <> logRingPos && kRd64 viewer 0<bytes> = 3L then
                kWr64 viewer 0<bytes> 1L
                wakeWaiterCpu viewer
            viewer <- kRdPtr viewer 48<bytes>
        let notify = console <> kptrNull && gpuLogTail <> logRingPos
        if notify then
            kWr64 lk 48<bytes> 0L
            kWr64 console 0<bytes> 1L
        if wake <> kptrNull then kWr64 lk 40<bytes> 0L
        kWr64 lk 8<bytes> 0L
        kWr64 lk 0<bytes> 0L
        // Do not hold the producer lock over an IPI.
        if wake <> kptrNull then wakeWaiterCpu wake
        if notify then wakeWaiterCpu console
        irqRestore enabled

// Register under the publication lock. The unlock rechecks the level so a
// line committed between the consumer's empty check and arm cannot be lost.
let logArmReader cell =
    putcLineAcquire ()
    kWrPtr (baseRawAt baseRawOffPutcLineLock) 48<bytes> cell
    putcLineRelease ()

let logWatch cell pos armed =
    putcLineAcquire ()
    let head = kAdd (baseRawAt baseRawOffPutcLineLock) 56<bytes>
    let mutable link = head
    while kRdPtr link 0<bytes> <> kptrNull && kRdPtr link 0<bytes> <> cell do
        link <- kAdd (kRdPtr link 0<bytes>) 48<bytes>
    if armed then
        kWr64 cell 56<bytes> pos
        if kRdPtr link 0<bytes> <> cell then
            kWrPtr cell 48<bytes> kptrNull
            kWrPtr link 0<bytes> cell
    elif kRdPtr link 0<bytes> = cell then
        kWrPtr link 0<bytes> (kRdPtr cell 48<bytes>)
    putcLineRelease ()

// Early boot and panic never depend on a scheduler, a queue or a lock.
let private putcDirect (c: int) =
    serialWait ()
    serialOut c
    logRingPutRaw c

// One raw byte FIFO with serialized producers and one consumer. Head and
// tail are monotonic 64-bit counts. Only the consumer advances tail, after
// sending the bytes; records cannot be overwritten while it is off-lock.
// +0 enabled, +8 head, +16 parked wait cell, +24 dropping, +64 tail,
// +72 consumer lock (normal worker vs. final reset/poweroff drain).
let serialStart () =
    putcLineAcquire ()
    kWr64 (baseRawAt baseRawOffSerial) 0<bytes> 1L
    putcLineRelease ()

// Without a usable TX IRQ keep the memory journal, not a synchronous
// UART wait in every scheduler/driver path. Panic output is independent.
let serialMemoryOnly () =
    putcLineAcquire ()
    kWr64 (baseRawAt baseRawOffSerial) 0<bytes> -1L
    putcLineRelease ()

let private serialEnqueue (q: KPtr) (src: KPtr) (n: int) =
    let head = kRd64 q 8<bytes>
    let space = int64 serialCapacity - (head - kRd64 q 64<bytes>)
    let data = baseRawAt baseRawOffSerialBytes
    // Never put a partial record on the wire. Reserve room to delimit and
    // report a gap even when the last producer in a burst overflows.
    let gap = "\r\n[UART] dropped output\r\n"
    let gapLen = gap.Length // ASCII
    if space >= int64 (n + gapLen) then
        ringAppendBytes data serialCapacity (int head) src n
        kWr64 q 24<bytes> 0L
        kWr64 q 8<bytes> (head + int64 n)
    elif kRd64 q 24<bytes> = 0L then
        let mutable i = 0
        while i < gapLen do
            kWr8 data (((int head + i) &&& (serialCapacity - 1)) * 1<bytes>) (strByteAt gap i)
            i <- i + 1
        kWr64 q 24<bytes> 1L
        kWr64 q 8<bytes> (head + int64 gapLen)
    let waiter = kptrOf (kRd64 q 16<bytes>)
    if waiter <> kptrNull then
        kWr64 q 16<bytes> 0L
        kWr64 waiter 0<bytes> 1L
        kWr64 (baseRawAt baseRawOffPutcLineLock) 40<bytes> (int64 waiter)

// Recheck for empty and publish sleep under the same lock as enqueue.
// The producer can signal before yieldProc; that wake remains in the cell.
[<NoPreempt>]
let serialPark (cell: KPtr) =
    let q = baseRawAt baseRawOffSerial
    putcLineAcquire ()
    let empty = kRd64 q 8<bytes> = kRd64 q 64<bytes>
    if empty then
        kWr64 cell 0<bytes> 3L
        kWr64 q 16<bytes> (int64 cell)
    putcLineRelease ()
    empty

// One bounded dispatch. Return -1 for an empty queue, zero for a busy
// transmitter. THRE means an empty FIFO, not just a single free entry.
let private serialDrainLocked (q: KPtr) (fifo: int) (limit: int) =
    let tail = kRd64 q 64<bytes>
    let n = min limit (int (kRd64 q 8<bytes> - tail))
    if n = 0 then -1
    else
        let data = baseRawAt baseRawOffSerialBytes
        let mutable i = 0
        while i < n && uartTxReady () do
            let stop = min n (i + fifo)
            while i < stop do
                serialOut (kRd8 data (((int tail + i) &&& (serialCapacity - 1)) * 1<bytes>))
                i <- i + 1
        if i > 0 then kWr64 q 64<bytes> (tail + int64 i)
        i

let serialDrain (fifo: int) =
    let q = baseRawAt baseRawOffSerial
    let lock = kAdd q 72<bytes>
    spinLockK lock
    let sent = serialDrainLocked q fifo 512
    spinUnlockK lock
    sent

// Final output must survive reset/S5, even on the worker's own CPU with
// interrupts disabled. Take over TX directly, never wait for scheduling.
// Bound both the snapshot and stalls (including an already stopped CPU).
let serialFlushTerminal () =
    let q = baseRawAt baseRawOffSerial
    if q <> kptrNull && kRd64 q 0<bytes> <> 0L && panicActive = 0 then
        let mutable tries = 100000
        while tries > 0 && kXchg64 q 72<bytes> 1L <> 0L do
            cpuPause ()
            tries <- tries - 1
        if tries > 0 then
            let mutable remaining = int (kRd64 q 8<bytes> - kRd64 q 64<bytes>)
            let mutable stalls = 8192
            while remaining > 0 && stalls > 0 do
                let n = serialDrainLocked q 1 remaining
                if n > 0 then
                    remaining <- remaining - n
                    stalls <- 8192
                else stalls <- stalls - 1
            while stalls > 0 && ioRd8 uartConsole uartLsr &&& 0x40 = 0 do
                stalls <- stalls - 1
            kWr64 q 72<bytes> 0L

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
let processSlotCount = 128            // includes PID 0; shared with the scheduler
let putcLineSlots = 2 * processSlotCount + 256 // kernel and ring-3 per PID, plus LAPIC IDs
let putcLinePages = putcLineSlots * 256 / 4096 + baseRawPages   // + the raw base block
let mutable putcLineBufs : KPtr = kptrNull   // null = not up: direct output
let mutable putcPerCpu : KPtr = kptrNull     // proc.fs perCpuTable: currentPid at +0, 64 B per LAPIC ID
// Rt supplies the xAPIC ID -> CPU index + 1 table and dense current-PID array.
let mutable putcCpuIndices = kptrNull

// Slot number s (an index) lives at putcLineBufs + s * 256: 64-bit length at +0,
// line bytes from +8.
let putcSlotPtr (slot: int) : KPtr = kAdd putcLineBufs (slot * 256<bytes>)

// The slot of the running context (ring3 = 1: its ring-3 output).
let putcSlot (ring3: int) : int =
    let cpu = ((mmioRd32 lapicMmio 0x20) >>> 24) &&& 255
    let index = if putcCpuIndices = kptrNull then 0 else kRd8 putcCpuIndices (cpu * 1<bytes>)
    let pid = if index = 0 then 0 else int (kRd64 putcPerCpu ((index - 1) * 8<bytes>))
    if pid > 0 && pid < processSlotCount then pid + ring3 * processSlotCount
    else 2 * processSlotCount + cpu

// Event metadata is process-local, like line assembly. 0 means infer severity
// from a legacy line. The first 512 bytes of baseRaw belong to console state.
let private logTagOffset slot = (512 + slot * 4) * 1<bytes>
let logEvent (level: int) (eventId: int) =
    if putcLineBufs <> kptrNull && panicActive = 0 then
        kWr32 baseRaw (logTagOffset (putcSlot 0)) ((eventId <<< 3) ||| (level + 1))

// The length word is about to be reset. Borrow its last two bytes for a
// separator so both rings publish the same record in a single operation.
let private putcEmitLocked (lk: KPtr) (slot: int) (len: int) =
    let p = putcSlotPtr slot
    let op = int (kRd64 lk 16<bytes>)
    let extra = if op <> 0 && op <> slot + 1 then 2 else 0
    if extra <> 0 then kWr16 p 6<bytes> 0x0A0D
    let src = kAdd p ((8 - extra) * 1<bytes>)
    let n = len + extra
    let tagOff = logTagOffset slot
    let tag = kRd32 baseRaw tagOff
    if tag <> 0 then kWr32 baseRaw tagOff 0
    let pid = if slot < 2 * processSlotCount then slot &&& (processSlotCount - 1) else 0
    logRingCommit src n (putcCpuTag () - 1) pid tag
    let q = baseRawAt baseRawOffSerial
    let mode = kRd64 q 0<bytes>
    if mode > 0L then serialEnqueue q src n
    elif mode = 0L then
        let mutable i = 0
        while i < n do
            serialWait ()
            serialOut (kRd8 src (i * 1<bytes>))
            i <- i + 1
    if kRd8 p ((7 + len) * 1<bytes>) = 10 then kWr64 lk 16<bytes> 0L
    else kWr64 lk 16<bytes> (int64 (slot + 1))
    kWr64 p 0<bytes> 0L

let putcEmit (slot: int) (len: int) =
    putcLineAcquire ()
    putcEmitLocked (baseRawAt baseRawOffPutcLineLock) slot len
    putcLineRelease ()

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
    if putcLineBufs <> kptrNull && pid > 0 && pid < processSlotCount then
        kWr64 (putcSlotPtr pid) 0<bytes> 0L
        kWr32 baseRaw (logTagOffset pid) 0
        if logRecordBase <> kptrNull then kZero (baseRawAt (baseRawOffLogRing + 32768 + pid * 128)) 128<bytes>
        kWr64 (putcSlotPtr (pid + processSlotCount)) 0<bytes> 0L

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
        if logRingBase = kptrNull then
            logRingSize <- 65536
            logRingBase <- baseRawAt baseRawOffLogRing
        putcPerCpu <- perCpu
        putcLineBufs <- bufs

// Immediate exception/ISR output bypasses the async wire queue.
let putcNow (c: int) =
    if putcLineBufs = kptrNull || panicActive = 1 then putcDirect c
    else
        serialWait ()
        serialOut c
        putcLineAcquire ()
        logRingPut c
        putcLineRelease ()

// Ring-3 putc/drain syscalls: their own slot (see putFlushRing3).
let putcSerial (c: int) =
    if putcLineBufs = kptrNull || panicActive = 1 then putcDirect c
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
    let mutable i = 0
    while i < str.Length && strCharUnchecked str i < 128 do
        let c = strCharUnchecked str i
        if c = 10 then putc 13
        putc c
        i <- i + 1
    if i < str.Length then
        let byteLen = int (strByteLen str)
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

let rec putxFrom (v: int64) (i: int) =
    if i >= 0 then
        putc (putxDigit (int ((v >>> i) &&& 0xFL)))
        putxFrom v (i - 4)

let putxL (v: int64) =
    putc 48  // '0'
    putc 120 // 'x'
    putxFrom v 60

let putx (v: int) = putxL (int64 v)

let putx32 (v: int) =
    putc 48
    putc 120
    putxFrom (int64 v) 28

let putx16 (v: int) = putxFrom (int64 v) 12

let putx8 (v: int) = putxFrom (int64 v) 4

let nl () = putc 13; putc 10

// Called only on exceptional paths. Each counter has one owner (a PID or
// its scheduler). Emit the first occurrence, then cumulative count + peak
// at powers of two: no periodic work and no serialization between producers.
let logAnomaly (pid: int) (kind: int) (label: string) (value: int64) =
    if logRecordBase <> kptrNull && baseRaw <> kptrNull && pid > 0 && pid < processSlotCount then
        let p = baseRawAt (baseRawOffLogRing + 32768 + pid * 128 + kind * 16)
        let count = kRd64 p 0<bytes> + 1L
        let peak = max value (kRd64 p 8<bytes>)
        kWr64 p 0<bytes> count
        kWr64 p 8<bytes> peak
        if count &&& (count - 1L) = 0L then
            logEvent 3 (200 + kind)
            putS label; putdU value; putS " pid="; putd pid
            putS " count="; putdU count; putS " peak="; putdU peak; nl ()

// Helper to avoid the printfn-no-args bug
let ioWait () =
    ioRd8 (ioPortOf 0x80) 0<regoff> |> ignore


