[<AutoOpen>]
module AmdVi

// AMD IOMMU specification: IVRS (5.2), device/page tables (2.2),
// command and event rings (2.4/2.5). This is the single, static q35 unit.
let private devTableReg = 0x0000<regoff>
let private cmdBaseReg = 0x0008<regoff>
let private eventBaseReg = 0x0010<regoff>
let private controlReg = 0x0018<regoff>
let private exclusionReg = 0x0020<regoff>
let private featureReg = 0x0030<regoff>
let private cmdHeadReg = 0x2000<regoff>
let private cmdTailReg = 0x2008<regoff>
let private eventHeadReg = 0x2010<regoff>
let private eventTailReg = 0x2018<regoff>
let private statusReg = 0x2020<regoff>

let private addrMask = 0x000FFFFFFFFFF000L
let private rw = (1L <<< 61) ||| (1L <<< 62)
let private running = 0x18L // Command buffer and event log both running.
let private statusAck = 7L // W1C: completion, event interrupt and event overflow.
let private entryBytes = 16<bytes>
let private cmdEntries = 256
let private cmdRingLen = 8L <<< 56 // log2(256) entries, each 16 bytes.
let private eventPages = 8
let private eventRingBytes = eventPages * pageBytes
let private eventRingLen = 11L <<< 56 // 2048 entries: one denied 4 KiB write can fault 1024 times.
let private invalDte = 2L <<< 60
let private invalPages = 3L <<< 60
let private invalAll = 8L <<< 60
let private allPages = 0x7FFFFFFFFFFFF003L // Whole domain, S=1 and PDE=1.

[<Struct; RawOverlay>]
type private AmdViState =
    { mutable Regs: MmioBase
      mutable Commands: KPtr
      mutable Events: KPtr
      mutable DeviceTable: KPtr
      mutable InterruptTable: KPtr
      mutable Completion: KPtr // Completion at +0, ring lock at +8.
      mutable Next: int
      mutable Pending: int }

let private amdViState (state: KPtr) = overlay<AmdViState> state

let private ridOf (b: Bdf) = int b
let private requesterDte (table: KPtr) (b: Bdf) = kAdd table (ridOf b * 32<bytes>)

let amdViNvmeIr : AmdIrIndex = 0<amdir>
let amdViTestIr : AmdIrIndex = 1<amdir>

let amdViStatusOk (status: int64) : bool =
    status <> -1L && (status &&& 0x19L) = 0x18L

let amdViCmdHasSpace (headBytes: int64) (nextIdx: int) (pending: int) (count: int) : bool =
    headBytes >= 0L && headBytes < 4096L && (headBytes &&& 15L) = 0L &&
    nextIdx >= 0 && nextIdx < 256 &&
    pending >= 0 && count > 0 && pending + count < 256 &&
    (let headIdx = int (headBytes >>> 4)
     let mutable ok = true
     let mutable k = 1
     while k <= count && ok do
         if ((nextIdx + k) &&& 255) = headIdx then ok <- false
         k <- k + 1
     ok)

let amdViEventOffsetValid (off: int64) : bool =
    off >= 0L && off < 32768L && (off &&& 15L) = 0L

// AMD IOMMU spec (Pub #48882) event code 0x8 = INVALID_DEVICE_REQUEST.
// The 3-bit Type subfield at bits [50:48] classifies:
//   000b = read / non-posted write to interrupt address range
//   001b = pretranslated transaction with I=0 or V=0
//   010b = port I/O space transaction with IoCtl=00b
//   011b = posted write to system management range (or ATS w/ HtAtsResv=1)
//   100b = read / non-posted write to system management range
// Linux drivers/iommu/amd/ (EVENT_TYPE_INV_DEV_REQ = 0x8) does not filter
// on Type for interrupt remapping faults, and posted MSI aborts do not map
// unambiguously to Type=000b (QEMU does not log IR aborts in the event ring).
// Stay conservative and match event code 0x8.
let amdViEventIsIrFault (word: int64) : bool =
    word <> -1L && ((word >>> 60) &&& 15L) = 8L

