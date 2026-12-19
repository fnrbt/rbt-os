[<AutoOpen>]
module AcpiButtons

// ============================================================================
// Laptop lid and hotkeys: ACPI notifications -> input events (track T).
//
// A proc subscribes to the ACPI service's Notify stream (kind 5 SUBSCRIBE;
// each Notify arrives as a kind 6 msg: +16 value, +24 node path) and turns
// the platform's button notifications into input.fs events on its own input
// device (kind 5, platform buttons), the way Linux's ACPI button, video and
// intel-hid drivers do:
//   PNP0C0D lid       Notify 0x80 -> EVAL <lid>._LID -> SW code 0 (SW_LID),
//                     value 1 closed / 0 open; the initial state at start
//   PNP0C0C / fixed   Notify 0x80 -> KEY 0x0C30 (consumer Power) down + up
//   video output      Notify 0x86 / 0x87 -> KEY 0x0C6F / 0x0C70 (brightness)
//   INT33D5 Intel HID Notify 0xC0 -> EVAL <hid>.HDEM -> key index (intel-hid
//                     keymap: 16 mute, 17 volume up, 18 volume down,
//                     19 / 20 brightness up / down) -> KEY 0x0Cxx down + up
// KEY codes >= 0x100 are 0x0C00 | consumer-page usage (input.fs).  Every
// event is followed by SYN.  A monitor proc subscribed to KEY|SW logs what
// comes out of the input rings as [KEYS] lines.
// No closures cross procs: requests and notifications are ring msgs.
// ============================================================================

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

// FIND the first present device with this _HID/_CID; its path -> dst (256 bytes)
let private btnFind (client: AcpiClient option) (hid: int[]) (dst: KPtr) =
    kWr8 dst 0<bytes> 0
    let h = bufAlloc 256
    if h <> 0 then
        let p = (acpiPacket h).AcpiPayload
        kWr32 p 0<bytes> 1
        kWr32 p 16<bytes> 0
        let mutable i = 0
        while i < Array.length hid do
            kWr8 p (24<bytes> + i * 1<bytes>) hid.[i]
            i <- i + 1
        kWr8 p (24<bytes> + i * 1<bytes>) 0
        let r = acpiCall client h
        if r > 0 then
            let reply = (acpiPacket r).AcpiPayload
            if kRd32 reply 4<bytes> = 0 then bstrCopy dst (kAdd reply 24<bytes>) 200<bytes>
            bufRelease r

// EVAL <path>.<4-char method> with no arguments -> integer, -1 on failure
let private btnEvalInt (client: AcpiClient option) (path: KPtr) (m0: int) (m1: int) (m2: int) (m3: int) =
    let h = bufAlloc 256
    if h = 0 then -1
    else
        let p = (acpiPacket h).AcpiPayload
        kWr32 p 0<bytes> 2
        kWr32 p 16<bytes> 0
        let n = bstrLen path
        bstrCopy (kAdd p 40<bytes>) path 200<bytes>
        kWr8 p (40<bytes> + n) 0x2E
        kWr8 p (41<bytes> + n) m0
        kWr8 p (42<bytes> + n) m1
        kWr8 p (43<bytes> + n) m2
        kWr8 p (44<bytes> + n) m3
        kWr8 p (45<bytes> + n) 0
        let r = acpiCall client h
        if r <= 0 then -1
        else
            let p = (acpiPacket r).AcpiPayload
            let v = if kRd32 p 4<bytes> = 0 && kRd32 p 16<bytes> = 1 then kRd32 p 24<bytes> else -1
            bufRelease r
            v

let private btnKey (ports: InputOutputs) code =
    for value = 1 downto 0 do
        inputPublish ports INPUT_KEY 6 code value |> ignore
        inputSend ports.Desktop INPUT_SYN 6 0 0

