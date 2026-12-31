[<AutoOpen>]
module Console

// ============================================================================
// Console translation: HID usage -> ASCII, unshifted
// Extracted out of drivers/usb/xhci.fs so xhci-hw owns strictly USB hardware.
// ============================================================================
let hidAscii : int[] = [|
    0x00; 0x00; 0x00; 0x00; 0x61; 0x62; 0x63; 0x64; 0x65; 0x66; 0x67; 0x68; 0x69; 0x6A; 0x6B; 0x6C
    0x6D; 0x6E; 0x6F; 0x70; 0x71; 0x72; 0x73; 0x74; 0x75; 0x76; 0x77; 0x78; 0x79; 0x7A; 0x31; 0x32
    0x33; 0x34; 0x35; 0x36; 0x37; 0x38; 0x39; 0x30; 0x00; 0x00; 0x00; 0x00; 0x20; 0x2D; 0x3D; 0x5B
    0x5D; 0x5C; 0x00; 0x3B; 0x27; 0x60; 0x2C; 0x2E; 0x2F; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]

// HID usage -> ASCII, shifted
let hidAsciiShift : int[] = [|
    0x00; 0x00; 0x00; 0x00; 0x41; 0x42; 0x43; 0x44; 0x45; 0x46; 0x47; 0x48; 0x49; 0x4A; 0x4B; 0x4C
    0x4D; 0x4E; 0x4F; 0x50; 0x51; 0x52; 0x53; 0x54; 0x55; 0x56; 0x57; 0x58; 0x59; 0x5A; 0x21; 0x40
    0x23; 0x24; 0x25; 0x5E; 0x26; 0x2A; 0x28; 0x29; 0x00; 0x00; 0x00; 0x00; 0x20; 0x5F; 0x2B; 0x7B
    0x7D; 0x7C; 0x00; 0x3A; 0x22; 0x7E; 0x3C; 0x3E; 0x3F; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00; 0x00 |]

// ============================================================================
// Console: a line editor on the input queue; commands help/reboot/poweroff
// ============================================================================
type private ConsoleState =
    { Line: int[]; mutable Len: int; mutable Shift: int; mutable Trace: bool; Graphics: GpuClient }

let private conLineIs (con: ConsoleState) (s: string) =
    let mutable same = if s.Length = con.Len then 1 else 0
    let mutable i = 0
    while same = 1 && i < s.Length do
        if int s.[i] <> con.Line.[i] then same <- 0
        i <- i + 1
    same

// heap: per-proc GC heap stats + buf counters (track M)
let conHeap () =
    procHeapDump ()
    bufStatsPrint ()

type private ConPower =
    { Client: AcpiClient option
      Ready: AcpiReady option
      Hardware: AcpiPowerHardware option
      mutable Started: bool
      mutable Pending: bool }

let private conPowerStarted (p: ConPower) =
    if not p.Started then
        match p.Ready with
        | Some rx -> p.Started <- endpointTryRecv rx = 1
        | None -> ()
    p.Started

// typec: the ACPI service's cached UCSI state, one request per connector
let private conTypec (p: ConPower) =
    if not (conPowerStarted p) || Option.isNone p.Client then putS "[CON] typec: ACPI service not available\n"
    elif p.Pending then putS "[CON] typec: ACPI service still busy with an earlier request\n"
    else
        let mutable con = 1
        let mutable count = 1
        while con <= count do
            let h = bufAlloc 256
            if h = 0 then
                putS "[CON] typec: out of buffers\n"
                count <- 0
            else
                acpiWrite32 (acpiPacket h) 0 17
                acpiWrite32 (acpiPacket h) 16 con
                let r = acpiRequest p.Client h (deadlineInMs 1000L<ms>)
                if r <= 0 then
                    p.Pending <- true
                    putS "[CON] typec: timed out waiting for the ACPI service\n"
                    count <- 0
                else
                    // Adopt reply into cleaner-backed OwnedBuf: auto-freed on GC, zero manual bufRelease.
                    match OwnedBuf.adopt r 256<bytes> with
                    | Error _ -> count <- 0
                    | Ok replyBuf ->
                        let m = acpiPacket (OwnedBuf.handle replyBuf)
                        let status = acpiRead32 m 4
                        if status = 0 then
                            count <- acpiRead32 m 16
                            let flags = acpiRead32 m 20
                            putS "[CON] typec "
                            putd con
                            if (flags &&& 1) = 0 then putS ": not connected"
                            else
                                putS (if (flags &&& 2) <> 0 then ": source " else ": sink ")
                                putd (acpiRead32 m 24)
                                putS " mV "
                                putd (acpiRead32 m 28)
                                putS " mA"
                                if (flags &&& 4) <> 0 then putS ", sink path on"
                            nl ()
                            con <- con + 1
                        else
                            putS (if status = -1 then "[CON] typec: no Type-C controller available\n" else "[CON] typec: no such connector\n")
                            count <- 0
                        OwnedBuf.markBoundary ()

let private conPowerCommand (p: ConPower) (kind: int) =
    conPowerStarted p |> ignore
    if p.Started && not p.Pending then p.Pending <- acpiSvcPower p.Client kind
    match p.Hardware with
    | Some hw when kind = 11 -> acpiPoweroffWith hw hw.SleepA hw.SleepB
    | Some hw -> acpiRebootWith hw
    | None -> ()

