[<AutoOpen>]
module Vtd

// New Q35 firmware lists individual PCI functions instead of INCLUDE_ALL.
// Match only direct endpoint scopes; a bridge path needs separate resolution.
let vtdCovers (s: KPtr) (len: int<bytes>) (b: Bdf) =
    let mutable found = (kRd8 s 4<bytes> &&& 1) <> 0
    let mutable off = 16<bytes>
    while off < len do
        if len - off < 8<bytes> then kernelPanic "VT-d: truncated scope"
        let d = kAdd s off
        let n = kRd8 d 1<bytes> * 1<bytes>
        if n < 8<bytes> || n > len - off then kernelPanic "VT-d: invalid scope"
        if kRd8 d 0<bytes> = 1 && n = 8<bytes> && kRd8 d 5<bytes> = bdfBus b && kRd8 d 6<bytes> = bdfDev b && kRd8 d 7<bytes> = bdfFn b then
            found <- true
        off <- off + n
    found

let private vtdDiscover (requesters: Bdf[]) =
    if acpiDmar = acpiNone then kernelPanic "VT-d: missing DMAR"
    let t = kvaOfPaddr acpiDmar
    let size = kRd32 t 4<bytes> * 1<bytes>
    if size < 48<bytes> || size > 1048576<bytes> || acpiSum t size <> 0 then kernelPanic "VT-d: invalid DMAR"
    let mutable pos = 48<bytes>
    let mutable p = paddrOf 0L
    while pos < size do
        if size - pos < 4<bytes> then kernelPanic "VT-d: truncated structure"
        let s = kAdd t pos
        let len = kRd16 s 2<bytes> * 1<bytes>
        if len < 4<bytes> || len > size - pos then kernelPanic "VT-d: invalid structure length"
        if kRd16 s 0<bytes> = 0 then
            if len < 16<bytes> || p <> paddrOf 0L || kRd16 s 6<bytes> <> 0 then
                kernelPanic "VT-d: unsupported DRHD topology"
            for b in requesters do
                if not (vtdCovers s len b) then kernelPanic "VT-d: requester outside DRHD"
            p <- paddrOf (kRd64 s 8<bytes>)
            if int64 p <= 0L || (int64 p &&& 4095L) <> 0L then kernelPanic "VT-d: invalid register base"
        elif kRd16 s 0<bytes> = 1 then kernelPanic "VT-d: reserved DMA ranges unsupported"
        pos <- pos + len
    if p = paddrOf 0L || pageMapIdentityRangeP p 4096 = 0 then kernelPanic "VT-d: no register window"
    mmioOf (int64 (kvaOfPaddr p))

[<Struct; RawOverlay>]
type private VtdState =
    { mutable Regs: MmioBase
      mutable Iotlb: int<regoff>
      mutable Fault: int<regoff>
      mutable Lock: KPtr
      mutable Queue: KPtr
      mutable Tail: int
      mutable IrTable: KPtr }

let private vtdState (state: KPtr) = overlay<VtdState> state

let vtdNvmeIr : VtdIrIndex = 0<vtdir>
let vtdTestIr : VtdIrIndex = 1<vtdir>

let vtdQiHasSpace (head: int64) (tail: int) : bool =
    head >= 0L && head < 4096L && (head &&& 15L) = 0L &&
    tail >= 0 && tail < 4096 && (tail &&& 15) = 0 &&
    (let h = int head
     let next = (tail + 16) &&& 4095
     let finish = (next + 16) &&& 4095
     next <> h && finish <> h)

let vtdFstsQiOk (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 0x70) = 0

let vtdGstsQiEnabled (gsts: int) : bool =
    not (isOnes32 gsts) && (gsts &&& 0x04000000) <> 0

let vtdFstsPpf (fsts: int) : bool =
    not (isOnes32 fsts) && (fsts &&& 2) <> 0

let vtdIrFaultMatch (fsts: int) (low: int64) (hi: int64) (rid: int) : bool =
    not (isOnes32 fsts) && low <> -1L && hi <> -1L &&
    (fsts &&& 3) = 2 && low = (1L <<< 48) &&
    (hi &&& 65535L) = int64 rid &&
    ((hi >>> 32) &&& 255L) = 0x26L &&
    (hi &&& (1L <<< 63)) <> 0L