let private btnLid client (ports: InputOutputs) (lid: KPtr) =
    let v = btnEvalInt client lid 0x5F 0x4C 0x49 0x44     // _LID
    if v >= 0 then
        inputSend ports.Monitor INPUT_SW 6 SW_LID (if v = 0 then 1 else 0)
        inputSend ports.Desktop INPUT_SYN 6 0 0
    v

// intel-hid keymap index -> consumer code (0 = not a key we map)
let btnHidKey (idx: int) =
    if idx = 16 then 0x0CE2
    elif idx = 17 then 0x0CE9
    elif idx = 18 then 0x0CEA
    elif idx = 19 then 0x0C6F
    elif idx = 20 then 0x0C70
    else 0

let private btnLogNotify (path: KPtr) (v: int) (what: int) =
    putS "[KEYS] notify "
    bstrPut path
    putS " 0x"
    putx8 v
    putS " -> "
    if what = 0 then putS "ignored"
    elif what = 1 then putS "lid"
    elif what = 2 then putS "key"
    else putS "unmapped"
    nl ()

let private btnNotify client (ports: InputOutputs) (lid: KPtr) (power: KPtr) (hid: KPtr) (path: KPtr) (v: int) =
    if v = 0x80 && bstrEq path lid then
        btnLid client ports lid |> ignore
        btnLogNotify path v 1
    elif v = 0x80 && (bstrEq path power || (kRd32 path 0<bytes> = 0x50584E4C && kRd32 path 4<bytes> = 0x4E425257)) then // "LNXPWRBN"
        btnKey ports 0x0C30
        btnLogNotify path v 2
    elif v = 0x86 then
        btnKey ports 0x0C6F
        btnLogNotify path v 2
    elif v = 0x87 then
        btnKey ports 0x0C70
        btnLogNotify path v 2
    elif v = 0xC0 && bstrEq path hid then
        let idx = btnEvalInt client hid 0x48 0x44 0x45 0x4D   // HDEM
        let code = btnHidKey idx
        if code <> 0 then
            btnKey ports code
            btnLogNotify path v 2
        else btnLogNotify path v 3
    else btnLogNotify path v 0

[<Immutable>]
let private pnp0c0d : int[] = [| 0x50; 0x4E; 0x50; 0x30; 0x43; 0x30; 0x44 |]
[<Immutable>]
let private pnp0c0c : int[] = [| 0x50; 0x4E; 0x50; 0x30; 0x43; 0x30; 0x43 |]
[<Immutable>]
let private int33d5 : int[] = [| 0x49; 0x4E; 0x54; 0x33; 0x33; 0x44; 0x35 |]

let btnProc (client: AcpiClient option, ports: InputOutputs) =
    bufCapStrict ()
    match client with
    | Some c when acpiSimple client 5 = 0 ->
        let lid = pageAllocK ()
        let power = kAdd lid 256<bytes>
        let hid = kAdd lid 512<bytes>
        btnFind client pnp0c0d lid
        btnFind client pnp0c0c power
        btnFind client int33d5 hid
        putS "[KEYS] platform buttons: input device "
        putd 6
        putS " lid="
        bstrPut lid
        putS " power="
        bstrPut power
        putS " intel-hid="
        bstrPut hid
        nl ()
        if bstrLen lid > 0<bytes> then
            let v = btnLid client ports lid
            putS "[KEYS] lid initial _LID="
            putd v
            nl ()
        let mutable running = true
        while running do
            let r = acpiRecvPacket c.Events deadlineNever
            if r <= 0 then running <- false
            else
                let p = (acpiPacket r).AcpiPayload
                if kRd32 p 0<bytes> = 6 then btnNotify client ports lid power hid (kAdd p 24<bytes>) (kRd32 p 16<bytes>)
                bufRelease r
        pageFreeK lid
    | _ -> putS "[KEYS] no ACPI service: lid/hotkeys off\n"

// --- monitor: KEY codes >= 0x100 and SW events out of an input ring ---------
let btnMonProc (ring: RecvEndpoint) =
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
