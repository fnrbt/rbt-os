module DeviceGrant

// Opt-in broker for one q35 EDU endpoint. The broker process alone holds the
// registers, DMA domain, pages and interrupt; a lease admits only the scalar
// operations of the Device protocol. No address, vector or requester ID
// crosses that boundary. Every call runs on the BSP in the owning process, one
// at a time: Transfer and revoke may sleep, so the pump must not be reentered.

// The decisions below touch no hardware. scripts/test_device_grant.sh checks
// these same definitions on the host.
let internal phaseIdle = 0
let internal phaseActive = 1
let internal phaseBusy = 2
let internal phaseQuarantined = 3
let internal phaseClosed = 4

let internal wordOk (offset: int) : bool = offset >= 0 && offset <= 4092 && (offset &&& 3) = 0

// Subtract rather than add: offset + size can wrap.
let internal transferOk (offset: int) (size: int) : bool =
    wordOk offset && size > 0 && (size &&& 3) = 0 && size <= 4096 - offset

/// The complete set of operations a live lease may perform.
let internal allowed (message: Device.Message) : bool =
    match message with
    | Device.Read32 offset -> offset = 0 || offset = 4
    | Device.Write32(offset, _) -> offset = 4
    | Device.Put(offset, _) -> wordOk offset
    | Device.Get offset -> wordOk offset
    | Device.Transfer(offset, size) -> transferOk offset size
    | Device.Result _ -> false

let internal admits (owner: int64) (caller: int64) (phase: int) (epoch: int64) (generation: int64) : bool =
    owner = caller && phase = phaseActive && epoch = generation

// The vector may be freed only once nothing can still raise it.
let internal quiesced (phase: int) (masked: bool) (stopped: bool) : bool =
    phase = phaseIdle && masked && stopped

// The pages go last, after the vector was really released.
let internal mayFreePages (phase: int) (masked: bool) (stopped: bool) (irqFreed: bool) : bool =
    quiesced phase masked stopped && irqFreed

#if !HOST_TEST
let private eduLiveness = 4<regoff>
let private eduIrqStatus = 0x24<regoff>
let private eduIrqAck = 0x64<regoff>
let private eduSource = 0x80<regoff>
let private eduTarget = 0x88<regoff>
let private eduCount = 0x90<regoff>
let private eduCommand = 0x98<regoff>
let private eduRun = 1
let private eduFromDevice = 2
let private eduRaiseIrq = 4
let private eduDmaIrq = 0x100
// Device-internal RAM, always addressed from its first byte. A transfer
// overwrites exactly the bytes it then reads back.
let private eduScratch : DmaAddr = dmaOfDevice 0x40000L

let private commandTimeout = 1000L<ms>
let private pollInterval = 5L<ms>

let private statusOk = 0
let private statusRevoked = -1
let private statusInvalid = -2
let private statusFailed = -3

// Handles are copied between heaps, so the authority they name lives in one
// kernel page. That page is never freed: a stale handle always finds the
// epoch that refuses it, not recycled memory.
[<Struct; RawOverlay>]
type private BrokerState =
    { mutable Owner: int64
      mutable Epoch: int64
      mutable Phase: int
      mutable ScratchDirty: int }

type Broker =
    private
        { Requester: Bdf
          Registers: MmioBase
          Domain: IoDomain
          MsiCap: int<regoff>
          Irq: IrqWait
          Pages: DmaBuf // Page 0 is device-readable, page 1 device-writable.
          State: KPtr }

type Lease = private { Granted: Broker; Generation: int64 }

let private stateOf (broker: Broker) = overlay<BrokerState> broker.State

let private self () =
    let pid = getMyPid ()
    int64 (procIdentityOf (pid * 1<pid>) (procSerialOf pid))

// AP scheduler contexts also run as PID 0. Only the BSP is admitted.
let private owns (broker: Broker) =
    cpuIndex () = 0 && (stateOf broker).Owner = self ()

let private isLive (lease: Lease) =
    cpuIndex () = 0 &&
    (let s = stateOf lease.Granted
     admits s.Owner (self ()) s.Phase s.Epoch lease.Generation)

