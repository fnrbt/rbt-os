[<AutoOpen>]
module Ec

// ============================================================================
// ACPI Embedded Controller driver (ACPI 6.5 ch. 12), as Linux drivers/acpi/ec.c
// does it: the EC host interface on its _CRS ports (data, command/status),
// RD_EC / WR_EC / BE_EC / BD_EC / QR_EC with IBF/OBF handshakes, and its SCI
// on the GPE named by _GPE (FADT GPE0_BLK, SCI_INT through the IOAPIC).
//
// The EC owns its hardware. ACPI sends gpe + 1 and EC_RW (kind 20) on its
// event port; EC returns EC_RW on its reverse-RPC response port. EC_UP
// and GPE_REGISTER are asynchronous so _REG can access EC while the EC
// waits for its normal response. EC_QUERY is fire and forget.
// With the service owning the SCI (GPE_REGISTER
// accepted) it gets gpe + 1 per EC GPE (edge: status cleared, never masked);
// without a service the proc may route the SCI
// itself (SCI_INT through the IOAPIC) and acks/enables its GPE.
// Static discovery (no interpreter needed): the PNP0C09 device body in the
// DSDT/SSDTs -> its two IO() descriptors and Name(_GPE, n).
// ============================================================================

let mutable ecData = ioPortOf 0
let mutable ecCmd = ioPortOf 0
let mutable ecGpe = -1
let mutable ecFound = 0
let mutable ecDevName = 0          // NameSeg of the EC device
let mutable ecTestRig = 0          // found in the fakehid test SSDT (OEM table ID "FAKEEC")
// GPE block from the FADT, discovered during kernel initialization.
let mutable ecGpeBlk = ioPortOf 0
let mutable ecGpeLen = 0<bytes>

// Wait for the service's GPE_REGISTER after EC_UP runs _REG(3,1).
let ecRegWait = 10000L<ms>

type EcState =
    { Client: AcpiClient option
      mutable Connected: bool
      mutable SpaceStatus: int
      mutable Transactions: int
      mutable Timeouts: int
      mutable Queries: int
      mutable IrqQueries: int
      mutable Irqs: int
      mutable Bursts: int
      mutable SciGsi: int
      mutable Irq: IrqWait
      mutable IoapicIdx: int
      mutable Redirection: int
      mutable ServiceGpe: int
      mutable GpeReplied: int
      mutable Dropped: int
      mutable RwServed: int
      Policy: ActorInstance
      mutable Pending: int64
      mutable Failed: bool }

let private ecState policy (client: AcpiClient option) : EcState =
    { Client = client
      Connected = Option.isSome client
      SpaceStatus = 0
      Transactions = 0
      Timeouts = 0
      Queries = 0
      IrqQueries = 0
      Irqs = 0
      Bursts = 0
      SciGsi = -1
      Irq = 0<irqwait>
      IoapicIdx = -1
      Redirection = 0
      ServiceGpe = 0
      GpeReplied = 0
      Dropped = 0
      RwServed = 0
      Policy = policy
      Pending = 0L
      Failed = false }

let private ecStep s word =
    if s.Failed then -1L
    else
        match rtActorCall s.Policy word with
        | Some reply -> reply
        | None ->
            s.Failed <- true
            -1L

let private ecQueueStep s word expected =
    let reply = ecStep s word
    if EcWire.valid reply && EcWire.depth reply = expected then s.Pending <- reply
    else s.Failed <- true

let ecSvcSend (s: EcState) (kind: int) (arg: int) =
    match s.Client with
    | Some c when s.Connected ->
        let h = bufAlloc 256
        if h = 0 then -3
        else
            let m = acpiPacket h
            acpiWrite32 m 0 kind
            acpiWrite32 m 16 arg
            let sent = acpiSendPacket c.Request h
            if sent <> 1 then bufRelease h
            sent
    | _ -> -2

// Leave a blocked query queued and continue serving reverse EC calls:
// AML evaluation can depend on them before the request port drains.
let ecFlushQueries (s: EcState) =
    let mutable blocked = Never
    let mutable full = false
    while not full && not s.Failed && s.Pending <> 0L do
        let epoch = bufGeneration ()
        let q = EcWire.front s.Pending
        let sent = ecSvcSend s 7 q
        if sent = 1 then ecQueueStep s (EcWire.delivered q) (EcWire.depth s.Pending - 1)
        else
            full <- true
            match s.Client with
            | Some c when sent = 0 -> blocked <- EndpointWritable (c.Request, 1)
            | _ when sent = -3 -> blocked <- BuffersChanged epoch
            | _ ->
                s.Dropped <- s.Dropped + EcWire.depth s.Pending
                ecQueueStep s EcWire.discard 0
    blocked

