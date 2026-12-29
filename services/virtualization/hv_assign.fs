[<AutoOpen>]
module HvAssign

// Dedicated q35 profile: one guest owns the QEMU EDU endpoint. Expose its
// register page, not PCI config, MSI, or a host driver proxy. The selected
// model's DMA mask excludes the APIC window. This is not a generic PCI grant.
// The boot proc reserves the requester before storage, with bus mastering off.
type EduGrant = private { Requester: Bdf; Registers: MmioBase; Base: PAddr; Domain: IoDomain }

let hvMoveEdu (grant: EduGrant option) child =
    match grant with
    | Some device -> ioMoveDomain device.Domain child
    | None -> ()
let private eduBarGpa = 0xD1000000L
let private eduBufSlot = 0x2BD0<bytes>
let private eduProbe = 0x2BD8<bytes>

// Boot-time recognition shared by the guest assignment and DeviceGrant. It
// admits one idle EDU, leaving memory decode on and mastering, INTx and MSI
// off. The caller checks its own boot profile and then creates the domain.
let internal eduRecognize () : struct (Bdf * MmioBase * PAddr) =
    let idx = pciFindId 0x1234 0x11E8 0
    if idx < 0 || pciFindId 0x1234 0x11E8 (idx + 1) >= 0 || pciFindClass 1 8 2 0 >= 0 ||
       fwcfgFind "opt/fsc/iommu-ahci" <> 0 then
        kernelPanic "EDU: require exclusive guest profile"
    let b = pciEntBdf idx
    let r = pciBarOf b 0
    pciWr16 b 4<regoff> 0x400
    let msi = pciCapFind b 5
    if msi <> 0<regoff> then pciWr16 b (msi + 2<regoff>) (pciRd16 b (msi + 2<regoff>) &&& ~~~1)
    if not (barIsMem r) || barBytes r <> 1048576L<bytes> || pciCapFind b 0x11 <> 0<regoff> then
        kernelPanic "EDU: unexpected device resources"
    let eduRegs = barMap r
    pciEnable b true false false
    if regRd32 eduRegs 0<regoff> <> 0x010000ED || regRd32 eduRegs 0x98<regoff> &&& 1 <> 0 then
        kernelPanic "EDU: not idle"
    struct (b, eduRegs, barPhys r)

let hvReserveEdu (exclusive: bool) =
    if fwcfgFind "opt/fsc/hv/edu" = 0 then None
    else
        if not exclusive then kernelPanic "EDU: require exclusive guest profile"
        let struct (b, eduRegs, phys) = eduRecognize ()
        let domain = (ioMakeDomains [| b |] false).[0]
        Some { Requester = b; Registers = eduRegs; Base = phys; Domain = domain }

// Install the guest CPU mappings exactly once, before the first entry. The
// optional guard page is never mapped for the guest CPU. Host pages stay
// pinned until the NPT is gone; the IOMMU grants have shorter lifetimes.
let hvAttachEdu (vm: KPtr) (grant: EduGrant option) (probe: bool) =
    match grant with
    | None -> true
    | Some device ->
        let buf = dmaPagesTry 3<pages>
        if not (dmaBufValid buf) then false
        else
            kWr32 vm eduBufSlot (int buf)
            kWr32 vm eduProbe (if probe then 1 else 0)
            let root = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
            let vendor = kRd32 vm (VM_VENDOR * 1<bytes>)
            let mem = dmaBufK buf
            let reg = device.Base
            hvLowRamEnd (kRd64 vm (VM_RAMSIZE * 1<bytes>)) <= eduBarGpa &&
            hvNptMapMmio vendor root eduBarGpa reg = 1 &&
            hvNptMap4K vendor root (dmaRaw ioBase) (paddrOfKva mem) = 1 &&
            hvNptMap4K vendor root (dmaRaw (ioSlot 1<pages>)) (paddrOfKva (kAdd mem pageBytes)) = 1

let private eduBuf (vm: KPtr) = kRd32 vm eduBufSlot * 1<dmabuf>

let hvGrantEdu (vm: KPtr) (grant: EduGrant option) =
    match grant with
    | None -> ()
    | Some device ->
        let eduRequester = device.Requester
        let mem = dmaBufK (eduBuf vm)
        let dst = kAdd mem pageBytes
        kZero mem (2 * pageBytes)
        if kRd32 vm eduProbe <> 0 then
            let guard = kAdd mem (2 * pageBytes)
            kZero guard pageBytes
            ioDomainMap device.Domain (ioSlot 2<pages>) guard 1<pages> true |> ignore
            ioDomainFlush device.Domain
            ioDomainRevoke device.Domain (ioSlot 2<pages>) 1<pages>
        ioDomainMap device.Domain ioBase mem 1<pages> false |> ignore
        ioDomainMap device.Domain (ioSlot 1<pages>) dst 1<pages> true |> ignore
        ioDomainFlush device.Domain
        pciEnable eduRequester true false true
        putS "[EDU] grant read="; putxL (int64 (paddrOfKva mem))
        putS " write="; putxL (int64 (paddrOfKva dst)); nl ()

// No vCPU can start another transfer after PARKED. Never hand the pages back
// on a failed drain or invalidation, even if the guest reported success.
let hvRevokeEdu (vm: KPtr) (grant: EduGrant option) =
    match grant with
    | None -> ()
    | Some device ->
        let eduRequester = device.Requester
        let eduRegs = device.Registers
        // The guest owns the DMA command and need not request an IRQ.
        // After PARK no new command can race the one final deadline check.
        if regRd32 eduRegs 0x98<regoff> &&& 1 <> 0 then
            syncUntil Never (deadlineInMs 1000L<ms>) |> ignore
            if regRd32 eduRegs 0x98<regoff> &&& 1 <> 0 then kernelPanic "EDU: DMA failed to drain"
        pciWr16 eduRequester 4<regoff> 0x402
        if pciRd16 eduRequester 4<regoff> &&& 4 <> 0 then kernelPanic "EDU: bus mastering still enabled"
        ioDomainRevoke device.Domain ioBase 2<pages>
        if kRd32 vm eduProbe <> 0 then
            if not (ioDomainDenied device.Domain (ioSlot 2<pages>) true) then kernelPanic "EDU: missing revoked-write fault"
            let guard = kAdd (dmaBufK (eduBuf vm)) (2 * pageBytes)
            dmaRmb ()
            for i = 0 to 511 do
                if kRd64 guard (i * 8<bytes>) <> 0L then kernelPanic "EDU: revoked page modified"
            putS "[EDU] revoked write denied, guard unchanged\n"
        putS "[EDU] master off, grants revoked\n"

let hvDetachEdu (vm: KPtr) =
    let buf = eduBuf vm
    if dmaBufValid buf then dmaFree buf
