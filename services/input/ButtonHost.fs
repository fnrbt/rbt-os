[<AutoOpen>]
module ButtonHost

// Only this worker owns the ACPI and input endpoints. The separately compiled
// actor sees path matches, never packet handles, page addresses or endpoints.
// NUL-terminated paths in raw message payloads and the driver's path page.
let private bstrLen (p: KPtr) =
    let mutable n = 0<bytes>
    while n < 250<bytes> && kRd8 p n <> 0 do
        n <- n + 1<bytes>
    n

let private bstrEq (a: KPtr) (b: KPtr) =
    let la = bstrLen a
    if la = 0<bytes> || la <> bstrLen b then false
    else
        let mutable ok = true
        let mutable i = 0<bytes>
        while ok && i < la do
            ok <- kRd8 a i = kRd8 b i
            i <- i + 1<bytes>
        ok

let private bstrCopy (dst: KPtr) (src: KPtr) (capacity: int<bytes>) =
    let mutable i = 0<bytes>
    let mutable more = true
    while more && i < capacity - 1<bytes> do
        let c = kRd8 src i
        if c = 0 then more <- false
        else
            kWr8 dst i c
            i <- i + 1<bytes>
    kWr8 dst i 0

let private bstrPut (p: KPtr) =
    let n = bstrLen p
    let mutable i = 0<bytes>
    while i < n do
        putc (kRd8 p i)
        i <- i + 1<bytes>

// FIND the first present device with this _HID/_CID into a local slot.
let private btnFind (client: AcpiClient option) (hid: string) (dst: KPtr) =
    kWr8 dst 0<bytes> 0
    let h = bufAlloc 256
    if h <> 0 then
        let p = (acpiPacket h).AcpiPayload
        kWr32 p 0<bytes> 1
        kWr32 p 16<bytes> 0
        let n = strCopyBytes hid (kAdd p 24<bytes>) 7<bytes>
        kWr8 p (24<bytes> + n) 0
        let r = acpiCall client h
        if r > 0 then
            let reply = (acpiPacket r).AcpiPayload
            if kRd32 reply 4<bytes> = 0 then bstrCopy dst (kAdd reply 24<bytes>) 200<bytes>
            bufRelease r

    if kRd8 dst 0<bytes> = 0 then ButtonWire.missing else ButtonWire.found

// EVAL <path>.<4-char method> with no arguments -> integer, -1 on failure
let private btnEvalInt (client: AcpiClient option) (path: KPtr) (methodName: string) =
    let h = bufAlloc 256
    if h = 0 then -1
    else
        let p = (acpiPacket h).AcpiPayload
        kWr32 p 0<bytes> 2
        kWr32 p 16<bytes> 0
        let n = bstrLen path
        bstrCopy (kAdd p 40<bytes>) path 200<bytes>
        kWr8 p (40<bytes> + n) 0x2E
        strCopyBytes methodName (kAdd p (41<bytes> + n)) 4<bytes> |> ignore
        kWr8 p (45<bytes> + n) 0
        let r = acpiCall client h
        if r <= 0 then -1
        else
            let p = (acpiPacket r).AcpiPayload
            let v = if kRd32 p 4<bytes> = 0 && kRd32 p 16<bytes> = 1 then kRd32 p 24<bytes> else -1
            bufRelease r
            v

let private btnLogNotify (path: KPtr) (v: int) (what: int64) =
    putS "[KEYS] notify "
    bstrPut path
    putS " 0x"
    putx8 v
    putS " -> "
    if what = ButtonWire.logIgnored then putS "ignored"
    elif what = ButtonWire.logLid then putS "lid"
    elif what = ButtonWire.logKey then putS "key"
    else putS "unmapped"
    nl ()

let private btnReceive client lid power hid path =
    let mutable result = ButtonWire.disconnected
    match client with
    | None -> ()
    | Some (c: AcpiClient) ->
        let mutable waiting = true
        while waiting do
            let r = acpiRecvPacket c.Events deadlineNever
            if r <= 0 then waiting <- false
            else
                let packet = acpiPacket r
                if packet.AcpiSize >= 224 && acpiRead32 packet 0 = 6 then
                    bstrCopy path (kAdd packet.AcpiPayload 24<bytes>) 200<bytes>
                    let mutable paths = 0
                    if bstrEq path lid then paths <- paths ||| ButtonWire.lidPath
                    if bstrEq path power then paths <- paths ||| ButtonWire.powerPath
                    if bstrEq path hid then paths <- paths ||| ButtonWire.hidPath
                    if bstrLen path = 8<bytes> && kRd32 path 0<bytes> = 0x50584E4C && kRd32 path 4<bytes> = 0x4E425257 then // LNXPWRBN
                        paths <- paths ||| ButtonWire.fixedPowerPath
                    result <- ButtonWire.notify paths (acpiRead32 packet 16)
                    waiting <- false
                bufRelease r
    result