// --- discovery -----------------------------------------------------------
// Name(_HID, EisaId("PNP0C09")): '_HID' DWordPrefix 41 D0 0C 09
[<Immutable>]
let ecHidEisa : int[] = [| 0x5F; 0x48; 0x49; 0x44; 0x0C; 0x41; 0xD0; 0x0C; 0x09 |]
// Name(_HID, "PNP0C09")
[<Immutable>]
let ecHidStr : int[] = [| 0x5F; 0x48; 0x49; 0x44; 0x0D; 0x50; 0x4E; 0x50; 0x30; 0x43; 0x30; 0x39; 0x00 |]
[<Immutable>]
let ecGpeName : int[] = [| 0x08; 0x5F; 0x47; 0x50; 0x45 |]

let ecParseDevice (tbl: KPtr) =
    // device NameSeg after 5B 82 PkgLength
    amlPkgLen (kAdd devStart 2<bytes>) |> ignore
    ecDevName <- kRd32 devStart (2<bytes> + amlPkgBytes)
    let mutable ios = 0
    let mutable p = devStart
    while p < kAdd devEnd (-8<bytes>) do
        // IO descriptor: 47 info minLo minHi maxLo maxHi align len (min = max)
        if kRd8 p 0<bytes> = 0x47 && kRd8 p 1<bytes> <= 1 && kRd16 p 2<bytes> = kRd16 p 4<bytes> && kRd8 p 7<bytes> = 1 then
            let port = ioPortOf (kRd16 p 2<bytes>)
            if ios = 0 then ecData <- port
            elif ios = 1 then ecCmd <- port
            ios <- ios + 1
            p <- kAdd p 8<bytes>
        elif amlMatch p ecGpeName = 1 then
            let v = kRd8 p 5<bytes>
            if v = 0x0A then ecGpe <- kRd8 p 6<bytes>
            elif v = 0x00 then ecGpe <- 0
            elif v = 0x01 then ecGpe <- 1
            p <- kAdd p 5<bytes>
        else p <- kAdd p 1<bytes>
    if ios >= 2 then
        ecFound <- 1
        // the fakehid test rig: OEM table ID "FAKEEC  " (harness handshake allowed)
        if kRd32 tbl 16<bytes> = 0x454B4146 && kRd16 tbl 20<bytes> = 0x4345 then ecTestRig <- 1

let ecDiscover () =
    if tpdTableCount = 0 then tpdCollectTables ()
    let mutable t = 0
    while ecFound = 0 && t < tpdTableCount do
        let tbl = tpdTables.[t]
        let len = kRd32 tbl 4<bytes> * 1<bytes>
        let mutable p = kAdd tbl 36<bytes>
        while ecFound = 0 && p < kAdd tbl (len - 13<bytes>) do
            if amlMatch p ecHidEisa = 1 || amlMatch p ecHidStr = 1 then
                amlEnclosingDevice tbl p
                if devStart <> kptrNull then ecParseDevice tbl
            p <- kAdd p 1<bytes>
        t <- t + 1

// --- host interface ------------------------------------------------------
let ecStatus () = ioRd8 ecCmd 0<regoff>
// 500 ms like Linux's ec_delay; 1 = condition met
let ecWait (s: EcState) (mask: int) (want: int) =
    let deadline = deadlineInMs 500L<ms>
    let mutable ok = 0
    let mutable fin = 0
    while fin = 0 do
        if (ecStatus () &&& mask) = want then
            ok <- 1
            fin <- 1
        elif deadlinePassed deadline then fin <- 1
        else spinUs 5L<us>
    if ok = 0 then
        s.Timeouts <- s.Timeouts + 1
        s.SpaceStatus <- 1
    ok
let ecIbfClear (s: EcState) = ecWait s 2 0
let ecObfSet (s: EcState) = ecWait s 1 1

let ecCommand (s: EcState) (c: int) =
    if ecIbfClear s = 1 then ioWr8 ecCmd 0<regoff> c
let ecPutData (s: EcState) (v: int) =
    if ecIbfClear s = 1 then ioWr8 ecData 0<regoff> v
let ecGetData (s: EcState) =
    if ecObfSet s = 1 then ioRd8 ecData 0<regoff> else 0

