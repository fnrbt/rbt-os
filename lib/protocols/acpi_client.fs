[<AutoOpen>]
module AcpiClient

// The composer creates a separate request/reply pair for each client and
// moves its ends to the two process identities before either one can run.
// An optional event stream and reverse RPC response are separate from replies.
type AcpiRole =
    | AcpiRoute
    | AcpiButtons
    | AcpiNamespace
    | AcpiPower
    | AcpiEmbeddedControl
    | AcpiQuiesce

[<Struct>]
type AcpiClient =
    { Request: SendEndpoint
      Reply: RecvEndpoint
      Events: RecvEndpoint
      Return: SendEndpoint }

[<Struct>]
type AcpiProvider =
    { Role: AcpiRole
      Request: RecvEndpoint
      Reply: SendEndpoint
      Events: SendEndpoint
      Return: RecvEndpoint }

type AcpiReady = RecvEndpoint

let acpiPort (role: AcpiRole) : AcpiClient option * AcpiProvider option =
    let struct (rqCtl, send, recv) = endpointCreate 4
    let struct (rpCtl, reply, response) = endpointCreate 4
    let events = role = AcpiButtons || role = AcpiEmbeddedControl || role = AcpiQuiesce
    let reverse = role = AcpiEmbeddedControl || role = AcpiQuiesce
    let struct (evCtl, post, watch) = if events then endpointCreate 32 else struct (0L<_>, 0L<_>, 0L<_>)
    let struct (rtCtl, back, ack) = if reverse then endpointCreate 4 else struct (0L<_>, 0L<_>, 0L<_>)
    if send = 0L<_> || reply = 0L<_> || (events && post = 0L<_>) || (reverse && back = 0L<_>) then
        if send <> 0L<_> then endpointRevoke rqCtl |> ignore
        if reply <> 0L<_> then endpointRevoke rpCtl |> ignore
        if post <> 0L<_> then endpointRevoke evCtl |> ignore
        if back <> 0L<_> then endpointRevoke rtCtl |> ignore
        None, None
    else
        Some { Request = send; Reply = response; Events = watch; Return = back },
        Some { Role = role; Request = recv; Reply = reply; Events = post; Return = ack }

let acpiReadyPort () : AcpiReady option * SendEndpoint option =
    let struct (_, tx, rx) = endpointCreate 2
    if tx = 0L<_> then None, None else Some rx, Some tx

let acpiBindReady (ready: AcpiReady option) (id: ProcIdentity) =
    match ready with
    | None -> Some None
    | Some r ->
        let rx = endpointMoveRecv r id false
        if rx = 0L<_> then None else Some (Some rx)

let acpiBindClient (client: AcpiClient option) (id: ProcIdentity) : AcpiClient option option =
    match client with
    | None -> Some None
    | Some c ->
        let tx = endpointMoveSend c.Request id false
        let rx = endpointMoveRecv c.Reply id false
        let events = if c.Events = 0L<_> then c.Events else endpointMoveRecv c.Events id false
        let back = if c.Return = 0L<_> then c.Return else endpointMoveSend c.Return id false
        if tx = 0L<_> || rx = 0L<_> || (c.Events <> 0L<_> && events = 0L<_>) || (c.Return <> 0L<_> && back = 0L<_>) then None
        else Some (Some { Request = tx; Reply = rx; Events = events; Return = back })

let acpiCloseReady (ready: AcpiReady option) =
    match ready with
    | Some rx -> endpointCloseRecv rx |> ignore
    | None -> ()

let acpiCloseClient (client: AcpiClient option) =
    match client with
    | Some c ->
        endpointCloseSend c.Request |> ignore
        endpointCloseRecv c.Reply |> ignore
        if c.Events <> 0L<_> then endpointCloseRecv c.Events |> ignore
        if c.Return <> 0L<_> then endpointCloseSend c.Return |> ignore
    | None -> ()

let acpiBindProvider (c: AcpiProvider) (id: ProcIdentity) =
    let rx = endpointMoveRecv c.Request id false
    let tx = endpointMoveSend c.Reply id false
    let events = if c.Events = 0L<_> then c.Events else endpointMoveSend c.Events id false
    let back = if c.Return = 0L<_> then c.Return else endpointMoveRecv c.Return id false
    if rx = 0L<_> || tx = 0L<_> || (c.Events <> 0L<_> && events = 0L<_>) || (c.Return <> 0L<_> && back = 0L<_>) then None
    else Some { Role = c.Role; Request = rx; Reply = tx; Events = events; Return = back }

