module CapRpc

// One synchronous call or one bounded pipeline per endpoint pair. No global
// object IDs. Target zero is the bootstrap capability supplied by the host.
// Frame: [method << 8 | kind, target, lo, hi]. Replies have method zero.
// For text/bytes lo is a channel-bound frozen grant. For a description hi
// packs method ID (16 bits), input and output kinds (8 bits each).
let emptyKind = 0
let wordKind = 1
let textKind = 2
let bytesKind = 3
let objectKind = 4
let private descriptionKind = 5
let private errorKind = 6
let private introductionTag = 7
let moduleKind = 8
let trustedCodeKind = 9

// In a pipeline, negative targets address earlier answers (-1 = first).
// The provider retains the answers, not the caller. Finish selects one
// word/error reply; abandon selects none. Both retire the entire group.
let private queued = 65536
let private finish = 131072
let private abandon = 262144
let private maxPending = 7

let closed = 1
let unknown = 2
let badType = 3
let exhausted = 4
let denied = 5

type Channel = { Send: SendEndpoint; Receive: RecvEndpoint }
type RemoteRef = private { Route: Channel; Target: int }
type Signature = { Name: string; Id: int; Input: int; Output: int }
type Value =
    | Empty
    | Word of int64
    | Text of string
    | Bytes of FrozenBuf
    | Capability of (int -> Value -> Value)
    | Remote of RemoteRef
    | Handoff of Channel
    | Image of BoxImage
    | TrustedCode of TrustedRbo
    | Description of Signature
    | Error of int

type Method = { Signature: Signature; Run: Value -> Value }

let kind value =
    match value with
    | Empty -> emptyKind
    | Word _ -> wordKind
    | Text _ -> textKind
    | Bytes _ -> bytesKind
    | Capability _ | Remote _ | Handoff _ -> objectKind
    | Image _ -> moduleKind
    | TrustedCode _ -> trustedCodeKind
    | Description _ -> descriptionKind
    | Error _ -> errorKind

let methodOf id name input output run =
    { Signature = { Id = id; Name = name; Input = input; Output = output }; Run = run }

// 0: describe (-1 = interface name, then zero-based member ordinals).
// 1: drop a remote reference. A local reference is owned by the GC.
let service (name: string) (methods: Method[]) =
    Capability (fun id arg ->
        if id = 0 then
            match arg with
            | Word -1L -> Text name
            | Word n when n >= 0L && n < int64 methods.Length -> Description methods.[int n].Signature
            | _ -> Error unknown
        elif id = 1 then Empty
        else
            let mutable i = 0
            while i < methods.Length && methods.[i].Signature.Id <> id do i <- i + 1
            if i = methods.Length then Error unknown
            else
                let m = methods.[i]
                if kind arg <> m.Signature.Input then Error badType
                else
                    let result = m.Run arg
                    if kind result = errorKind || kind result = m.Signature.Output then result
                    else Error badType)

// An overlay is itself an ordinary object. Give an allowlisting resolver
// no parent at all, or explicitly delegate selected lookups to another one.
let environment (names: string[]) (resolve: string -> Value) =
    service "Environment/1" [|
        methodOf 2 "service" wordKind textKind (fun arg ->
            match arg with
            | Word n when n >= 0L && n < int64 names.Length -> Text names.[int n]
            | _ -> Error unknown)
        methodOf 3 "resolve" textKind objectKind (fun arg ->
            match arg with Text name -> resolve name | _ -> Error badType)
    |]

let private close channel =
    endpointCloseSend channel.Send |> ignore
    endpointCloseRecv channel.Receive |> ignore

let private sendText tx tag target text extra =
    let n = strByteLen text
    let h = if n > 4096<bytes> then 0 else bufAllocPrivate n
    if h = 0 then false
    else
        strCopyBytes text (bufAddrPtr h) n |> ignore
        let grant = bufFreeze h
        if grant = noFrozenBuf then
            bufRelease h
            false
        else
            let sent = bufFrozenSend4 tx tag target grant extra
            bufFrozenRelease grant
            sent