let private btnRun instance client (ports: InputOutputs) lid =
    let power = kAdd lid 256<bytes>
    let hid = kAdd lid 512<bytes>
    let path = kAdd lid 768<bytes>
    kWr8 lid 0<bytes> 0
    kWr8 power 0<bytes> 0
    kWr8 hid 0<bytes> 0
    kWr8 path 0<bytes> 0
    let mutable eventValue = 0
    let mutable reply = ButtonWire.start
    let mutable running = true
    while running do
        match rtActorCall instance reply with
        | None ->
            putS "[KEYS] button driver fault\n"
            running <- false
        | Some action ->
            let value = ButtonWire.arg action
            reply <- ButtonWire.ack
            if action = ButtonWire.subscribe then
                if acpiSimple client 5 <> 0 then reply <- ButtonWire.unavailable
            elif action = ButtonWire.findLid then reply <- btnFind client "PNP0C0D" lid
            elif action = ButtonWire.findPower then reply <- btnFind client "PNP0C0C" power
            elif action = ButtonWire.findHid then reply <- btnFind client "INT33D5" hid
            elif action = ButtonWire.logDevices then
                putS "[KEYS] platform buttons: input device "
                putd 6
                putS " lid="
                bstrPut lid
                putS " power="
                bstrPut power
                putS " intel-hid="
                bstrPut hid
                nl ()
            elif action = ButtonWire.evalLid && kRd8 lid 0<bytes> <> 0 then
                reply <- ButtonWire.evaluated (btnEvalInt client lid "_LID")
            elif action = ButtonWire.evalHdem && kRd8 hid 0<bytes> <> 0 then
                reply <- ButtonWire.evaluated (btnEvalInt client hid "HDEM")
            elif action = ButtonWire.receive then
                reply <- btnReceive client lid power hid path
                eventValue <- ButtonWire.arg reply
            elif ButtonWire.tag action = ButtonWire.initialTag then
                putS "[KEYS] lid initial _LID="
                putd value
                nl ()
            elif action = ButtonWire.logIgnored || action = ButtonWire.logLid || action = ButtonWire.logKey || action = ButtonWire.logUnmapped then
                btnLogNotify path eventValue action
            elif action = ButtonWire.logUnavailable then
                putS "[KEYS] no ACPI service: lid/hotkeys off\n"
            elif action = ButtonWire.lidSwitch 0 || action = ButtonWire.lidSwitch 1 then
                inputSendEvent ports.Monitor 6 (Input.Event.Switch (Input.SwitchKind.Lid, value = 1))
                inputSendEvent ports.Desktop 6 (Input.Event.Sync 0L)
            elif (ButtonWire.tag action = ButtonWire.downTag || ButtonWire.tag action = ButtonWire.upTag) &&
                 (value = 0x0C30 || value = 0x0C6F || value = 0x0C70 || value = 0x0CE2 || value = 0x0CE9 || value = 0x0CEA) then
                let edge =
                    if ButtonWire.tag action = ButtonWire.downTag then Input.KeyAction.Down
                    else Input.KeyAction.Up
                inputPublishEvent ports 6 (Input.Event.Key (value, edge)) |> ignore
                inputSendEvent ports.Desktop 6 (Input.Event.Sync 0L)
            else
                if action <> ButtonWire.stop then putS "[KEYS] invalid driver action\n"
                running <- false

let private btnProc (client: AcpiClient option, ports: InputOutputs) =
    bufCapStrict ()
    match rtActorOpen 1 with
    | None -> putS "[KEYS] button driver unavailable: lid/hotkeys off\n"
    | Some instance ->
        let paths = pageAllocK ()
        if kIsNull paths then putS "[KEYS] no path storage: lid/hotkeys off\n"
        else
            btnRun instance client ports paths
            pageFreeK paths
        rtActorClose instance
    acpiCloseClient client

// --- monitor: KEY codes >= 0x100 and SW events out of an input ring ---------
let private btnMonProc (ring: RecvEndpoint) =
    let ev = { Header = 0; Value = 0; Timestamp = 0L<tsc> }
    while inputRead ring ev deadlineNever = 1 do
        let w0 = ev.Header
        let k = inputKind w0
        if k = INPUT_SW || (k = INPUT_KEY && inputCode w0 >= 0x100) then
            putS "[KEYS] input dev="
            putd (inputDev w0)
            if k = INPUT_SW then putS " SW code=" else putS " KEY code=0x"
            if k = INPUT_SW then putd (inputCode w0) else putx16 (inputCode w0)
            putS " value="
            putd ev.Value
            nl ()

let btnStart desktop client =
    let struct (monitor, rx) = inputOpen ()
    let hs = heapSize 1048576L<bytes>
    let monWire owner = Some (inputMoveRecv rx owner)
    let q = spawnWithEndpointWiring "keymon" 0 hs 0L<bytes> monWire btnMonProc
    let wire owner =
        match acpiBindClient client owner with
        | Some bound -> Some (bound, inputMoveOutputs { Monitor = monitor; Desktop = desktop } owner)
        | None -> None
    let p = spawnWithEndpointWiring "acpibtn" 0 hs 0L<bytes> wire btnProc
    if p = 0L<procidentity> || q = 0L<procidentity> then kernelPanic "ACPI button input spawn"
    putS "[KEYS] lid/hotkey pid="; putd (int (procIdentityPid p))
    putS " monitor pid="; putd (int (procIdentityPid q)); nl ()