// Readiness is a one-shot observation, not an ACPI request grant. Absence
// and provider retirement are terminal; only a pending connection can time out.
let acpiAwaitReady (ready: AcpiReady option) (deadline: Deadline) =
    match ready with
    | None -> true
    | Some rx ->
        let signal = syncUntil (endpointRecvEvent rx) deadline
        signal <> NOT_READY

// Only an authenticated endpoint sender can publish a packet. The recipient
// must also import its explicit buffer grant; process retirement sweeps grants.
[<Struct>]
type AcpiPacket =
    { AcpiHandle: int
      AcpiPayload: KPtr
      AcpiSize: int }

let acpiPacket (h: int) =
    { AcpiHandle = h; AcpiPayload = bufAddrK (bufH h); AcpiSize = bufLen h }
let acpiRead32 (m: AcpiPacket) off = kRd32 m.AcpiPayload (off * 1<bytes>)
let acpiWrite32 (m: AcpiPacket) off v = kWr32 m.AcpiPayload (off * 1<bytes>) v

let acpiSendPacket (tx: SendEndpoint) (h: int) =
    let serial = endpointReceiverForSend tx
    if serial <= 0 || bufShareTo h serial = 0 then -2
    else
        let sent = endpointTrySendTo tx serial h
        if sent = 1 then bufRelease h
        else bufCancelGrant h serial |> ignore
        sent
let acpiAcceptPacket (rx: RecvEndpoint) (h: int) = bufTakeFrom h (endpointSenderForRecv rx) = 1

let acpiRecvPacket (rx: RecvEndpoint) (deadline: Deadline) =
    let evt = endpointRecvEvent rx
    let mutable h = syncUntil evt deadline
    while h >= 0 && not (acpiAcceptPacket rx h) do
        h <- syncUntil evt deadline
    h

// Successful enqueue transfers the sole reference. After enqueue a timeout
// must never dereference it; late replies are dropped by the next wait or
// by the console's reply readiness event.
let acpiRequest (c: AcpiClient option) (h: int) (deadline: Deadline) =
    let mutable sent = -2
    match c with
    | Some port ->
        sent <- acpiSendPacket port.Request h
        while sent = 0 && not (deadlinePassed deadline) do
            if syncUntil (EndpointWritable (port.Request, 1)) deadline = 1 then
                sent <- acpiSendPacket port.Request h
            else sent <- -2
    | None -> ()
    if sent <> 1 then
        acpiWrite32 (acpiPacket h) 4 -1
        h
    else
        match c with
        | Some port ->
            let mutable r = acpiRecvPacket port.Reply deadline
            while r > 0 && r <> h do
                bufRelease r
                r <- acpiRecvPacket port.Reply deadline
            r
        | None -> NOT_READY

let acpiCall (c: AcpiClient option) (h: int) = acpiRequest c h deadlineNever

let acpiSimple (c: AcpiClient option) (kind: int) =
    let h = match c with Some _ -> bufAlloc 256 | None -> 0
    if h = 0 then -1
    else
        acpiWrite32 (acpiPacket h) 0 kind
        let r = acpiCall c h
        if r <= 0 then -1
        else
            let status = acpiRead32 (acpiPacket r) 4
            bufRelease r
            status

// PCI INTx (_PRT, link devices, and bridge swizzle). Pin 1..4; status -1
// means no route, otherwise gsi | (activeLow << 24) | (level << 25).
let pciIrqRoute (c: AcpiClient option) (bus: int) (dev: int) (pin: int) =
    let h = match c with Some _ -> bufAlloc 256 | None -> 0
    if h = 0 then -1
    else
        let m = acpiPacket h
        acpiWrite32 m 0 10
        acpiWrite32 m 16 bus
        acpiWrite32 m 20 dev
        acpiWrite32 m 24 pin
        let r = acpiCall c h
        if r <= 0 then -1
        else
            let m = acpiPacket r
            let route = if acpiRead32 m 4 = 0 then acpiRead32 m 16 else -1
            bufRelease r
            route