let private send tx id target value =
    let tag = (id <<< 8) ||| kind value
    match value with
    | Empty -> endpointTrySend4 tx tag target 0 0 = 1
    | Word n -> endpointTrySend4 tx tag target (int n) (int (n >>> 32)) = 1
    | Text s -> sendText tx tag target s 0
    | Bytes b -> bufFrozenSend4 tx tag target b 0
    | Image image -> boxSend tx tag image
    | TrustedCode rbo -> rboSend tx tag rbo
    | Description s -> sendText tx tag target s.Name (s.Id ||| (s.Input <<< 16) ||| (s.Output <<< 24))
    | Error code -> endpointTrySend4 tx tag target code 0 = 1
    | Handoff client -> endpointIntroduce tx ((id <<< 8) ||| introductionTag) target client.Send client.Receive
    | Capability _ | Remote _ -> false

let private decode rx tag lo hi =
    let k = tag &&& 255
    if k = emptyKind then Empty
    elif k = wordKind then Word ((int64 hi <<< 32) ||| (int64 lo &&& 0xFFFFFFFFL))
    elif k = errorKind then Error lo
    elif k = moduleKind then
        match boxReceive rx lo with Some image -> Image image | None -> Error badType
    elif k = trustedCodeKind then
        match rboReceive rx lo with Some rbo -> TrustedCode rbo | None -> Error badType
    elif k = bytesKind || k = textKind || k = descriptionKind then
        let b = bufFrozenReceive rx lo
        if b = noFrozenBuf then Error badType
        elif k = bytesKind then Bytes b
        else
            let text = bufFrozenText b
            bufFrozenRelease b
            match text with
            | None -> Error badType
            | Some s when k = textKind -> Text s
            | Some s -> Description { Name = s; Id = hi &&& 65535; Input = (hi >>> 16) &&& 255; Output = hi >>> 24 }
    else Error badType

let private receive rx =
    let tag = sync (endpointRecvEvent rx) 0
    if tag < 0 then None
    else
        let struct (status, target, lo, hi) = endpointTryRead3 rx
        if status = 1 then Some (tag, target, lo, hi) else None

let root channel = Remote { Route = channel; Target = 0 }

// Explicitly move an entire route. A wrapped or subordinate capability
// cannot be upgraded to its connection's root.
let move target =
    match target with
    | Remote r when r.Target = 0 -> Handoff r.Route
    | _ -> Error denied

let private accept rx requests replies =
    let struct (tx, input) = endpointAccept rx requests replies
    if tx = 0L<sendendpoint> then Error closed
    else root { Send = tx; Receive = input }

let invoke target id arg =
    match target with
    | Capability call -> call id arg
    | Remote r ->
        let channel = r.Route
        let movable = match arg with Handoff _ -> true | _ -> false
        if id < 0 || id > 65535 || (kind arg > bytesKind && not movable) then Error badType
        elif id = 1 && r.Target = 0 then
            close channel
            Empty
        elif not (send channel.Send id r.Target arg) then Error closed
        else
            match receive channel.Receive with
            | None -> Error closed
            | Some (tag, _, lo, hi) ->
                if tag = introductionTag then accept channel.Receive lo hi
                elif tag = objectKind && lo > 0 then Remote { Route = channel; Target = lo }
                else decode channel.Receive tag lo hi
    | _ -> Error badType

// Never expose wire positions as durable handles. Each pipeline has its
// own route, and client tickets decrease monotonically across groups.
type Pipeline = private {
    mutable Route: Channel option
    mutable Next: int64
    mutable Count: int
}

let newPipeline () = { Route = None; Next = -1L; Count = 0 }
let pending p = p.Count > 0

let private answerTarget p ticket =
    if ticket <= p.Next || ticket > p.Next + int64 p.Count then 0
    else int (ticket - p.Next) - p.Count - 1

let enqueue p receiver ticket id arg =
    let publish channel target =
        if not (send channel.Send (queued ||| id) target arg) then Error closed
        else
            if p.Count = 0 then p.Route <- Some channel
            let key = p.Next
            p.Next <- key - 1L
            p.Count <- p.Count + 1
            Word key
    if id < 2 || id > 65535 || (kind arg <> textKind && kind arg <> wordKind) then Error badType
    elif p.Count = maxPending || p.Next = -0x4000000000000000L then Error exhausted
    else
        match p.Route, receiver with
        | None, Remote r -> publish r.Route r.Target
        | Some route, Empty ->
            let target = answerTarget p ticket
            if target = 0 then Error closed else publish route target
        | _ -> Error closed