let private vtdWait (regs: MmioBase) (off: int<regoff>) (mask: int) (expected: int) =
    let r = regWait32 regs off mask expected (deadlineInMs 100L<ms>)
    if not (waitMatched r) then
        putS (if waitDeviceGone r then "[IOMMU] device gone reg=" else "[IOMMU] timeout reg=")
        putx (int off)
        putS " value="
        putx (regRd32 regs off)
        nl ()
        kernelPanic "VT-d: command timed out"

// The caller serializes access. Each queued invalidation ends in a
// status-write descriptor, so completion covers all preceding operations.
let private vtdInvalidateTry (state: KPtr) (desc: int64) : bool =
    let mutable s = vtdState state
    if kIsNull s.Queue then false
    elif not (vtdGstsQiEnabled (regRd32 s.Regs 0x1C<regoff>)) ||
         not (vtdFstsQiOk (regRd32 s.Regs 0x34<regoff>)) then false
    else
        let tail = s.Tail
        if not (vtdQiHasSpace (regRd64 s.Regs 0x80<regoff>) tail) then false
        else
            let queue = s.Queue
            let donePtr = kAdd queue pageBytes
            // Monotonic non-zero sequence token at donePtr+8 prevents a late
            // completion from a previously timed-out invalidation aliasing this wait.
            let prevTok = kRd32 donePtr 8<bytes>
            let token = if prevTok = 0 || prevTok = -1 then 1 else prevTok + 1
            kWr32 donePtr 8<bytes> token
            kWr32 donePtr 0<bytes> 0
            kWr64 queue (tail * 1<bytes>) desc
            kWr64 queue ((tail + 8) * 1<bytes>) 0L
            let next = (tail + 16) &&& 4095
            // inv_wait_dsc: type=5, SW=1 (bit 5), FN=1 (bit 6) => 0x65L so all
            // prior queued invalidations complete before hardware writes status.
            kWr64 queue (next * 1<bytes>) (((int64 (uint32 token)) <<< 32) ||| 0x65L)
            kWr64 queue ((next + 8) * 1<bytes>) (int64 (paddrOfKva donePtr))
            let finish = (next + 16) &&& 4095
            dmaWmb ()
            regWr64 s.Regs 0x88<regoff> (int64 finish)
            let dl = deadlineInMs 100L<ms>
            let mutable failed = false
            while kRd32 donePtr 0<bytes> <> token && not failed && not (deadlinePassed dl) do
                if not (vtdFstsQiOk (regRd32 s.Regs 0x34<regoff>)) then failed <- true
                else cpuRelax ()
            let ok = not failed && kRd32 donePtr 0<bytes> = token && vtdFstsQiOk (regRd32 s.Regs 0x34<regoff>)
            if ok then
                dmaRmb ()
                s.Tail <- finish
            ok

let private vtdInvalidate (state: KPtr) (desc: int64) =
    if not (vtdInvalidateTry state desc) then kernelPanic "VT-d: queued invalidation timed out"

// Invalidate before reuse. The actual granularity must indicate success;
// a cleared request bit alone can also mean the operation was rejected.
let vtdFlush (state: KPtr) (domain: int) =
    let s = vtdState state
    spinLockK s.Lock
    dmaWmb ()
    if not (kIsNull s.IrTable) then vtdInvalidate state ((int64 domain <<< 16) ||| 0x22L)
    else
        regWr64 s.Regs s.Iotlb ((0xAL <<< 60) ||| (int64 domain <<< 32))
        vtdWait s.Regs (s.Iotlb + 4<regoff>) (sx32 0x86000000L) 0x04000000
    spinUnlockK s.Lock