let private conExec (con: ConsoleState) (power: ConPower) =
    putS "[CON] $ "
    let mutable i = 0
    while i < con.Len do
        putc con.Line.[i]
        i <- i + 1
    nl ()
    if conLineIs con "help" = 1 then putS "[CON] commands: help, pci, reboot, poweroff, keys (toggle key trace), heap, typec, brightness [0-100]\n"
    elif conLineIs con "pci" = 1 then pciTablePrint ()
    elif conLineIs con "reboot" = 1 then conPowerCommand power 12
    elif conLineIs con "poweroff" = 1 then conPowerCommand power 11
    elif conLineIs con "keys" = 1 then con.Trace <- not con.Trace
    elif conLineIs con "heap" = 1 then conHeap ()
    elif conLineIs con "typec" = 1 then conTypec power
    elif gpuConBrightness con.Graphics con.Line con.Len = 1 then ()
    elif con.Len > 0 then putS "[CON] unknown command (try help)\n"
    con.Len <- 0

let private conKeyDown (con: ConsoleState) power (u: int) =
    if u = 0x28 || u = 0x58 then conExec con power
    elif u = 0x2A then
        if con.Len > 0 then con.Len <- con.Len - 1
    elif u < 64 then
        let c = if con.Shift <> 0 then hidAsciiShift.[u] else hidAscii.[u]
        if c <> 0 && con.Len < 80 then
            con.Line.[con.Len] <- c
            con.Len <- con.Len + 1

let private conEvent (con: ConsoleState) power header value =
    let kind = inputKind header
    let code = inputCode header
    if kind = INPUT_KEY then
        if con.Trace then
            putS "[KBD] usage="; putx16 code
            if value <> 0 then putS " down\n" else putS " up\n"
        if code = 0xE1 || code = 0xE5 then
            let bit = if code = 0xE1 then 1 else 2
            con.Shift <- if value = 0 then con.Shift &&& (~~~bit) else con.Shift ||| bit
        elif value <> 0 then conKeyDown con power code
    elif con.Trace && (kind = INPUT_REL || kind = INPUT_BTN || kind = INPUT_ABS) then
        if kind = INPUT_REL then putS "[PTR] rel dev="
        elif kind = INPUT_ABS then putS "[PTR] abs dev="
        else putS "[PTR] btn dev="
        putd (inputDev header); putS " code="; putd code; putS " value="; putd value; nl ()
    elif con.Trace && kind = INPUT_TOUCH then
        putS "[TOUCH] dev="; putd (inputDev header); putS " slot="; putd (inputTouchSlot code)
        putS " phase="; putd (inputTouchPhase code)
        putS " x="; putd (inputTouchX value); putS " y="; putd (inputTouchY value); nl ()

let private conProc (wiring, ps2Output, inputs, graphics, client, ready, hw) =
    bufCapStrict ()
    let ps2 = ps2Init wiring
    if not (ps2Ready ps2) && ps2Output <> inputNoSend then endpointCloseSend ps2Output |> ignore
    if ps2MouseReady ps2 then inputSend ps2Output INPUT_CAP 2 INPUT_CAP_REL_XY 1
    let con = { Line = Array.zeroCreate 80; Len = 0; Shift = 0; Trace = false; Graphics = gpuOpen graphics }
    let power = { Client = client; Ready = ready; Hardware = hw; Started = false; Pending = false }
    let interrupts = ps2Interrupts ps2
    let mutable selected = inputNoRecv
    let watch (sources: RecvEndpoint list) =
        let mutable evt = interrupts
        for rx in sources do
            evt <- Choose (Wrap (endpointRecvEvent rx, fun h -> selected <- rx; h), evt)
        evt
    let mutable live: RecvEndpoint list = inputs
    let mutable wait = watch live
    while true do
        if power.Pending && acpiDrainPowerReply power.Client then power.Pending <- false
        ps2Service ps2 ps2Output
        let mutable backlog = false
        for rx in live do
            let mutable remaining = 64
            while remaining > 0 do
                let struct (header, value, _, _) = endpointTryRecv4 rx
                if header < 0 then remaining <- 0
                else
                    conEvent con power header value
                    remaining <- remaining - 1
                    if remaining = 0 then backlog <- true
        if backlog then yield_ ()
        else
            let ready =
                match power.Client with
                | Some port when power.Pending -> Choose (EndpointReadable port.Reply, wait)
                | _ -> wait
            selected <- inputNoRecv
            let header = syncUntil ready deadlineNever
            if selected <> inputNoRecv then
                if header = ENDPOINT_CLOSED then
                    live <- List.filter (fun rx -> rx <> selected) live
                    wait <- watch live
                else
                    let struct (status, value, _, _) = endpointTryRead3 selected
                    if status = 1 then conEvent con power header value

let conStart wiring ps2Output inputs graphics client ready hardware =
    let wire owner =
        let brightness = gpuBindPort graphics owner
        match acpiBindClient client owner, acpiBindReady ready owner with
        | Some power, Some startup when not (gpuPortAvailable graphics) || gpuPortAvailable brightness ->
            Some (wiring, inputMoveSend ps2Output owner, List.map (fun rx -> inputMoveRecv rx owner) inputs, brightness, power, startup, hardware)
        | _ -> None
    // Tiny heap + 32 KiB stack instead of 1 MiB + 1 MiB.
    let identity = spawnWithEndpointWiring "console" 0 (heapSize 262144L<bytes>) 32768L<bytes> wire conProc
    if identity = 0L<procidentity> then kernelPanic "console input owner spawn"
    procIdentityPid identity
