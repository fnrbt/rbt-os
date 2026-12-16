[<AutoOpen>]
module Ec

// ============================================================================
// ACPI Embedded Controller driver (ACPI 6.5 ch. 12), as Linux drivers/acpi/ec.c
// does it: the EC host interface on its _CRS ports (data, command/status),
// RD_EC / WR_EC / BE_EC / BD_EC / QR_EC with IBF/OBF handshakes, and its SCI
// on the GPE named by _GPE (FADT GPE0_BLK, SCI_INT through the IOAPIC).
//
// All EC port I/O happens in the EC proc. Everything else talks to it through
// its ring (acpiEcRing, acpi_client.fs), whose words are either a GPE int
// (< 4096: gpe + 1 from the ACPI service, or 0 from our own SCI path) or a
// msg (payload +0 kind, +4 status, +8 reply ring, +16..):
//   in:  kind 20 EC_RW (ACPI service region handler, track P): +16 address,
//        +20 bits (8..64, little-endian, burst mode above 8 like Linux),
//        +24 1 = write, +32 value (i64, in or out); answered on +8
//   in:  replies to our own requests: kind 9 REG_DONE (to EC_UP, kind 8:
//        the service ran _REG(3,1)), kind 13 (to GPE_REGISTER; +4 status)
//   out: kind 7 EC_QUERY q (fire and forget): the service evaluates _Qxx
// The EC proc never blocks on the service: requests go out with reply ring =
// acpiEcRing and the replies are handled in its loop, so _REG's own EC
// accesses are served meanwhile. With the service owning the SCI (GPE_REGISTER
// accepted) it gets gpe + 1 per EC GPE (edge: status cleared, never masked);
// without a service, or when GPE_REGISTER is refused, the proc routes the SCI
// itself (SCI_INT through the IOAPIC) and acks/enables its GPE.
// Static discovery (no interpreter needed): the PNP0C09 device body in the
// DSDT/SSDTs -> its two IO() descriptors and Name(_GPE, n).
// ============================================================================

let ecVector = 0x47
let mutable ecData = 0
let mutable ecCmd = 0
let mutable ecGpe = -1
let mutable ecFound = 0
let mutable ecTable : KPtr = kptrNull
let mutable ecDevName = 0          // NameSeg of the EC device
let mutable ecTestRig = 0          // found in the fakehid test SSDT (OEM table ID "FAKEEC")
let mutable ecSpaceStatus = 0
let mutable ecStarted = 0
let mutable ecRegDoneFlag = 0
// counters
let mutable ecTx = 0
let mutable ecTimeouts = 0
let mutable ecQueries = 0
let mutable ecQueriesIrq = 0
let mutable ecIrqs = 0
let mutable ecBursts = 0
// GPE / SCI
let mutable ecGpeBlk = 0
let mutable ecGpeLen = 0
let mutable ecSciGsi = -1
let mutable ecIrqFlag : KPtr = kptrNull   // flag word the SCI stub sets (raw page)
let mutable ecIoapicIdx = -1
let mutable ecRedir = 0
let mutable ecIrqOn = 0

let ecReady () = ecStarted
// how long the driver waits for the ACPI service's GPE_REGISTER answer (it
// comes after EC_UP's _REG(3,1)) before routing the SCI itself
let mutable ecRegWaitMs = 10000
// 0 = never route the SCI (poll only; debugging)
let mutable ecUseSci = 1
let ecRegDone () = ecRegDoneFlag <- 1

// --- EC -> ACPI service --------------------------------------------------
let mutable ecRing = 0
let mutable ecSvcGpe = 0           // 1 = the ACPI service owns the SCI
let mutable ecGpeReplied = 0
let mutable ecMsgDropped = 0
let mutable ecRwServed = 0
// queries waiting for room in the service's request ring
[<PerProc>]
let ecQPend : int[] = Array.zeroCreate 64
let mutable ecQHead = 0
let mutable ecQTail = 0

// the service can withdraw at runtime (acpiReqRing back to 0): checked per send
let ecSvcSend (kind: int) (a0: int) (a1: int) (reply: int) =
    let rq = acpiReqRing
    let m = if rq = 0 then 0 else msgAlloc 256
    if m = 0 then 0
    else
        let p = msgPayload m
        ptrWrite32 p kind
        ptrWrite32 (p + 4) 0
        ptrWrite64 (p + 8) reply
        ptrWrite64 (p + 16) a0
        ptrWrite64 (p + 24) a1
        if ringTryWriteWake rq m = 1 then 1
        else
            msgRelease m
            0

