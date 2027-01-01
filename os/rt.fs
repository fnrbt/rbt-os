[<AutoOpen>]
module Rt

open RcAttrs

// ============================================================================
// OS layer v1: the runtime layer.
// Interface: docs/handoff/RC/layer/v1/rt.fsi. The ONLY OS file that knows the
// compiler/runtime: the per-proc context, heap windows, the collector, roots,
// cleaners and the process switch. Every other file calls these plain F#
// functions. Strings live in rt_str.fs, boot facts (memory map, boot info) in
// rt_boot.fs, the console in base.fs, IRQ waits (V) and CML in ipc.fs.
//
// ============================================================================

// ---- shared types ----
type ProcEntry = unit -> unit

/// Private budget: 4 KiB header + Cleaners*24 + Roots*8 + two semispaces.
/// The runtime additionally reserves the compiler's permanent literal prefix.
[<Struct>]
type HeapSize = { WindowBytes: int64<bytes>; Cleaners: int; Roots: int }

[<Struct>]
type GcStats =
    { Collections: int; LiveBytes: int64<bytes>; SemispaceBytes: int64<bytes>; UsedBytes: int64<bytes>
      CleanersLive: int; CleanersFired: int }

/// A strong root of the current proc's heap. Index is the runtime's slot number.
[<Struct>]
type RootSlot<'a> = { Index: int }

/// A registered release function (cookie model: kind + 48-bit token).
[<Struct>]
type CleanerKind = { Kind: int }


// ---- shared: heap sizes ----
let heapDefaultCleaners = 64
let heapDefaultRoots = 16
let heapSize (windowBytes: int64<bytes>) : HeapSize =
    { WindowBytes = windowBytes; Cleaners = heapDefaultCleaners; Roots = heapDefaultRoots }
let heapSizeWith (windowBytes: int64<bytes>) (cleaners: int) (roots: int) : HeapSize =
    { WindowBytes = windowBytes; Cleaners = cleaners; Roots = roots }