let ecReadByte (s: EcState) (a: int) =
    s.Transactions <- s.Transactions + 1
    ecCommand s 0x80
    ecPutData s a
    ecGetData s
let ecWriteByte (s: EcState) (a: int) (v: int) =
    s.Transactions <- s.Transactions + 1
    ecCommand s 0x81
    ecPutData s a
    ecPutData s v
    ecIbfClear s |> ignore
let ecBurstOn (s: EcState) =
    s.Bursts <- s.Bursts + 1
    ecCommand s 0x82
    ecGetData s |> ignore           // 0x90 burst acknowledge
let ecBurstOff (s: EcState) =
    ecCommand s 0x83
    ecIbfClear s |> ignore
let ecQueryByte (s: EcState) =
    ecCommand s 0x84
    ecGetData s

// --- EmbeddedControl OperationRegion handler -----------------------------
let private ecSpaceRead (s: EcState) (addr: int) n : int64 =
    s.SpaceStatus <- 0
    if n > 1 then ecBurstOn s
    let mutable v = 0L
    let mutable i = 0
    while i < n && s.SpaceStatus = 0 do
        v <- v ||| (int64 (ecReadByte s (addr + i)) <<< (8 * i))
        i <- i + 1
    if n > 1 then ecBurstOff s
    v

let private ecSpaceWrite (s: EcState) (addr: int) n (v: int64) =
    s.SpaceStatus <- 0
    if n > 1 then ecBurstOn s
    let mutable i = 0
    while i < n && s.SpaceStatus = 0 do
        ecWriteByte s (addr + i) (int ((v >>> (8 * i)) &&& 0xFFL))
        i <- i + 1
    if n > 1 then ecBurstOff s

// --- SCI / GPE -----------------------------------------------------------
let ecGpeStsOff () = (ecGpe / 8) * 1<regoff>
let ecGpeEnOff () = (int ecGpeLen / 2 + ecGpe / 8) * 1<regoff>
let ecGpeBit () = 1 <<< (ecGpe % 8)
let ecGpeAck () = ioWr8 ecGpeBlk (ecGpeStsOff ()) (ecGpeBit ())
let ecGpeEnable () =
    ecGpeAck ()
    let off = ecGpeEnOff ()
    ioWr8 ecGpeBlk off (ioRd8 ecGpeBlk off ||| ecGpeBit ())

let ecUnmask (s: EcState) =
    if s.Irq <> 0<irqwait> then ioapicWriteReg (0x10<regoff> + s.IoapicIdx * 2<regoff>) s.Redirection

// SCI_INT (an ISA IRQ, normally 9: level, active-high per the MADT override)
// -> a counted IRQ wait; the IOAPIC line stays masked until after each drain.
let ecRouteSci (s: EcState) =
    let sci = kRd16 (kvaOfPaddr acpiFadt) 46<bytes>
    let irq = if sci < 16 then sci else 9
    s.SciGsi <- if sci < 16 then acpiIsoGsi.[irq] else sci
    let flags = if sci < 16 then acpiIsoFlags.[irq] else 0
    // MPS INTI flags: polarity bits 0-1 (3 = low), trigger bits 2-3 (1 = edge);
    // Match the ACPI service's level/active-low defaults.
    let low = if (flags &&& 3) = 1 then 0 else 1
    let level = if ((flags >>> 2) &&& 3) = 1 then 0 else 1
    ioapicInit ()
    let idx = s.SciGsi - acpiIoapicGsiBase
    let baseM = ioapicBaseM ()
    if sci > 0 && baseM <> mmioOf 0L && idx >= 0 && idx <= ioapicMaxRedir then
        let reg = 0x10<regoff> + idx * 2<regoff>
        let w = irqWaitAlloc ()
        let route =
            int (irqWaitVector w)
            ||| (if low = 1 then 1 <<< 13 else 0)
            ||| (if level = 1 then 1 <<< 15 else 0)
        let masked = route ||| (1 <<< 16)
        irqWaitMaskIoapic w baseM (ioapicLock ()) reg masked
        ioapicWriteReg reg (1 <<< 16)
        ioapicWriteReg (reg + 1<regoff>) (rtLapicId () <<< 24)
        ioapicWriteReg reg masked
        s.IoapicIdx <- idx
        s.Redirection <- route
        s.Irq <- w
    putS "[EC] sci: irq="
    putd sci
    putS " gsi="
    putd s.SciGsi
    if level = 1 then putS " level" else putS " edge"
    if low = 1 then putS " active-low" else putS " active-high"
    putS " gpe0_blk="
    putx (int ecGpeBlk)
    putS " len="
    putd (int ecGpeLen)
    putS " gpe="
    putx ecGpe
    if s.Irq = 0<irqwait> then putS " (no IOAPIC route: events disabled)"
    nl ()