let amdViIrFaultMatch (word: int64) (rid: int) : bool =
    amdViEventIsIrFault word && int (word &&& 0xFFFFL) = rid

let private tableAddress (k: KPtr) : int64 =
    let p = int64 (paddrOfKva k)
    if p = 0L || p &&& addrMask <> p then kernelPanic "[AMDVI] invalid table address"
    p

let private findIvhd () : KPtr =
    if acpiIvrs = acpiNone then kernelPanic "[AMDVI] missing IVRS"
    let table = kvaOfPaddr acpiIvrs
    let length = kRd32 table 4<bytes> * 1<bytes>
    if kRd32 table 0<bytes> <> 0x53525649 || kRd8 table 8<bytes> <> 1 ||
       length < 48<bytes> || length > 1048576<bytes> || acpiSum table length <> 0 then
        kernelPanic "[AMDVI] invalid IVRS header or checksum"

    let mutable off = 48<bytes>
    let mutable legacy = kptrNull
    let mutable extended = kptrNull
    while off < length do
        if length - off < 4<bytes> then kernelPanic "[AMDVI] truncated IVRS block"
        let block = kAdd table off
        let kind = kRd8 block 0<bytes>
        let size = kRd16 block 2<bytes> * 1<bytes>
        let header = if kind = 0x10 then 24<bytes> else 40<bytes>
        if (kind <> 0x10 && kind <> 0x11) || size < header || size > length - off then
            kernelPanic "[AMDVI] unsupported IVRS block or length"
        if kRd16 block 16<bytes> <> 0 then kernelPanic "[AMDVI] nonzero IVHD PCI segment"
        if kind = 0x10 then
            if not (kIsNull legacy) then kernelPanic "[AMDVI] multiple legacy IVHDs"
            legacy <- block
        else
            if not (kIsNull extended) then kernelPanic "[AMDVI] multiple extended IVHDs"
            extended <- block
        off <- off + size

    // q35 describes the same unit and device scopes in both blocks. Type 11h
    // also tells us when QEMU host address translation is disabled (HATDis).
    if kIsNull legacy || kIsNull extended then kernelPanic "[AMDVI] missing IVHD"
    let scopes = (kRd16 extended 2<bytes> * 1<bytes>) - 40<bytes>
    if kRd32 legacy 4<bytes> <> kRd32 extended 4<bytes> ||
       kRd64 legacy 8<bytes> <> kRd64 extended 8<bytes> ||
       (kRd16 legacy 2<bytes> * 1<bytes>) - 24<bytes> <> scopes then
        kernelPanic "[AMDVI] inconsistent IVHDs"
    if kRd32 extended 20<bytes> &&& 1 <> 0 then kernelPanic "[AMDVI] host address translation disabled"
    off <- 0<bytes>
    while off < scopes do
        if kRd8 legacy (24<bytes> + off) <> kRd8 extended (40<bytes> + off) then
            kernelPanic "[AMDVI] inconsistent IVHD device scopes"
        off <- off + 1<bytes>
    extended

// Resolve the PCI function to the requester ID QEMU sees. Bit 16 marks an alias;
// sharing a requester ID with an admitted device isn't safe.
let private ivhdRequester (ivhd: KPtr) (rid: int) : int =
    let length = kRd16 ivhd 2<bytes> * 1<bytes>
    let mutable off = 40<bytes>
    let mutable rangeStart = -1
    let mutable rangeAlias = -1
    let mutable result = -1
    while off < length do
        let kind = kRd8 ivhd off
        let size = if kind >= 0x40 then 8<bytes> else 4<bytes>
        if size > length - off then kernelPanic "[AMDVI] truncated IVHD device entry"
        let id = kRd16 ivhd (off + 1<bytes>)
        let mutable selected = -1
        if rangeStart >= 0 && kind <> 4 then kernelPanic "[AMDVI] unterminated IVHD device range"
        if kind = 1 then selected <- rid // All devices
        elif kind = 2 then
            if id = rid then selected <- id
        elif kind = 0x42 then // Alias Select
            if id = rid then selected <- 0x10000 ||| kRd16 ivhd (off + 5<bytes>)
        elif kind = 3 || kind = 0x43 then // Start of (alias) range
            rangeStart <- id
            rangeAlias <- if kind = 3 then -1 else kRd16 ivhd (off + 5<bytes>)
        elif kind = 4 then
            if rangeStart < 0 || id < rangeStart then kernelPanic "[AMDVI] invalid IVHD device range"
            if rid >= rangeStart && rid <= id then
                selected <- if rangeAlias < 0 then rid else 0x10000 ||| rangeAlias
            rangeStart <- -1
        elif kind <> 0 && kind <> 0x40 && kind <> 0x48 then // Pads and special (IOAPIC) devices.
            kernelPanic "[AMDVI] unsupported IVHD device entry"
        if selected >= 0 then
            if result >= 0 && result <> selected then kernelPanic "[AMDVI] conflicting IVHD device scopes"
            result <- selected
        off <- off + size
    if rangeStart >= 0 then kernelPanic "[AMDVI] unterminated IVHD device range"
    result