// Validate the ticket before touching the active group. Consume exactly
// one reply before reuse; losing the acknowledgement invalidates the route.
let private settle p ticket op =
    let target = answerTarget p ticket
    match p.Route with
    | Some route when target <> 0 ->
        p.Route <- None
        p.Count <- 0
        let reply = if send route.Send op target Empty then receive route.Receive else None
        match reply with
        | Some (tag, 0, 0, 0) when op = abandon && tag = emptyKind -> Empty
        | Some (tag, 0, lo, hi) when op = finish && (tag = wordKind || tag = errorKind) ->
            decode route.Receive tag lo hi
        | _ ->
            close route
            Error closed
    | _ -> Error closed

let awaitAnswer p ticket = settle p ticket finish

// Any live ticket can discard the group's answers. This is an ordered
// barrier, not rollback: methods ahead of it may already have committed.
let cancelAnswer p ticket = settle p ticket abandon

let describe target index = invoke target 0 (Word (int64 index))
let release target = invoke target 1 Empty

let lookup target (name: string) =
    let mutable i = 0
    let mutable found = None
    let mutable searching = true
    while searching do
        match describe target i with
        | Description s ->
            if s.Name = name then
                found <- Some s
                searching <- false
            else i <- i + 1
        | _ -> searching <- false
    found

let byName target name arg =
    match lookup target name with
    | Some s -> invoke target s.Id arg
    | None -> Error unknown

// Export slots are connection-local strong roots. Reuse storage, never IDs:
// an escaped proxy cannot address a later occupant. Disconnect drops all.
let serve channel bootstrap =
    let exports = Array.create 64 Empty
    let tickets = Array.create 64 -1
    exports.[0] <- bootstrap
    tickets.[0] <- 0
    let mutable next = 1
    let mutable running = true
    let mutable answers = [||]
    let mutable count = 0
    while running do
        match receive channel.Receive with
        | None -> running <- false
        | Some (tag, target, lo, hi) ->
            let op = tag >>> 8
            let piped = op &&& queued <> 0
            let id = op &&& 65535
            let introduced = tag &&& 255 = introductionTag
            let arg = if introduced then accept channel.Receive lo hi else decode channel.Receive tag lo hi
            let mutable slot = 0
            if target >= 0 then
                while slot < tickets.Length && tickets.[slot] <> target do slot <- slot + 1
            let result =
                if op = finish || op = abandon then
                    if target >= 0 || target < -count then Error unknown
                    elif kind arg <> emptyKind then Error badType
                    else
                        let reply =
                            if op = abandon then Empty
                            else
                                let answer = answers.[-target - 1]
                                match answer with
                                | Word _ | Error _ -> answer
                                | _ -> Error badType
                        for i = 0 to count - 1 do answers.[i] <- Empty
                        count <- 0
                        reply
                elif piped then
                    if id < 2 || (kind arg <> textKind && kind arg <> wordKind) then Error badType
                    elif count >= maxPending then Error exhausted
                    elif count = 0 && target >= 0 && slot < tickets.Length then invoke exports.[slot] id arg
                    elif target < 0 && target >= -count then
                        match answers.[-target - 1] with
                        | Capability _ as cap -> invoke cap id arg
                        | Error code -> Error code
                        | _ -> Error badType
                    else Error unknown
                elif count <> 0 || op <> id then Error badType
                elif target < 0 || slot = tickets.Length then Error unknown
                elif id = 1 && target > 0 then
                    tickets.[slot] <- -1
                    exports.[slot] <- Empty
                    Empty
                elif kind arg > bytesKind && not (introduced && kind arg = objectKind) then Error badType
                else invoke exports.[slot] id arg
            // Release inputs before acknowledging completion. A buffer
            // result must carry an independently owned reference.
            match arg with
            | Bytes b -> bufFrozenRelease b
            | Image image -> boxRelease image
            | TrustedCode rbo -> rboRelease rbo
            | _ -> ()
            match result with
            | _ when piped ->
                // Do not retain transport grants or mint an export for a
                // temporary. Only provider-local objects may be chained.
                let answer =
                    match result with
                    | Capability _ | Word _ | Error _ -> result
                    | Handoff client -> close client; Error badType
                    | Bytes b -> bufFrozenRelease b; Error badType
                    | TrustedCode rbo -> rboRelease rbo; Error badType
                    | _ -> Error badType
                if count = maxPending then running <- false
                else
                    if answers.Length = 0 then answers <- Array.create maxPending Empty
                    answers.[count] <- answer
                    count <- count + 1
            | Handoff client ->
                if not (send channel.Send 0 0 result) then
                    close client
                    running <- send channel.Send 0 0 (Error closed)
            | Capability _ | Remote _ ->
                let mutable free = 1
                while free < tickets.Length && tickets.[free] >= 0 do free <- free + 1
                if free = tickets.Length || next = 2147483647 then
                    running <- send channel.Send 0 0 (Error exhausted)
                else
                    exports.[free] <- result
                    tickets.[free] <- next
                    running <- endpointTrySend4 channel.Send objectKind 0 next 0 = 1
                    next <- next + 1
            | _ ->
                running <- send channel.Send 0 0 result
                match result with
                | Bytes b -> bufFrozenRelease b
                | TrustedCode rbo -> rboRelease rbo
                | _ -> ()
            // Moving a borrowed route onward invalidates our tickets.
            match arg with Remote r -> close r.Route | _ -> ()
    close channel