// Firmware may have populated Interrupt Line even when there is no
// namespace service (notably early boot). INTx is active-low, level.
let pciIntxRoute (acpi: AcpiClient option) (b: Bdf) =
    let config = pciRd32 b 0x3C<regoff>
    let pin = (config >>> 8) &&& 255
    if pin < 1 || pin > 4 then -1
    else
        // Only issue ACPI RPC when running in a scheduled process; early BSP
        // probe (pid 0) falls back to Q35/Interrupt Line until driver proc binds.
        let route = if getMyPid () <> 0 then pciIrqRoute acpi (bdfBus b) (bdfDev b) pin else -1
        let line = config &&& 255
        if route >= 0 then route
        // QEMU Q35 root add-in slots use PIRQ E-H (ich9_cc_init).
        // Interrupt Line can instead name the legacy PIC input. Check the
        // emulated host subsystem too: physical ICH9 boards differ.
        elif bdfBus b = 0 && bdfDev b < 25 &&
             pciRd32 (bdfOf 0 0 0) 0<regoff> = 0x29C08086 &&
             pciRd32 (bdfOf 0 0 0) 0x2C<regoff> = 0x11001AF4 then
            (20 + ((bdfDev b + pin - 1) &&& 3)) ||| 0x3000000
        elif line > 0 && line < 255 then line ||| 0x3000000
        else -1

// EC region traffic uses its separately bound reverse RPC pair, so _REG
// can access EC registers while the EC is waiting for its normal reply.
let acpiEcRw (tx: SendEndpoint) (rx: RecvEndpoint) (addr: int<regoff>) bits write (v: int64) (st: int[]) =
    let h = if tx = 0L<_> then 0 else bufAlloc 64
    st.[0] <- -1
    if h = 0 then 0L
    else
        let m = acpiPacket h
        acpiWrite32 m 0 20
        acpiWrite32 m 16 (int addr)
        acpiWrite32 m 20 bits
        acpiWrite32 m 24 (if write then 1 else 0)
        kWr64 m.AcpiPayload 32<bytes> v
        let mutable sent = acpiSendPacket tx h
        while sent = 0 do
            if syncUntil (EndpointWritable (tx, 1)) deadlineNever = 1 then sent <- acpiSendPacket tx h
            else sent <- -2
        if sent <> 1 then
            bufRelease h
            0L
        else
            let r = acpiRecvPacket rx deadlineNever
            if r <= 0 then 0L
            else
                let m = acpiPacket r
                st.[0] <- acpiRead32 m 4
                let out = kRd64 m.AcpiPayload 32<bytes>
                bufRelease r
                out

// The console receives both narrow service and readiness ends explicitly.
// Direct power remains the fallback when no service is ready or on failure.
let acpiSvcPower (client: AcpiClient option) (kind: int) =
    let h = match client with Some _ -> bufAlloc 256 | None -> 0
    if h = 0 then false
    else
        acpiWrite32 (acpiPacket h) 0 kind
        let r = acpiRequest client h (deadlineInMs 30000L<ms>)
        if r > 0 then bufRelease r
        r = NOT_READY

let acpiDrainPowerReply (client: AcpiClient option) =
    match client with
    | None -> true
    | Some c ->
        let h = endpointTryRecv c.Reply
        if h > 0 && acpiAcceptPacket c.Reply h then bufRelease h
        h <> NOT_READY

let acpiQuiesceRegister (client: AcpiClient option) (timeoutMs: int) (order: int) (name: string) =
    let h = match client with Some _ -> bufAlloc 256 | None -> 0
    if h = 0 then -1
    else
        let m = acpiPacket h
        acpiWrite32 m 0 14
        acpiWrite32 m 24 timeoutMs
        acpiWrite32 m 28 order
        let n = strCopyBytes name (kAdd m.AcpiPayload 32<bytes>) 63<bytes>
        kWr8 m.AcpiPayload (32<bytes> + n) 0
        let r = acpiCall client h
        if r <= 0 then -1
        else
            let status = acpiRead32 (acpiPacket r) 4
            bufRelease r
            status

let acpiQuiesceAck (client: AcpiClient) (h: int) =
    acpiWrite32 (acpiPacket h) 0 16
    if acpiSendPacket client.Return h <> 1 then bufRelease h