// --- events --------------------------------------------------------------
// Drain every pending event: QR_EC while SCI_EVT (bit 5) is set.
let ecDrain (s: EcState) (fromIrq: int) =
    let mutable guard = 0
    let mutable st = ecStatus ()
    while st <> 0xFF && (st &&& 0x20) <> 0 && guard < EcWire.capacity &&
          not s.Failed && EcWire.depth s.Pending < EcWire.capacity do
        let q = ecQueryByte s
        guard <- guard + 1
        if q <> 0 && q <> 0xFF then
            s.Queries <- s.Queries + 1
            if fromIrq = 1 then s.IrqQueries <- s.IrqQueries + 1
            if s.Connected then ecQueueStep s (EcWire.enqueue q) (EcWire.depth s.Pending + 1)
            putS "[EC] query 0x"
            putx8 q
            putS " n="
            putd s.Queries
            if fromIrq = 1 then putS " (sci)" else putS " (startup)"
            nl ()
        st <- ecStatus ()
    st <> 0xFF && st &&& 0x20 <> 0

let ecPrintRam (s: EcState) =
    // A single hex dump exceeds the 248-byte per-process log slot. Emit
    // whole addressed rows so completion GPEs cannot split their payload.
    for row = 0 to 3 do
        let start = row * 64
        putS "[EC] ram "
        putx8 start
        putc 32
        for i = start to start + 63 do putx8 (ecReadByte s i)
        nl ()

let ecPrintStatus (s: EcState) =
    putS "[EC] status: queries="
    putd s.Queries
    putS " sci_queries="
    putd s.IrqQueries
    putS " irqs="
    putd s.Irqs
    putS " tx="
    putd s.Transactions
    putS " bursts="
    putd s.Bursts
    putS " timeouts="
    putd s.Timeouts
    putS " msg_dropped="
    putd s.Dropped
    putS " rw_served="
    putd s.RwServed
    putS " gpe_via="
    putS (if s.ServiceGpe = 1 then "acpi" elif s.Irq <> 0<irqwait> then "sci" else "disabled")
    nl ()
    // Interrupt-path state at the end: both IOAPIC entries and LAPIC TPR.
    putS "[EC] irqstate: sci-redir="
    putx (if s.IoapicIdx >= 0 then ioapicReadReg (0x10<regoff> + s.IoapicIdx * 2<regoff>) else 0)
    putS " tpd-redir="
    putx (tpdRedirection ())
    if s.Irq <> 0<irqwait> then
        let bank = (int (irqWaitVector s.Irq) / 32) * 16<regoff>
        putS " lapic-isr="
        putx (regRd32 lapicMmio (0x100<regoff> + bank))
        putS " lapic-irr="
        putx (regRd32 lapicMmio (0x200<regoff> + bank))
    putS " tpr="
    putx (regRd32 lapicMmio 0x80<regoff>)
    nl ()

// GPE: the service's (GPE_REGISTER accepted) or our own SCI route.
let ecSetupGpe (s: EcState) (recv: Event) =
    let available = ecGpeBlk <> ioPortOf 0 && ecGpe >= 0 && ecGpe < int ecGpeLen * 4
    let route = ecStep s (EcWire.route (s.ServiceGpe = 1) s.Connected available)
    if route = EcWire.viaAcpi && s.Connected && s.ServiceGpe = 1 then
        putS "[EC] gpe "
        putx ecGpe
        putS ": handler registered with the ACPI service\n"
    elif s.Connected then
        // Never steal the SCI from a live firmware service.
        putS "[EC] GPE registration unavailable; serving EC region requests only\n"
    elif route = EcWire.viaSci && available then
        ecRouteSci s
        if s.Irq <> 0<irqwait> then
            ecGpeEnable ()
            ecUnmask s
    else putS "[EC] No usable GPE0 block / _GPE; events disabled\n"
    if s.Irq = 0<irqwait> then recv
    else Choose (recv, Wrap (WaitIrq s.Irq, fun _ -> 0))