let private vtdInstallDomain (root: KPtr) (b: Bdf) (pt: KPtr) (domain: int) =
    let bus = bdfBus b * 16<bytes>
    let rootEntry = kRd64 root bus
    let ctx =
        if rootEntry = 0L then
            let table = dmaBufK (dmaPages 1<pages>)
            kWr64 root bus (int64 (paddrOfKva table) ||| 1L)
            table
        else kvaOfPaddr (paddrOf (rootEntry &&& ~~~4095L))
    let dev = kAdd ctx ((int b &&& 255) * 16<bytes>)
    kWr64 dev 8<bytes> ((int64 domain <<< 8) ||| 1L) // AW=1 (39-bit)
    kWr64 dev 0<bytes> (int64 (paddrOfKva pt) ||| 1L)
    let l2 = kAdd pt pageBytes
    kWr64 pt 128<bytes> (int64 (paddrOfKva l2) ||| 3L)
    let mutable i = 0
    while i < 6 do
        let leaf = kAdd pt ((i + 2) * pageBytes)
        kWr64 l2 (i * 8<bytes>) (int64 (paddrOfKva leaf) ||| 3L)
        i <- i + 1

let vtdStart (state: KPtr) (requesters: Bdf[]) (tables: KPtr[]) =
    let m = vtdDiscover requesters
    let cap = regRd64 m 8<regoff>
    let ecap = regRd64 m 16<regoff>
    let iro = int ((ecap >>> 8) &&& 1023L) * 16 + 8
    let fro = int ((cap >>> 24) &&& 1023L) * 16
    // QEMU walks coherent guest RAM even though it does not advertise ECAP.C.
    if (cap &&& 0x200L) = 0L || iro < 0x80 || iro > 4088 || fro < 0x80 || fro > 4080 then
        kernelPanic "VT-d: require legacy 39-bit translation"
    if (regRd32 m 0x1C<regoff> &&& (sx32 0x86000000L)) <> 0 || (regRd32 m 0x34<regoff> &&& 3) <> 0 then
        kernelPanic "VT-d: remapper already active or faulted"
    let mutable s = vtdState state
    s.Regs <- m
    s.Iotlb <- iro * 1<regoff>
    s.Fault <- fro * 1<regoff>
    let root = dmaBufK (dmaPages 2<pages>)
    s.Lock <- kAdd root pageBytes
    for i = 0 to requesters.Length - 1 do
        vtdInstallDomain root requesters.[i] tables.[i] (i + 1)
    dmaWmb ()
    regWr64 m 0x20<regoff> (int64 (paddrOfKva root))
    regWr32 m 0x18<regoff> 0x40000000
    vtdWait m 0x1C<regoff> 0x40000000 0x40000000
    regWr64 m 0x28<regoff> (5L <<< 61)
    vtdWait m 0x2C<regoff> (sx32 0x98000000L) 0x08000000
    regWr64 m s.Iotlb (9L <<< 60) // global invalidation at startup only
    vtdWait m (s.Iotlb + 4<regoff>) (sx32 0x86000000L) 0x02000000
    let te = sx32 0x80000000L
    regWr32 m 0x18<regoff> te
    vtdWait m 0x1C<regoff> te te

// Two preinstalled entries allow the test to send the real controller's
// interrupt through a deliberately mismatched requester without rewriting a
// live entry. All other entries remain non-present.
let vtdInterruptStart (state: KPtr) (b: Bdf) (vector: int<vector>) (apic: int) (test: bool) =
    let mutable s = vtdState state
    if not (kIsNull s.IrTable) then kernelPanic "VT-d: interrupt remapping already started"
    let regs = s.Regs
    let ecap = regRd64 regs 16<regoff>
    if ecap = -1L || (ecap &&& 0xAL) <> 0xAL then kernelPanic "VT-d: interrupt remapping requires QI and IR"
    let table = dmaBufK (dmaPages 1<pages>)
    let low = 1L ||| (int64 (int vector) <<< 16) ||| (int64 (apic &&& 255) <<< 40)
    kWr64 table 0<bytes> low
    kWr64 table 8<bytes> ((1L <<< 18) ||| int64 (int b))
    if test then
        kWr64 table 16<bytes> low
        kWr64 table 24<bytes> ((1L <<< 18) ||| int64 ((int b) ^^^ 1))
    let queue = dmaBufK (dmaPages 2<pages>)
    spinLockK s.Lock
    s.Queue <- queue
    dmaWmb ()
    regWr64 regs 0x90<regoff> (int64 (paddrOfKva s.Queue))
    let te = sx32 0x80000000L
    regWr32 regs 0x18<regoff> (te ||| 0x04000000)
    vtdWait regs 0x1C<regoff> 0x04000000 0x04000000
    regWr64 regs 0xB8<regoff> (int64 (paddrOfKva table))
    regWr32 regs 0x18<regoff> (te ||| 0x04000000 ||| 0x01000000)
    vtdWait regs 0x1C<regoff> 0x01000000 0x01000000
    vtdInvalidate state 0x04L
    regWr32 regs 0x18<regoff> (te ||| 0x04000000 ||| 0x02000000)
    vtdWait regs 0x1C<regoff> 0x02000000 0x02000000
    s.IrTable <- table
    spinUnlockK s.Lock

