[<AutoOpen>]
module Iommu

[<Struct>]
type IoDomain = private IoDomain of DmaBuf

// The kernel constructs each domain once. Its descriptor and page tables are
// pinned for the controller lifetime. A controller can change only its own
// leaves; it never receives a requester selector or the unit's register grant.
let ioNoDomain = IoDomain 0<dmabuf>
let ioDomainPresent (IoDomain d) = dmaBufValid d
let ioBase = dmaOfDevice 0x400000000L
let ioSlot (page: int<pages>) = dmaAdd ioBase (pagesToBytes page)

let private ioOwner = 0<bytes>
let private ioRequester = 8<bytes>
let private ioNumber = 12<bytes>
let private ioUnit = 16<bytes>
let private ioIsAmd = 24<bytes>
let private ioHasIr = 28<bytes>

let private ioSelf () =
    let pid = getMyPid ()
    int64 (procIdentityOf (pid * 1<pid>) (procSerialOf pid))

let private ioCheckOwner (IoDomain d) =
    if not (dmaBufValid d) then kptrNull
    else
        let k = dmaBufK d
        if kRd64 k ioOwner = ioSelf () then k else kptrNull

let private ioRequire (domain: IoDomain) =
    let k = ioCheckOwner domain
    if kIsNull k then kernelPanic "IOMMU: no domain authority"
    k

// Only the current owner may move a domain to a newly wired process.
// Process serial is part of the owner identity; PID reuse cannot revive it.
let ioMoveDomain (domain: IoDomain) (owner: ProcIdentity) =
    if ioDomainPresent domain then
        if owner = 0L<procidentity> then kernelPanic "IOMMU: invalid domain transfer"
        let k = ioRequire domain
        kWr64 k ioOwner (int64 owner)

let ioBindDomain (k: KPtr) (off: int<bytes>) (b: Bdf) (domain: IoDomain) =
    let (IoDomain d) = domain
    if dmaBufValid d && kRd32 (ioRequire domain) ioRequester <> int b then
        kernelPanic "IOMMU: domain grant belongs to a different requester"
    kWr32 k off (int d)
let ioLoadDomain (k: KPtr) (off: int<bytes>) = IoDomain (kRd32 k off * 1<dmabuf>)

let ioStopMaster (b: Bdf) =
    pciWr16 b 4<regoff> (pciRd16 b 4<regoff> &&& ~~~4)
    if (pciRd16 b 4<regoff> &&& 4) <> 0 then kernelPanic "IOMMU: cannot disable bus mastering"

let ioMakeDomains (requesters: Bdf[]) (irqRemap: bool) =
    if ioSelf () <> 0L || requesters.Length = 0 || (irqRemap && requesters.Length <> 1) then
        kernelPanic "IOMMU: invalid boot domain topology"
    if (acpiIvrs = acpiNone) = (acpiDmar = acpiNone) then kernelPanic "IOMMU: require exactly one remapper"
    let amd = acpiIvrs <> acpiNone
    let unit = dmaBufK (dmaPages 1<pages>)
    let tables = Array.zeroCreate<KPtr> requesters.Length
    let domains = Array.create requesters.Length ioNoDomain
    for i = 0 to requesters.Length - 1 do
        let b = requesters.[i]
        for j = 0 to i - 1 do
            if requesters.[j] = b then kernelPanic "IOMMU: duplicate requester"
        // Leave masters off until the driver resets the controller and maps queues.
        ioStopMaster b
        let d = dmaPages 9<pages>
        let k = dmaBufK d
        kWr32 k ioRequester (int b)
        kWr32 k ioNumber (i + 1)
        kWrPtr k ioUnit unit
        kWr32 k ioIsAmd (if amd then 1 else 0)
        kWr32 k ioHasIr (if irqRemap then 1 else 0)
        tables.[i] <- kAdd k pageBytes
        domains.[i] <- IoDomain d
    if amd then amdViStart unit requesters tables irqRemap else vtdStart unit requesters tables
    domains

let ioDomainAmd (d: IoDomain) = kRd32 (ioRequire d) ioIsAmd <> 0
let ioDomainIr (d: IoDomain) = ioDomainPresent d && kRd32 (ioRequire d) ioHasIr <> 0
let private ioDomainBdf (k: KPtr) = kRd32 k ioRequester * 1<bdf>

let private ioScopedIr (d: IoDomain) =
    let k = ioRequire d
    if kRd32 k ioHasIr = 0 then kernelPanic "IOMMU: interrupt remapping was not delegated"
    k