// fire-and-forget EC_QUERY, in order; 0 = the request ring is full
let ecFlushQueries () =
    let mutable full = 0
    while full = 0 && ecQHead <> ecQTail do
        if ecSvcSend 7 ecQPend.[ecQHead &&& 63] 0 0 = 1 then ecQHead <- ecQHead + 1
        else full <- 1
let ecQueueQuery (q: int) =
    if ecQTail - ecQHead >= 64 then ecMsgDropped <- ecMsgDropped + 1
    else
        ecQPend.[ecQTail &&& 63] <- q
        ecQTail <- ecQTail + 1
    ecFlushQueries ()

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
    amlPkgLenK (kAdd devStartK 2) |> ignore
    ecDevName <- kRd32 devStartK (2 + amlPkgBytes)
    let span = int (kDiff devEndK devStartK)
    let mutable ios = 0
    let mutable off = 0
    while off < span - 8 do
        let p = kAdd devStartK off
        // IO descriptor: 47 info minLo minHi maxLo maxHi align len (min = max)
        if kRd8 p 0 = 0x47 && kRd8 p 1 <= 1 && kRd16 p 2 = kRd16 p 4 && kRd8 p 7 = 1 then
            let port = kRd16 p 2
            if ios = 0 then ecData <- port
            elif ios = 1 then ecCmd <- port
            ios <- ios + 1
            off <- off + 8
        elif amlMatchK p ecGpeName = 1 then
            let v = kRd8 p 5
            if v = 0x0A then ecGpe <- kRd8 p 6
            elif v = 0x00 then ecGpe <- 0
            elif v = 0x01 then ecGpe <- 1
            off <- off + 5
        else off <- off + 1
    if ios >= 2 then
        ecFound <- 1
        ecTable <- tbl
        // the fakehid test rig: OEM table ID "FAKEEC  " (harness handshake allowed)
        if kRd32 tbl 16 = 0x454B4146 && kRd16 tbl 20 = 0x4345 then ecTestRig <- 1

let ecScanTable (tbl: KPtr) =
    let len = kRd32 tbl 4
    let mutable off = 36
    while ecFound = 0 && off < len - 13 do
        let p = kAdd tbl off
        if amlMatchK p ecHidEisa = 1 || amlMatchK p ecHidStr = 1 then
            if amlEnclosingDeviceK tbl p = 1 then ecParseDevice tbl
        off <- off + 1

let ecDiscover () =
    if tpdTableCount = 0 then tpdCollectTables ()
    let mutable t = 0
    while ecFound = 0 && t < tpdTableCount do
        ecScanTable (tpdTableK t)
        t <- t + 1

// TSC (int64): now, and n ms of ticks
let ecNow () : int64 = int64 (cpuRdtsc ())
let ecTscMs (n: int) : int64 = int64 n * 1000L * int64 (if tscPerUs > 0 then tscPerUs else 1000)

// --- host interface ------------------------------------------------------
let ecStatus () = portIn8 ecCmd
// 500 ms like Linux's ec_delay; 1 = condition met
let ecWait (mask: int) (want: int) =
    let deadline = ecNow () + ecTscMs 500
    let mutable ok = 0
    let mutable fin = 0
    while fin = 0 do
        if (ecStatus () &&& mask) = want then
            ok <- 1
            fin <- 1
        elif ecNow () > deadline then fin <- 1
        else delayUs 5
    if ok = 0 then
        ecTimeouts <- ecTimeouts + 1
        ecSpaceStatus <- 1
    ok
let ecIbfClear () = ecWait 2 0
let ecObfSet () = ecWait 1 1

let ecCommand (c: int) =
    if ecIbfClear () = 1 then portOut8 ecCmd c
let ecPutData (v: int) =
    if ecIbfClear () = 1 then portOut8 ecData v
let ecGetData () =
    if ecObfSet () = 1 then portIn8 ecData else 0

let ecReadByte (a: int) =
    ecTx <- ecTx + 1
    ecCommand 0x80
    ecPutData a
    ecGetData ()
let ecWriteByte (a: int) (v: int) =
    ecTx <- ecTx + 1
    ecCommand 0x81
    ecPutData a
    ecPutData v
    ecIbfClear () |> ignore
let ecBurstOn () =
    ecBursts <- ecBursts + 1
    ecCommand 0x82
    ecGetData () |> ignore           // 0x90 burst acknowledge
