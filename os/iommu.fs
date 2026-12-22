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

let ioInterruptStop (d: IoDomain) : bool =
    let k = ioScopedIr d
    let unit = kRdPtr k ioUnit
    if kRd32 k ioIsAmd <> 0 then amdViInterruptStop unit (ioDomainBdf k)
    else vtdInterruptStop unit

let ioRemoveTestIrte (d: IoDomain) =
    let k = ioScopedIr d
    let unit = kRdPtr k ioUnit
    if kRd32 k ioIsAmd <> 0 then amdViRemoveTestIrte unit (ioDomainBdf k)
    else vtdRemoveTestIrte unit

let ioInterruptFaultPending (d: IoDomain) =
    let k = ioScopedIr d
    let unit = kRdPtr k ioUnit
    if kRd32 k ioIsAmd <> 0 then amdViIrFaultPending unit
    else vtdIrFaultPending unit

let ioInterruptDenied (d: IoDomain) =
    let k = ioScopedIr d
    let unit = kRdPtr k ioUnit
    let b = ioDomainBdf k
    if kRd32 k ioIsAmd <> 0 then amdViCheckIrDenied unit b
    else vtdCheckIrDenied unit b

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