let ioInterruptStart (d: IoDomain) (vector: int<vector>) (apic: int) (test: bool) =
    let k = ioScopedIr d
    let unit = kRdPtr k ioUnit
    let b = ioDomainBdf k
    if kRd32 k ioIsAmd <> 0 then amdViInterruptStart unit b vector apic test
    else vtdInterruptStart unit b vector apic test

// Mirror VtdState (os/vtd.fs) and AmdViState (os/amdvi.fs) for IR teardown
// while keeping os/vtd.fs and os/amdvi.fs untouched. Follow-up wave can move
// these helpers into those modules directly.
[<Struct; RawOverlay>]
type private VtdIrState =
    { mutable Regs: MmioBase
      mutable Iotlb: int<regoff>
      mutable Fault: int<regoff>
      mutable Lock: KPtr
      mutable Queue: KPtr
      mutable Tail: int
      mutable IrTable: KPtr }

[<Struct; RawOverlay>]
type private AmdViIrState =
    { mutable Regs: MmioBase
      mutable Commands: KPtr
      mutable Events: KPtr
      mutable DeviceTable: KPtr
      mutable InterruptTable: KPtr
      mutable Completion: KPtr // Completion at +0, ring lock at +8.
      mutable Next: int
      mutable Pending: int }

// Clear installed VT-d IRTEs (indices 0 and 1) and complete a global IEC
// queued invalidation (VT-d spec §6.5.2.4) with an Invalidation Wait (§6.5.2.3).
// Leaves IrTable pinned/non-null so subsequent vtdFlush stays on QI.
let private vtdIrStop (state: KPtr) : bool =
    let mutable s = overlay<VtdIrState> state
    if kIsNull s.IrTable then true
    elif kIsNull s.Queue || kIsNull s.Lock then false
    else
        spinLockK s.Lock
        kWr64 s.IrTable 0<bytes> 0L
        kWr64 s.IrTable 8<bytes> 0L
        kWr64 s.IrTable 16<bytes> 0L
        kWr64 s.IrTable 24<bytes> 0L
        let tail = s.Tail
        let queue = s.Queue
        let donePtr = kAdd queue pageBytes
        kWr32 donePtr 0<bytes> 0
        kWr64 queue (tail * 1<bytes>) 0x04L
        kWr64 queue ((tail + 8) * 1<bytes>) 0L
        let next = (tail + 16) &&& 4095
        kWr64 queue (next * 1<bytes>) ((1L <<< 32) ||| 0x25L)
        kWr64 queue ((next + 8) * 1<bytes>) (int64 (paddrOfKva donePtr))
        let finish = (next + 16) &&& 4095
        dmaWmb ()
        regWr64 s.Regs 0x88<regoff> (int64 finish)
        let dl = deadlineInMs 100L<ms>
        while kRd32 donePtr 0<bytes> = 0 && not (deadlinePassed dl) do cpuRelax ()
        let ok = kRd32 donePtr 0<bytes> = 1
        if ok then
            dmaRmb ()
            s.Tail <- finish
        spinUnlockK s.Lock
        ok

// Clear installed AMD-Vi IRTEs (indices 0 and 1) and complete
// INVALIDATE_INTERRUPT_TABLE + COMPLETION_WAIT.
let private amdViIrStop (state: KPtr) (b: Bdf) : bool =
    let mutable s = overlay<AmdViIrState> state
    if kIsNull s.InterruptTable then true
    elif kIsNull s.Commands || kIsNull s.Completion then false
    else
        let lock = kAdd s.Completion 8<bytes>
        spinLockK lock
        if s.Pending >= 254 then
            spinUnlockK lock
            false
        else
            kWr32 s.InterruptTable 0<bytes> 0
            kWr32 s.InterruptTable 4<bytes> 0
            let compPhys = int64 (paddrOfKva s.Completion)
            let token = (kRd64 s.Completion 0<bytes> + 1L) &&& 0xFFFFFFFFL
            let off1 = s.Next * 16<bytes>
            kWr64 s.Commands off1 ((5L <<< 60) ||| int64 (int b))
            kWr64 s.Commands (off1 + 8<bytes>) 0L
            let next1 = (s.Next + 1) &&& 255
            let off2 = next1 * 16<bytes>
            kWr64 s.Commands off2 ((1L <<< 60) ||| compPhys ||| 5L)
            kWr64 s.Commands (off2 + 8<bytes>) token
            let next2 = (next1 + 1) &&& 255
            s.Next <- next2
            s.Pending <- s.Pending + 2
            dmaWmb ()
            regWr64 s.Regs 0x2008<regoff> (int64 (next2 * 16<bytes>))
            let dl = deadlineInMs 100L<ms>
            while kRd64 s.Completion 0<bytes> <> token && not (deadlinePassed dl) do cpuRelax ()
            let ok = kRd64 s.Completion 0<bytes> = token && (regRd64 s.Regs 0x2020<regoff> &&& 0x19L) = 0x18L
            if ok then
                dmaRmb ()
                s.Pending <- 0
            spinUnlockK lock
            ok