// one EmbeddedControl access for the AML interpreter
let ecServeRw (s: EcState) (tx: SendEndpoint) (m: AcpiPacket) =
    let p = m.AcpiPayload
    let addr = kRd32 p 16<bytes>
    let bits = kRd32 p 20<bytes>
    let count = if addr < 0 || addr > 255 || bits < 1 || bits > 64 then -1L else ecStep s (EcWire.region addr bits)
    if count < 1L || count > 8L || int count > 256 - addr || int count <> (bits + 7) / 8 then
        s.SpaceStatus <- 1
    elif kRd32 p 24<bytes> = 1 then ecSpaceWrite s addr (int count) (kRd64 p 32<bytes>)
    else kWr64 p 32<bytes> (ecSpaceRead s addr (int count))
    kWr32 p 4<bytes> (if s.SpaceStatus = 0 then 0 else -1)
    s.RwServed <- s.RwServed + 1
    if acpiSendPacket tx m.AcpiHandle <> 1 then bufRelease m.AcpiHandle

let ecHandleMsg (s: EcState) (c: AcpiClient) (fromEvents: bool) (h: int) =
    let rx = if fromEvents then c.Events else c.Reply
    if acpiAcceptPacket rx h then
        let m = acpiPacket h
        let kind = acpiRead32 m 0
        if fromEvents && kind = 20 then ecServeRw s c.Return m
        else
            if kind = 9 then putS "[EC] _REG(3,1) done\n"
            elif kind = 13 then
                if acpiRead32 m 4 = 0 then s.ServiceGpe <- 1
                s.GpeReplied <- 1
            bufRelease h

let private ecRun policy (client: AcpiClient option) =
    let s = ecState policy client
    if s.Connected then
        ecSvcSend s 8 0 |> ignore
        if ecGpe >= 0 then ecSvcSend s 13 ecGpe |> ignore
        else s.GpeReplied <- 1
    else
        s.GpeReplied <- 1
        putS "[EC] no ACPI service: _REG(3,1) not run, events still drained\n"
    let regDeadline = deadlineInMs ecRegWait
    let fromEvents = Array.create 1 false
    let recv =
        match client with
        | Some c ->
            Choose (Wrap (endpointRecvEvent c.Events, fun w -> fromEvents.[0] <- true; w),
                    Wrap (endpointRecvEvent c.Reply, fun w -> fromEvents.[0] <- false; w))
        | None -> Never
    let mutable ev = recv
    let mutable setup = 0
    let mutable fin = 0
    let mutable statusAt = if ecTestRig = 0 then deadlineInMs 20000L<ms> else deadlineNever
    let mutable rigStarted = false
    let mutable finish = deadlineNever
    let mutable backlog = false
    let mutable pending = Never
    while fin = 0 && not s.Failed do
        if setup = 0 && (s.GpeReplied = 1 || deadlinePassed regDeadline) then
            setup <- 1
            ev <- ecSetupGpe s (if s.Connected then recv else Never)
            // Registration may have cleared a pre-existing edge.
            if s.ServiceGpe = 1 || s.Irq <> 0<irqwait> then
                backlog <- ecDrain s 0
                if s.Connected then pending <- ecFlushQueries s
        let notifications = s.ServiceGpe = 1 || s.Irq <> 0<irqwait>
        if setup = 1 && notifications && ecTestRig = 1 && not rigStarted then
            ecWriteByte s 0xF0 0xA5
            rigStarted <- true
            if ecReadByte s 0xF2 = 0x5A then finish <- deadlineInMs 2100L<ms>
            putS "[EC] test rig: script started\n"
        let mutable next = deadlineEarliest statusAt finish
        if setup = 0 then next <- deadlineEarliest next regDeadline
        let ready =
            match pending with
            | Never -> ev
            | _ -> Choose (ev, Wrap (pending, fun _ -> -3))
        let previousQueries = s.Queries
        let w =
            if s.Failed || (setup = 1 && not notifications && not s.Connected) then
                fin <- 1
                NOT_READY
            elif backlog && EcWire.depth s.Pending < EcWire.capacity then
                yield_ ()
                trySync ready
            else syncUntil ready next
        if w = NOT_READY then
            if notifications && backlog then backlog <- ecDrain s 1
        elif w = -3 then ()
        elif w = -2 then
            s.Connected <- false
            s.GpeReplied <- 1
            ecQueueStep s EcWire.discard 0
            if setup = 1 then
                s.ServiceGpe <- 0
                putS "[EC] ACPI service gone\n"
                ev <- ecSetupGpe s Never
                backlog <- s.Irq <> 0<irqwait> && ecDrain s 0
        elif w = 0 then
            s.Irqs <- s.Irqs + 1
            ecGpeAck ()
            backlog <- ecDrain s 1
            ecUnmask s
        elif w < 4096 then
            // the service already cleared the GPE status (edge)
            s.Irqs <- s.Irqs + 1
            backlog <- ecDrain s 1
        else
            match client with
            | Some c -> ecHandleMsg s c fromEvents.[0] w
            | None -> ()
        pending <- if s.Connected then ecFlushQueries s else Never
        if deadlinePassed statusAt then
            statusAt <- deadlineNever
            ecPrintStatus s
        // HDON is set with the last query. Reading it on completion-only
        // GPEs would itself generate another GPE and keep the driver busy.
        if rigStarted && s.Queries <> previousQueries && deadlineIsNever finish && ecReadByte s 0xF2 = 0x5A then
            finish <- deadlineInMs 2100L<ms>
        if deadlinePassed finish then fin <- 1
    if deadlinePassed finish then
        ecPrintRam s
        ecPrintStatus s
    if s.Irq <> 0<irqwait> then
        ioapicWriteReg (0x10<regoff> + s.IoapicIdx * 2<regoff>) (s.Redirection ||| 0x10000)
        let off = ecGpeEnOff ()
        ioWr8 ecGpeBlk off (ioRd8 ecGpeBlk off &&& ~~~(ecGpeBit ()))
        irqWaitFree s.Irq true |> ignore