// Q35 advertises the platform IOAPIC only with intremap=on. Its trusted
// legacy GSIs keep their existing routing; no PCI requester may use its RID.
let private amdViIoapicRequester (ivhd: KPtr) : int =
    let length = kRd16 ivhd 2<bytes> * 1<bytes>
    let mutable off = 40<bytes>
    let mutable requester = -1
    while off < length do
        let kind = kRd8 ivhd off
        let size = if kind >= 0x40 then 8<bytes> else 4<bytes>
        if size > length - off then kernelPanic "[AMDVI] truncated IVHD device entry"
        if kind = 0x48 && kRd8 ivhd (off + 7<bytes>) = 1 then
            if requester >= 0 then kernelPanic "[AMDVI] multiple IOAPIC requesters"
            requester <- kRd16 ivhd (off + 5<bytes>)
        off <- off + size
    if requester < 0 then kernelPanic "[AMDVI] interrupt remapping requires an IVHD IOAPIC scope"
    requester

let private mapUnit (ivhd: KPtr) : MmioBase =
    let rid = kRd16 ivhd 4<bytes>
    let b = bdfOf (rid >>> 8) ((rid >>> 3) &&& 31) (rid &&& 7)
    let cap = kRd16 ivhd 6<bytes>
    if pciRd32 b 0<regoff> <> 0x14191022 || cap < 0x40 || cap > 0xE8 || cap &&& 3 <> 0 then
        kernelPanic "[AMDVI] invalid IOMMU PCI function or capability offset"
    let header = pciRd32 b (cap * 1<regoff>)
    if header &&& 0x080700FF <> 0x0803000F then kernelPanic "[AMDVI] invalid IOMMU capability"
    let baseAddr = kRd64 ivhd 8<bytes>
    let capLo = u32ToI64 (pciRd32 b ((cap + 4) * 1<regoff>))
    let capHi = u32ToI64 (pciRd32 b ((cap + 8) * 1<regoff>))
    if baseAddr = 0L || baseAddr <> ((capHi <<< 32) ||| (capLo &&& 0xFFFFC000L)) then
        kernelPanic "[AMDVI] invalid IOMMU MMIO base"
    let phys = paddrOf baseAddr
    if pageMapIdentityRangeP phys (int (4 * pageBytes)) <> 1 then kernelPanic "[AMDVI] cannot map MMIO"
    let m = mmioOf (int64 (kvaOfPaddr phys))
    let features = regRd64 m featureReg
    if features = -1L || features &&& (1L <<< 6) = 0L ||
       features <> kRd64 ivhd 24<bytes> then
        kernelPanic "[AMDVI] invalid MMIO extended features"
    m

let private enqueue (state: KPtr) (lo: int64) (hi: int64) =
    let mutable s = amdViState state
    if s.Pending >= cmdEntries - 1 then kernelPanic "[AMDVI] command ring full"
    let off = s.Next * entryBytes
    kWr64 s.Commands off lo
    kWr64 s.Commands (off + 8<bytes>) hi
    s.Next <- (s.Next + 1) &&& (cmdEntries - 1)
    s.Pending <- s.Pending + 1