type Worker = private { Id: ProcIdentity; Client: Channel }

let remote worker = root worker.Client

// Bind only a whole, idle route; an exported subobject must stay behind
// its provider. A transferred route conveys no process lifecycle authority.
let bindRoot value owner =
    match value with
    | Remote r when r.Target = 0 ->
        let tx = endpointMoveSend r.Route.Send owner false
        let rx = endpointMoveRecv r.Route.Receive owner false
        if int64 tx = 0L || int64 rx = 0L then None
        else Some (root { Send = tx; Receive = rx })
    | _ -> None

let retired worker = rtProcRetired worker.Id

// Moving the client endpoints does not transfer their creator's teardown
// authority. The composer must stay alive while the delegate uses the route.
let awaitRetirement worker =
    while not (rtProcRetired worker.Id) do
        syncUntil Never (deadlineInMs 10L<ms>) |> ignore

// Bootstrap wiring only: the compositor may pass this idle connection
// down one more level. The creator retains teardown authority.
let wireClient worker owner transferable =
    let tx = endpointMoveSend worker.Client.Send owner transferable
    let rx = endpointMoveRecv worker.Client.Receive owner transferable
    if tx = 0L<sendendpoint> || rx = 0L<recvendpoint> then failwith "RPC bootstrap wiring"
    { worker with Client = { Send = tx; Receive = rx } }

// Transfer the whole client connection, never an arbitrary child export.
// To attenuate authority, return a service closure instead.
let handoff worker = Handoff worker.Client

let spawn name cpu heap stack wire abort ([<HeapEntry>] entry: Channel * 'R -> unit) =
    // Seven four-word sends and a terminal frame fit without a receiver turn.
    let struct (_, tx, requests) = endpointCreate 64
    let struct (_, replies, rx) = endpointCreate 8
    let id =
        if tx = 0L<sendendpoint> || replies = 0L<sendendpoint> then 0L<procidentity>
        else
            spawnWithWiring name cpu heap stack
                (fun child ->
                    let input = endpointMoveRecv requests child false
                    let output = endpointMoveSend replies child false
                    if input = 0L<recvendpoint> || output = 0L<sendendpoint> then None
                    else
                        match wire child with
                        | None -> None
                        | Some state -> Some ({ Send = output; Receive = input }, state))
                entry (fun child -> abort child; endpointAbort child)
    if id = 0L<procidentity> then
        endpointCloseSend tx |> ignore
        endpointCloseRecv requests |> ignore
        endpointCloseSend replies |> ignore
        endpointCloseRecv rx |> ignore
        None
    else Some { Id = id; Client = { Send = tx; Receive = rx } }

let stop worker =
    close worker.Client
    worker.Id