// Accessors: OS code never reads rt record fields (README "OPAQUE VALUE TYPES").
let heapWindowBytes (h: HeapSize) : int64<bytes> = h.WindowBytes
let heapCleaners (h: HeapSize) : int = h.Cleaners
let heapRoots (h: HeapSize) : int = h.Roots
let rootIndex (s: RootSlot<'a>) : int = s.Index
let cleanerKindIndex (k: CleanerKind) : int = k.Kind

// ---- shared: managed byte arrays <-> raw memory (element access only, no array layout) ----
let bytesCopyIn (a: byte[]) (dst: KPtr) : unit =
    let n = a.Length
    let mutable i = 0
    while i < n do
        kWr8 dst (i * 1<bytes>) (int a.[i])
        i <- i + 1

let bytesCopyOut (src: KPtr) (n: int<bytes>) : byte[] =
    let len = int n
    let a : byte[] = Array.zeroCreate len
    let mutable i = 0
    while i < len do
        a.[i] <- byte (kRd8 src (i * 1<bytes>))
        i <- i + 1
    a

// ---- shared: per-CPU blocks and the CPU index ----
// Raw runtime area, established before the scheduler starts.
//   page 0: +0 lock, +8 CPUs registered, +16 memory-pressure epoch,
//           +24 idle wake enabled, +32 sole CPU's LAPIC id + 1 or 0 = read the
//           LAPIC (spinLapicId), +64 wake IPI counter and null waiter,
//           +256..+511 LAPIC id -> index + 1, +512..+527 index -> LAPIC id,
//           +528..+543 index -> 1 while that CPU runs the OS exception
//           handlers in xAPIC mode (rtPanicPeerSet),
//           +2048 heap fault entry per LAPIC id (rtHeapFaultCpu).
//   page 1: per-CPU blocks, starting with ctx and the save area for cpuEnterCode.
//   page 2: one 24-byte cell per allocatable vector: count, waiter, consumed count.
//   page 3 onward: packed process slots. Wait cells remain at fixed addresses
//   across retirement; allocating a slot never needs a separate page.
let rtMaxCpus = 16
let rtCpuBlockBytes = 256
let rtMaxPids = processSlotCount
// Includes kernel-maintained DMA bindings; never pack per-proc grants into
// another process's wait cell when the scheduler grows its process table.
let procBlockBytes = pageBytes
let private procBlocksOffset = 12288<bytes>
let mutable private rtArea = kptrNull

let rtAreaGet () : KPtr = rtArea

// Shared outside the heap graph. The IPC allocator serializes publishers;
// consumers sample once per low-memory episode at a GC-safe boundary.
let internal rtGcPressureSignal epoch = kWr64 (rtAreaGet ()) 16<bytes> (int64 epoch)
let private rtGcPressureEpoch () = kRd64 (rtAreaGet ()) 16<bytes>

[<NoPreempt>]
let rtLock (a: KPtr) =
    spinDepthDelta 1L
    while kXchg64 a 0<bytes> 1L <> 0L do ArchHw.cpuPause ()
[<NoPreempt>]
let rtUnlock (a: KPtr) =
    kWr64 a 0<bytes> 0L
    spinDepthDelta -1L

/// LAPIC id of this CPU (xAPIC MMIO; proc.fs keeps the LAPIC in xAPIC mode),
/// cached only on a one-vCPU native guest (rtConsoleInit).
let rtLapicId () : int = spinLapicId ()

/// Register the BSP first, then reserve AP indices before sending their SIPIs.
[<NoPreempt>]
let cpuIndexFor (id: int) : int =
    if id < 0 || id > 255 then failwith "rt: invalid xAPIC id"
    let a = rtAreaGet ()
    let v = kRd8 a ((256 + id) * 1<bytes>)
    if v <> 0 then v - 1
    else
        rtLock a
        let v2 = kRd8 a ((256 + id) * 1<bytes>)
        let idx =
            if v2 <> 0 then v2 - 1
            else
                let n = int (kRd64 a 8<bytes>)
                if n >= rtMaxCpus then
                    rtUnlock a
                    failwith "rt: CPU table full"
                // A second CPU must never see the BSP's cached id: drop it
                // before publishing the index, so before any SIPI.
                if n > 0 then kWr32 a 32<bytes> 0
                kWr8 a ((512 + n) * 1<bytes>) id
                kWr8 a ((256 + id) * 1<bytes>) (n + 1)
                kWr64 a 8<bytes> (int64 (n + 1))
                n
        rtUnlock a
        idx

[<NoPreempt>]
let cpuIndex () : int = cpuIndexFor (rtLapicId ())

/// Whether a panicking CPU may stop this one by NMI. An index is reserved before
/// its AP starts, so registration alone does not mean the CPU has our IDT.
let internal rtPanicPeerSet (cpu: int) (ready: bool) : unit =
    kWr8 (rtAreaGet ()) ((528 + cpu) * 1<bytes>) (if ready then 1 else 0)

/// Stop the other CPUs that run our exception handlers. Never broadcast: an NMI
/// to a CPU still parked in firmware can reset the machine. Takes no locks and
/// gives up if the ICR stays busy, so the report always proceeds.
[<NoAlloc>]
let internal rtPanicStopPeers () : unit =
    let a = rtAreaGet ()
    if not (kIsNull a) then
        let self = rtLapicId ()
        let mutable cpu = 0
        let mutable usable = true
        while usable && cpu < rtMaxCpus do
            if kRd8 a ((528 + cpu) * 1<bytes>) <> 0 then
                let id = kRd8 a ((512 + cpu) * 1<bytes>)
                if id <> self && id <> 255 then
                    if not (ArchIrq.sendNmi id) then usable <- false
            cpu <- cpu + 1

let perCpuBlock (cpu: int) : KPtr = kAdd (rtAreaGet ()) ((4096 + cpu * rtCpuBlockBytes) * 1<bytes>)

let procBlockOf (pid: Pid) : KPtr =
    let p = int pid
    if p < 0 || p >= rtMaxPids then kptrNull
    else kAdd (rtAreaGet ()) (procBlocksOffset + p * procBlockBytes)

/// A new proc in slot pid starts with a zeroed block.
let private rtProcBlockReset (pid: Pid) =
    kZero (procBlockOf pid) procBlockBytes

let ringSerialMagic = (0x5E41 <<< 16) ||| 0x1A15

// ipc.fs's part of the rt proc block (bytes 0..47 of procBlockOf pid): the
// proc's spawn serial (its identity for rings and bufs: serials never repeat,
// pids do) and its capability counters. Spawn sets it (ipcSetProcSerial)
// before the proc first runs; SerialOk = ringSerialMagic marks it set, so
// the kernel and AP scheduler contexts (never spawned) read serial 0.
[<Struct; RawOverlay>]
type IpcProc =
    { mutable Serial: int64
      mutable SerialOk: int64
      mutable Pid: int64
      mutable CapStrict: int64      // 1 = follows the capability rules, 2 = enforced self-test
      mutable CapImplicit: int64    // violations carried out implicitly (audit)
      mutable CapDenied: int64 }    // violations denied

let ipcProcOf (pid: int) : KPtr = procBlockOf (pid * 1<pid>)
let ipcProcOk (b: KPtr) : bool =
    not (kIsNull b) && (overlay<IpcProc> b).SerialOk = int64 ringSerialMagic

// Spawn: a new proc in slot pid, serial ser (fields reset for the slot's new proc).
let ipcSetProcSerial (pid: int) (ser: int) =
    let b = ipcProcOf pid
    if not (kIsNull b) then
        let mutable r = overlay<IpcProc> b
        r.Serial <- int64 ser
        r.Pid <- int64 pid
        r.CapStrict <- 0L
        r.CapImplicit <- 0L
        r.CapDenied <- 0L
        r.SerialOk <- int64 ringSerialMagic

// Exit/reap: the slot no longer names a live serial.
let ipcClearProc (pid: int) =
    let b = ipcProcOf pid
    if not (kIsNull b) then
        let mutable r = overlay<IpcProc> b
        r.SerialOk <- 0L

let ipcSerialOfPid (pid: int) : int =
    let b = ipcProcOf pid
    if ipcProcOk b then int (overlay<IpcProc> b).Serial else 0

// IRQ ownership lasts until the source is masked/quiesced and freed via
// irqWaitFree / vectorFree. Install the gate before programming the device.
// No heap references are reachable from the ISR.
// Page 2 tail (offsets 12032..12103, below procBlocksOffset = 12288) holds
// three 24-byte bitmaps over vectors [lyrVectorFirst .. lyrVectorLast]:
//   +12032 free vectors ready for reuse
//   +12056 vectors whose IDT gate points to a plain isrWakeStub (no device MMIO)
//   +12080 vectors currently owned via irqWaitAlloc
[<Measure>] type irqwait
type IrqWait = int<irqwait>
let private rtIrqFreeMapOff = 12032<bytes>
let private rtIrqPlainStubOff = 12056<bytes>
let private rtIrqOwnedMapOff = 12080<bytes>
let private rtIrqVecIndex (v: int) : int =
    if v < lyrVectorFirst || v > lyrVectorLast || lyrVectorReserved v then -1
    else v - lyrVectorFirst
let private rtIrqBitGet (a: KPtr) (baseOff: int<bytes>) (idx: int) : bool =
    (kRd64 a (baseOff + (idx >>> 6) * 8<bytes>) &&& (1L <<< (idx &&& 63))) <> 0L
let private rtIrqBitSet (a: KPtr) (baseOff: int<bytes>) (idx: int) (v: bool) =
    let off = baseOff + (idx >>> 6) * 8<bytes>
    let mask = 1L <<< (idx &&& 63)
    let old = kRd64 a off
    kWr64 a off (if v then old ||| mask else old &&& ~~~mask)
let irqWaitVector (w: IrqWait) : int<vector> = int w * 1<vector>
let rtIrqCounter (w: IrqWait) : KPtr =
    kAdd (rtAreaGet ()) (8192<bytes> + (int w - lyrVectorFirst) * 24<bytes>)
// One consumer per vector. Several interrupts can coalesce into one drain;
// an interrupt arriving during that drain remains pending for the next sync.
let irqPending (w: IrqWait) =
    let p = rtIrqCounter w
    kRd64 p 0<bytes> <> kRd64 p 16<bytes>
let irqConsume (w: IrqWait) =
    let p = rtIrqCounter w
    let n = kRd64 p 0<bytes>
    let previous = kRd64 p 16<bytes>
    if n = previous then false
    else
        kWr64 p 16<bytes> n
        // Consumer context, never the ISR. Report coalescing rather than
        // inferring an IRQ rate from a consumer that could have stalled.
        if n - previous >= 1024L then
            let bursts = irqBurst (int w)
            if bursts > 0L && bursts &&& (bursts - 1L) = 0L then
                putS "[IRQ] warning: vector="; putd (int w)
                putS " deliveries before drain="; putdU (n - previous)
                putS " large bursts="; putdU bursts; nl ()
        true

let internal irqSnapshot (w: IrqWait) =
    let index = rtIrqVecIndex (int w)
    let owned = index >= 0 && rtIrqBitGet (rtAreaGet ()) rtIrqOwnedMapOff index
    let p = rtIrqCounter w
    // Compare only: another CPU may have disarmed this waiter already.
    let cell = kRdPtr p 8<bytes>
    let pid =
        if kIsNull cell then 0
        else int ((int64 cell - int64 (procBlockOf 0<pid>)) / int64 procBlockBytes)
    struct (owned, kRd64 p 0<bytes>, pid)
let irqSetWaiter (w: IrqWait) (state: KPtr) =
    let p = rtIrqCounter w
    kWrPtr p 8<bytes> state
    dmaRmb ()
let irqWaitCount (w: IrqWait) : int = int (kRd64 (rtIrqCounter w) 0<bytes>)
let irqWaitAlloc () : IrqWait =
    let count = lyrVectorLast - lyrVectorFirst + 1
    if count * 24 > 3840 || rtIrqOwnedMapOff + 24<bytes> > procBlocksOffset then failwith "rt: IRQ table full"
    let a = rtAreaGet ()
    let mutable reused = -1
    let mutable plain = false
    rtLock a
    let mutable idx = 0
    while idx < count && reused < 0 do
        if rtIrqBitGet a rtIrqFreeMapOff idx then
            reused <- idx
            plain <- rtIrqBitGet a rtIrqPlainStubOff idx
            rtIrqBitSet a rtIrqFreeMapOff idx false
            rtIrqBitSet a rtIrqOwnedMapOff idx true
        idx <- idx + 1
    rtUnlock a
    if reused >= 0 then
        let v = (lyrVectorFirst + reused) * 1<vector>
        let w = int v * 1<irqwait>
        let p = rtIrqCounter w
        kXchg64 p 8<bytes> 0L |> ignore
        dmaRmb ()
        kWr64 p 16<bytes> (kRd64 p 0<bytes>)
        if not plain then
            isrWakeStub v p
            rtLock a
            rtIrqBitSet a rtIrqPlainStubOff reused true
            rtUnlock a
        w
    else
        let v = vectorAlloc ()
        let w = int v * 1<irqwait>
        isrWakeStub v (rtIrqCounter w)
        let i = int v - lyrVectorFirst
        if i >= 0 && i < count then
            rtLock a
            rtIrqBitSet a rtIrqFreeMapOff i false
            rtIrqBitSet a rtIrqPlainStubOff i true
            rtIrqBitSet a rtIrqOwnedMapOff i true
            rtUnlock a
        w
// Reclaim an IrqWait only after the caller has masked/quiesced its source.
// Never frees executable stub memory of a live IDT gate (safe against cross-CPU
// late interrupts); diverts any custom MMIO-masking stub back to a plain wake stub.
let irqWaitFree (w: IrqWait) (quiesced: bool) : bool =
    if not quiesced then false
    else
        let v = int w
        let idx = rtIrqVecIndex v
        let a = rtAreaGet ()
        if idx < 0 || kIsNull a then false
        else
            rtLock a
            let owned = rtIrqBitGet a rtIrqOwnedMapOff idx
            let alreadyFree = rtIrqBitGet a rtIrqFreeMapOff idx
            let plain = rtIrqBitGet a rtIrqPlainStubOff idx
            if not owned || alreadyFree then
                rtUnlock a
                false
            else
                rtIrqBitSet a rtIrqOwnedMapOff idx false
                irqRouteSet v 0L
                rtUnlock a
                let p = rtIrqCounter w
                kXchg64 p 8<bytes> 0L |> ignore
                dmaRmb ()
                kWr64 p 16<bytes> (kRd64 p 0<bytes>)
                if not plain then
                    isrWakeStub (v * 1<vector>) p
                rtLock a
                rtIrqBitSet a rtIrqPlainStubOff idx true
                rtIrqBitSet a rtIrqFreeMapOff idx true
                rtUnlock a
                true
// Reclaim a raw allocatable IDT vector only when masked/quiesced and not owned
// by an active IrqWait (those must be released via irqWaitFree).
let vectorFree (v: int<vector>) (quiesced: bool) : bool =
    if not quiesced then false
    else
        let raw = int v
        let idx = rtIrqVecIndex raw
        let a = rtAreaGet ()
        if idx < 0 || kIsNull a then false
        else
            rtLock a
            let owned = rtIrqBitGet a rtIrqOwnedMapOff idx
            let alreadyFree = rtIrqBitGet a rtIrqFreeMapOff idx
            if owned || alreadyFree then
                rtUnlock a
                false
            else
                rtUnlock a
                irqRouteSet raw 0L
                let p = rtIrqCounter (raw * 1<irqwait>)
                kXchg64 p 8<bytes> 0L |> ignore
                dmaRmb ()
                kWr64 p 16<bytes> (kRd64 p 0<bytes>)
                isrWakeStub v p
                rtLock a
                rtIrqBitSet a rtIrqPlainStubOff idx true
                rtIrqBitSet a rtIrqFreeMapOff idx true
                rtUnlock a
                true
// INTx only. Configure before unmasking the source.
let irqWaitMask (w: IrqWait) (reg: MmioBase) (off: int<regoff>) (value: int) =
    let idx = rtIrqVecIndex (int w)
    if idx >= 0 then
        let a = rtAreaGet ()
        rtLock a
        rtIrqBitSet a rtIrqPlainStubOff idx false
        rtUnlock a
    isrWakeMaskStub (irqWaitVector w) (rtIrqCounter w) reg off value

/// IOAPIC level-triggered IRQ: mask the redirection register before EOI.
let irqWaitMaskIoapic (w: IrqWait) (controller: MmioBase) (lock: SpinLock) (reg: int<regoff>) (value: int) =
    let idx = rtIrqVecIndex (int w)
    if idx >= 0 then
        let a = rtAreaGet ()
        rtLock a
        rtIrqBitSet a rtIrqPlainStubOff idx false
        rtUnlock a
    isrWakeIoapicStub (irqWaitVector w) (rtIrqCounter w) controller lock reg value

// One permanent IDT gate per PCI line, not per function. The native table
// contains 256 line heads (next, redirection) and one subscriber record per
// allocatable vector (next, counter, pending). No managed pointers in the ISR.
let mutable private intxTable = kptrNull
let private intxMember (w: IrqWait) = kAdd intxTable (4096<bytes> + rtIrqVecIndex (int w) * 24<bytes>)
let private intxWrite reg value =
    let io = ioapicBaseM ()
    regWr32 io 0<regoff> reg
    regWr32 io 0x10<regoff> value

// Call while the function is masked. Keep edge inputs enabled; a level
// input stays masked after delivery until every subscriber has acknowledged.
// Never hold ioapicLock (IF=0, shared with ISRs) across poolLock or stubLock.
let ioapicBindIntx (route: int) (w: IrqWait) =
    ioapicInit ()
    let idx = (route &&& 0xFFFFFF) - acpiIoapicGsiBase
    if route < 0 || idx < 0 || idx > ioapicMaxRedir || ioapicBaseM () = mmioOf 0L || rtIrqVecIndex (int w) < 0 then false
    else
        let flags = (((route >>> 24) &&& 1) <<< 13) ||| (((route >>> 25) &&& 1) <<< 15)
        let reg = 0x10 + 2 * idx
        let lock = ioapicLock ()
        // Allocate intxTable outside ioapicLock so poolLock is never nested under ioapicLock.
        if intxTable = kptrNull then
            let candidate = pageAllocContiguousK 2
            if candidate <> kptrNull then
                kZero candidate 8192<bytes>
                let enabled0 = irqSaveDisable ()
                spinLockK lock
                let keep =
                    if intxTable = kptrNull then
                        intxTable <- candidate
                        true
                    else false
                spinUnlockK lock
                irqRestore enabled0
                if not keep then pageFreeContiguousK candidate 2<pages>
        if intxTable = kptrNull then false
        else
            let head = kAdd intxTable (idx * 16<bytes>)
            let slot = intxMember w
            let io = ioapicBaseM ()
            // Check whether this GSI still needs a new vector + INTx fanout stub.
            let enabled1 = irqSaveDisable ()
            spinLockK lock
            let needInit =
                if kRd32 head 8<bytes> <> 0 then false
                else
                    regWr32 io 0<regoff> reg
                    // Do not replace an ISA/SCI owner of this input.
                    (regRd32 io 0x10<regoff> &&& 0x1FFFF) = 0x10000
            spinUnlockK lock
            irqRestore enabled1
            // Allocate vector and install stub OUTSIDE ioapicLock (touches rtLock + stubLock).
            let preVec =
                if needInit then
                    let v = vectorAlloc ()
                    let rVal = int v ||| flags
                    let mask = if flags &&& 0x8000 <> 0 then 0x10000 else 0
                    isrIntxStub v head io reg (rVal ||| mask)
                    v
                else 0<vector>
            let enabled2 = irqSaveDisable ()
            spinLockK lock
            let mutable bound = false
            let mutable redir = kRd32 head 8<bytes>
            let mutable unusedVec = false
            if redir = 0 && int preVec <> 0 then
                regWr32 io 0<regoff> reg
                if regRd32 io 0x10<regoff> &&& 0x1FFFF = 0x10000 then
                    redir <- int preVec ||| flags
                    kWr32 head 8<bytes> redir
                    let target = rtLapicId ()
                    kWr32 head 12<bytes> target
                    intxWrite (reg + 1) (target <<< 24)
                else unusedVec <- true
            elif int preVec <> 0 then
                unusedVec <- true
            if redir <> 0 && redir &&& 0xA000 = flags && kRdPtr slot 8<bytes> = kptrNull then
                let first = kRdPtr head 0<bytes>
                kWrPtr slot 0<bytes> first
                kWrPtr slot 8<bytes> (rtIrqCounter w)
                kWr8 slot 16<bytes> 0
                kWrPtr head 0<bytes> slot
                if first = kptrNull then intxWrite reg redir
                let target = kRd32 head 12<bytes>
                irqRouteSet (int w) ((int64 target <<< 40) ||| (3L <<< 32) ||| (int64 (redir &&& 255) <<< 24) ||| int64 (route &&& 0xFFFFFF))
                bound <- true
            spinUnlockK lock
            irqRestore enabled2
            if unusedVec then vectorFree preVec true |> ignore
            bound

let private intxAck (route: int) (w: IrqWait) remove =
    let idx = (route &&& 0xFFFFFF) - acpiIoapicGsiBase
    let enabled = irqSaveDisable ()
    let lock = ioapicLock ()
    spinLockK lock
    let head = kAdd intxTable (idx * 16<bytes>)
    let slot = intxMember w
    let mutable link = head
    let mutable p = kRdPtr link 0<bytes>
    let mutable pending = false
    while p <> kptrNull do
        if p = slot then
            kWr8 p 16<bytes> 0
            if remove then
                kWrPtr link 0<bytes> (kRdPtr p 0<bytes>)
                kWrPtr p 8<bytes> kptrNull
                irqRouteSet (int w) 0L
            else link <- p
        else
            pending <- pending || kRd8 p 16<bytes> <> 0
            link <- p
        p <- kRdPtr link 0<bytes>
    let redir = kRd32 head 8<bytes>
    if kRdPtr head 0<bytes> = kptrNull then intxWrite (0x10 + 2 * idx) (redir ||| 0x10000)
    elif not pending && redir &&& 0x8000 <> 0 then intxWrite (0x10 + 2 * idx) redir
    spinUnlockK lock
    irqRestore enabled

let ioapicRearmIntx route w = intxAck route w false
let ioapicUnbindIntx route w = intxAck route w true

// ---- shared: proc stacks (RB2's S2 finding: an overflow silently corrupted what lay below) ----
// Default 1 MiB (spawnProc's stackBytes; 0 = this default). Native process stacks
// have a non-present guard page and retain the floor canary as an additional check.
let rtDefaultStackBytes : int64<bytes> = 1048576L<bytes>
let rtTinyStackBytes : int64<bytes> = 32768L<bytes>
let rtMinStackBytes : int64<bytes> = 16384L<bytes>
let rtStackBytesOr (b: int64<bytes>) : int64<bytes> = if int64 b <= 0L then rtDefaultStackBytes else b
/// Check the floor canary (addr.fs rtStackCanarySet); on a broken one panic naming the pid (no return).
[<NoPreempt>]
let rtStackCanaryCheck (floor: KPtr) (pid: Pid) =
    if not (Raw.scratchCanaryOk ()) then
        putS "[RT] Raw.scratch overrun (its canary is broken)"
        nl ()
        failwith "scratch overrun"
    if int64 floor <> 0L && kRd64 floor 0<bytes> <> rtStackCanary then
        putS "[RT] stack overflow: pid="
        putd (int pid)
        putS " floor="
        putx (int (int64 floor))
        nl ()
        failwith "stack overflow"

// ============================================================================
// Runtime facts (rbt compiler/Runtime/NativeHostLayout.fs). The host
// block sits below the RuntimeContext; offsets are from the context.
// ============================================================================
let rtHostGcCount = -24
let rtHostLiveBytes = -32
let rtHostCleanerBase = -40
let rtHostCleanerCount = -48
let rtHostFiredBase = -64
let rtHostFiredCount = -72
let rtHostRootCount = -88
let rtHostPermStart = -96
let rtHostPermEnd = -104
let rtHostEmbedder = -112
let rtHostBootInfo = -120
let rtHostGcAcquireHook = -232
let rtHostGcReleaseHook = -240
let rtCtxAllocPtr = 0
let rtCtxHeapBase = 48
let rtCtxYoungFrom = 64
let rtCtxYoungTo = 72
let rtCtxYoungSize = 80
let rtPreemptPendingOff = 1568L
let rtPreemptHandlerOff = 1576L
let rtPreemptSpinDepthOff = 160<bytes>
let rtPreemptCurCtxOff = 168<bytes>
let rtPreemptStubOff = 176<bytes>
let rtPreemptCountOff = 224<bytes>
let rtPreemptCount (cpu: int) : int64 = kRd64 (perCpuBlock cpu) rtPreemptCountOff

// Per-heap rt state: one raw page wired into the embedder word (ctx-112)
// when the heap is constructed. No process needs page-allocation authority.
//   +0 root-slot bitmap (bits 0, 1 = the cleaner-kind arrays), +8 kind count, +16 gc threshold,
//   +24 live off-heap pressure, +32 last observed collection count,
//   +40 pressure at last collection, +48 idle disabled, +56 idle collections,
//   +64 measured explicit collections, +72 max measured ticks, +80 total ticks,
//   +88 policy override enabled, +96 last live bytes, +104 pressure collections,
//   +112 adaptive budget, +120 observed shared memory-pressure epoch,
//   +128..1151 last 128 explicit pause ticks.
//   +2040 argument, +2048..3615 isolated context for synchronous scalar boxes.
// Only explicit collections can be timed here; allocation-triggered collections
// need a runtime collector hook. The heap window is fixed and must not be moved.
let rtHeapBlock () : int64 = Raw.ctxRead64 rtHostEmbedder

// Cleaner kinds (see "cleaners"): release functions in root slot 0, adopt functions in slot 1,
// count in the heap block.
let rtKindCount () : int = int (Raw.rd64 (rtHeapBlock () + 8L))
let rtKindRels () : (int64 -> unit)[] = if rtKindCount () = 0 then [||] else Raw.rootGet 0L
let rtKindAdps () : (int64 -> Pid -> unit)[] = if rtKindCount () = 0 then [||] else Raw.rootGet 1L
/// In a new heap, before its entry: the parent's kinds (copied with the entry) at the same indices.
let rtInstallKinds (rels: (int64 -> unit)[]) (adps: (int64 -> Pid -> unit)[]) (n: int) : unit =
    if n > 0 then
        Raw.rootSet 0L rels
        Raw.rootSet 1L adps
        Raw.wr64 (rtHeapBlock () + 8L) (int64 n)
/// In the parent, after the copy into ctx: adopt every cleaner entry the copy gave the child.
let rtAdoptAll (ctx: int64) (child: Pid) : unit =
    let n = int (Raw.rd64 (rtHeapBlock () + 8L))
    if n > 0 then
        let adps : (int64 -> Pid -> unit)[] = Raw.rootGet 1L
        let table = Raw.rd64 (ctx + int64 rtHostCleanerBase)
        let count = Raw.rd64 (ctx + int64 rtHostCleanerCount)
        let mutable i = 0L
        while i < count do
            let cookie = Raw.rd64 (table + i * 16L + 8L)
            let kind = int (cookie >>> 48)
            if kind < n then adps.[kind] (cookie &&& 0xFFFFFFFFFFFFL) child
            i <- i + 1L

// Pop before calling release: it may allocate and trigger another collection.
let rtReleaseCookie (cookie: int64) =
    let kind = int (cookie >>> 48)
    if kind >= rtKindCount () then failwith "rt: unknown cleaner kind"
    let rels : (int64 -> unit)[] = Raw.rootGet 0L
    rels.[kind] (cookie &&& 0xFFFFFFFFFFFFL)

let cleanersDrain () : int =
    let fired = Raw.ctxRead64 rtHostFiredBase
    let mutable n = 0
    while Raw.ctxRead64 rtHostFiredCount > 0L do
        let last = Raw.ctxRead64 rtHostFiredCount - 1L
        let cookie = Raw.rd64 (fired + last * 8L)
        Raw.ctxWrite64 rtHostFiredCount last
        rtReleaseCookie cookie
        n <- n + 1
    n

// A dying heap has no survivors, even objects pinned by its own roots.
let rtExitCleaners () =
    cleanersDrain () |> ignore
    while Raw.ctxRead64 rtHostCleanerCount > 0L do
        let last = Raw.ctxRead64 rtHostCleanerCount - 1L
        let cookie = Raw.rd64 (Raw.ctxRead64 rtHostCleanerBase + last * 16L + 8L)
        Raw.ctxWrite64 rtHostCleanerCount last
        rtReleaseCookie cookie
        cleanersDrain () |> ignore

// Proc table: +0 lock, +8 serial, +12 admission tie-break cursor,
// +16 allocation authority, +64 + cpu*8 current pid per CPU,
// +192 + cpu*4 admitted slots (including pending reservations),
// +256 + pid*96 records: +0 state, +8 ctx, +16 save area (SP, FP, RBX), +40 stack floor (the
// guard page is the page below it), +48 stack pages incl. the guard, +56 window base, +64 window pages, +72 cpu,
// +80 name (15 bytes + 0).
let rtProcFree = 0L
let rtProcReady = 1L
let rtProcRunning = 2L
let rtProcDead = 3L
let rtProcReserved = 4L
let rtProcExiting = 5L
let rtProcYielding = 6L
// The BSP adds APs in index order only after each has checked in.
let mutable rtOnlineCpus = 1
let rtProcRecBytes = 96L
let mutable rtProcArea = 0L
let rtProcAreaGet () : int64 = rtProcArea
let private rtPagePool area = pagePoolLoad (kAdd area 16<bytes>)
// The emergency stack must not close over the managed PagePool module value.
let rtFreePageSnapshot () = pagePoolFreeCount (rtPagePool (kptrOf (rtProcAreaGet ())))
let rtProcRec (pid: int) : int64 = rtProcAreaGet () + 256L + int64 pid * rtProcRecBytes
let rtCurPidAddr (cpu: int) : int64 = rtProcAreaGet () + 64L + int64 cpu * 8L
let rtConsoleInit () =
    let pool = rtPagePool (kptrOf (rtProcAreaGet ()))
    let bufs = pagePoolAllocK pool (putcLinePages * 1<pages>) 1<pages>
    if bufs = kptrNull then kernelPanic "no console buffers"
    putcLineInit (kptrOf (rtCurPidAddr 0)) bufs
    putcCpuIndices <- kAdd (rtAreaGet ()) 256<bytes>
    // Boot CPU, after procInit: its IDT is loaded and it holds index 0.
    rtPanicPeerSet 0 true
    // The native boot ABI fixes the vCPU count at +0xB8 (bootNativeFault) and has
    // no AP path. A CPU count of one alone proves nothing: firmware boots also
    // have one registered here, before their APs start.
    let a = rtAreaGet ()
    if bootNative () && rtBootRd 0xB8L = 1L && kRd64 a 8<bytes> = 1L then
        kWr32 a 32<bytes> (kRd8 a 512<bytes> + 1)
/// Scheduler view (proc.fs): a pid that switchFromIdle may run.
let rtProcRunnable (pid: Pid) : bool =
    let p = int pid
    p > 0 && p < rtMaxPids && Raw.rd64 (rtProcRec p) = rtProcReady
let rtProcCpu (pid: Pid) : int = int (Raw.rd64 (rtProcRec (int pid) + 72L))

/// Published only by the assigned scheduler during the switch sequence.
let rtProcMarkRunning (pid: Pid) = Raw.wr64 (rtProcRec (int pid)) rtProcRunning

// OS proc block: IPC occupies 0..47, the sync guard is at 48 (56 is free), the
// wait cell starts at 64, and scheduler accounting occupies 128..191, and IPC
// budgets start at 192. Spawn clears all of it on slot reuse.
// The wait cell is full: +0 wait word, +8 deadline, +16 timer link, +24 doorbell,
// +32 source mask, +40 source batch, +48 log-viewer link, +56 log position.
let private waitCellOf (block: KPtr) = kAdd block 64<bytes>
let rtWaitCell (pid: Pid) = waitCellOf (procBlockOf pid)
/// Sync guard, relative to the wait cell. Nonzero while syncUntil publishes,
/// arms, queues or withdraws a wait: a preemption there would park the process
/// as SLEEPING before anything can wake it, or leave a stale timer-queue
/// cursor. Only the owning process writes it. It defers preemption polls of
/// this process alone; deliberate yields and interrupts are unaffected.
let rtSyncGuardOff = -16<bytes>
let rtWaitDeadline (cell: KPtr) = kRdDeadline cell 8<bytes>
let rtWaitSetDeadline (cell: KPtr) (expires: Deadline) =
    let offset = 8<bytes>
    kWrDeadline cell offset expires

// Sole writer after publication: the owning scheduler. The same CPU sequence
// covers its own counters and the current proc's counters, so readers don't
// contend on a global lock at a switch. x86 preserves the order of these
// aligned loads/stores. A reader must not run from interrupt context.
[<Struct; RawOverlay>]
type private SchedCpuState =
    { mutable Seq: int64
      mutable Since: int64<tsc>
      mutable RunSince: int64<tsc>
      mutable Busy: int64<tsc>
      mutable Slices: int64
      mutable SliceUs: int64<us>
      mutable SyncRun: int64 }

[<Struct; RawOverlay>]
type private SchedProcState =
    { mutable ReadySince: int64<tsc>
      mutable RunTotal: int64<tsc>
      mutable RunMax: int64<tsc>
      mutable Slices: int64
      mutable ReadySamples: int64
      mutable ReadyTotal: int64<tsc>
      mutable ReadyMax: int64<tsc>
      mutable SliceUs: int64<us> }

let private schedCpuState (block: KPtr) = overlay<SchedCpuState> (kAdd block 64<bytes>)
let private schedProcState (block: KPtr) = overlay<SchedProcState> (kAdd block 128<bytes>)

let rtTimerQueueHead (cpu: int) = kAdd (perCpuBlock cpu) 128<bytes>

// One bit per published process, never for an unfinished reservation.
// Writers serialize on the slot lock. A set bit is stable for the owning
// scheduler: only it can retire that process, and there is no migration.
let internal rtResidents cpu = kAdd (perCpuBlock cpu) 136<bytes>

let private rtSetResident cpu pid live =
    let map = rtResidents cpu
    let off = (pid >>> 6) * 8<bytes>
    let mask = 1L <<< (pid &&& 63)
    let old = kRd64 map off
    kWr64 map off (if live then old ||| mask else old &&& ~~~mask)

// Per CPU: +232 doorbell (0 active, 1 work published, 2 armed),
// +240 xAPIC destination. Wait-cell +24 points here for the whole lifetime
// of a published slot. These CPU blocks never move or get reclaimed.
let internal rtIdleDoorbell cpu = kAdd (perCpuBlock cpu) 232<bytes>

// Install before starting APs. F0 is outside the allocatable range and
// matches the fixed IPI in stubSignalTemplate. No dispatch in the ISR.
let internal rtEnableIdleWake () =
    let area = rtAreaGet ()
    isrWakeStub 0xF0<vector> (kAdd area 64<bytes>)
    // Boot may already have composed workers. There is still just one CPU
    // here, and no scheduler can retire a slot while we bind it.
    for p in 1 .. rtMaxPids - 1 do
        let pid = p * 1<pid>
        if rtProcRunnable pid then
            kWrPtr (rtWaitCell pid) 24<bytes> (rtIdleDoorbell (rtProcCpu pid))
    kWr8 area 24<bytes> 1

let internal rtWakeIdleCpu cpu =
    if kRd8 (rtAreaGet ()) 24<bytes> <> 0 then notifyIdleCpu (rtIdleDoorbell cpu)

// The ISR still uses 3 -> 1. Ring wakes publish the timestamp and the
// signal in one aligned store so the scheduler never pairs a new wake with
// a previous timestamp. Reserve words 0..3 for the original wait protocol.
let internal rtSignalWaiter (pid: int) =
    let cell = rtWaitCell (pid * 1<pid>)
    if kRd64 cell 0<bytes> = 3L then
        kWr64 cell 0<bytes> (int64 (cycles ()) ||| 4L)
        wakeWaiterCpu cell

[<NoPreempt>]
let selfPid () : Pid = int (Raw.rd64 (rtCurPidAddr (cpuIndex ()))) * 1<pid>

// Single-shot subscriber sets live outside the reusable process slots.
// The producer serializes generation increments; a waiter always rechecks
// the condition after arming. No subscriber scan on an uncontended release.
let internal rtWatchBytes = 16<bytes> + ((rtMaxPids + 63) / 64) * 8<bytes>
let internal rtWatchSet index =
    kAdd (rtAreaGet ()) (procBlocksOffset + rtMaxPids * procBlockBytes + index * rtWatchBytes)
let internal rtWatchArm watchers armed =
    let pid = int (selfPid ())
    let off = 16<bytes> + (pid >>> 6) * 8<bytes>
    let bit = 1L <<< (pid &&& 63)
    spinLockK watchers
    let old = kRd64 watchers off
    kWr64 watchers off (if armed then old ||| bit else old &&& ~~~bit)
    spinUnlockK watchers

let internal rtWatchWakePublished watchers =
    let map = kAdd watchers 16<bytes>
    if bitmapNextSet map 0 rtMaxPids < rtMaxPids then
        spinLockK watchers
        let mutable p = bitmapNextSet map 1 rtMaxPids
        while p < rtMaxPids do
            rtSignalWaiter p
            p <- bitmapNextSet map (p + 1) rtMaxPids
        kZero map (rtWatchBytes - 16<bytes>)
        spinUnlockK watchers

let internal rtWatchWake watchers =
    // Pair publication with the arm-side lock before the empty fast path.
    cpuMfence ()
    rtWatchWakePublished watchers

let internal rtWatchGeneration index = kRd64 (rtWatchSet index) 8<bytes>
let internal rtWatchChanged index =
    let row = rtWatchSet index
    kWr64 row 8<bytes> (kRd64 row 8<bytes> + 1L)
    rtWatchWake row

// A diagnostic can request a one-shot notification on its next park.
// Use the retirement row: its epoch otherwise has no producer. The wait
// state alone isn't proof of blocking until the scheduler owns the stack.
let internal rtNotifyOnPark () =
    kWr64 (rtWatchSet (int (selfPid ()))) 8<bytes> -1L

let private rtReadyAge block wait since at =
    if wait = 0L || wait = 2L then max 0L<tsc> (at - since)
    else
        let overdue = deadlineOverdueCycles (rtWaitDeadline (waitCellOf block)) at
        if wait = 1L || wait = 3L then overdue
        else max overdue (max 0L<tsc> (at - wait * 1L<tsc>))

/// Explicit checkpoints and every eighth ready poll also service overdue
/// local deadlines. A long slice must not delay a short timer, but waking
/// from a block should not itself force an immediate second switch.
let rtCheckpointDue (readySync: bool) =
    let cpu = cpuIndex ()
    let mutable c = schedCpuState (perCpuBlock cpu)
    if c.SliceUs = 0L<us> then false // idle context
    else
        if readySync then c.SyncRun <- c.SyncRun + 1L
        let at = cycles ()
        if c.SyncRun >= 64L || at - c.RunSince >= (int64 c.SliceUs * lyrTimeRate ()) * 1L<tsc> then true
        elif readySync && c.SyncRun &&& 7L <> 0L then false
        else
            let first = kRd32 (rtTimerQueueHead cpu) 0<bytes>
            first <> 0 && deadlineOverdueCycles (rtWaitDeadline (rtWaitCell (first * 1<pid>))) at >= 0L<tsc>

/// Begin measuring capacity even if no proc is runnable yet.
let rtSchedStart (cpu: int) =
    kWr32 (rtIdleDoorbell cpu) 8<bytes> (rtLapicId () <<< 24)
    let mutable c = schedCpuState (perCpuBlock cpu)
    if c.Since = 0L<tsc> then c.Since <- cycles ()

// Counts include one kernel-owned metadata/guard page beyond the requested bytes.
let private rtPagesWithExtra (bytes: int64<bytes>) : int<pages> =
    if bytes <= 0L<bytes> || int64 bytes > int64 (maxPages - 1) * pageSizeL then 0<pages>
    else (int ((int64 bytes + pageSizeL - 1L) / pageSizeL) + 1) * 1<pages>

let private rtFreePages pool (first: int64) count =
    if not (pagePoolFreeK pool (kptrOf first) count) then kernelPanic "[RT] invalid page release"

let private rtReleaseHeap pool (win: int64) =
    if not (pageHeapRelease pool (kptrOf win)) then kernelPanic "[RT] invalid heap release"

// Only after switching off the process stack. Needs interrupts (shootdown).
let private rtFreeHeap pool r =
    let win = Raw.rd64 (r + 56L)
    if win <> 0L then
        rtReleaseHeap pool win
        Raw.wr64 (r + 56L) 0L

// Only after switching off the process stack and restoring its guard.
let private rtFreeWindow pool r =
    rtFreePages pool (Raw.rd64 (r + 40L) - pageSizeL) (int (Raw.rd64 (r + 48L)) * 1<pages>)
    rtFreeHeap pool r
    kZero (kptrOf r) (int rtProcRecBytes * 1<bytes>)

let private rtRestoreGuard r =
    pageStackUnguard (paddrOfKva (kptrOf (Raw.rd64 (r + 40L) - pageSizeL)))

// Detach dead process windows under rtLock, then run guard unguard/shootdown
// and page/heap frees outside rtLock so rtLock is never held across TLB shootdowns.
let private rtReapDeadFrom area pool =
    let mutable reaped = false
    let mutable pid = 1
    while pid < rtMaxPids do
        rtLock area
        let r = rtProcRec pid
        if Raw.rd64 r = rtProcDead then
            let guardBase = Raw.rd64 (r + 40L) - pageSizeL
            let stackPages = int (Raw.rd64 (r + 48L)) * 1<pages>
            let win = Raw.rd64 (r + 56L)
            Raw.wr64 (r + 8L) 0L
            Raw.wr64 (r + 56L) 0L
            Raw.wr64 r rtProcReserved
            rtUnlock area
            pageStackUnguard (paddrOfKva (kptrOf guardBase))
            rtFreePages pool guardBase stackPages
            if win <> 0L then rtReleaseHeap pool win
            rtLock area
            kZero (kptrOf r) (int rtProcRecBytes * 1<bytes>)
            rtUnlock area
            reaped <- true
        else
            rtUnlock area
        pid <- pid + 1
    reaped

/// Reclaim all retired stacks without waiting for a new spawn to reuse each slot.
let rtReapDead () =
    let area = kptrOf (rtProcAreaGet ())
    rtReapDeadFrom area (rtPagePool area) |> ignore

// Try the fast path first. A failed contiguous allocation can mean either
// exhausted memory or fragmentation; teardown may restore a usable run.
let private rtPagesTry area pool count =
    let first = pagePoolAllocK pool count 1<pages>
    if first = kptrNull && count > 0<pages> && rtReapDeadFrom area pool then
        pagePoolAllocK pool count 1<pages>
    else first

// Image growth must not shrink small workers' semispaces or prevent
// them from starting. Keep invalid sizes invalid before adding.
let private rtHeapWindow (hs: HeapSize) =
    let bytes = int64 hs.WindowBytes
    if bytes <= 0L || bytes > int64 (maxPages - 1) * pageSizeL then hs
    else
        let literals = Raw.ctxRead64 rtHostPermEnd - Raw.ctxRead64 rtHostPermStart
        heapSizeWith ((bytes + literals) * 1L<bytes>) hs.Cleaners hs.Roots

// Lay out an owned window; the last page is the per-heap rt state.
let private rtWindowInit win (hs: HeapSize) (hpages: int<pages>) =
    let permSrc = Raw.ctxRead64 rtHostPermStart
    let permBytes = Raw.ctxRead64 rtHostPermEnd - permSrc
    let ctx = Raw.heapWindowInit win (int64 hs.WindowBytes) permSrc permBytes (int64 hs.Cleaners) (int64 hs.Roots)
    let meta = win + (int64 hpages - 1L) * pageSizeL
    kZero (kptrOf meta) (pageSize * 1<bytes>)
    Raw.wr64 (meta + 120L) (rtGcPressureEpoch ())
    Raw.wr64 (ctx + int64 rtHostEmbedder) meta
    Raw.wr64 (ctx + int64 rtHostBootInfo) (Raw.ctxRead64 rtHostBootInfo)
    ctx

// A process may always commit up to 1 MiB + literals + 1 page, capped to its
// actual window size `hpages` so tiny 64-256 KiB processes never force a 1 MiB
// commit floor. A larger window grows while free frames last.
let private rtHeapGuarantee () =
    bytesToPagesCeil ((1048576L + Raw.ctxRead64 rtHostPermEnd - Raw.ctxRead64 rtHostPermStart) * 1L<bytes>) + 1<pages>

let private rtHeapGuaranteeFor (hpages: int<pages>) =
    min hpages (rtHeapGuarantee ())

let private rtHeapReserve area pool (count: int<pages>) (guaranteed: int<pages>) =
    let first = pageHeapReserve pool count guaranteed
    if first = kptrNull && count > 0<pages> && rtReapDeadFrom area pool then
        pageHeapReserve pool count guaranteed
    else first

// A virtual heap window and a physically contiguous stack.
let private rtWindowNew area pool (hs: HeapSize) hpages spages =
    let stack = int64 (rtPagesTry area pool spages)
    let win = if stack = 0L then 0L else int64 (rtHeapReserve area pool hpages (rtHeapGuaranteeFor hpages))
    if win = 0L then
        if stack <> 0L then rtFreePages pool stack spages
        struct (0L, 0L, 0L)
    else struct (rtWindowInit win hs hpages, win, stack)

// Give back the idle semispace of a heap beyond its first `keep` bytes. The
// collector left nothing there. Keep a little slack on large heaps so that a
// process near its budget does not interrupt every CPU after each collection;
// on tiny heaps (<= 256 KiB semispace) unmap the entire idle half cleanly.
// On no-MMU staggered heaps YoungTo is 0 between collections (no-op).
let private rtHeapTrim pool ctx (keep: int64) =
    let idle = Raw.rd64 (ctx + int64 rtCtxYoungTo)
    if idle <> 0L then
        let youngSize = Raw.rd64 (ctx + int64 rtCtxYoungSize)
        let first = pageAlignUp (idle + keep)
        let count = (pageAlignDown (idle + youngSize) - first) / pageSizeL
        if count > 0L then
            let slack = if youngSize <= 262144L then 0<pages> else 32<pages>
            pageHeapDecommit pool (kptrOf first) (int count * 1<pages>) slack |> ignore

/// ArchHeap seam: read the effective heap base (R14) of context `ctx`.
/// Preserves the exact MMU fast path (`ctx + rtCtxBytes`) when `Context.HeapBase`
/// equals `ctx + rtCtxBytes` or is unset, while supporting decoupled `HeapBase`
/// (shared low ArenaBase / XIP Flash) on no-MMU targets with zero virtual dispatch.
let rtHeapBaseOf (ctx: int64) : int64 =
    let hb = Raw.rd64 (ctx + int64 rtCtxHeapBase)
    if hb <> 0L then hb else ctx + rtCtxBytes

/// ArchHeap seam: install optional native-ABI collector hooks on `ctx`
/// (0L = no-op on MMU hosts, zero overhead when unused).
let rtSetGcHooks (ctx: int64) (acquireHook: int64) (releaseHook: int64) : unit =
    Raw.wr64 (ctx + int64 rtHostGcAcquireHook) acquireHook
    Raw.wr64 (ctx + int64 rtHostGcReleaseHook) releaseHook

// Spawn copy; 0 when it does not fit or memory is short. The runtime clears a
// forwarding table as large as half the destination's idle semispace. Bound it
// by what this heap can hold (at least 8 bytes per object, so it cannot fill), or
// a large reservation would be committed just to start. Guarantee everything
// the copy can touch, so that it cannot run out of memory in a page fault.
let private rtCopyRoot pool (run: unit -> unit) win ctx hpages slots =
    // A native call writes the allocation pointer back to the context.
    irqRestore (irqSaveDisable ())
    let used = Raw.ctxRead64 rtCtxAllocPtr - Raw.ctxRead64 rtCtxYoungFrom + 4096L
    let extra = bytesToPagesCeil (3L * used * 1L<bytes>) + 2<pages>
    let baseGuar = rtHeapGuaranteeFor hpages
    if not (pageHeapGuarantee pool win (min hpages (baseGuar + extra))) then 0L
    else
        let sizeAt = ctx + int64 rtCtxYoungSize
        let size = Raw.rd64 sizeAt
        Raw.wr64 sizeAt (min size (2L * used + 32L))
        let cref = Raw.copyGraph run ctx slots
        Raw.wr64 sizeAt size
        if cref <> 0L then
            let trimKeep = if size <= 262144L then 0L else 65536L
            rtHeapTrim pool ctx trimKeep
        pageHeapGuarantee pool win baseGuar |> ignore
        cref

/// A virtual window for a separately linked managed image (rt_heap.fs).
let internal rtHeapWindowAlloc (count: int<pages>) (guaranteed: int<pages>) : KPtr =
    let area = kptrOf (rtProcAreaGet ())
    rtHeapReserve area (rtPagePool area) count guaranteed
let internal rtHeapWindowFree (window: KPtr) =
    rtReleaseHeap (rtPagePool (kptrOf (rtProcAreaGet ()))) (int64 window)

let private rtGuardTry area pool stack =
    let guard = paddrOfKva (kptrOf stack)
    pageTryStackGuard pool guard ||
    (rtReapDeadFrom area pool && pageTryStackGuard pool guard)

[<Measure>] type procidentity
type ProcIdentity = int64<procidentity>

let procIdentityOf (pid: Pid) (serial: int) : ProcIdentity =
    ((int64 serial <<< 32) ||| int64 pid) * 1L<procidentity>

let procIdentityPid (identity: ProcIdentity) : Pid =
    int (int64 identity &&& 0xFFFFFFFFL) * 1<pid>

/// A tracked spawn has retired only after the scheduler leaves its stack and
/// publishes DEAD. FREE/RESERVED or a different serial imply prior retirement.
let rtProcRetired (identity: ProcIdentity) =
    let p = int (procIdentityPid identity)
    let serial = int64 identity >>> 32
    if serial <= 0L || p <= 0 || p >= rtMaxPids then false
    else
        let a = kptrOf (rtProcAreaGet ())
        rtLock a
        let state = Raw.rd64 (rtProcRec p)
        // Capabilities are invalidated before the scheduler's sweep finishes.
        // Compare the retained serial, not IPC liveness. The slot lock prevents
        // reuse between sampling the state and checking that serial.
        let retired =
            state = rtProcDead || state = rtProcFree ||
            (if state = rtProcReserved then ipcSerialOfPid p <> int serial
             else (overlay<IpcProc> (ipcProcOf p)).Serial <> serial)
        rtUnlock a
        retired

/// Placement is a scheduling policy for a new proc, not authority over an
/// existing proc or exclusive use of a CPU. Indices are logical, not APIC IDs.
[<Measure>] type cpuplacement
type CpuPlacement = int<cpuplacement>

let cpuPinned (cpu: int) : CpuPlacement =
    (if cpu >= 0 && cpu < rtMaxCpus then 1 <<< cpu else 0) * 1<cpuplacement>

let cpuPlacementAny : CpuPlacement = ((1 <<< rtMaxCpus) - 1) * 1<cpuplacement>
let cpuPlacementOr (a: CpuPlacement) (b: CpuPlacement) : CpuPlacement =
    (int a ||| int b) * 1<cpuplacement>

let private rtLegacyPlacement (cpu: int) = if cpu = -1 then cpuPlacementAny else cpuPinned cpu
let private rtDefaultSlice = 2000L<us>
let procMaxSlice = 1000000L<us>

let private rtAdmissionOff (cpu: int) = (192 + cpu * 4) * 1<bytes>

/// Count admitted slots, including sleeping processes and unfinished spawns,
/// not a momentary idle sample. Ties rotate; there is no live migration.
let private rtAdmissionTarget (area: KPtr) (online: int) (placement: CpuPlacement) =
    let allowed = int placement
    let mutable target = -1
    let mutable fewest = rtMaxPids
    let mutable left = online
    let mutable cpu = kRd32 area 12<bytes> % online
    while left > 0 && fewest > 0 do
        if allowed &&& (1 <<< cpu) <> 0 then
            let load = kRd32 area (rtAdmissionOff cpu)
            if load < fewest then
                target <- cpu
                fewest <- load
        cpu <- if cpu + 1 = online then 0 else cpu + 1
        left <- left - 1
    target

// Slot lock held. Releasing admission on the transition to DEAD (not when
// its memory happens to be reaped) prevents exited procs distorting placement.
let private rtReleaseAdmission (area: KPtr) (r: int64) (state: int64) =
    let off = rtAdmissionOff (int (Raw.rd64 (r + 72L)))
    kWr32 area off (kRd32 area off - 1)
    Raw.wr64 r state

// The effective heap (default and literals applied) and the page counts of the
// heap window and stack. A count is 0 when its size is invalid.
let private rtSpawnSizes (hs: HeapSize) (stackBytes: int64<bytes>) =
    let hs = if hs.WindowBytes = 0L<bytes> then heapSizeWith 1048576L<bytes> hs.Cleaners hs.Roots else hs
    let hs = rtHeapWindow hs
    let hpages = rtPagesWithExtra hs.WindowBytes
    let spages = rtPagesWithExtra (rtStackBytesOr stackBytes)
    struct (hs, hpages, spages)

/// The most pages a spawn with these sizes can hold: the full heap window, its
/// page tables and the stack. 0 when either size is invalid. Each count is at
/// most maxPages (about 2^20), so the int sum cannot overflow.
let internal rtSpawnPageCost (hs: HeapSize) (stackBytes: int64<bytes>) : int =
    let struct (_, hpages, spages) = rtSpawnSizes hs stackBytes
    if hpages <= 0<pages> || spages <= 0<pages> then 0
    else pageHeapWindowCost hpages + int spages

/// Reserve placement and identity before wiring. READY commits the root;
/// failure must undo admission as well as any pre-dispatch endpoint moves.
let private rtSpawn (name: string) (placement: CpuPlacement) (slice: int64<us>) (hs: HeapSize) (stackBytes: int64<bytes>) (slots: int64)
                    (makeRun: ProcIdentity -> (unit -> unit) option) (abort: ProcIdentity -> unit) : ProcIdentity =
    let struct (hs, hpages, spages) = rtSpawnSizes hs stackBytes
    let a = kptrOf (rtProcAreaGet ())
    let pool = rtPagePool a
    // Reap dead slots outside rtLock before searching for a free PID.
    rtReapDeadFrom a pool |> ignore
    rtLock a
    let mutable pid = 0
    let mutable i = 1
    let mutable serial = 0
    let online = rtOnlineCpus
    let target = rtAdmissionTarget a online placement
    while hpages > 0<pages> && spages > 0<pages> && target >= 0 && pid = 0 && i < rtMaxPids do
        let r = rtProcRec i
        if Raw.rd64 r = rtProcFree then
            pid <- i
            // Reserve the affinity and capability identity together with the slot.
            serial <- kRd32 a 8<bytes> + 1
            if serial <= 0 then
                rtUnlock a
                failwith "rt: exhausted process serials"
            kWr32 a 8<bytes> serial
            let off = rtAdmissionOff target
            kWr32 a off (kRd32 a off + 1)
            kWr32 a 12<bytes> ((target + 1) % online)
            Raw.wr64 (r + 72L) (int64 target)
            Raw.wr64 r rtProcReserved
        i <- i + 1
    rtUnlock a
    if pid = 0 then
        if baseRaw <> kptrNull then
            logEvent 4 101
            putS "[PROC] admission failed name="; putS name; putS " target="; putd target; nl ()
        0L<procidentity>
    else
        let r = rtProcRec pid
        let struct (ctx, win, stack) = rtWindowNew a pool hs hpages spages
        let identity = procIdentityOf (pid * 1<pid>) serial
        let cref =
            if stack = 0L then 0L
            else
                rtProcBlockReset (pid * 1<pid>)
                if kRd8 (rtAreaGet ()) 24<bytes> <> 0 then
                    kWrPtr (rtWaitCell (pid * 1<pid>)) 24<bytes> (rtIdleDoorbell target)
                ipcSetProcSerial pid serial
                match makeRun identity with
                | Some run -> rtCopyRoot pool run (kptrOf win) ctx hpages slots
                | None -> 0L
        if cref = 0L || not (rtGuardTry a pool stack) then
            if stack <> 0L then
                abort identity
                ipcClearProc pid
                rtFreePages pool stack spages
                rtReleaseHeap pool win
            rtLock a
            rtReleaseAdmission a r rtProcFree
            rtUnlock a
            if baseRaw <> kptrNull then
                logEvent 4 102
                putS "[PROC] start failed name="; putS name
                putS (if stack = 0L then " memory" elif cref = 0L then " wiring/root copy" else " stack guard")
                putS " free-pages="; putd (pagePoolFreeCount pool); nl ()
            0L<procidentity>
        else
            Raw.wr64 (r + 8L) ctx
            Raw.wr64 (r + 40L) (stack + 4096L)
            Raw.wr64 (r + 48L) (int64 spages)
            Raw.wr64 (r + 56L) win
            Raw.wr64 (r + 64L) (int64 hpages)
            let nlen = min 15 (int (strByteLen name))
            for i in 0 .. 15 do Raw.wr8 (r + 80L + int64 i) (if i < nlen then strByteAt name i else 0)
            rtStackPrepare (r + 16L) (stack + 4096L) ((int64 spages - 1L) * pageSizeL) ctx cref
            rtAdoptAll ctx (pid * 1<pid>)
            let mutable stats = schedProcState (procBlockOf (pid * 1<pid>))
            stats.SliceUs <- slice
            if baseRaw <> kptrNull then
                logEvent 2 103
                putS "[PROC] start pid="; putd pid; putS " name="; putS name; putS " cpu="; putd target; nl ()
            rtLock a
            stats.ReadySince <- cycles ()
            Raw.wr64 r rtProcReady
            rtSetResident target pid true
            rtUnlock a
            rtWakeIdleCpu target
            // A remote child may already have exited when the caller resumes.
            identity

/// Before BSP enters dispatch, move an unstarted READY process by name from CPU 0 to an online AP.
let rtMigrateReady (name: string) (target: int) : unit =
    if target > 0 && target < rtOnlineCpus then
        let a = kptrOf (rtProcAreaGet ())
        let nlen = min 15 (int (strByteLen name))
        rtLock a
        let mutable i = 1
        while i < rtMaxPids do
            let r = rtProcRec i
            if Raw.rd64 r = rtProcReady && Raw.rd64 (r + 72L) = 0L then
                let mutable eq = true
                let mutable j = 0
                while eq && j < nlen do
                    if Raw.rd8 (r + 80L + int64 j) <> strByteAt name j then eq <- false
                    j <- j + 1
                if eq && (nlen = 15 || Raw.rd8 (r + 80L + int64 nlen) = 0) then
                    let oldOff = rtAdmissionOff 0
                    let newOff = rtAdmissionOff target
                    kWr32 a oldOff (kRd32 a oldOff - 1)
                    kWr32 a newOff (kRd32 a newOff + 1)
                    rtSetResident 0 i false
                    Raw.wr64 (r + 72L) (int64 target)
                    if kRd8 (rtAreaGet ()) 24<bytes> <> 0 then
                        kWrPtr (rtWaitCell (i * 1<pid>)) 24<bytes> (rtIdleDoorbell target)
                    rtSetResident target i true
                    if baseRaw <> kptrNull then
                        putS "[SMP] pinned pid="; putd i; putS " name="; putS name; putS " -> cpu="; putd target; nl ()
                    rtWakeIdleCpu target
            i <- i + 1
        rtUnlock a

// ============================================================================
// processes
// ============================================================================
/// From a proc to its CPU's idle context (the scheduler), checking the proc's stack canary.
[<NoPreempt>]
let switchToIdle () : unit =
    let cpu = cpuIndex ()
    let pid = int (Raw.rd64 (rtCurPidAddr cpu))
    let r = rtProcRec pid
    rtStackCanaryCheck (kptrOf (Raw.rd64 (r + 40L))) (pid * 1<pid>)
    let blk = int64 (perCpuBlock cpu)
    Raw.processSwitch (r + 16L) (blk + 8L) (Raw.rd64 blk)
[<NoPreempt>]
let yieldProc () : unit =
    let r = rtProcRec (int (selfPid ()))
    Raw.wr64 r rtProcYielding
    switchToIdle ()
let exitProc () : 'a =
    rtExitCleaners ()
    let r = rtProcRec (int (selfPid ()))
    Raw.wr64 r rtProcExiting
    switchToIdle ()
    failwith "exitProc returned"
/// spawn copies `fun () -> entry (); exitProc ()` (and the entry's module slot set only) into
/// the new heap, with the parent's cleaner kinds; cleaner-owned objects in the copy are adopted
/// (rtAdoptAll) before the child first runs. name is advisory; cpu is the affinity (rtProcCpu) the scheduler honours.
/// Pid 0 when no pid slot, window, copy room or stack.
/// Safe-point preemption handler invoked from rbt-compiler's __rbt_preempt_poll
/// slow path via rt_closure_entry on the running managed process's own heap.
/// Defers if a spinlock is held, the process is inside syncUntil's wait
/// transition (rtSyncGuardOff), or local interrupts are disabled.
[<NoPreempt>]
let rtPreemptSafePoint () : unit =
    let cpu = cpuIndex ()
    let blk = perCpuBlock cpu
    // Address the wait cell directly: rtWaitCell's helpers can poll themselves.
    let pid = int (Raw.rd64 (rtCurPidAddr cpu))
    let cell = kAdd rtArea (procBlocksOffset + pid * procBlockBytes + 64<bytes>)
    if kRd64 blk rtPreemptSpinDepthOff <> 0L || kRd64 cell rtSyncGuardOff <> 0L then
        // PreemptPending was cleared by the stub prefix before entering rt_closure_entry;
        // restore it so the next safe point after the lock or guard is released yields.
        Raw.ctxWrite64 (int rtPreemptPendingOff) 1L
    else
        let enabled = irqSaveDisable ()
        irqRestore enabled
        if enabled then
            kWr64 blk rtPreemptCountOff (kRd64 blk rtPreemptCountOff + 1L)
            yieldProc ()
        else
            Raw.ctxWrite64 (int rtPreemptPendingOff) 1L

let private rtInstallPreempt () : unit =
    if Raw.ctxRead64 rtHostRootCount > 2L then
        Raw.rootSet 2L (rtPreemptSafePoint : unit -> unit)

let spawnProc (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) ([<HeapEntry>] entry: ProcEntry) : Pid =
    let slots = Raw.heapEntrySlots entry
    let n = rtKindCount ()
    let rels = rtKindRels ()
    let adps = rtKindAdps ()
    rtSpawn name (rtLegacyPlacement cpu) rtDefaultSlice hs stackBytes slots (fun _ ->
        Some (fun () ->
            rtInstallKinds rels adps n
            rtInstallPreempt ()
            let block = ipcProcOf (int (selfPid ()))
            Raw.wr64 (rtHeapBlock () + 24L) (kRd64 block 96<bytes>)
            entry ()
            exitProc ())) ignore
    |> procIdentityPid

let internal spawnPlacedWithWiring (name: string) (placement: CpuPlacement) (slice: int64<us>) (hs: HeapSize) (stackBytes: int64<bytes>)
                             (wire: ProcIdentity -> 'R option) ([<HeapEntry>] entry: 'R -> unit)
                             (abort: ProcIdentity -> unit) : ProcIdentity =
    let slots = Raw.heapEntrySlots entry
    let n = rtKindCount ()
    let rels = rtKindRels ()
    let adps = rtKindAdps ()
    rtSpawn name placement slice hs stackBytes slots (fun identity ->
        match wire identity with
        | None -> None
        | Some root ->
            Some (fun () ->
                rtInstallKinds rels adps n
                rtInstallPreempt ()
                let block = ipcProcOf (int (selfPid ()))
                Raw.wr64 (rtHeapBlock () + 24L) (kRd64 block 96<bytes>)
                entry root
                exitProc ())) abort

let internal spawnWithWiring name cpu hs stackBytes (wire: ProcIdentity -> 'R option)
                             ([<HeapEntry>] entry: 'R -> unit) abort =
    spawnPlacedWithWiring name (rtLegacyPlacement cpu) rtDefaultSlice hs stackBytes wire entry abort

/// Admit onto the least-loaded online CPU allowed by placement and return a
/// stable identity. Zero means invalid budget, no eligible CPU, or exhaustion.
/// `slice` is checked only at cooperative checkpoints, not by an interrupt.
let spawnPlacedWithIdentity (name: string) (placement: CpuPlacement) (slice: int64<us>) (hs: HeapSize) (stackBytes: int64<bytes>) (root: 'R) ([<HeapEntry>] entry: 'R -> unit) : ProcIdentity =
    if slice <= 0L<us> || slice > procMaxSlice then 0L<procidentity>
    else spawnPlacedWithWiring name placement slice hs stackBytes (fun _ -> Some root) entry ignore

/// Legacy callers specify an exact CPU (or -1 for any online CPU).
let spawnWithIdentity (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (root: 'R) ([<HeapEntry>] entry: 'R -> unit) : ProcIdentity =
    spawnPlacedWithIdentity name (rtLegacyPlacement cpu) rtDefaultSlice hs stackBytes root entry

let spawnWith (name: string) (cpu: int) (hs: HeapSize) (stackBytes: int64<bytes>) (root: 'R) ([<HeapEntry>] entry: 'R -> unit) : Pid =
    spawnWithIdentity name cpu hs stackBytes root entry |> procIdentityPid

// ---- scheduler switches ----
/// From this CPU's idle context (its scheduler loop, on the CPU's own heap) into pid, until
/// it yields, blocks or exits. `wait` is the wait word before the scheduler claimed it.
/// [<NoAlloc>] path: the switch changes the current heap.
let rtPreemptStubFor (cpu: int) : int64 =
    let blk = perCpuBlock cpu
    let existing = kRd64 blk rtPreemptStubOff
    if existing <> 0L then existing
    elif stubArena = 0L then 0L
    else
        let a = rtAreaGet ()
        rtLock a
        let again = kRd64 blk rtPreemptStubOff
        let res =
            if again <> 0L then again
            else
                let c = stubInstall "preempt" (Array.zeroCreate 64) []
                let k = int64 c
                archPreemptThunkWrite k
                kWr64 blk rtPreemptStubOff k
                k
        rtUnlock a
        res

[<NoPreempt>]
let rtDispatch (cpu: int) (pid: Pid) (wait: int64) : bool =
    let p = int pid
    let r = rtProcRec p
    let cpuBlock = perCpuBlock cpu
    let blk = int64 cpuBlock
    let pidAddr = rtCurPidAddr cpu
    let block = procBlockOf pid
    let mutable c = schedCpuState cpuBlock
    let mutable s = schedProcState block
    let seq = c.Seq
    c.Seq <- seq + 1L
    let at = cycles ()
    // IRQs have no timestamp. Only a missed deadline gives a lower bound.
    let ready = rtReadyAge block wait s.ReadySince at
    if ready >= 0L<tsc> then
        s.ReadySamples <- s.ReadySamples + 1L
        s.ReadyTotal <- s.ReadyTotal + ready
        s.ReadyMax <- max s.ReadyMax ready
    if c.Since = 0L<tsc> then c.Since <- at // direct runtime dispatch (without procSchedule)
    c.Slices <- c.Slices + 1L
    s.Slices <- s.Slices + 1L
    rtProcMarkRunning pid
    kWr64 (waitCellOf block) 0<bytes> 2L
    Raw.wr64 blk (Raw.ctxBase ())
    c.SliceUs <- s.SliceUs
    c.SyncRun <- 0L
    c.RunSince <- cycles ()
    Raw.wr64 pidAddr (int64 p)
    c.Seq <- seq + 2L
    let curCtx = Raw.rd64 (r + 8L)
    if curCtx <> 0L then
        let pstub = rtPreemptStubFor cpu
        if pstub <> 0L && Raw.rd64 (curCtx + int64 rtHostRootCount) > 2L then
            Raw.wr64 (pstub + 40L) curCtx
            Raw.wr64 (pstub + 48L) 2L
            Raw.wr64 (curCtx + rtPreemptPendingOff) 0L
            Raw.wr64 (curCtx + rtPreemptHandlerOff) pstub
        kWr64 cpuBlock rtPreemptCurCtxOff curCtx
    Raw.processSwitch (blk + 8L) (r + 16L) curCtx
    kWr64 cpuBlock rtPreemptCurCtxOff 0L
    let stop = cycles ()
    c.Seq <- seq + 3L
    let elapsed = max 0L<tsc> (stop - c.RunSince)
    c.Busy <- c.Busy + elapsed
    s.RunTotal <- s.RunTotal + elapsed
    s.RunMax <- max s.RunMax elapsed
    c.SliceUs <- 0L<us>
    Raw.wr64 pidAddr 0L
    // Only now is the stack safe for another CPU to resume or reclaim.
    rtStackCanaryCheck (kptrOf (Raw.rd64 (r + 40L))) pid
    let state = Raw.rd64 r
    if state = rtProcYielding then
        s.ReadySince <- stop
        Raw.wr64 r rtProcReady
    c.Seq <- seq + 4L
    if lyrTimeTscPerUs > 0L && max ready elapsed > 33000L<tsc> * lyrTimeTscPerUs then
        if ready > 33000L<tsc> * lyrTimeTscPerUs then
            logAnomaly p 0 "[SCHED] slow ready us=" (int64 ready / lyrTimeTscPerUs)
        if elapsed > 33000L<tsc> * lyrTimeTscPerUs then
            logAnomaly p 1 "[SCHED] long dispatch us=" (int64 elapsed / lyrTimeTscPerUs)
    if state = rtProcYielding && kRd64 (waitCellOf block) 0<bytes> = 3L && rtWatchGeneration p = -1L then
        rtWatchChanged p
    state = rtProcExiting

// The scheduler owns the EXITING slot. Restore the stack guard and unmap the
// heap before taking the process table lock: a TLB shootdown can wait for every
// CPU. Heap reports read the context under that lock, so withdraw it first.
// Publish retirement only after returning both extents, not on the next
// spawn (which might never happen after a desktop subtree is closed).
let internal rtFinishExit (pid: Pid) reclaim =
    if baseRaw <> kptrNull then
        logEvent 2 104
        putS "[PROC] exit pid="; putd (int pid); nl ()
    ipcClearProc (int pid)
    let a = kptrOf (rtProcAreaGet ())
    let r = rtProcRec (int pid)
    if reclaim then
        rtRestoreGuard r
        rtLock a
        Raw.wr64 (r + 8L) 0L
        rtUnlock a
        rtFreeHeap (rtPagePool a) r
    rtLock a
    rtSetResident (rtProcCpu pid) (int pid) false
    rtReleaseAdmission a r rtProcDead
    if reclaim then rtFreeWindow (rtPagePool a) r
    rtUnlock a
    rtWatchWake (rtWatchSet (int pid))

let rtRetire (pid: Pid) = rtFinishExit pid false

let switchFromIdle (cpu: int) (pid: Pid) : unit =
    if rtDispatch cpu pid 0L then rtRetire pid

/// Times include switch overhead and any interrupts while the proc is on CPU.
/// CPU utilization over a window is delta BusyTicks / delta OnlineTicks.
[<Struct>]
type CpuSchedStats =
    { OnlineTicks: int64<tsc>
      BusyTicks: int64<tsc>
      Dispatches: int64
      RunningPid: Pid }

/// Counters belong to one spawn serial. Serial=0 means no live proc in the slot.
/// Ready samples cover first dispatch, cooperative requeues, deadlines and
/// ring wakes. Untimestamped IRQ wakes only provide a lower bound when late.
[<Struct>]
type ProcSchedStats =
    { Serial: int
      Cpu: int
      Dispatches: int64
      RunTicks: int64<tsc>
      MaxSliceTicks: int64<tsc>
      ReadySamples: int64
      ReadyTicks: int64<tsc>
      MaxReadyTicks: int64<tsc>
      Runnable: bool
      PendingTicks: int64<tsc> }

let rtCpuSchedSnapshot (cpu: int) : CpuSchedStats =
    let c = schedCpuState (perCpuBlock cpu)
    let pidAddr = rtCurPidAddr cpu
    let mutable seq = -1L
    let mutable since = 0L<tsc>
    let mutable busy = 0L<tsc>
    let mutable slices = 0L
    let mutable running = 0<pid>
    let mutable now = 0L<tsc>
    while seq <> c.Seq || (seq &&& 1L) <> 0L do
        seq <- c.Seq
        since <- c.Since
        running <- int (Raw.rd64 pidAddr) * 1<pid>
        now <- cycles ()
        busy <- c.Busy + (if running = 0<pid> then 0L<tsc> else max 0L<tsc> (now - c.RunSince))
        slices <- c.Slices
    { OnlineTicks = if since = 0L<tsc> then 0L<tsc> else max 0L<tsc> (now - since)
      BusyTicks = busy; Dispatches = slices; RunningPid = running }

let private rtNoProcStats () : ProcSchedStats =
    { Serial = 0; Cpu = -1; Dispatches = 0L; RunTicks = 0L<tsc>; MaxSliceTicks = 0L<tsc>
      ReadySamples = 0L; ReadyTicks = 0L<tsc>; MaxReadyTicks = 0L<tsc>
      Runnable = false; PendingTicks = 0L<tsc> }

let rtProcSchedSnapshot (pid: Pid) : ProcSchedStats =
    let p = int pid
    let mutable ss = rtNoProcStats ()
    if p > 0 && p < rtMaxPids then
        let area = kptrOf (rtProcAreaGet ())
        let r = rtProcRec p
        // Pin the slot while sampling: the owner may switch but can't be
        // reaped/replaced with a different serial under this lock.
        rtLock area
        let state = Raw.rd64 r
        if state <> rtProcFree && state <> rtProcReserved && state <> rtProcDead then
            let serial = ipcSerialOfPid p
            if serial <> 0 then
                let cpu = rtProcCpu pid
                let c = schedCpuState (perCpuBlock cpu)
                let block = procBlockOf pid
                let s = schedProcState block
                let cell = waitCellOf block
                let pidAddr = rtCurPidAddr cpu
                let mutable seq = -1L
                let mutable runnable = false
                let mutable pending = 0L<tsc>
                let mutable run = 0L<tsc>
                let mutable maxSlice = 0L<tsc>
                let mutable slices = 0L
                let mutable samples = 0L
                let mutable total = 0L<tsc>
                let mutable longest = 0L<tsc>
                while seq <> c.Seq || (seq &&& 1L) <> 0L do
                    seq <- c.Seq
                    let ready = Raw.rd64 r = rtProcReady
                    let running = Raw.rd64 pidAddr = int64 p
                    let now = cycles ()
                    let active = if running then max 0L<tsc> (now - c.RunSince) else 0L<tsc>
                    run <- s.RunTotal + active
                    maxSlice <- max s.RunMax active
                    slices <- s.Slices
                    samples <- s.ReadySamples
                    total <- s.ReadyTotal
                    longest <- s.ReadyMax
                    let wait = if ready then kRd64 cell 0<bytes> else 0L
                    let age = if ready then rtReadyAge block wait s.ReadySince now else -1L<tsc>
                    runnable <- ready && (wait <> 3L || age >= 0L<tsc>)
                    pending <- max 0L<tsc> age
                ss <-
                    { Serial = serial; Cpu = cpu; Dispatches = slices; RunTicks = run; MaxSliceTicks = maxSlice
                      ReadySamples = samples; ReadyTicks = total; MaxReadyTicks = longest
                      Runnable = runnable; PendingTicks = pending }
        rtUnlock area
    ss

/// Supervisors keep the identity returned by spawn. Never report the new
/// occupant of a reused slot as the old worker.
let rtProcScopedStats (id: ProcIdentity) : ProcSchedStats =
    let s = rtProcSchedSnapshot (procIdentityPid id)
    if s.Serial = int (int64 id >>> 32) then s else rtNoProcStats ()

/// Stack pages including the guard, and the frames the heap holds now
/// including its page tables. A heap's share changes as it runs and collects.
let rtProcWindowPages (id: ProcIdentity) =
    let p = int (procIdentityPid id)
    let serial = int (int64 id >>> 32)
    if p <= 0 || p >= rtMaxPids || serial <= 0 then 0
    else
        let area = kptrOf (rtProcAreaGet ())
        let r = rtProcRec p
        rtLock area
        let pages =
            let state = Raw.rd64 r
            // Losing IPC authority does not free a heap. Include an exiting
            // or deferred-reap window until its pages have actually returned.
            if state = rtProcFree || state = rtProcReserved ||
               (overlay<IpcProc> (ipcProcOf p)).Serial <> int64 serial then 0
            else int (Raw.rd64 (r + 48L)) + pageHeapCommitted (rtPagePool area) (kptrOf (Raw.rd64 (r + 56L)))
        rtUnlock area
        pages

// ---- CPUs and isolated procs ----
/// On the BSP: build CPU cpu's own heap with entry copied in and a fresh stack, into its
/// per-CPU block {+0 ctx; +8 save area}; the AP trampoline then jumps to cpuEnterCode with
/// RDI = perCpuBlock cpu. The entry is that CPU's idle context (its scheduler loop).
let startCpu (cpu: int) (hs: HeapSize) ([<HeapEntry>] entry: ProcEntry) : unit =
    let slots = Raw.heapEntrySlots entry
    let area = kptrOf (rtProcAreaGet ())
    let pool = rtPagePool area
    let hs = rtHeapWindow hs
    let hpages = rtPagesWithExtra hs.WindowBytes
    let spages = rtPagesWithExtra rtDefaultStackBytes
    // Physical, not virtual: this CPU's heap faults are handled on this heap.
    // Reserve the larger extent first: the smaller one could otherwise take
    // the only hole that fits both sizes.
    let first = int64 (rtPagesTry area pool (max hpages spages))
    let second = if first = 0L then 0L else int64 (rtPagesTry area pool (min hpages spages))
    if second = 0L && first <> 0L then rtFreePages pool first (max hpages spages)
    let win = if second = 0L then 0L elif spages > hpages then second else first
    let guarded = if second = 0L then 0L elif spages > hpages then first else second
    let ctx = if win = 0L then 0L else rtWindowInit win hs hpages
    let cref = if ctx = 0L then 0L else Raw.copyGraph (fun () -> entry (); while true do ArchHw.cpuHalt ()) ctx slots
    let sbytes = int64 rtDefaultStackBytes
    if cref = 0L || not (rtGuardTry area pool guarded) then
        if guarded <> 0L then
            rtFreePages pool guarded spages
            rtFreePages pool win hpages
        failwith "startCpu: no room for the CPU's heap or stack"
    let stack = guarded + 4096L
    let blk = int64 (perCpuBlock cpu)
    Raw.wr64 blk ctx
    rtStackPrepare (blk + 8L) stack sbytes ctx cref

// ---- boot: Raw.scratch's region ----
/// Wire the runtime's kernel allocator before starting a scheduler or proc.
let rtMemoryInit (pool: PagePool) : unit =
    if 136 + 8 * ((rtMaxPids + 63) / 64) > rtCpuBlockBytes then kernelPanic "[RT] CPU bitmap overflow"
    let scratch = pagePoolAllocK pool 64<pages> 1<pages>
    let tableBytes = 256<bytes> + rtMaxPids * int rtProcRecBytes * 1<bytes>
    let area = pagePoolAllocK pool (bytesToPagesCeil (bytesI64 tableBytes)) 1<pages>
    let meta = pagePoolAllocK pool 1<pages> 1<pages>
    // Retirement sets, two allocator sets, and the persistent display mailbox.
    let bytes = procBlocksOffset + rtMaxPids * procBlockBytes + (rtMaxPids + 5) * rtWatchBytes
    let shared = pagePoolAllocK pool (bytesToPagesCeil (bytesI64 bytes)) 1<pages>
    if scratch = kptrNull || area = kptrNull || meta = kptrNull || shared = kptrNull then
        kernelPanic "[RT] out of boot memory"
    kZero area tableBytes
    kZero meta 4096<bytes>
    kZero shared bytes
    pagePoolStore (kAdd area 16<bytes>) pool
    pageHeapInit pool
    Raw.ctxWrite64 rtHostEmbedder (int64 meta)
    rtProcArea <- int64 area
    rtArea <- shared
    spinDepthInit shared
    Raw.scratchInit (int64 scratch) (64L * pageSizeL)

// ---- per-proc OS block ----
let procBlock () : KPtr = procBlockOf (selfPid ())

// ============================================================================
// GC
// ============================================================================
// Scalar accessors read the host block (no record: safe in PID 0).
let gcCollections () : int = int (Raw.ctxRead64 rtHostGcCount)
let gcLiveBytes () : int64<bytes> = Raw.ctxRead64 rtHostLiveBytes * 1L<bytes>
let gcSemispaceBytes () : int64<bytes> = Raw.ctxRead64 rtCtxYoungSize * 1L<bytes>
let gcUsedBytes () : int64<bytes> = (Raw.ctxRead64 rtCtxAllocPtr - Raw.ctxRead64 rtCtxYoungFrom) * 1L<bytes>
let gcCleanersLive () : int = int (Raw.ctxRead64 rtHostCleanerCount)
let gcCleanersFired () : int = int (Raw.ctxRead64 rtHostFiredCount)
let gcStats () : GcStats =
    { Collections = gcCollections (); LiveBytes = gcLiveBytes (); SemispaceBytes = gcSemispaceBytes ()
      UsedBytes = gcUsedBytes (); CleanersLive = gcCleanersLive (); CleanersFired = gcCleanersFired () }
let rtGcPolicy (threshold: int64<bytes>) : unit =
    let b = rtHeapBlock ()
    Raw.wr64 (b + 16L) (int64 threshold)
    Raw.wr64 (b + 88L) 1L

/// Disable voluntary collection for a latency-sensitive process.
let gcDisableIdle () : unit = Raw.wr64 (rtHeapBlock () + 48L) 1L
/// Bytes held by cleaner-owned off-heap resources. The safe-point policy
/// compares new pressure to the previous collection, not to the live heap size.
let gcPressureAdd (b: int64<bytes>) : unit =
    let a = rtHeapBlock () + 24L
    let old = Raw.rd64 a
    let next = max 0L (old + int64 b)
    Raw.wr64 a next
    // Releases reduce both current pressure and its baseline. Otherwise a
    // release followed by fresh allocations could mask the new pressure.
    if next < old then
        let baseAddr = a + 16L
        Raw.wr64 baseAddr (max 0L (Raw.rd64 baseAddr - (old - next)))
let rtGcPressure () : int64 = Raw.rd64 (rtHeapBlock () + 24L)
/// Explicit collection pause statistics; automatic allocation pauses are not sampled.
let gcIdleCollections () : int = int (Raw.rd64 (rtHeapBlock () + 56L))
let gcMeasuredCollections () : int = int (Raw.rd64 (rtHeapBlock () + 64L))
let gcMeasuredMaxTicks () : int64 = Raw.rd64 (rtHeapBlock () + 72L)
let gcMeasuredPausePct (pct: int) : int64 =
    let b = rtHeapBlock ()
    let n = min 128 (int (Raw.rd64 (b + 64L)))
    if n = 0 then 0L
    else
        let rank = max 1 ((n * (min 100 (max 0 pct)) + 99) / 100)
        let mutable best = 0L
        let mutable have = false
        let mutable i = 0
        while i < n do
            let v = Raw.rd64 (b + 128L + int64 i * 8L)
            let mutable below = 0
            let mutable j = 0
            while j < n do
                if Raw.rd64 (b + 128L + int64 j * 8L) <= v then below <- below + 1
                j <- j + 1
            if below >= rank && (not have || v < best) then
                best <- v
                have <- true
            i <- i + 1
        best
/// Every live cleaner in the system: each proc heap's table count, plus this heap's when it is not a
/// proc's (PID 0). Counts may change, but the window cannot be reclaimed during a read.
let gcCleanersLiveAll () : int =
    let a = kptrOf (rtProcAreaGet ())
    let mutable n = 0
    rtLock a
    for i in 1 .. rtMaxPids - 1 do
        let r = rtProcRec i
        let st = Raw.rd64 r
        if st <> rtProcFree && st <> rtProcDead && st <> rtProcReserved then
            let ctx = Raw.rd64 (r + 8L)
            if ctx <> 0L then n <- n + int (Raw.rd64 (ctx + int64 rtHostCleanerCount))
    rtUnlock a
    if int (selfPid ()) = 0 then n + gcCleanersLive () else n

// Snapshot under the reaper lock; never hold it over serial output.
let rtHeapReport (pid: int) =
    let a = kptrOf (rtProcAreaGet ())
    let r = rtProcRec pid
    rtLock a
    let state = Raw.rd64 r
    let present = state <> rtProcFree && state <> rtProcReserved && state <> rtProcDead && Raw.rd64 (r + 8L) <> 0L
    let mutable capacity = 0L
    let mutable live = 0L
    let mutable collections = 0
    let mutable cleaners = 0
    let mutable used = 0L
    let mutable pressure = 0L
    let mutable idle = 0L
    let mutable measured = 0L
    let mutable maxTicks = 0L
    let mutable committed = 0
    if present then
        committed <- pageHeapCommitted (rtPagePool a) (kptrOf (Raw.rd64 (r + 56L)))
        let ctx = Raw.rd64 (r + 8L)
        capacity <- Raw.rd64 (ctx + int64 rtCtxYoungSize)
        live <- Raw.rd64 (ctx + int64 rtHostLiveBytes)
        used <- Raw.rd64 (ctx + int64 rtCtxAllocPtr) - Raw.rd64 (ctx + int64 rtCtxYoungFrom)
        collections <- int (Raw.rd64 (ctx + int64 rtHostGcCount))
        cleaners <- int (Raw.rd64 (ctx + int64 rtHostCleanerCount))
        let b = Raw.rd64 (ctx + int64 rtHostEmbedder)
        if b <> 0L then
            pressure <- Raw.rd64 (b + 24L)
            idle <- Raw.rd64 (b + 56L)
            measured <- Raw.rd64 (b + 64L)
            maxTicks <- Raw.rd64 (b + 72L)
    rtUnlock a
    if present then
        putS "[HEAP] pid="
        putd pid
        putS " semispace="
        putxL capacity
        putS " live="
        putxL live
        putS " collections="
        putd collections
        putS " cleaners="
        putd cleaners
        putS " used="
        putxL used
        putS " pressure="
        putxL pressure
        putS " idle="
        putd (int idle)
        putS " measured="
        putd (int measured)
        putS " max-explicit-ticks="
        putxL maxTicks
        putS " committed-pages="
        putd committed
        nl ()
    present

// ============================================================================
// roots
// ============================================================================
// The heap's strong root table (HeapSize.Roots slots, at most 64); slot 0 holds the cleaner
// kinds' release functions, slot 1 their adopt functions. One allocator for OS roots and
// fsharpEntry.
let rtRootBitmap () : int64 = Raw.rd64 (rtHeapBlock ()) ||| 7L
let rootAlloc<'a> () : RootSlot<'a> =
    let n = min 64 (int (Raw.ctxRead64 rtHostRootCount))
    let used = rtRootBitmap ()
    let mutable i = 3
    while i < n && (used &&& (1L <<< i)) <> 0L do i <- i + 1
    if i >= n then failwith "rootAlloc: root table full"
    Raw.wr64 (rtHeapBlock ()) (used ||| (1L <<< i))
    { Index = i }
let rootFree (s: RootSlot<'a>) : unit =
    Raw.rootClear (int64 s.Index)
    Raw.wr64 (rtHeapBlock ()) (rtRootBitmap () &&& ~~~(1L <<< s.Index))
let rootSet (s: RootSlot<'a>) (v: 'a) : unit = Raw.rootSet (int64 s.Index) v
let rootGet (s: RootSlot<'a>) : 'a = Raw.rootGet<'a> (int64 s.Index)

// ============================================================================
// cleaners
// ============================================================================
// Cookie = kind <<< 48 | 48-bit token. The collector moves a dead owner's cookie to the fired
// list (nothing runs inside the GC); cleanersDrain runs kind.f token newest first, so a release
// function that allocates (and collects) only appends to what is left. The kinds are arrays
// in root slots 0 (release) and 1 (adopt), so they live in the proc's own heap; a spawn copies
// them into the child at the same indices.
let rtGrow (old: 'T[]) (n: int) (fill: 'T) : 'T[] =
    if n < old.Length then old
    else
        let bigger : 'T[] = Array.create (max 8 (2 * n)) fill
        for i in 0 .. n - 1 do bigger.[i] <- old.[i]
        bigger
let rtNoAdopt (token: int64) (child: Pid) : unit = ()
/// A kind whose resources are adopted when a spawn copies an owner: adopt token child runs in
/// the parent, before the child first runs (the child gets a cleaner for the copy, same kind).
let cleanerKindWithAdopt (release: int64 -> unit) (adopt: int64 -> Pid -> unit) : CleanerKind =
    let hb = rtHeapBlock ()
    let n = int (Raw.rd64 (hb + 8L))
    let rels : (int64 -> unit)[] = if n = 0 then [||] else Raw.rootGet 0L
    let adps : (int64 -> Pid -> unit)[] = if n = 0 then [||] else Raw.rootGet 1L
    let rels2 = rtGrow rels n release
    let adps2 = rtGrow adps n adopt
    rels2.[n] <- release
    adps2.[n] <- adopt
    Raw.rootSet 0L rels2
    Raw.rootSet 1L adps2
    Raw.wr64 (hb + 8L) (int64 (n + 1))
    { Kind = n }
let cleanerKind (f: int64 -> unit) : CleanerKind = cleanerKindWithAdopt f rtNoAdopt
let cleanerAdd (owner: 'a) (k: CleanerKind) (token: int64) : bool =
    Raw.cleanerAdd owner ((int64 k.Kind <<< 48) ||| (token &&& 0xFFFFFFFFFFFFL)) = 1L

// This is a voluntary collection budget, not a semispace size. In particular,
// neither AllocEnd nor YoungSize may be reduced: the allocation slow path and
// Cheney collector must always have the entire reserved semispace available.
// The budget also bounds what the idle semispace keeps mapped between
// collections; its address range is owned until process retirement.
let gcCollectionBudgetBytes () : int64<bytes> =
    let b = rtHeapBlock ()
    let budget = Raw.rd64 (b + 112L)
    if budget <> 0L then budget * 1L<bytes>
    else min 65536L (int64 (gcSemispaceBytes ())) * 1L<bytes>

let private rtGcTrim () =
    let cap = int64 (gcSemispaceBytes ())
    let keep = if cap <= 262144L then 0L else int64 (gcCollectionBudgetBytes ())
    rtHeapTrim (rtPagePool (kptrOf (rtProcAreaGet ()))) (Raw.ctxBase ()) keep

/// Hint to the next `rtGcSafePoint` that a cleaner-backed off-heap handle
/// (such as an `OwnedBuf`) was dropped or transferred at a work-unit boundary,
/// so post-drop off-heap pages are reclaimed promptly without spin-collecting.
let rtGcMarkDrop () : unit =
    let b = rtHeapBlock ()
    Raw.wr64 (b + 1152L) 1L

let rtGcAdaptBudget (b: int64) : unit =
    let capacity = int64 (gcSemispaceBytes ())
    let floor = min 65536L capacity
    let live = int64 (gcLiveBytes ())
    let mutable budget = int64 (gcCollectionBudgetBytes ())
    // Grow until the last measured live set has at least equal headroom.
    while budget < capacity && live > budget / 2L do
        budget <- min capacity (budget * 2L)
    // Hysteresis: shrink only when live occupies at most one quarter.
    while budget > floor && live <= budget / 4L do
        budget <- max floor (budget / 2L)
    Raw.wr64 (b + 112L) budget

/// Account explicit pauses separately: allocation-triggered collections have
/// no timing hook. Record before draining, whose releases may themselves GC.
let rtGcCollectMeasured (idle: bool) : unit =
    let b = rtHeapBlock ()
    Raw.wr64 (b + 120L) (rtGcPressureEpoch ())
    let start = ArchHw.rdCounter ()
    Raw.gcCollect () |> ignore
    let elapsed = max 0L (ArchHw.rdCounter () - start)
    if lyrTimeTscPerUs > 0L && elapsed >= 16000L * lyrTimeTscPerUs then
        logAnomaly (int (selfPid ())) 2 "[GC] slow collection us=" (elapsed / lyrTimeTscPerUs)
    let n = Raw.rd64 (b + 64L)
    Raw.wr64 (b + 128L + (n &&& 127L) * 8L) elapsed
    Raw.wr64 (b + 64L) (n + 1L)
    Raw.wr64 (b + 72L) (max elapsed (Raw.rd64 (b + 72L)))
    Raw.wr64 (b + 80L) (Raw.rd64 (b + 80L) + elapsed)
    if idle then Raw.wr64 (b + 56L) (Raw.rd64 (b + 56L) + 1L)
    Raw.wr64 (b + 32L) (Raw.ctxRead64 rtHostGcCount)
    Raw.wr64 (b + 40L) (Raw.rd64 (b + 24L))
    Raw.wr64 (b + 96L) (int64 (gcLiveBytes ()))
    Raw.wr64 (b + 1152L) 0L
    rtGcAdaptBudget b
    rtGcTrim ()
    cleanersDrain () |> ignore

/// Collect now, then run the fired cleaners.
let gcCollect () : unit = rtGcCollectMeasured false

/// Collect at a blocking/yield safe point after half the remaining budget has
/// been allocated, after new off-heap pressure crosses the heap-scaled
/// watermark (32 KiB..1 MiB), or when a cleaner-backed handle drop was marked
/// at a work-unit boundary. Compare against the last live set, so a large
/// permanent live set does not collect on every wake. An explicit rtGcPolicy
/// overrides the adaptive heap threshold; zero disables voluntary collection.
[<NoPreempt>]
let rtGcSafePoint () : unit =
    let b = rtHeapBlock ()
    // Automatic collections queue cleaners even when voluntary GC is off.
    cleanersDrain () |> ignore
    let count = Raw.ctxRead64 rtHostGcCount
    if count <> Raw.rd64 (b + 32L) then
        Raw.wr64 (b + 32L) count
        Raw.wr64 (b + 96L) (int64 (gcLiveBytes ()))
        Raw.wr64 (b + 40L) (min (Raw.rd64 (b + 40L)) (Raw.rd64 (b + 24L)))
        Raw.wr64 (b + 1152L) 0L
        rtGcAdaptBudget b
        rtGcTrim ()
        // The collector does not tell us when the automatic collection
        // happened, so retaining the pressure baseline may collect early,
        // but cannot lose pressure added since that collection.
    if Raw.rd64 (b + 48L) = 0L then
        let used = int64 (gcUsedBytes ())
        let live = Raw.rd64 (b + 96L)
        let budget = int64 (gcCollectionBudgetBytes ())
        let capacity = int64 (gcSemispaceBytes ())
        let override_ = Raw.rd64 (b + 88L) <> 0L
        let threshold = if override_ then Raw.rd64 (b + 16L) else max 1L ((budget - live) / 2L)
        // Scale pressure watermark to heap size (32 KiB..1 MiB) so tiny processes
        // promptly reclaim off-heap OwnedBufs instead of hoarding up to 1 MiB.
        let pressureLimit = min 1048576L (max 32768L (capacity * 2L))
        let pressure = max 0L (Raw.rd64 (b + 24L) - Raw.rd64 (b + 40L))
        let dropHint = Raw.rd64 (b + 1152L) <> 0L && (rtGcPressure () > 0L || gcCleanersLive () > 0)
        let heapWants = if override_ then used + pressure > threshold else used - live >= threshold
        let pressureWants =
            not override_ && (pressure >= pressureLimit || dropHint ||
                (rtGcPressure () > 0L && Raw.rd64 (b + 120L) <> rtGcPressureEpoch ()))
        if threshold > 0L && (heapWants || pressureWants) then
            Raw.wr64 (b + 1152L) 0L
            if pressureWants then Raw.wr64 (b + 104L) (Raw.rd64 (b + 104L) + 1L)
            rtGcCollectMeasured true

// ============================================================================
// F# entries (stubs.fsi's native-entry contract; here because they need the root table)
// SysV; args RDI, RSI; result RAX; DF clear; XMM clobbered; f runs on its creator's heap,
// pinned in a root slot; an uncaught throw returns 0. If the entry can interrupt or re-enter its
// own heap, f must be [<NoAlloc>] and must not throw.
// ============================================================================
// A 48-byte stub block: [thunk 28][pad][record: ctx @32, root index @40]. The thunk shifts the
// caller's args (rbt closure_thunk_write), so a stub calls it like any SysV function.
let rtEntryNew (index: int) : CodePtr =
    let c = stubInstall "fsharpEntry" (Array.zeroCreate 48) []
    let k = int64 c
    Raw.wr64 (k + 32L) (Raw.ctxBase ())
    Raw.wr64 (k + 40L) (int64 index)
    archClosureThunkWrite k (k + 32L)
    c
let fsharpEntry1 (name: string) ([<NoAllocArg>] f: int64 -> int64) : CodePtr =
    let s = rootAlloc<int64 -> int64> ()
    rootSet s f
    rtEntryNew s.Index
let fsharpEntry2 (name: string) ([<NoAllocArg>] f: int64 -> int64 -> int64) : CodePtr =
    let s = rootAlloc<int64 -> int64 -> int64> ()
    rootSet s f
    rtEntryNew s.Index
/// A unit handler as an entry (ISRs): rt_closure_entry passes RDI as its unit argument; RAX is
/// whatever the handler leaves.
let rtFsharpEntryUnit (name: string) ([<NoAllocArg>] f: unit -> unit) : CodePtr =
    let s = rootAlloc<unit -> unit> ()
    rootSet s f
    rtEntryNew s.Index
let fsharpEntryFree (c: CodePtr) : unit =
    let index = int (Raw.rd64 (int64 c + 40L))
    rootFree ({ Index = index } : RootSlot<int64>)
    stubFree c

/// ISR that runs an F# handler: a NAMED [<NoAlloc>] function (it may interrupt its own heap: no
/// allocation, no throw).
let isrFsharp (vector: int<vector>) ([<NoAllocArg>] handler: unit -> unit) : unit =
    isrEntryStub vector (rtFsharpEntryUnit "isr" handler)

// ============================================================================
// CPU exceptions (stubs.fs excStubInstall): an uncaught F# exception in a native proc ends in
// ud2 (#UD) and a CPU fault anywhere lands here; both become an OS panic naming the vector, RIP and
// the proc. Runs on the kernel heap, possibly while the faulting heap is mid-operation: no
// allocation, no throw. Isolated (ring-3) procs: kill and reschedule comes with S4; today a panic too.
// ============================================================================
/// The proc whose heap context is ctx (0 = the kernel or not a proc's heap).
let procOfContext (ctx: int64) : Pid =
    let mutable found = 0
    let mutable i = 1
    while found = 0 && i < rtMaxPids do
        let r = rtProcRec i
        if Raw.rd64 r <> rtProcFree && Raw.rd64 (r + 8L) = ctx then found <- i
        i <- i + 1
    found * 1<pid>
/// The heap context the faulting code ran on, from its R14 (the frame's +0).
/// Exact fast path on x86_64/ARM64 MMU where HeapBase = ctx + rtCtxBytes.
let rtCtxOfR14 (r14: int64) : int64 = r14 - rtCtxBytes

/// Resolve the active heap context on `cpu`, preferring per-CPU `rtPreemptCurCtxOff`
/// (maintained on every process dispatch) so targets where R14 (HeapBase) is decoupled
/// from `ctx` (e.g. shared ArenaBase / XIP Flash) resolve the exact process context
/// without assuming `ctx = R14 - rtCtxBytes`. Falls back to `rtCtxOfR14` for kernel code.
[<NoAlloc>]
let rtCurrentCtxOrR14 (cpu: int) (r14: int64) : int64 =
    if cpu >= 0 && cpu < rtMaxCpus then
        let cur = kRd64 (perCpuBlock cpu) rtPreemptCurCtxOff
        if cur <> 0L then cur else rtCtxOfR14 r14
    else rtCtxOfR14 r14
let rtProcNameAt (pid: int) (i: int) : int = Raw.rd8 (rtProcRec pid + 80L + int64 i)

// The panic writer: hw.fs panicPutByte/panicPutHex (the console UART, polled, no lock, no hook).
let rtPanicPutc (c: int) : unit = panicPutByte c
/// Up to 8 ASCII bytes packed little-endian in a word (stops at a 0 byte): panic text without
/// strings, whose reads may throw (and so allocate) under rbt.
let rtPanicPutW (w: int64) : unit =
    let mutable v = w
    let mutable k = 0
    while k < 8 && (v &&& 0xFFL) <> 0L do
        rtPanicPutc (int (v &&& 0xFFL))
        v <- v >>> 8
        k <- k + 1

let rtPanicPutHex (v: int64) : unit = panicPutHex v
// Literal divisors only: under rbt a variable divisor has a DivideByZeroException path (an
// allocation), which the NoAlloc exception path may not reach.
let rec rtPanicPutDecU (n: int64) : unit =
    if n >= 10L then rtPanicPutDecU (n / 10L)
    rtPanicPutc (48 + int (n % 10L))
let rtPanicPutDec (v: int) : unit =
    if v < 0 then
        rtPanicPutc 45
        let n = int64 v
        let q = -(n / 10L)
        if q > 0L then rtPanicPutDecU q
        rtPanicPutc (48 + int (-(n % 10L)))
    else rtPanicPutDecU (int64 v)

/// The exception's mnemonic, packed for rtPanicPutW.
let rtExcName (v: int) : int64 =
    if v = 0 then 0x454423L   // #DE
    elif v = 1 then 0x424423L   // #DB
    elif v = 2 then 0x494D4EL   // NMI
    elif v = 3 then 0x504223L   // #BP
    elif v = 4 then 0x464F23L   // #OF
    elif v = 5 then 0x524223L   // #BR
    elif v = 6 then 0x445523L   // #UD
    elif v = 7 then 0x4D4E23L   // #NM
    elif v = 8 then 0x464423L   // #DF
    elif v = 10 then 0x535423L   // #TS
    elif v = 11 then 0x504E23L   // #NP
    elif v = 12 then 0x535323L   // #SS
    elif v = 13 then 0x504723L   // #GP
    elif v = 14 then 0x465023L   // #PF
    elif v = 16 then 0x464D23L   // #MF
    elif v = 17 then 0x434123L   // #AC
    elif v = 18 then 0x434D23L   // #MC
    elif v = 19 then 0x4D5823L   // #XM
    elif v = 20 then 0x455623L   // #VE
    elif v = 21 then 0x504323L   // #CP
    else 0x43584523L

// Installed after the framebuffer and input layers are initialized. Early
// exceptions retain the serial-only emergency path.
let mutable private rtPanicReportEntry = codeOf 0L
let rtInstallPanicReport (entry: CodePtr) = rtPanicReportEntry <- entry

/// A CPU exception (ctx 0 / an unknown ctx = the kernel): "[PANIC] #UD (vector 6) err=.. rip=.. in proc NAME (pid N)", then this CPU
/// halts with interrupts off. frame = the CPU's interrupt frame (+0 RIP, +8 CS, +16 RFLAGS, +24 RSP,
/// +32 SS); ctx = the faulting code's heap context (procOfContext's argument).
[<NoAlloc>]
let onCpuException (vector: int) (err: int64) (frame: KPtr) (ctx: int64) : unit =
    let pid = int (procOfContext ctx)
    rtPanicPutW 0x43494E41505B0A0DL   // "\r\n[PANIC"
    rtPanicPutW 0x205DL   // "] "
    rtPanicPutW (rtExcName vector)
    rtPanicPutW 0x726F746365762820L   // " (vector"
    rtPanicPutW 0x20L   // " "
    rtPanicPutDec vector
    rtPanicPutW 0x3D7272652029L   // ") err="
    rtPanicPutHex err
    rtPanicPutW 0x3D70697220L   // " rip="
    rtPanicPutHex (kRd64 frame 0<bytes>)
    if pid = 0 then
        rtPanicPutW 0x20656874206E6920L   // " in the "
        rtPanicPutW 0x6C656E72656BL   // "kernel"
    else
        rtPanicPutW 0x636F7270206E6920L   // " in proc"
        rtPanicPutW 0x20L   // " "
        let mutable i = 0
        while i < 15 && rtProcNameAt pid i <> 0 do
            rtPanicPutc (rtProcNameAt pid i)
            i <- i + 1
        rtPanicPutW 0x206469702820L   // " (pid "
        rtPanicPutDec pid
        rtPanicPutW 0x29L   // ")"
    if (kRd64 frame 8<bytes> &&& 3L) = 3L then
        rtPanicPutW 0x3320676E69725B20L   // " [ring 3"
        rtPanicPutW 0x5DL   // "]"
    rtPanicPutW 0xA0DL   // "\r\n"

/// Mark a PID as protected (e.g. Home, CapInspector, compositor) so OOM reaping
/// never silently terminates critical shell/recovery processes.
let rtMarkProtectedProc (pid: int) (protect: bool) : unit =
    let a = rtAreaGet ()
    if not (kIsNull a) && pid > 0 && pid < rtMaxPids then
        kWr8 a ((576 + pid) * 1<bytes>) (if protect then 1 else 0)

let rtOomKillCount () : int64 =
    let a = rtAreaGet ()
    if kIsNull a then 0L else kRd64 a 560<bytes>

[<NoAlloc>]
let private rtCpuIndexNoAlloc () : int =
    let a = rtAreaGet ()
    if kIsNull a then -1
    else
        let id = rtLapicId ()
        if id < 0 || id > 255 then -1
        else
            let v = kRd8 a ((256 + id) * 1<bytes>)
            if v > 0 && v <= rtMaxCpus then v - 1 else -1

/// The stub's entry receives the saved native register frame.
[<NoAlloc>]
let rtExcEntry (vector: int64) (sf: int64) : int64 =
    let frame = sf + 144L
    let isRing3 = (Raw.rd64 (frame + 8L) &&& 3L) = 3L
    // Restore kernel IA32_GS_BASE if NMI/#DF/#MC interrupted CPL3 OR if a
    // CPL0 fault/NMI/#MC hit the post-SWAPGS IRETQ window in ring3Template.
    if isRing3 || isRing3PostSwapgsRip (Raw.rd64 frame) then
        ArchHw.swapgs ()
    let a = rtAreaGet ()
    let cpu = rtCpuIndexNoAlloc ()
    let oomFlag =
        if not (kIsNull a) && cpu >= 0 && cpu < rtMaxCpus then
            let f = kRd8 a ((544 + cpu) * 1<bytes>)
            kWr8 a ((544 + cpu) * 1<bytes>) 0
            f
        else 0
    let ctx =
        if isRing3 then 0L
        else rtCurrentCtxOrR14 cpu (Raw.rd64 (sf + 24L))
    let pid =
        if isRing3 && cpu >= 0 then int (Raw.rd64 (rtCurPidAddr cpu))
        else int (procOfContext ctx)
    let protectedProc =
        pid <= 0 || pid >= rtMaxPids || kIsNull a || kRd8 a ((576 + pid) * 1<bytes>) <> 0
    // Reap only the offending userland/non-protected process on Ring-3 fault or
    // heap OOM instead of halting peer CPUs and killing Home / CapInspector.
    if (isRing3 || (oomFlag <> 0 && (vector = 14L || vector = 6L))) && not protectedProc && cpu >= 0 then
        let r = rtProcRec pid
        if Raw.rd64 r <> rtProcFree then
            rtPanicPutW 0x5D4D4F4F5B0A0DL   // "\r\n[OOM]"
            rtPanicPutW 0x70207061657220L   // " reap p"
            rtPanicPutW 0x3D6469L           // "id="
            rtPanicPutDec pid
            rtPanicPutW 0xA0DL              // "\r\n"
            kWr64 a 560<bytes> (kRd64 a 560<bytes> + 1L)
            Raw.wr64 r rtProcExiting
            excReleasePanic ()
            let blk = int64 (perCpuBlock cpu)
            Raw.processSwitch (r + 16L) (blk + 8L) (Raw.rd64 blk)
            0L
        else
            rtPanicStopPeers ()
            onCpuException (int vector) (Raw.rd64 (sf + 136L)) (kptrOf frame) ctx
            if int64 rtPanicReportEntry <> 0L then
                callCode2 rtPanicReportEntry vector sf |> ignore
            ArchHw.irqDisable ()
            while true do ArchHw.cpuHalt ()
            0L
    else
        // The first CPU owns the report stack; stop the other CPUs with NMI.
        rtPanicStopPeers ()
        onCpuException (int vector) (Raw.rd64 (sf + 136L)) (kptrOf frame) ctx
        if int64 rtPanicReportEntry <> 0L then
            callCode2 rtPanicReportEntry vector sf |> ignore
        ArchHw.irqDisable ()
        while true do ArchHw.cpuHalt ()
        0L

/// Back a process heap page (stubs.fs heapFaultStubInstall): nonzero retries the
/// access, zero continues to the exception handler (which reaps userland OOM).
[<NoAlloc>]
let rtHeapFault (va: int64) (error: int64) : int64 =
    if error &&& 1L <> 0L then 0L // a protection violation, not a missing page
    else
        let result = pageHeapFault (kptrOf (rtProcAreaGet () + 16L)) va
        if result < 0 then
            let a = rtAreaGet ()
            let cpu = rtCpuIndexNoAlloc ()
            if not (kIsNull a) && cpu >= 0 && cpu < rtMaxCpus then
                kWr8 a ((544 + cpu) * 1<bytes>) 1
            rtPanicPutW 0x5D54525B0A0DL   // "\r\n[RT]"
            rtPanicPutW 0x666F2074756F20L   // " out of"
            rtPanicPutW 0x79726F6D656D20L   // " memory"
            rtPanicPutW 0x70616568202D20L   // " - heap"
        if result > 0 then 1L else 0L

/// Handle this CPU's heap faults on its idle context, which is parked or
/// interrupted (never moved) while a process runs. Call from that context,
/// before it can run a process or touch another heap.
let rtHeapFaultCpu () : unit =
    let slot = kAdd (rtAreaGet ()) ((2048 + rtLapicId () * 8) * 1<bytes>)
    if kRd64 slot 0<bytes> = 0L then kWr64 slot 0<bytes> (int64 (fsharpEntry2 "heapFault" rtHeapFault))

/// Install the exception stubs for vectors 0..31 (proc.fs idtInit, after stubsInit).
let excStubsInstall () : unit =
    let emergency = pageAllocContiguousK 65
    if kIsNull emergency then failwith "rt: exception stack allocation failed"
    kZero emergency 4096<bytes>
    excSetEmergencyStack emergency (kAdd emergency (65 * 4096<bytes>))
    let entry = fsharpEntry2 "cpuException" rtExcEntry
    for v in 0 .. 31 do excStubInstall (v * 1<vector>) entry
    rtHeapFaultCpu ()
    heapFaultStubInstall (kAdd (rtAreaGet ()) 2048<bytes>)