let private eventOffset (regs: MmioBase) (r: int<regoff>) : int<bytes> =
    let off = regRd64 regs r
    if not (amdViEventOffsetValid off) then
        kernelPanic "[AMDVI] invalid event pointer"
    int off * 1<bytes>

let private checkedEvent (events: KPtr) (off: int<bytes>) : int64 =
    let word = kRd64 events off
    let code = (word >>> 60) &&& 15L
    if code <> 2L then kernelPanic "[AMDVI] unexpected IOMMU event (table or command error)"
    word

let private nextEvent (off: int<bytes>) : int<bytes> = (off + entryBytes) % eventRingBytes

let private waitCommands (state: KPtr) =
    let mutable s = amdViState state
    let completion = s.Completion
    let regs = s.Regs
    // Completion Wait, Store and Fence, no interrupt. A fresh token proves
    // completion across wrap; the head register reports queue consumption,
    // not invalidation completion, and need not equal the modulo tail.
    let token = (kRd64 completion 0<bytes> + 1L) &&& 0xFFFFFFFFL
    enqueue state ((1L <<< 60) ||| tableAddress completion ||| 5L) token
    dmaWmb ()
    let tail = int64 (s.Next * entryBytes)
    regWr64 regs cmdTailReg tail
    let deadline = deadlineInMs 100L<ms>
    while kRd64 completion 0<bytes> <> token do
        if not (amdViStatusOk (regRd64 regs statusReg)) then kernelPanic "[AMDVI] command or event log stopped"
        if deadlinePassed deadline then kernelPanic "[AMDVI] command completion timeout"
        cpuRelax ()
    let status = regRd64 regs statusReg
    if not (amdViStatusOk status) then kernelPanic "[AMDVI] command or event log stopped"
    // QEMU can keep processing commands after reporting an illegal command.
    // Check errors here without consuming fault evidence before its caller checks it.
    let mutable off = eventOffset regs eventHeadReg
    let limit = eventOffset regs eventTailReg
    dmaRmb ()
    while off <> limit do
        checkedEvent s.Events off |> ignore
        off <- nextEvent off
    s.Pending <- 0

let private invalidateDte (state: KPtr) (rid: int) =
    if (amdViState state).Pending >= cmdEntries - 3 then waitCommands state
    enqueue state (invalDte ||| int64 rid) 0L

let private installDomain (table: KPtr) (b: Bdf) (pt: KPtr) (domain: int) =
    // IOVA 0x400000000 uses root index 16. Permissions apply at every level.
    let l2 = kAdd pt pageBytes
    kWr64 pt (16 * 8<bytes>) (tableAddress l2 ||| rw ||| (2L <<< 9) ||| 1L)
    let mutable i = 0
    while i < 6 do
        let l1 = kAdd pt ((i + 2) * pageBytes)
        kWr64 l2 (i * 8<bytes>) (tableAddress l1 ||| rw ||| (1L <<< 9) ||| 1L)
        i <- i + 1
    let dte = requesterDte table b
    kWr64 dte 8<bytes> (int64 domain)
    kWr64 dte 0<bytes> (tableAddress pt ||| rw ||| (3L <<< 9) ||| 3L)