let ecBurstOff () =
    ecCommand 0x83
    ecIbfClear () |> ignore
let ecQueryByte () =
    ecCommand 0x84
    ecGetData ()

// --- EmbeddedControl OperationRegion handler -----------------------------
let ecSpaceRead (addr: int) (bits: int) : int =
    ecSpaceStatus <- 0
    if ecStarted = 0 then
        ecSpaceStatus <- 1
        0
    else
        let n = (bits + 7) / 8
        if n > 1 then ecBurstOn ()
        let mutable v = 0
        let mutable i = 0
        while i < n && ecSpaceStatus = 0 do
            v <- v ||| (ecReadByte (addr + i) <<< (8 * i))
            i <- i + 1
        if n > 1 then ecBurstOff ()
        v
let ecSpaceWrite (addr: int) (bits: int) (v: int) =
    ecSpaceStatus <- 0
    if ecStarted = 0 then ecSpaceStatus <- 1
    else
        let n = (bits + 7) / 8
        if n > 1 then ecBurstOn ()
        let mutable i = 0
        while i < n && ecSpaceStatus = 0 do
            ecWriteByte (addr + i) ((v >>> (8 * i)) &&& 0xFF)
            i <- i + 1
        if n > 1 then ecBurstOff ()

// --- SCI / GPE -----------------------------------------------------------
let ecGpeStsPort () = ecGpeBlk + ecGpe / 8
let ecGpeEnPort () = ecGpeBlk + ecGpeLen / 2 + ecGpe / 8
let ecGpeBit () = 1 <<< (ecGpe % 8)
let ecGpeAck () = portOut8 (ecGpeStsPort ()) (ecGpeBit ())
let ecGpeEnable () =
    ecGpeAck ()
    portOut8 (ecGpeEnPort ()) (portIn8 (ecGpeEnPort ()) ||| ecGpeBit ())

let ecUnmask () =
    if ecIrqOn = 1 then
        let ifOn = cpuIfEnabled ()
        cpuCli ()
        ioapicWrite (0x10 + ecIoapicIdx * 2) ecRedir
        if ifOn <> 0 then cpuSti ()

// SCI_INT (an ISA IRQ, normally 9: level, active-high per the MADT override)
// -> ecVector through the mask-in-ISR stub; unmasked after each drain.
let ecRouteSci () =
    let fadt = kptrOf (int64 acpiFadt)      // LEGACY crossing: acpiFadt is an int global of pci.fs (core)
    let sci = kRd16 fadt 46
    let irq = if sci < 16 then sci else 9
    ecSciGsi <- if sci < 16 then acpiIsoGsi.[irq] else sci
    let flags = if sci < 16 then acpiIsoFlags.[irq] else 0
    // MPS INTI flags: polarity bits 0-1 (3 = low), trigger bits 2-3 (1 = edge);
    // the SCI defaults to level, active-high
    let low = if (flags &&& 3) = 3 then 1 else 0
    let level = if ((flags >>> 2) &&& 3) = 1 then 0 else 1
    ioapicInit ()
    let idx = ecSciGsi - acpiIoapicGsiBase
    let pg = pageAllocContiguousK 1
    if ioapicBase <> 0 && int64 pg <> 0L && idx >= 0 && idx <= ioapicMaxRedir then
        kZero pg 4096
        if int64 ecIrqFlag = 0L then ecIrqFlag <- kAdd pg 2048
        tpdBuildIsr pg ecIrqFlag (0x10 + idx * 2)
        idtSetEntry ecVector (int (int64 pg))   // LEGACY: idtSetEntry takes an int handler address (proc.fs, core)
        ecIoapicIdx <- idx
        ecRedir <- ecVector ||| (if low = 1 then 1 <<< 13 else 0) ||| (if level = 1 then 1 <<< 15 else 0)
        ioapicWrite (0x10 + idx * 2) (1 <<< 16)
        ioapicWrite (0x11 + idx * 2) ((getLapicId () &&& 0xFF) <<< 24)
        ioapicWrite (0x10 + idx * 2) (ecRedir ||| (1 <<< 16))
        ecIrqOn <- 1
    putS "[EC] sci: irq="
    putd sci
    putS " gsi="
    putd ecSciGsi
    if level = 1 then putS " level" else putS " edge"
    if low = 1 then putS " active-low" else putS " active-high"
    putS " gpe0_blk="
    putx ecGpeBlk
    putS " len="
    putd ecGpeLen
    putS " gpe="
    putx ecGpe
    if ecIrqOn = 0 then putS " (no IOAPIC route: polling)"
    nl ()

