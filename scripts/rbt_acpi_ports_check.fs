module RbtAcpiPortsCheck

let private findRequest (hid: string) =
    let h = bufAlloc 256
    if h = 0 then kernelPanic "acpi check buffer"
    let m = acpiPacket h
    acpiWrite32 m 0 1
    acpiWrite32 m 16 0
    let n = strCopyBytes hid (kAdd m.AcpiPayload 24<bytes>) 32<bytes>
    kWr8 m.AcpiPayload (24<bytes> + n) 0
    h

let private find client hid exists =
    let h = findRequest hid
    let r = acpiRequest client h (deadlineInMs 5000L<ms>)
    if r <> h then kernelPanic "acpi check misrouted reply"
    let m = acpiPacket r
    let ok = acpiRead32 m 4 = 0
    if ok <> exists || (ok && kRd8 m.AcpiPayload 24<bytes> <> 0x5C) then kernelPanic "acpi check FIND"
    bufRelease r

let private clientA (client, gate, witness) =
    bufCapStrict ()
    if syncUntil (endpointRecvEvent gate) (deadlineInMs 5000L<ms>) <> 1 then kernelPanic "acpi check gate"
    find (Some client) "PNP0A08" true
    // Submit once and retire without receiving the reply. B will check it
    // can still issue a request and this abandoned buffer is reclaimed.
    let abandoned = findRequest "PNP0A08"
    if acpiSendPacket client.Request abandoned <> 1 then kernelPanic "acpi check submit"
    if endpointTrySend witness abandoned <> 1 then kernelPanic "acpi check witness"

let private clientB (client, (foreign: AcpiClient), peer, gate, witness) =
    bufCapStrict ()
    if acpiSimple None 5 <> -1 || pciIrqRoute None 0 0 1 <> -1 then kernelPanic "acpi check absent"
    if endpointTrySend foreign.Request 0 <> -2 then kernelPanic "acpi check foreign end"
    if endpointTrySend gate 1 <> 1 then kernelPanic "acpi check start peer"
    find (Some client) "ZZZ0000" false
    let denied = findRequest "PNP0A08"
    acpiWrite32 (acpiPacket denied) 0 12
    let r = acpiRequest (Some client) denied (deadlineInMs 5000L<ms>)
    if r <> denied || acpiRead32 (acpiPacket r) 4 <> -1 then kernelPanic "acpi check power grant"
    bufRelease r
    let abandoned = syncUntil (endpointRecvEvent witness) (deadlineInMs 5000L<ms>)
    if abandoned <= 0 then kernelPanic "acpi check missing request"
    while not (rtProcRetired peer) do yield_ ()
    find (Some client) "PNP0A08" true
    // A closed sender's final request may be drained after B's first turn.
    let until = deadlineInMs 5000L<ms>
    while bufValid abandoned = 1 && not (deadlinePassed until) do yield_ ()
    if bufValid abandoned = 1 then kernelPanic "acpi check abandoned buffer leaked"
    putS "[ACPI-PORT] PASS absent independent foreign denied abandoned\n"

let extend (ports: AcpiProvider option[]) =
    let first, a = acpiPort AcpiButtons
    let second, b = acpiPort AcpiButtons
    let struct (_, start, gate) = endpointCreate 2
    let struct (_, publish, observe) = endpointCreate 2
    let mutable firstBound = None
    let wireA id =
        match acpiBindClient first id with
        | Some (Some c) ->
            firstBound <- Some c
            let rx = endpointMoveRecv gate id false
            let tx = endpointMoveSend publish id false
            if rx = 0L<_> || tx = 0L<_> then None else Some (c, rx, tx)
        | _ -> None
    let identity = spawnWithEndpointWiring "acpi-test-a" 0 (heapSize 1048576L<bytes>) 0L<bytes> wireA clientA
    let wireB id =
        match acpiBindClient second id, firstBound with
        | Some (Some c), Some foreign ->
            let tx = endpointMoveSend start id false
            let rx = endpointMoveRecv observe id false
            if rx = 0L<_> || tx = 0L<_> then None else Some (c, foreign, identity, tx, rx)
        | _ -> None
    let producer = spawnWithEndpointWiring "acpi-test-b" 0 (heapSize 1048576L<bytes>) 0L<bytes> wireB clientB
    if identity = 0L<procidentity> || producer = 0L<procidentity> then kernelPanic "acpi check boot wiring"
    Array.append ports [| a; b |]