let amdViStart (state: KPtr) (requesters: Bdf[]) (tables: KPtr[]) (remap: bool) =
    if pciTabFull <> 0 || pciAssignFail <> 0 || pciAssigned <> 0 then
        kernelPanic "[AMDVI] PCI enumeration disagrees with firmware"
    let ivhd = findIvhd ()
    let ioapic = if remap then amdViIoapicRequester ivhd else -1
    // QEMU's page-fault record contains devfn, not bus. Admit only root-bus
    // requesters so faults name the exact, unique requester ID.
    for b in requesters do
        if bdfBus b <> 0 || ivhdRequester ivhd (ridOf b) <> ridOf b then
            kernelPanic "[AMDVI] device has no direct root-bus IVHD scope"
    let mutable i = 0
    let mutable present = 0
    while i < pciCount () do
        let devId = ridOf (pciEntBdf i)
        let requester = ivhdRequester ivhd devId
        let effective = requester &&& 0xFFFF
        if requester < 0 then kernelPanic "[AMDVI] unknown DMA requester ID"
        if effective = ioapic then kernelPanic "[AMDVI] PCI requester shares IOAPIC ID"
        for b in requesters do
            if effective = ridOf b then
                if devId <> effective then kernelPanic "[AMDVI] shared DMA requester ID"
                present <- present + 1
        i <- i + 1
    if present <> requesters.Length then kernelPanic "[AMDVI] requester not enumerated"

    let regs = mapUnit ivhd
    if regRd64 regs controlReg &&& 1L <> 0L then kernelPanic "[AMDVI] already started"
    let mutable s = amdViState state
    s.Regs <- regs
    // V=0 (or V=TV=1 with mode 0) is passthrough in QEMU. V=1/TV=0
    // instead blocks DMA, including requesters that have no assigned domain.
    // Use all 65536 DTEs: QEMU doesn't bound requester lookup by DevTabSize.
    let deviceTable = pageAllocContiguousK 512
    let rings = pageAllocContiguousK (eventPages + 2)
    let tablePhys = tableAddress deviceTable
    let cmdPhys = tableAddress rings
    let completion = kAdd rings pageBytes
    s.DeviceTable <- deviceTable
    s.Commands <- rings
    s.Completion <- completion
    s.Events <- kAdd completion pageBytes
    kZero rings (eventRingBytes + 2 * pageBytes)
    i <- 0
    while i < 65536 do
        let off = i * 32<bytes>
        kWr64 deviceTable off 1L
        kWr64 deviceTable (off + 8<bytes>) 0L
        // InterruptValid / IntCtl=abort, until an IRQ owner is installed.
        kWr64 deviceTable (off + 16<bytes>) (if ioapic >= 0 && i <> ioapic then 1L else 0L)
        kWr64 deviceTable (off + 24<bytes>) 0L
        i <- i + 1

    for j = 0 to requesters.Length - 1 do
        installDomain deviceTable requesters.[j] tables.[j] (j + 1)

    regWr64 regs controlReg 0L
    if not (waitMatched (regWait32 regs statusReg (int running) 0 (deadlineInMs 100L<ms>))) then
        kernelPanic "[AMDVI] cannot stop firmware rings"
    regWr64 regs statusReg statusAck
    regWr64 regs exclusionReg 0L
    regWr64 regs devTableReg (tablePhys ||| 511L)
    regWr64 regs cmdBaseReg (cmdPhys ||| cmdRingLen)
    regWr64 regs eventBaseReg (tableAddress s.Events ||| eventRingLen)
    regWr64 regs cmdHeadReg 0L
    regWr64 regs cmdTailReg 0L
    regWr64 regs eventHeadReg 0L
    regWr64 regs eventTailReg 0L
    dmaWmb ()
    regWr64 regs controlReg 0x1005L // IommuEn, EventLogEn, CmdBufEn.
    if regRd64 regs controlReg <> 0x1005L then kernelPanic "[AMDVI] cannot enable translation"
    enqueue state invalAll 0L
    // QEMU initially gives existing PCI address spaces a passthrough region.
    // INV_DEVTAB_ENTRY switches each one to the region selected by its DTE.
    i <- 0
    while i < pciCount () do
        let requester = ivhdRequester ivhd (ridOf (pciEntBdf i)) &&& 0xFFFF
        invalidateDte state requester
        i <- i + 1
    waitCommands state

let private invalidateInterrupts (state: KPtr) (b: Bdf) =
    let s = amdViState state
    if not (amdViCmdHasSpace (regRd64 s.Regs cmdHeadReg) s.Next s.Pending 2) then
        kernelPanic "[AMDVI] command ring full"
    enqueue state ((5L <<< 60) ||| int64 (ridOf b)) 0L
    waitCommands state