// --- events --------------------------------------------------------------
let mutable ecLastQ = 0
// Drain every pending event: QR_EC while SCI_EVT (bit 5) is set.
let ecDrain (fromIrq: int) =
    let mutable guard = 0
    while (ecStatus () &&& 0x20) <> 0 && guard < 100 do
        let q = ecQueryByte ()
        guard <- guard + 1
        if q <> 0 then
            ecQueries <- ecQueries + 1
            if fromIrq = 1 then ecQueriesIrq <- ecQueriesIrq + 1
            ecLastQ <- q
            if acpiReqRing <> 0 then ecQueueQuery q
            putS "[EC] query 0x"
            putx8 q
            putS " n="
            putd ecQueries
            if fromIrq = 1 then putS " (sci)" else putS " (poll)"
            nl ()

let ecPrintRam () =
    putS "[EC] ram "
    let mutable a = 0
    while a < 256 do
        let v = ecReadByte a
        putx8 v
        a <- a + 1
    nl ()

let ecPrintStatus () =
    putS "[EC] status: queries="
    putd ecQueries
    putS " sci_queries="
    putd ecQueriesIrq
    putS " irqs="
    putd ecIrqs
    putS " tx="
    putd ecTx
    putS " bursts="
    putd ecBursts
    putS " timeouts="
    putd ecTimeouts
    putS " msg_dropped="
    putd ecMsgDropped
    putS " rw_served="
    putd ecRwServed
    putS " gpe_via="
    putS (if ecSvcGpe = 1 then "acpi" else (if ecIrqOn = 1 then "sci" else "poll"))
    nl ()
    // interrupt-path state at the end (IOAPIC entries, LAPIC ISR/IRR for vectors 0x40-0x5F)
    let lap = mmioOf 0xFEE00000L
    putS "[EC] irqstate: sci-redir="
    putx (if ecIoapicIdx >= 0 then ioapicRead (0x10 + ecIoapicIdx * 2) else 0)
    putS " tpd-redir="
    putx (if tpdIoapicIdx >= 0 then ioapicRead (0x10 + tpdIoapicIdx * 2) else 0)
    putS " lapic-isr2="
    putx (mmioRd32 lap 0x120)
    putS " lapic-irr2="
    putx (mmioRd32 lap 0x220)
    putS " tpr="
    putx (mmioRd32 lap 0x80)
    nl ()

let mutable ecRigStarted = 0
let mutable ecRigNextCheck = 0L

// GPE: the service's (GPE_REGISTER accepted) or our own SCI route
let ecSetupGpe () =
    if ecSvcGpe = 1 then
        putS "[EC] gpe "
        putx ecGpe
        putS ": handler registered with the ACPI service\n"
    elif ecUseSci = 1 && ecGpeBlk <> 0 && ecGpe >= 0 && ecGpe < ecGpeLen * 4 then
        if acpiReqRing <> 0 then putS "[EC] GPE_REGISTER refused or unanswered: routing the SCI here\n"
        ecRouteSci ()
        ecGpeEnable ()
    else putS "[EC] no usable GPE0 block / _GPE: polling\n"

// one EmbeddedControl access for the AML interpreter
let ecServeRw (m: int) =
    let p = msgPayload m
    let addr = ptrRead32 (p + 16)
    let bits = ptrRead32 (p + 20)
    if ptrRead32 (p + 24) = 1 then ecSpaceWrite addr bits (ptrRead64 (p + 32))
    else ptrWrite64 (p + 32) (ecSpaceRead addr bits)
    ptrWrite32 (p + 4) (if ecSpaceStatus = 0 then 0 else -1)
    ecRwServed <- ecRwServed + 1
    let reply = ptrRead64 (p + 8)
    if reply = 0 || ringTryWriteWake reply m = 0 then msgRelease m

let ecHandleMsg (m: int) =
    let p = msgPayload m
    let kind = ptrRead32 p
    if kind = 20 then ecServeRw m
    else
        if kind = 9 then
            ecRegDone ()
            putS "[EC] _REG(3,1) done\n"
        elif kind = 13 then
            if ptrRead32 (p + 4) = 0 then ecSvcGpe <- 1
            ecGpeReplied <- 1
        msgRelease m

