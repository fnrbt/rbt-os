module RbtLayerWire

open Counter
open RbtLayerTest

let private check ok message = if not ok then kernelPanic message
let private receive rx = syncUntil (endpointRecvEvent rx) (deadlineInMs 3000L<ms>)
let private frame rx =
    match WireIpc.receive rx (receive rx) with
    | Some f -> f
    | None -> kernelPanic "missing wire frame"; failwith "wire"

let private send tx f =
    check (WireIpc.trySend tx (endpointReceiverForSend tx) f) "wire send"

type private Meter() =
    let mutable value = 0L
    interface Counter.ICounter with
        member _.Apply change = if change.Enabled then value <- value + change.Amount
        member _.Read () = value
        member _.Scale (n, d) = value * int64 n / int64 d

let private server (rx, tx) =
    bufCapStrict ()
    let meter = Meter() :> Counter.ICounter
    for _ = 1 to 3 do
        let f = frame rx
        match ICounterCodec.dispatch meter f with
        | Wire.Delivered -> ()
        | Wire.Reply answer -> send tx answer
        | Wire.Rejected -> WireIpc.discard f; kernelPanic "bad counter call"
    receive rx |> ignore

let private client (rx, ack) =
    bufCapStrict ()
    let confirm () = check (endpointTrySend ack 1 = 1) "wire ack"
    let bad = frame rx
    check ((EventCodec.tryDecode bad).IsNone) "accepted wrong ABI"
    WireIpc.discard bad
    WireIpc.discard bad
    confirm ()
    match EventCodec.tryDecode (frame rx) with
    | Some (Counter.Changed (change, 254uy, data)) ->
        let h = WireIpc.handle data
        check (change.Amount = -4294967297L && change.Enabled && bufRd32 h 0 = 123) "bad shared payload"
        bufRelease h
    | _ -> kernelPanic "missing ARC grant"
    confirm ()
    match EventCodec.tryDecode (frame rx) with
    | Some (Counter.Bound (42u, port)) ->
        let struct (req, rep) = WireIpc.endpoints port
        let meter = ICounterCodec.client (WireIpc.transport req rep 3000)
        meter.Apply { Amount = -4294967297L; Enabled = true }
        check (meter.Read () = -4294967297L) "typed Read"
        check (meter.Scale (-3, 1) = 12884901891L) "typed Scale"
        endpointCloseSend req |> ignore
    | _ -> kernelPanic "missing introduced channel"
    confirm ()
    receive rx |> ignore

let private spawn name wire ([<HeapEntry>] entry: 'T -> unit) =
    let pid = spawnWithEndpointWiring name 0 (heapSize 1048576L<bytes>) 65536L<bytes> wire entry
    check (int64 pid <> 0L) "wire process spawn"

let private composer () =
    bufCapStrict ()
    let struct (_, req, requests) = endpointCreate 32
    let struct (_, replies, rep) = endpointCreate 32
    let struct (_, tx, rx) = endpointCreate 32
    let struct (_, ack, result) = endpointCreate 4
    spawn "counter" (fun id -> Some (endpointMoveRecv requests id false, endpointMoveSend replies id false)) server
    spawn "client" (fun id -> Some (endpointMoveRecv rx id false, endpointMoveSend ack id false)) client
    let h = bufAlloc 4
    bufWr32 h 0 123
    let grant = WireIpc.share h
    let bad = Wire.create (EventCodec.abi ^^^ 1L) 2 4
    Wire.attachBuffer bad grant
    check (not (WireIpc.trySend tx (endpointReceiverForSend tx + 1) bad) && bufRefs h = 1) "wrong-recipient grant"
    send tx bad
    check (receive result = 1 && bufRefs h = 1) "rejected grant leaked"
    let change: Counter.Delta = { Amount = -4294967297L; Enabled = true }
    send tx (EventCodec.encode (Counter.Changed (change, 254uy, grant)))
    check (receive result = 1 && bufRefs h = 1) "accepted grant leaked"
    bufRelease h
    let port = WireIpc.pair<Counter.ICounter> req rep
    let intro = EventCodec.encode (Counter.Bound (42u, port))
    send tx intro
    check (not (WireIpc.trySend tx (endpointReceiverForSend tx) intro)) "moved twice"
    check (receive result = 1) "client did not finish"
    testInt "wire" 1
    Raw.out32 0xF4 0x10

let main () =
    runLayerTest (fun () ->
        picDisable ()
        procInit (int (procPitTicks () / 10000L<tsc>))
        rtConsoleInit ()
        spawn "composer" (fun _ -> Some ()) composer
        procSchedule 0)