let private setMsi (broker: Broker) (on: bool) : bool =
    let at = broker.MsiCap + 2<regoff>
    let control = pciRd16 broker.Requester at
    if control = 0xFFFF then false
    else
        pciWr16 broker.Requester at (if on then control ||| 1 else control &&& ~~~1)
        let now = pciRd16 broker.Requester at
        now <> 0xFFFF && ((now &&& 1) <> 0) = on

// Program the plain MSI capability in remappable form, leaving it disabled.
// VT-d takes the table index from the address; AMD-Vi takes it from the data.
let private routeMsi (b: Bdf) (cap: int<regoff>) (amd: bool) =
    let control = pciRd16 b (cap + 2<regoff>)
    if control = 0xFFFF || (control &&& 0x100) <> 0 then kernelPanic "EDU broker: unexpected MSI capability"
    pciWr16 b (cap + 2<regoff>) (control &&& ~~~0x71)
    let wide = (control &&& 0x80) <> 0
    let address =
        if amd then sx32 0xFEE00000L
        else sx32 (0xFEE00018L ||| (int64 (int vtdNvmeIr) <<< 5))
    let data = if amd then int amdViNvmeIr else 0
    let dataOff = if wide then cap + 12<regoff> else cap + 8<regoff>
    pciWr32 b (cap + 4<regoff>) address
    if wide then pciWr32 b (cap + 8<regoff>) 0
    pciWr16 b dataOff data
    if pciRd32 b (cap + 4<regoff>) <> address || pciRd16 b dataOff <> data ||
       (wide && pciRd32 b (cap + 8<regoff>) <> 0) || (pciRd16 b (cap + 2<regoff>) &&& 1) <> 0 then
        kernelPanic "EDU broker: MSI route not accepted"

/// Boot process only, before storage or any other DMA driver starts. The
/// remapper is a boot singleton, so this succeeds at most once per boot.
let reserveEdu () : Broker =
    if getMyPid () <> 0 || cpuIndex () <> 0 then kernelPanic "EDU broker: reserve outside boot"
    if fwcfgFind "opt/rbt-os/env-device" = 0 then kernelPanic "EDU broker: not requested"
    if fwcfgFind "opt/fsc/hv/edu" <> 0 || fwcfgFind "opt/fsc/iommu" <> 0 || fwcfgFind "opt/fsc/iommu-ahci" <> 0 then
        kernelPanic "EDU broker: conflicting IOMMU profile"
    let struct (b, regs, _) = eduRecognize ()
    let cap = pciCapFind b 5
    if cap = 0<regoff> then kernelPanic "EDU broker: requires MSI"
    regWr32 regs eduIrqAck (regRd32 regs eduIrqStatus)
    regWr32 regs eduLiveness (-1)
    if regRd32 regs eduIrqStatus <> 0 || regRd32 regs eduLiveness <> 0 then kernelPanic "EDU broker: device not quiet"
    let state = pageAllocK ()
    if kIsNull state then kernelPanic "EDU broker: no state page"
    kZero state pageBytes
    let pages = dmaPages 2<pages>
    let domain = (ioMakeDomains [| b |] true).[0]
    if not (ioDomainIr domain) then kernelPanic "EDU broker: requires interrupt remapping"
    let irq = irqWaitAlloc ()
    // The start path panics if the unit cannot remap interrupts. There is no
    // compatibility-format route to fall back to.
    ioInterruptStart domain (irqWaitVector irq) bspLapicId false
    routeMsi b cap (ioDomainAmd domain)
    // A zeroed state page is idle and owned by PID 0.
    { Requester = b; Registers = regs; Domain = domain; MsiCap = cap; Irq = irq; Pages = pages; State = state }

/// Give an idle broker to a process that has not started yet. The sender's
/// copy of the handle loses all authority.
let move (broker: Broker) (child: ProcIdentity) =
    let mutable s = stateOf broker
    if not (owns broker) || s.Phase <> phaseIdle || child = 0L<procidentity> then
        kernelPanic "EDU broker: invalid transfer"
    ioMoveDomain broker.Domain child
    s.Owner <- int64 child