// Clear installed VT-d IRTEs (indices 0 and 1) and complete a global IEC
// queued invalidation (VT-d spec §6.5.2.4) with an Invalidation Wait (§6.5.2.3).
// Leaves IrTable pinned/non-null so subsequent vtdFlush stays on QI.
let vtdInterruptStop (state: KPtr) : bool =
    let s = vtdState state
    if kIsNull s.IrTable then true
    elif kIsNull s.Queue || kIsNull s.Lock then false
    else
        spinLockK s.Lock
        let nvmeOff = int vtdNvmeIr * 16<bytes>
        let testOff = int vtdTestIr * 16<bytes>
        kWr64 s.IrTable nvmeOff 0L
        kWr64 s.IrTable (nvmeOff + 8<bytes>) 0L
        kWr64 s.IrTable testOff 0L
        kWr64 s.IrTable (testOff + 8<bytes>) 0L
        let ok = vtdInvalidateTry state 0x04L
        spinUnlockK s.Lock
        ok

let vtdRemoveTestIrte (state: KPtr) =
    let s = vtdState state
    if kIsNull s.IrTable then kernelPanic "VT-d: interrupt table not active"
    spinLockK s.Lock
    let testOff = int vtdTestIr * 16<bytes>
    kWr64 s.IrTable testOff 0L
    kWr64 s.IrTable (testOff + 8<bytes>) 0L
    dmaWmb ()
    vtdInvalidate state ((1L <<< 32) ||| 0x14L)
    spinUnlockK s.Lock

let vtdIrFaultPending (state: KPtr) =
    vtdFstsPpf (regRd32 (vtdState state).Regs 0x34<regoff>)

let vtdCheckIrDenied (state: KPtr) (b: Bdf) =
    let s = vtdState state
    spinLockK s.Lock
    let fsts = regRd32 s.Regs 0x34<regoff>
    let low = regRd64 s.Regs s.Fault
    let hi = regRd64 s.Regs (s.Fault + 8<regoff>)
    let valid = vtdIrFaultMatch fsts low hi (int b)
    if valid then regWr64 s.Regs (s.Fault + 8<regoff>) (1L <<< 63)
    else
        putS "[IOMMU] IR FSTS="
        putx fsts
        putS " FRCD="
        putxL hi
        putxL low
        nl ()
    let cleared = valid && (regRd32 s.Regs 0x34<regoff> &&& 3) = 0
    spinUnlockK s.Lock
    cleared

// Consume exactly one fresh, non-PASID DMA permission fault.
let vtdCheckDenied (state: KPtr) (b: Bdf) (addr: DmaAddr) (deviceWrites: bool) =
    let s = vtdState state
    spinLockK s.Lock
    let fsts = regRd32 s.Regs 0x34<regoff>
    let low = regRd64 s.Regs s.Fault
    let hi = regRd64 s.Regs (s.Fault + 8<regoff>)
    let kind = if deviceWrites then 2L else 3L // valid bit plus read indicator
    let reason = if deviceWrites then 5L else 6L
    let valid = (fsts &&& 3) = 2 && low = dmaRaw addr && (hi >>> 62 &&& 3L) = kind && (hi &&& 65535L) = int64 (int b) && ((hi >>> 32) &&& 255L) = reason
    if valid then regWr64 s.Regs (s.Fault + 8<regoff>) (1L <<< 63)
    elif (hi &&& 65535L) = int64 (int b) then
        putS "[IOMMU] FSTS="
        putx fsts
        putS " FRCD="
        putxL hi
        putxL low
        nl ()
    let cleared = valid && (regRd32 s.Regs 0x34<regoff> &&& 3) = 0
    spinUnlockK s.Lock
    cleared