let amdViInterruptStart (state: KPtr) (b: Bdf) (vector: int<vector>) (apic: int) (test: bool) =
    let mutable s = amdViState state
    let dte = requesterDte s.DeviceTable b
    if not (kIsNull s.InterruptTable) || kRd64 dte 0<bytes> &&& 3L <> 3L then
        kernelPanic "[AMDVI] invalid IRQ owner"
    if kRd64 dte 16<bytes> <> 1L then kernelPanic "[AMDVI] interrupt remapping not requested"
    // GAEn is off. Use a 32-bit IRTE for every possible 11-bit index:
    // QEMU masks the incoming MSI data but does not enforce IntTabLen.
    let table = pageAllocContiguousK 2
    let baseAddr = tableAddress table
    kZero table (2 * pageBytes)
    let irte = (int vector <<< 16) ||| ((apic &&& 255) <<< 8) ||| 1
    kWr32 table (int amdViNvmeIr * 4<bytes>) irte
    if test then kWr32 table (int amdViTestIr * 4<bytes>) irte
    let lock = kAdd s.Completion 8<bytes>
    spinLockK lock
    // IntCtl=remap, length=2^11, InterruptValid=1. DMA translation fields
    // stay in the first two qwords and are not changed here.
    kWr64 dte 16<bytes> ((2L <<< 60) ||| baseAddr ||| (11L <<< 1) ||| 1L)
    invalidateDte state (ridOf b)
    invalidateInterrupts state b
    s.InterruptTable <- table
    spinUnlockK lock

// Clear installed AMD-Vi IRTEs (indices 0 and 1) and complete
// INVALIDATE_INTERRUPT_TABLE + COMPLETION_WAIT.
let amdViInterruptStop (state: KPtr) (b: Bdf) : bool =
    let mutable s = amdViState state
    if kIsNull s.InterruptTable then true
    elif kIsNull s.Commands || kIsNull s.Completion then false
    else
        let lock = kAdd s.Completion 8<bytes>
        spinLockK lock
        kWr32 s.InterruptTable (int amdViNvmeIr * 4<bytes>) 0
        kWr32 s.InterruptTable (int amdViTestIr * 4<bytes>) 0
        let status = regRd64 s.Regs statusReg
        let head = regRd64 s.Regs cmdHeadReg
        if not (amdViStatusOk status) || not (amdViCmdHasSpace head s.Next s.Pending 2) then
            dmaWmb ()
            spinUnlockK lock
            false
        else
            let compPhys = tableAddress s.Completion
            let token = (kRd64 s.Completion 0<bytes> + 1L) &&& 0xFFFFFFFFL
            enqueue state ((5L <<< 60) ||| int64 (ridOf b)) 0L
            enqueue state ((1L <<< 60) ||| compPhys ||| 5L) token
            dmaWmb ()
            regWr64 s.Regs cmdTailReg (int64 (s.Next * entryBytes))
            let dl = deadlineInMs 100L<ms>
            let mutable stopped = false
            while kRd64 s.Completion 0<bytes> <> token && not stopped && not (deadlinePassed dl) do
                if not (amdViStatusOk (regRd64 s.Regs statusReg)) then stopped <- true
                else cpuRelax ()
            let ok = not stopped && kRd64 s.Completion 0<bytes> = token && amdViStatusOk (regRd64 s.Regs statusReg)
            if ok then
                dmaRmb ()
                s.Pending <- 0
            spinUnlockK lock
            ok

let amdViRemoveTestIrte (state: KPtr) (b: Bdf) =
    let s = amdViState state
    if kIsNull s.InterruptTable then kernelPanic "[AMDVI] interrupt table not active"
    let lock = kAdd s.Completion 8<bytes>
    spinLockK lock
    kWr32 s.InterruptTable (int amdViTestIr * 4<bytes>) 0
    invalidateInterrupts state b
    spinUnlockK lock

let amdViFlush (state: KPtr) (domain: int) =
    let s = amdViState state
    let lock = kAdd s.Completion 8<bytes>
    spinLockK lock
    if not (amdViCmdHasSpace (regRd64 s.Regs cmdHeadReg) s.Next s.Pending 2) then
        kernelPanic "[AMDVI] command ring full"
    enqueue state (invalPages ||| (int64 domain <<< 32)) allPages
    waitCommands state
    spinUnlockK lock