// The device missed a deadline or misreported a completion. Cut it off and
// retain its pages and vector for the rest of the boot.
let private quarantine (broker: Broker) =
    let mutable s = stateOf broker
    s.Phase <- phaseQuarantined
    s.Epoch <- s.Epoch + 1L
    setMsi broker false |> ignore
    ioStopMaster broker.Requester
    ioDomainRevoke broker.Domain ioBase 2<pages>
    putS "[EDU] broker quarantined\n"

let private start (broker: Broker) (source: DmaAddr) (target: DmaAddr) (size: int<bytes>) (flags: int) =
    let regs = broker.Registers
    regWrDma regs eduSource source
    regWrDma regs eduTarget target
    regWr64 regs eduCount (int64 (int size))
    dmaWmb ()
    regWr64 regs eduCommand (int64 (flags ||| eduRun))

// A vanished device reads as all ones and therefore never settles.
let private settle (broker: Broker) (deadline: Deadline) : bool =
    let regs = broker.Registers
    let mutable running = (regRd32 regs eduCommand &&& eduRun) <> 0
    while running && not (deadlinePassed deadline) do
        syncUntil Never (deadlineEarliest deadline (deadlineInMs pollInterval)) |> ignore
        running <- (regRd32 regs eduCommand &&& eduRun) <> 0
    not running

// Completion needs all three: one delivered interrupt, RUN clear and the DMA
// status bit, which must then acknowledge.
let private complete (broker: Broker) (before: int) (deadline: Deadline) : bool =
    let irq = broker.Irq
    while irqWaitCount irq = before && not (deadlinePassed deadline) do
        syncUntil (WaitIrq irq) deadline |> ignore
    if not (settle broker deadline) || irqWaitCount irq - before <> 1 then false
    else
        let regs = broker.Registers
        let status = regRd32 regs eduIrqStatus
        regWr32 regs eduIrqAck status
        status = eduDmaIrq && regRd32 regs eduIrqStatus = 0

let private sameBytes (a: KPtr) (b: KPtr) (size: int<bytes>) : bool =
    let mutable off = 0<bytes>
    while off < size && kRd32 a off = kRd32 b off do off <- off + 4<bytes>
    off >= size

// Returns the number of interrupts delivered, always 2, or -1 after
// quarantining the device. Bus mastering is on only inside this function
// and scrub.
let private transfer (broker: Broker) (offset: int<bytes>) (size: int<bytes>) : int =
    let mutable s = stateOf broker
    let source = kAdd (dmaBufK broker.Pages) offset
    let target = kAdd source pageBytes
    let at = bytesI64 offset
    s.Phase <- phaseBusy
    s.ScratchDirty <- 1
    kZero target size
    irqConsume broker.Irq |> ignore
    let before = irqWaitCount broker.Irq
    pciEnable broker.Requester false false true
    start broker (dmaAdd ioBase at) eduScratch size eduRaiseIrq
    let mutable ok = complete broker before (deadlineInMs commandTimeout)
    if ok then
        start broker eduScratch (dmaAdd (ioSlot 1<pages>) at) size (eduFromDevice ||| eduRaiseIrq)
        ok <- complete broker (before + 1) (deadlineInMs commandTimeout)
    ioStopMaster broker.Requester
    dmaRmb ()
    let count = irqWaitCount broker.Irq - before
    // EDU reports no DMA errors. Comparing the pages catches a transfer the
    // IOMMU refused, for example because the model's DMA mask is too narrow.
    if ok && count = 2 && sameBytes source target size then
        s.Phase <- phaseActive
        count
    else
        quarantine broker
        -1

// Overwrite everything a previous lease left inside the device. The source
// page must still be mapped, and MSI must already be off.
let private scrub (broker: Broker) : bool =
    let regs = broker.Registers
    let mutable s = stateOf broker
    let mutable ok = true
    if s.ScratchDirty <> 0 then
        kZero (dmaBufK broker.Pages) pageBytes
        pciEnable broker.Requester false false true
        start broker ioBase eduScratch pageBytes 0
        ok <- settle broker (deadlineInMs commandTimeout)
        if ok then s.ScratchDirty <- 0
    ioStopMaster broker.Requester
    // The register holds the complement of the last write: restore zero.
    regWr32 regs eduLiveness (-1)
    ok && regRd32 regs eduLiveness = 0