// Generic Power.protocol.fs adapter for the Embedded Controller.
let ecQueryEventFrame (code: int) : Wire.Frame =
    Power.PowerEventCodec.encode (Power.PowerEvent.Notify (Power.PowerEventKind.EcQuery, 0, code))

let ecHandlePowerControl (s: EcState) (frame: Wire.Frame) : Wire.Frame =
    let reply =
        match Power.ControlRequestCodec.tryDecode frame with
        | Some (Power.ControlRequest.QueryBattery index) ->
            Power.ControlResponse.Battery
                { Index = index; State = Power.BatteryState.Unknown; Percent = 0uy
                  DesignMWh = 0; RemainingMWh = 0; RateMw = 0; VoltageMv = 0 }
        | Some (Power.ControlRequest.QueryThermal zone) ->
            Power.ControlResponse.Thermal
                { Zone = zone; TempDeciC = 0; Trip = Power.ThermalTrip.Normal
                  PassiveDeciC = 0; CriticalDeciC = 0 }
        | Some (Power.ControlRequest.SetBacklight _) ->
            Power.ControlResponse.Ack Power.PowerError.Unsupported
        | Some (Power.ControlRequest.SleepState target) ->
            let status =
                match target with
                | Power.SleepTarget.Active -> Power.PowerError.Ok
                | _ -> if s.Failed then Power.PowerError.HardwareFault else Power.PowerError.Unsupported
            Power.ControlResponse.Ack status
        | None ->
            Power.ControlResponse.Ack Power.PowerError.Denied
    Power.ControlResponseCodec.encode reply

let ecProc (client: AcpiClient option) =
    bufCapStrict ()
    match rtActorOpen 13 with
    | Some policy ->
        ecRun policy client
        rtActorClose policy
    | None -> putS "[EC] driver bind failed\n"
    acpiCloseClient client

let ecStart (client: AcpiClient option) =
    ecDiscover ()
    if ecFound = 0 then
        acpiCloseClient client
        putS "[EC] no PNP0C09 device: EC driver not started\n"
    else
        acpiEnterAcpiMode ()
        ecGpeBlk <- ioPortOf (kRd32 (kvaOfPaddr acpiFadt) 80<bytes>)
        ecGpeLen <- kRd8 (kvaOfPaddr acpiFadt) 92<bytes> * 1<bytes>
        putS "[EC] PNP0C09 "
        putc (ecDevName &&& 0xFF)
        putc ((ecDevName >>> 8) &&& 0xFF)
        putc ((ecDevName >>> 16) &&& 0xFF)
        putc ((ecDevName >>> 24) &&& 0xFF)
        putS ": data="
        putx (int ecData)
        putS " cmd="
        putx (int ecCmd)
        putS " gpe="
        putx ecGpe
        putS " status=0x"
        putx8 (ecStatus ())
        if ecTestRig = 1 then putS " (fakehid test rig)"
        nl ()
        let id = spawnWithEndpointWiring "ec" 0 (heapSize 1048576L<bytes>) 0L<bytes> (acpiBindClient client) ecProc
        let p = procIdentityPid id
        putS "[EC] driver pid="
        putd (int p)
        nl ()