// Read-only poll for a pending AMD-Vi INVALID_DEVICE_REQUEST (IR fault) event.
// Returns false safely when rings are inactive, stopped, overflowed, disconnected,
// or when running under QEMU (which does not log IR aborts in the event ring).
let amdViIrFaultPending (state: KPtr) : bool =
    let s = amdViState state
    if kIsNull s.Events || kIsNull s.InterruptTable then false
    elif not (amdViStatusOk (regRd64 s.Regs statusReg)) then false
    else
        let head = regRd64 s.Regs eventHeadReg
        let tail = regRd64 s.Regs eventTailReg
        if not (amdViEventOffsetValid head) || not (amdViEventOffsetValid tail) || head = tail then false
        else
            dmaRmb ()
            let mutable off = int head * 1<bytes>
            let limit = int tail * 1<bytes>
            let mutable steps = 0
            let mutable found = false
            while not found && off <> limit && steps < eventRingBytes / entryBytes do
                if amdViEventIsIrFault (kRd64 s.Events off) then found <- true
                off <- nextEvent off
                steps <- steps + 1
            found

// Consume a matching prefix of INVALID_DEVICE_REQUEST events for requester b.
// Never discards another requester's or another event class's entry.
let amdViCheckIrDenied (state: KPtr) (b: Bdf) : bool =
    let s = amdViState state
    if kIsNull s.Events || kIsNull s.InterruptTable || kIsNull s.Completion then false
    else
        let regs = s.Regs
        let lock = kAdd s.Completion 8<bytes>
        spinLockK lock
        let mutable consumed = false
        if amdViStatusOk (regRd64 regs statusReg) then
            let headRaw = regRd64 regs eventHeadReg
            let tailRaw = regRd64 regs eventTailReg
            if amdViEventOffsetValid headRaw && amdViEventOffsetValid tailRaw then
                let head = int headRaw * 1<bytes>
                let tail = int tailRaw * 1<bytes>
                dmaRmb ()
                let mutable off = head
                let mutable matches = true
                let rid = ridOf b
                while matches && off <> tail do
                    matches <- amdViIrFaultMatch (kRd64 s.Events off) rid
                    if matches then off <- nextEvent off
                if head <> off then
                    regWr64 regs eventHeadReg (int64 off)
                    if off = tail then regWr64 regs statusReg 2L
                    consumed <- true
        spinUnlockK lock
        consumed

let amdViCheckDenied (state: KPtr) (b: Bdf) (addr: DmaAddr) (deviceWrites: bool) =
    let s = amdViState state
    if kIsNull s.Events || kIsNull s.Completion then false
    else
        let regs = s.Regs
        let lock = kAdd s.Completion 8<bytes>
        spinLockK lock
        let status = regRd64 regs statusReg
        let mutable consumed = false
        let mutable missingIova = false
        let mutable stopped = false
        if amdViStatusOk status then
            let headRaw = regRd64 regs eventHeadReg
            let tailRaw = regRd64 regs eventTailReg
            if amdViEventOffsetValid headRaw && amdViEventOffsetValid tailRaw then
                let head = int headRaw * 1<bytes>
                let tail = int tailRaw * 1<bytes>
                dmaRmb ()
                let finish = dmaAdd addr (bytesI64 pageBytes)
                let mutable off = head
                let mutable matches = true
                // Never acknowledge another requester's events. Consume only the
                // matching prefix, leaving the next fault for its own domain.
                while matches && off <> tail do
                    let word = checkedEvent s.Events off
                    let source = int (word &&& 0xFFFFL)
                    let writes = word &&& (1L <<< 49) <> 0L
                    let iova = dmaOfDevice (kRd64 s.Events (off + 8<bytes>))
                    matches <- writes = deviceWrites && source = ridOf b && (iova = 0L<dma> || (iova >= addr && iova < finish))
                    if matches then
                        missingIova <- missingIova || iova = 0L<dma>
                        off <- nextEvent off
                if head <> off then
                    regWr64 regs eventHeadReg (int64 off)
                    if off = tail then regWr64 regs statusReg 2L
                    consumed <- true
        elif status <> -1L then
            stopped <- true
        spinUnlockK lock
        if stopped then kernelPanic "[AMDVI] event log stopped or overflowed"
        if missingIova then putS "[IOMMU] AMD-Vi event missing IOVA; require QEMU trace\n"
        consumed
