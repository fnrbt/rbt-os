module FacetLab

// A caller knows the contract, never an endpoint number or a provider name.
[<Measure>] type percent
type Brightness = { Read: unit -> int<percent> option; Set: int<percent> -> bool }
type Display = { Brightness: Brightness }
type Environment = { Display: Display }

let private check ok why = if not ok then kernelPanic why
let private valid n = n >= 0<percent> && n <= 100<percent>
let private local initial =
    let mutable level = initial
    { Read = fun () -> Some level
      Set = fun n ->
          if valid n then
              level <- n
              true
          else false }

let private limit maximum (next: Brightness) =
    { Read = next.Read
      Set = fun n -> valid n && n <= maximum && next.Set n }

// Each direction uses one atomic ring word. No sender-supplied length or
// pointer. Bit 31 is always clear: negative words are transport statuses.
type private BitsAttribute(n: int) =
    inherit System.Attribute()

[<Struct; RawOverlay>]
type private Packet =
    { [<Bits 2>] mutable Slot: int
      [<Bits 7>] mutable Level: int
      [<Bits 23>] mutable Reserved: int }

let private scratch () =
    let size = Prelude.overlaySizeOf<Packet> ()
    check (size = 4) "facet wire size"
    let msg = msgAlloc size
    check (msg <> 0) "facet scratch"
    msg

let private pack p slot level =
    let mutable packet = kStruct<Packet> p
    packet.Reserved <- 0
    packet.Slot <- slot
    packet.Level <- int level
    kRd32 p 0<bytes>

let private dispatch (receiver: Brightness) p word =
    kWr32 p 0<bytes> word
    let packet = kStruct<Packet> p
    let level = packet.Level * 1<percent>
    if packet.Reserved <> 0 || not (valid level) then 101
    elif packet.Slot = 0 && level = 0<percent> then
        match receiver.Read () with
        | Some n -> int n
        | None -> 101
    elif packet.Slot = 1 && receiver.Set level then int level
    else 101

let private receive rx = syncUntil (endpointRecvEvent rx) (deadlineInMs 2000L<ms>)

let private serve (rx, tx, initial) =
    let receiver = local initial
    let msg = scratch ()
    let p = msgPayloadK msg
    let mutable active = true
    while active do
        let request = receive rx
        if request < 0 then active <- false
        else active <- endpointTrySend tx (dispatch receiver p request) = 1
    msgRelease msg
    endpointCloseRecv rx |> ignore
    endpointCloseSend tx |> ignore

// The composer owns disconnect. The client sees only the two method closures.
// A timeout retires this single-flight stream; a late reply can never be
// consumed as the response to a later call.
type private Connection = { View: Brightness; Disconnect: unit -> unit; Worker: ProcIdentity }

let private connect initial =
    let struct (requests, send, inbox) = endpointCreate 4
    let struct (responses, reply, read) = endpointCreate 4
    let wire id =
        let rx = endpointMoveRecv inbox id false
        let tx = endpointMoveSend reply id false
        if rx = 0L<recvendpoint> || tx = 0L<sendendpoint> then None
        else Some (rx, tx, initial)
    let worker = spawnWithEndpointWiring "facet-display" 0 (heapSize 262144L<bytes>) 65536L<bytes> wire serve
    if worker = 0L<procidentity> then
        endpointRevoke requests |> ignore
        endpointRevoke responses |> ignore
        kernelPanic "facet wiring"
    let msg = scratch ()
    let mutable live = true
    let close () =
        if live then
            live <- false
            endpointCloseSend send |> ignore
            endpointCloseRecv read |> ignore
            msgRelease msg
    let call slot level =
        if not live || not (valid level) then None
        else
            let word = pack (msgPayloadK msg) slot level
            let result = if endpointTrySend send word = 1 then receive read else ENDPOINT_CLOSED
            if result >= 0 && result <= 100 then Some (result * 1<percent>)
            else
                if result <> 101 then close ()
                None
    let view =
        { Read = fun () -> call 0 0<percent>
          Set = fun n ->
              match call 1 n with
              | Some actual -> actual = n
              | None -> false }
    { View = view; Disconnect = close; Worker = worker }

let private environment brightness = { Display = { Brightness = brightness } }
let private exercise (env: Environment) =
    let b = env.Display.Brightness
    check (b.Set 0<percent> && b.Set 100<percent>) "facet inclusive bounds"
    check (not (b.Set -1<percent>) && not (b.Set 128<percent>) && not (b.Set 101<percent>)) "facet reject before packing"
    match b.Read () with
    | Some 100<percent> -> ()
    | _ -> kernelPanic "facet invalid write changed state"

let private retired id =
    let serial = int (int64 id >>> 32)
    let deadline = deadlineInMs 2000L<ms>
    while procSerialAlive serial <> 0 && not (deadlinePassed deadline) do yield_ ()
    check (procSerialAlive serial = 0) "facet worker did not retire"

let private run () =
    let model = local 20<percent>
    let msg = scratch ()
    let p = msgPayloadK msg
    check (pack p 1 100<percent> = 401) "facet wire order"
    check (dispatch model p 3 = 101 && dispatch model p 4 = 101 && dispatch model p 405 = 101 &&
           dispatch model p 513 = 101 && dispatch model p 0 = 20) "facet invalid wire request"
    msgRelease msg
    exercise (environment model)
    let a = connect 20<percent>
    let b = connect 30<percent>
    exercise (environment a.View)
    let child = environment (limit 60<percent> a.View)
    check (child.Display.Brightness.Set 60<percent> && not (child.Display.Brightness.Set 61<percent>)) "facet limit"
    match a.View.Read (), b.View.Read () with
    | Some 60<percent>, Some 30<percent> -> ()
    | _ -> kernelPanic "facet state or interception leaked"
    a.Disconnect ()
    retired a.Worker
    match child.Display.Brightness.Read () with
    | None -> ()
    | _ -> kernelPanic "facet stale alias"
    exercise (environment b.View)
    b.Disconnect ()
    retired b.Worker
    putS "[FACET] local remote bounds substitution isolation disconnect PASS\n"

let boot () =
    let pid = spawnProc "facet-lab" 0 (heapSize 262144L<bytes>) 65536L<bytes> run
    check (int pid <> 0) "facet boot"