let ioInterruptStop (d: IoDomain) : bool =
    let k = ioScopedIr d
    let unit = kRdPtr k ioUnit
    if kRd32 k ioIsAmd <> 0 then amdViIrStop unit (ioDomainBdf k)
    else vtdIrStop unit

let ioRemoveTestIrte (d: IoDomain) =
    let k = ioScopedIr d
    let unit = kRdPtr k ioUnit
    if kRd32 k ioIsAmd <> 0 then amdViRemoveTestIrte unit (ioDomainBdf k)
    else vtdRemoveTestIrte unit

let ioInterruptFaultPending (d: IoDomain) = vtdIrFaultPending (kRdPtr (ioScopedIr d) ioUnit)
let ioInterruptDenied (d: IoDomain) =
    let k = ioScopedIr d
    vtdCheckIrDenied (kRdPtr k ioUnit) (ioDomainBdf k)

let private ioFlushK (k: KPtr) =
    let unit = kRdPtr k ioUnit
    let domain = kRd32 k ioNumber
    if kRd32 k ioIsAmd <> 0 then amdViFlush unit domain else vtdFlush unit domain

let ioDomainFlush (d: IoDomain) = ioFlushK (ioRequire d)

let private ioDeniedK (k: KPtr) (addr: DmaAddr) (deviceWrites: bool) =
    let unit = kRdPtr k ioUnit
    let b = ioDomainBdf k
    if kRd32 k ioIsAmd <> 0 then amdViCheckDenied unit b addr deviceWrites
    else vtdCheckDenied unit b addr deviceWrites

let ioDomainDenied (d: IoDomain) (addr: DmaAddr) (deviceWrites: bool) =
    let k = ioCheckOwner d
    not (kIsNull k) && ioDeniedK k addr deviceWrites

let private ioLeaf (k: KPtr) (addr: DmaAddr) (pages: int<pages>) =
    let off = dmaRaw (addr - ioBase)
    if off < 0L || (off &&& 4095L) <> 0L || pages < 1<pages> || pages > 3072<pages> ||
       off > int64 (pagesToBytes (3072<pages> - pages)) then
        kernelPanic "IOMMU: invalid mapping range"
    kAdd k (3 * pageBytes + int (off >>> 9) * 1<bytes>)

// Permissions are relative to the device. The owner flushes before exposing
// new maps, and revocation completes the domain invalidation before returning.
let private ioInstall (k: KPtr) (addr: DmaAddr) (buf: KPtr) (pages: int<pages>) (perm: int64) =
    let pte = ioLeaf k addr pages
    if kIsNull buf || (int64 buf &&& 4095L) <> 0L then kernelPanic "IOMMU: unaligned backing"
    let flags = if kRd32 k ioIsAmd <> 0 then (perm <<< 61) ||| 1L else perm
    let mutable i = 0
    while i < int pages do
        if kRd64 pte (i * 8<bytes>) <> 0L then kernelPanic "IOMMU: mapping still in use"
        let phys = paddrOfKva (kAdd buf (i * pageBytes))
        kWr64 pte (i * 8<bytes>) (int64 phys ||| flags)
        i <- i + 1
    addr

let ioDomainMap (d: IoDomain) (addr: DmaAddr) (buf: KPtr) (pages: int<pages>) (deviceWrites: bool) =
    ioInstall (ioRequire d) addr buf pages (if deviceWrites then 2L else 1L)

let ioDomainMapBidirectional (d: IoDomain) (addr: DmaAddr) (buf: KPtr) (pages: int<pages>) =
    ioInstall (ioRequire d) addr buf pages 3L

let private ioRevokeK (k: KPtr) (addr: DmaAddr) (pages: int<pages>) =
    kZero (ioLeaf k addr pages) (int pages * 8<bytes>)
    ioFlushK k

let ioTryRevoke (d: IoDomain) (addr: DmaAddr) (pages: int<pages>) =
    let k = ioCheckOwner d
    if kIsNull k then false
    else
        ioRevokeK k addr pages
        true

let ioDomainRevoke (d: IoDomain) (addr: DmaAddr) (pages: int<pages>) =
    if not (ioTryRevoke d addr pages) then kernelPanic "IOMMU: no domain authority to revoke"