let ecProc () =
    // EC_UP (_REG(3,1)) then GPE_REGISTER, both answered on ecRing
    let svc = if acpiReqRing <> 0 then 1 else 0
    if svc = 1 then
        ecSvcSend 8 0 0 ecRing |> ignore
        if ecUseSci = 1 && ecGpe >= 0 then ecSvcSend 13 ecGpe ecRing ecRing |> ignore
        else ecGpeReplied <- 1
    else
        ecGpeReplied <- 1
        putS "[EC] no ACPI service: _REG(3,1) not run, events still drained\n"
    let regDeadline = ecNow () + ecTscMs ecRegWaitMs
    // LEGACY: WaitFlag takes an int address (proc.fs, core)
    let ev = Choose (Recv ecRing, Wrap (WaitFlag (int (int64 ecIrqFlag)), fun (_: int) -> 0))
    let mutable setup = 0
    let mutable fin = 0
    let mutable doneAt = 0
    let mutable polls = 0
    while fin = 0 do
        if setup = 0 && (ecGpeReplied = 1 || ecNow () > regDeadline) then
            setup <- 1
            ecSetupGpe ()
        let w = if ecIrqOn = 1 then syncUs ev 50000 else syncUs (Recv ecRing) 50000
        if w = NOT_READY then
            // lost-SCI safety net (Linux polls too when the GPE misbehaves)
            if (ecStatus () &&& 0x20) <> 0 then ecDrain 0
            if ecIrqOn = 1 then ecUnmask ()
            polls <- polls + 1
        elif w = 0 then
            ecIrqs <- ecIrqs + 1
            ecGpeAck ()
            ecDrain 1
            ecUnmask ()
        elif w < 4096 then
            // the service already cleared the GPE status (edge)
            ecIrqs <- ecIrqs + 1
            ecDrain 1
        else ecHandleMsg w
        if acpiReqRing = 0 then
            ecQHead <- ecQTail
            if ecSvcGpe = 1 then
                // the service withdrew: take the SCI back
                ecSvcGpe <- 0
                putS "[EC] ACPI service gone\n"
                ecSetupGpe ()
        else ecFlushQueries ()
        if setup = 1 && ecTestRig = 1 && doneAt = 0 && ecRigStarted = 0 then
            // fakehid harness: start the platform script (EC RAM 0xF0 = 0xA5)
            ecWriteByte 0xF0 0xA5
            ecRigStarted <- 1
            putS "[EC] test rig: script started\n"
        if ecRigStarted = 1 && doneAt = 0 && ecNow () > ecRigNextCheck then
            ecRigNextCheck <- ecNow () + ecTscMs 500
            if ecReadByte 0xF2 = 0x5A then doneAt <- polls + 1
        if doneAt <> 0 && polls - doneAt > 40 then fin <- 1
        // a real EC runs for good: status once after ~20 s
        if ecTestRig = 0 && polls = 400 then ecPrintStatus ()
    ecPrintRam ()
    ecPrintStatus ()


let ecHeapBytes = 0

let ecStart () =
    ecDiscover ()
    if ecFound = 0 then putS "[EC] no PNP0C09 device: EC driver not started\n"
    else
        acpiEnterAcpiMode ()
        let fadt = kptrOf (int64 acpiFadt)      // LEGACY crossing (pci.fs, core)
        ecGpeBlk <- kRd32 fadt 80
        ecGpeLen <- kRd8 fadt 92
        putS "[EC] PNP0C09 "
        putc (ecDevName &&& 0xFF)
        putc ((ecDevName >>> 8) &&& 0xFF)
        putc ((ecDevName >>> 16) &&& 0xFF)
        putc ((ecDevName >>> 24) &&& 0xFF)
        putS ": data="
        putx ecData
        putS " cmd="
        putx ecCmd
        putS " gpe="
        putx ecGpe
        putS " status=0x"
        putx8 (ecStatus ())
        if ecTestRig = 1 then putS " (fakehid test rig)"
        nl ()
        ecStarted <- 1
        // the EC proc's ring: created at kernel init, before any proc runs
        ecRing <- ringCreate 64
        acpiEcRing <- ecRing
        if int64 ecIrqFlag = 0L then
            ecIrqFlag <- pageAllocK ()
            kZero ecIrqFlag 64
        let p = spawnWith ecHeapBytes 0 0 (fun () -> ecProc ())
        putS "[EC] driver pid="
        putd p
        nl ()