// Admission stops first, then the device settles, and only invalidated pages
// are wiped for the next lease.
let private retire (broker: Broker) : bool =
    let regs = broker.Registers
    let mutable s = stateOf broker
    s.Phase <- phaseBusy
    s.Epoch <- s.Epoch + 1L
    let settled = settle broker (deadlineInMs commandTimeout)
    let masked = setMsi broker false
    regWr32 regs eduIrqAck (regRd32 regs eduIrqStatus)
    if not settled || not masked || regRd32 regs eduIrqStatus <> 0 || not (scrub broker) then
        quarantine broker
        false
    else
        ioDomainRevoke broker.Domain ioBase 2<pages>
        kZero (dmaBufK broker.Pages) (2 * pageBytes)
        s.Phase <- phaseIdle
        true

/// The owning process takes the single lease. None if the caller is not the
/// owner, a lease is outstanding, or the broker is quarantined or closed.
let acquire (broker: Broker) : Lease option =
    let mutable s = stateOf broker
    // PID 0 cannot block, so a broker must be moved before it is used.
    if getMyPid () = 0 || not (owns broker) || s.Phase <> phaseIdle then None
    else
        let mem = dmaBufK broker.Pages
        ioDomainMap broker.Domain ioBase mem 1<pages> false |> ignore
        ioDomainMap broker.Domain (ioSlot 1<pages>) (kAdd mem pageBytes) 1<pages> true |> ignore
        ioDomainFlush broker.Domain
        s.Epoch <- s.Epoch + 1L
        if setMsi broker true then
            s.Phase <- phaseActive
            Some { Granted = broker; Generation = s.Epoch }
        else
            quarantine broker
            None

/// Perform one request. Every refusal leaves the device and pages untouched.
let dispatch (lease: Lease) (message: Device.Message) : Device.Message =
    let refuse status = Device.Result(status, 0)
    if not (isLive lease) then refuse statusRevoked
    elif not (allowed message) then refuse statusInvalid
    else
        let broker = lease.Granted
        let mem = dmaBufK broker.Pages
        match message with
        | Device.Read32 offset ->
            Device.Result(statusOk, regRd32 broker.Registers (offset * 1<regoff>))
        | Device.Write32(offset, value) ->
            regWr32 broker.Registers (offset * 1<regoff>) value
            Device.Result(statusOk, 0)
        | Device.Put(offset, value) ->
            kWr32 mem (offset * 1<bytes>) value
            Device.Result(statusOk, 0)
        | Device.Get offset ->
            Device.Result(statusOk, kRd32 mem (pageBytes + offset * 1<bytes>))
        | Device.Transfer(offset, size) ->
            let count = transfer broker (offset * 1<bytes>) (size * 1<bytes>)
            if count < 0 then refuse statusFailed else Device.Result(statusOk, count)
        | Device.Result _ -> refuse statusInvalid

/// True once the device is quiet, unmapped and wiped, so that acquire may
/// succeed again. False for a stale lease, or if the device was quarantined.
let revoke (lease: Lease) : bool = isLive lease && retire lease.Granted

/// Permanently retire the device, revoking any live lease first. No effect
/// for a caller that is not the owner, or on a second call. Pages and vector
/// are freed only when the device and remapper have confirmed they are idle.
/// Otherwise the pages are retained and the kernel panics.
let close (broker: Broker) : unit =
    let mutable s = stateOf broker
    if owns broker && s.Phase <> phaseClosed then
        if s.Phase = phaseBusy then kernelPanic "EDU broker: reentrant close"
        if s.Phase = phaseActive then retire broker |> ignore
        let final = s.Phase
        s.Phase <- phaseClosed
        s.Epoch <- s.Epoch + 1L
        let masked = setMsi broker false
        ioStopMaster broker.Requester
        let stopped = ioInterruptStop broker.Domain
        // Decode and mastering off, INTx still disabled.
        pciWr16 broker.Requester 4<regoff> 0x400
        let freed = irqWaitFree broker.Irq (quiesced final masked stopped)
        if mayFreePages final masked stopped freed then dmaFree broker.Pages
        else kernelPanic "EDU broker: unclean close, resources retained"
#endif
