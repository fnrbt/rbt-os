/// A small xHCI controller with devices on its root ports, written against the
/// xHCI and USB 2.0 specifications and sharing no code with the driver. It reads
/// rings and contexts from raw memory and refuses what hardware would refuse.
module XhciModel

open System
open System.Collections.Generic

type Setup = { Type: int; Request: int; Value: int; Index: int; Length: int }

type Answer =
    | Data of byte[]
    | Stall
    | Silent
    /// The transfer ends with this completion code: 3 babble, 4 transaction error.
    | Broken of int

/// What software did to recover an endpoint, in order.
type Step =
    /// Reset Endpoint (14), Stop Endpoint (15) or Set TR Dequeue Pointer (16).
    | EndpointCommand of kind: int * dci: int
    /// Configure Endpoint, with its flags.
    | Configured of drop: int * add: int
    | Requested of Setup

type Device =
    { Descriptor: byte[]
      Configuration: byte[]
      /// Report descriptors by interface number.
      Reports: Map<int, byte[]>
      /// Requests that this device answers in its own way.
      Special: Setup -> Answer option
      Requests: List<Setup>
      /// Data stages of storage commands, by command wrapper, that differ from
      /// the usual. After a stalled one the command has failed.
      Storage: byte[] -> Answer option
      /// Status stages that differ from the usual wrapper, which is given.
      Status: byte[] -> Answer option
      Wrappers: List<byte[]> }

let device (descriptor: byte[]) configuration reports =
    { Descriptor = descriptor; Configuration = configuration; Reports = Map.ofList reports
      Special = (fun _ -> None); Requests = List(); Storage = (fun _ -> None)
      Status = (fun _ -> None); Wrappers = List() }

/// Numbers of the mass storage interfaces in a configuration.
let private storageInterfaces (all: byte[]) =
    let rec from at =
        if at + 2 > all.Length || all.[at] < 2uy then []
        elif all.[at + 1] = 4uy && at + 9 <= all.Length && all.[at + 5] = 8uy then
            int all.[at + 2] :: from (at + int all.[at])
        else from (at + int all.[at])
    from 0

/// What the storage holds from a block on.
let blocks first length = Array.init length (fun i -> byte ((first + i / 512) * 31 + i))

let private answer (d: Device) (s: Setup) =
    d.Requests.Add s
    let known (all: byte[]) = Data (Array.truncate s.Length all)
    match d.Special s with
    | Some special -> special
    | None ->
        match s.Type, s.Request, s.Value >>> 8 with
        | 0x80, 6, 1 -> known d.Descriptor
        | 0x80, 6, 2 -> known d.Configuration
        | 0x81, 6, 0x22 when d.Reports.ContainsKey s.Index -> known d.Reports.[s.Index]
        | 0x00, 9, _ | 0x21, 0x0A, _ | 0x21, 0x0B, _ | 0x21, 0xFF, _ | 0x02, 1, _ -> Data [||]
        | _ -> Stall

type private Endpoint =
    { mutable Dequeue: int64
      mutable Cycle: int
      /// The device stalls it until the halt feature is cleared.
      mutable Stalled: bool
      /// Packets since each side last started at DATA0. The wire carries only the
      /// parity; comparing the counts also finds a missed reset when it is even.
      mutable HostData: int
      mutable DeviceData: int
      Type: int
      Packet: int }

/// Where bulk-only reset recovery stands. The device takes no command unless Idle.
type private Recovery =
    | Idle
    /// It has sent a status wrapper which is not valid.
    | Wanted
    /// It was reset; bulk IN, then bulk OUT, are still to be cleared.
    | ClearIn
    | ClearOut

type private Slot =
    { mutable Device: Device option
      mutable Port: int
      mutable Output: int64
      /// What a storage device sends next: data, then its status wrapper.
      Bulk: Queue<Answer>
      mutable Recovery: Recovery
      Endpoints: Endpoint option[] }

type private Port =
    { mutable Attached: Device option
      mutable Status: int }

let private connected, private enabled = 1, 2
let private connectChange, private resetChange = 1 <<< 17, 1 <<< 21
let private changes = 0x00FE0000

let private word (at: int64) = BitConverter.ToInt32 (Memory.read at 4, 0)
let private address lo hi = ((int64 hi <<< 32) ||| (int64 lo &&& 0xFFFFFFFFL)) - dmaOffset

type Controller(slotCount: int, portCount: int) =
    let slots = Array.init (slotCount + 1) (fun _ -> { Device = None; Port = 0; Output = 0L; Bulk = Queue(); Recovery = Idle; Endpoints = Array.create 32 None })
    let ports = Array.init (portCount + 1) (fun _ -> { Attached = None; Status = 0 })
    let registers = Dictionary<int, int>()
    let mutable gone = false
    let mutable failed = false
    let mutable commandAt = 0L
    let mutable commandCycle = 1
    let mutable eventIndex = 0
    let mutable eventCycle = 1
    let op, runtime, doorbells = 0x20, 0x2000, 0x3000
    let register off = match registers.TryGetValue off with | true, v -> v | _ -> 0

    let post lo hi status control =
        let part name = Memory.field interrupter name
        let table = address (part "erstbaLo") (part "erstbaHi")
        let ring, size = address (word table) (word (table + 4L)), word (table + 8L)
        let at = ring + int64 eventIndex * 16L
        Memory.write at (Array.collect (fun (v: int) -> BitConverter.GetBytes v) [| lo; hi; status; control ||| eventCycle |])
        eventIndex <- eventIndex + 1
        if eventIndex = size then
            eventIndex <- 0
            eventCycle <- 1 - eventCycle
        Host.interrupted <- true

    // The TRB at the head of a ring if software has handed it over, past any link.
    let rec take (at: int64) cycle =
        let control = word (at + 12L)
        if control &&& 1 <> cycle then None
        elif (control >>> 10) &&& 63 = 6 then
            take (address (word at) (word (at + 4L)) &&& ~~~15L) (if control &&& 2 <> 0 then 1 - cycle else cycle)
        else Some (struct (at, cycle))

    let slotContext (at: int64) = word at
    let entries (context: int64) = (slotContext context >>> 27) &&& 31

    let endpointFrom (context: int64) =
        let dequeue = word (context + 8L)
        { Dequeue = address (dequeue &&& ~~~15) (word (context + 12L)); Cycle = dequeue &&& 1
          Stalled = false; HostData = 0; DeviceData = 0
          Type = (word (context + 4L) >>> 3) &&& 7; Packet = (word (context + 4L) >>> 16) &&& 0xFFFF }

    let copyContext (source: int64) (target: int64) (state: int) =
        let data = Memory.read source 32
        data.[0] <- byte (int data.[0] &&& ~~~7 ||| state)
        Memory.write target data

    // Endpoint state as software sees it: 1 running, 2 halted, 3 stopped.
    let state (slot: Slot) dci = int (Memory.read (slot.Output + int64 dci * 32L) 1).[0] &&& 7
    let setState (slot: Slot) dci value =
        let at = slot.Output + int64 dci * 32L
        Memory.write at [| byte ((int (Memory.read at 1).[0] &&& ~~~7) ||| value) |]
    let clear (slot: Slot) =
        slot.Device <- None
        slot.Bulk.Clear ()
        slot.Recovery <- Idle
        Array.fill slot.Endpoints 0 32 None
    /// Both sides have seen a transfer of this many bytes.
    let passed (e: Endpoint) length =
        let packets = max 1 ((length + e.Packet - 1) / e.Packet)
        e.HostData <- e.HostData + packets
        e.DeviceData <- e.DeviceData + packets

    member val Commands = List<int>()
    member val Steps = List<Step>()
    /// Endpoint commands (type, endpoint) which that endpoint's state forbids.
    member val Invalid = List<struct (int * int)>()
    /// Completion codes for commands of a type, used once each.
    member val Refuse = Dictionary<int, int>()
    member val DisableFails = false with get, set
    /// A Configure Endpoint naming one of these fails with "no resources".
    member val Unavailable = 0 with get, set

    member private this.Configure (slot: Slot) (input: int64) =
        let drop, add = word input, word (input + 4L)
        let refused = this.Unavailable &&& add <> 0
        let dropped dci = drop &&& (1 <<< dci) <> 0
        let present =
            [ for dci in 2 .. 31 do
                if add &&& (1 <<< dci) <> 0 || (slot.Endpoints.[dci].IsSome && not (dropped dci)) then yield dci ]
        let context dci = input + int64 (dci + 1) * 32L
        let good dci =
            let e = endpointFrom (context dci)
            (slot.Endpoints.[dci].IsNone || dropped dci) && e.Packet > 0 && Memory.isLive e.Dequeue &&
            (e.Type >= 5) = (dci &&& 1 = 1)
        // Not left to a completion code: software must have stopped what it drops.
        for dci in 2 .. 31 do
            if dropped dci then
                if slot.Endpoints.[dci].IsNone then failwithf "endpoint %d is dropped but not configured" dci
                if state slot dci <> 3 then failwithf "endpoint %d is dropped in state %d" dci (state slot dci)
        if refused then 7
        // Context Entries must still cover the endpoints that are not mentioned.
        elif drop &&& 3 <> 0 || add &&& 1 = 0 || entries (input + 32L) < List.fold max 1 present then 17
        elif [ 2 .. 31 ] |> List.exists (fun dci -> add &&& (1 <<< dci) <> 0 && not (good dci)) then 17
        else
            for dci in 2 .. 31 do
                let old = slot.Endpoints.[dci]
                if add &&& (1 <<< dci) <> 0 then
                    let e = endpointFrom (context dci)
                    match old with
                    | Some before ->
                        // The host starts over at DATA0; the device knows nothing of it.
                        e.Stalled <- before.Stalled
                        e.DeviceData <- before.DeviceData
                        if e.Type <> before.Type || e.Packet <> before.Packet then failwithf "endpoint %d changes its kind" dci
                        if (take e.Dequeue e.Cycle).IsSome then failwithf "endpoint %d would repeat an old transfer" dci
                    | None -> ()
                    slot.Endpoints.[dci] <- Some e
                    copyContext (context dci) (slot.Output + int64 dci * 32L) 1
                elif dropped dci then
                    slot.Endpoints.[dci] <- None
                    setState slot dci 0
            Memory.write slot.Output (Memory.read (input + 32L) 32)
            1

    member private this.Command (at: int64) =
        let lo, hi, control = word at, word (at + 4L), word (at + 12L)
        let kind = (control >>> 10) &&& 63
        let id = (control >>> 24) &&& 255
        this.Commands.Add kind
        if kind = 12 then
            let input = address lo hi
            this.Steps.Add (Configured (word input, word (input + 4L)))
        elif kind >= 14 && kind <= 16 then this.Steps.Add (EndpointCommand (kind, (control >>> 16) &&& 31))
        let done' code slot = post (int (at + dmaOffset)) (int ((at + dmaOffset) >>> 32)) (code <<< 24) ((33 <<< 10) ||| (slot <<< 24))
        match this.Refuse.TryGetValue kind with
        | true, code ->
            this.Refuse.Remove kind |> ignore
            done' code id
        | _ ->
        match kind with
        | 9 ->
            let free = seq { 1 .. slotCount } |> Seq.find (fun i -> slots.[i].Port = 0)
            slots.[free].Port <- -1
            done' 1 free
        | 10 when this.DisableFails -> done' 4 id
        | 10 ->
            let s = slots.[id]
            s.Port <- 0
            clear s
            done' 1 id
        | 11 ->
            let input = address lo hi
            let s = slots.[id]
            s.Port <- (word (input + 36L) >>> 16) &&& 255
            s.Device <- ports.[s.Port].Attached
            let table = address (register (op + 0x30)) (register (op + 0x34))
            s.Output <- BitConverter.ToInt64 (Memory.read (table + int64 id * 8L) 8, 0) - dmaOffset
            s.Endpoints.[1] <- Some (endpointFrom (input + 64L))
            copyContext (input + 64L) (s.Output + 32L) 1
            Memory.write s.Output (Memory.read (input + 32L) 32)
            done' 1 id
        | 12 -> done' (this.Configure slots.[id] (address lo hi)) id
        | 14 | 15 | 16 ->
            // Reset wants a halted endpoint, Stop a running and Set Dequeue a stopped one.
            let dci = (control >>> 16) &&& 31
            let e = slots.[id].Endpoints.[dci].Value
            if state slots.[id] dci <> (match kind with 14 -> 2 | 15 -> 1 | _ -> 3) then
                this.Invalid.Add (struct (kind, dci))
                done' 19 id
            else
                if kind = 16 then
                    e.Dequeue <- address (lo &&& ~~~15) hi
                    e.Cycle <- lo &&& 1
                else setState slots.[id] dci 3
                // Only Reset Endpoint without Transfer State Preserve starts over at
                // DATA0; the other two leave the host's toggle alone.
                if kind = 14 && control &&& (1 <<< 9) = 0 then e.HostData <- 0
                done' 1 id
        | 13 | 23 -> done' 1 id
        | other -> failwithf "unexpected command %d" other

    member private this.Control id =
        let e = slots.[id].Endpoints.[1].Value
        let mutable setup = None
        let mutable buffer = 0L
        let mutable more = true
        while more do
            match take e.Dequeue e.Cycle with
            | None -> more <- false
            | Some (struct (at, cycle)) ->
                let lo, hi, status, control = word at, word (at + 4L), word (at + 8L), word (at + 12L)
                e.Dequeue <- at + 16L
                e.Cycle <- cycle
                let complete code residual =
                    post (int (at + dmaOffset)) (int ((at + dmaOffset) >>> 32)) ((code <<< 24) ||| residual) ((32 <<< 10) ||| (1 <<< 16) ||| (id <<< 24))
                match (control >>> 10) &&& 63 with
                | 2 ->
                    setup <- Some { Type = lo &&& 255; Request = (lo >>> 8) &&& 255; Value = (lo >>> 16) &&& 0xFFFF
                                    Index = hi &&& 0xFFFF; Length = (hi >>> 16) &&& 0xFFFF }
                    buffer <- 0L
                | 3 -> buffer <- address lo hi
                | 4 ->
                    this.Steps.Add (Requested setup.Value)
                    match slots.[id].Device with
                    | Some d when ports.[slots.[id].Port].Attached.IsSome ->
                        match answer d setup.Value with
                        | Data bytes ->
                            if bytes.Length > 0 then Memory.write buffer bytes
                            let slot = slots.[id]
                            match setup.Value.Type, setup.Value.Request with
                            | 0x02, 1 ->
                                if setup.Value.Value <> 0 || setup.Value.Length <> 0 then failwithf "not a halt to clear: %A" setup.Value
                                let at = setup.Value.Index
                                let cleared = slot.Endpoints.[(at &&& 15) * 2 + (at >>> 7)].Value
                                // Whether it was halted or not.
                                cleared.Stalled <- false
                                cleared.DeviceData <- 0
                                match slot.Recovery, cleared.Type with
                                | ClearIn, 6 -> slot.Recovery <- ClearOut
                                | ClearOut, 2 -> slot.Recovery <- Idle
                                | (ClearIn | ClearOut), (2 | 6) -> failwith "reset recovery clears the bulk endpoints out of order"
                                | _ -> ()
                            | 0x21, 0xFF ->
                                if setup.Value.Value <> 0 || setup.Value.Length <> 0 ||
                                   not (List.contains setup.Value.Index (storageInterfaces d.Configuration)) then
                                    failwithf "not a reset of the storage interface: %A" setup.Value
                                // Neither halts nor data toggles change with it.
                                slot.Bulk.Clear ()
                                slot.Recovery <- ClearIn
                            | _ -> ()
                            complete 1 0
                        | Broken code ->
                            setState slots.[id] 1 2
                            complete code 0
                        | Stall ->
                            setState slots.[id] 1 2
                            complete 6 0
                        | Silent -> ()
                    | _ ->
                        setState slots.[id] 1 2
                        complete 4 0
                | other -> failwithf "unexpected TRB %d on endpoint 0 (status %d)" other status

    /// Bulk-only storage of 1000 blocks, which nothing here may write to.
    member private this.Bulk id dci =
        let slot = slots.[id]
        let e = slot.Endpoints.[dci].Value
        match take e.Dequeue e.Cycle with
        | None -> ()
        | Some _ when ports.[slot.Port].Attached.IsNone -> this.Complete id dci 4 [||] |> ignore
        | Some _ when e.Stalled -> this.Complete id dci 6 [||] |> ignore
        | Some (struct (at, cycle)) when dci &&& 1 = 0 ->
            let wrapper = Memory.read (address (word at) (word (at + 4L))) 31
            if word (at + 8L) &&& 0x1FFFF <> 31 || BitConverter.ToInt32 (wrapper, 0) <> 0x43425355 then failwith "not a command wrapper"
            if slot.Recovery <> Idle then failwithf "a command before reset recovery is over: %A" slot.Recovery
            if slot.Bulk.Count > 0 then failwith "the last command is not over"
            if e.HostData <> e.DeviceData then failwithf "data toggles differ: %d and %d packets" e.HostData e.DeviceData
            let length = BitConverter.ToInt32 (wrapper, 8)
            if length > 0 && wrapper.[12] < 0x80uy then failwith "storage is written to"
            let d = slot.Device.Value
            d.Wrappers.Add wrapper
            let usual =
                match wrapper.[15] with
                | 0x25uy -> [| 0uy; 0uy; 3uy; 0xE7uy; 0uy; 0uy; 2uy; 0uy |]
                | 0x28uy -> blocks (Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian (ReadOnlySpan<byte> (wrapper, 17, 4))) length
                | _ -> Array.zeroCreate length
            let status (code: byte) =
                let good = Array.concat [ [| 0x55uy; 0x53uy; 0x42uy; 0x53uy |]; wrapper.[4..7]; Array.zeroCreate 4; [| code |] ]
                let sent = defaultArg (d.Status good) (Data good)
                match sent with
                // A phase error is a valid wrapper, but calls for the same recovery.
                | Data bytes when bytes.Length <> 13 || bytes.[0..7] <> good.[0..7] || bytes.[12] > 1uy -> slot.Recovery <- Wanted
                | _ -> ()
                slot.Bulk.Enqueue sent
            match defaultArg (d.Storage wrapper) (Data usual) with
            | Data bytes ->
                if length > 0 then slot.Bulk.Enqueue (Data bytes)
                status 0uy
            | (Stall | Broken _) as bad ->
                slot.Bulk.Enqueue bad
                status 1uy
            | Silent -> ()
            passed e 31
            e.Dequeue <- at + 16L
            e.Cycle <- cycle
            this.Event id dci (at + dmaOffset) 1 0
        | Some _ when slot.Bulk.Count > 0 ->
            match slot.Bulk.Dequeue () with
            | Data bytes -> this.Complete id dci 1 bytes |> ignore
            | Stall -> this.Complete id dci 6 [||] |> ignore
            | Broken code -> this.Complete id dci code [||] |> ignore
            | Silent -> ()
        | Some _ -> ()

    member this.Read off =
        if gone then -1
        elif off = 0 then op ||| (0x100 <<< 16)
        elif off = 4 then slotCount ||| (1 <<< 8) ||| (portCount <<< 24)
        elif off = 0x14 then doorbells
        elif off = 0x18 then runtime
        elif off < op then 0
        elif off = op + 4 then (if register op &&& 1 = 0 then 1 else 0) ||| (if failed then 4 else 0)
        elif off >= op + 0x400 && off < op + 0x400 + portCount * 16 && (off - op) % 16 = 0 then
            ports.[(off - op - 0x400) / 16 + 1].Status
        else register off

    member this.Write off (value: int) =
        if not gone then
            if off = op then
                if value &&& 2 <> 0 then
                    failed <- false
                    for s in slots do
                        s.Port <- 0
                        clear s
                    eventIndex <- 0
                    eventCycle <- 1
                registers.[off] <- value &&& ~~~2
            elif off = op + 4 then ()
            elif off = op + 0x18 then
                commandAt <- int64 value
                commandCycle <- value &&& 1
            elif off = op + 0x1C then commandAt <- address (int commandAt &&& ~~~63) value
            elif off >= op + 0x400 && off < op + 0x400 + portCount * 16 && (off - op) % 16 = 0 then
                let p = ports.[(off - op - 0x400) / 16 + 1]
                p.Status <- p.Status &&& ~~~(value &&& changes)
                if value &&& 16 <> 0 && p.Attached.IsSome then p.Status <- p.Status ||| enabled ||| resetChange
            elif off = doorbells then
                let mutable more = true
                while more do
                    match take commandAt commandCycle with
                    | None -> more <- false
                    | Some (struct (at, cycle)) ->
                        commandAt <- at + 16L
                        commandCycle <- cycle
                        this.Command at
            elif off > doorbells then
                let id = (off - doorbells) / 4
                match slots.[id].Endpoints.[value] with
                // A halted endpoint ignores its doorbell.
                | Some e when state slots.[id] value <> 2 ->
                    setState slots.[id] value 1
                    if value = 1 then this.Control id
                    elif e.Type = 2 || e.Type = 6 then this.Bulk id value
                | _ -> ()
            else registers.[off] <- value

    member _.Attach port (d: Device) =
        // Full speed (PORTSC speed 1).
        ports.[port].Attached <- Some d
        ports.[port].Status <- connected ||| connectChange ||| (1 <<< 10)
        if register op &&& 1 <> 0 then post (port <<< 24) 0 (1 <<< 24) (34 <<< 10)
    member _.Detach port =
        ports.[port].Attached <- None
        ports.[port].Status <- connectChange
        post (port <<< 24) 0 (1 <<< 24) (34 <<< 10)
    /// All registers read as ones from now on.
    member _.Vanish () =
        gone <- true
        Host.interrupted <- true
    /// Host System Error: recoverable by a reset.
    member _.Fail () =
        failed <- true
        Host.interrupted <- true

    member _.SlotOf port = Array.FindIndex (slots, fun s -> s.Port = port)
    /// Configured endpoints other than endpoint 0, as device context indices.
    member _.Endpoints port =
        let s = slots.[Array.FindIndex (slots, fun s -> s.Port = port)]
        [ for dci in 2 .. 31 do if s.Endpoints.[dci].IsSome then yield dci, s.Endpoints.[dci].Value.Type ]
    member _.ContextEntries port = entries slots.[Array.FindIndex (slots, fun s -> s.Port = port)].Output
    /// Length of the transfer that waits on an endpoint, if any.
    member _.Armed slot dci =
        match slots.[slot].Endpoints.[dci] with
        | Some e when state slots.[slot] dci = 1 ->
            match take e.Dequeue e.Cycle with
            | Some (struct (at, _)) -> Some (word (at + 8L) &&& 0x1FFFF)
            | None -> None
        | _ -> None
    /// The page an endpoint takes its transfers from.
    member _.Ring slot dci = slots.[slot].Endpoints.[dci].Value.Dequeue >>> 12
    /// The device halts an endpoint, which shows at its next transfer.
    member _.Halt slot dci = slots.[slot].Endpoints.[dci].Value.Stalled <- true
    /// Post any transfer event.
    member _.Event slot dci (trb: int64) code residual =
        post (int trb) (int (trb >>> 32)) ((code <<< 24) ||| residual) ((32 <<< 10) ||| (dci <<< 16) ||| (slot <<< 24))
    /// Finish the waiting transfer with this report or error; returns its TRB.
    member this.Complete slot dci code (report: byte[]) =
        let e = slots.[slot].Endpoints.[dci].Value
        if state slots.[slot] dci <> 1 then failwithf "slot %d endpoint %d is not running" slot dci
        if code = 1 && (e.Stalled || e.HostData <> e.DeviceData) then
            failwithf "slot %d endpoint %d was not recovered (%d and %d packets)" slot dci e.HostData e.DeviceData
        // Babble, transaction error and stall halt the endpoint.
        let halts = code = 3 || code = 4 || code = 6
        if halts then setState slots.[slot] dci 2
        // The packet went out, but its handshake was lost.
        if code = 4 then e.DeviceData <- e.DeviceData + 1
        if code = 6 then e.Stalled <- true
        match take e.Dequeue e.Cycle with
        | None -> failwithf "slot %d endpoint %d is not armed" slot dci
        | Some (struct (at, cycle)) ->
            let length = word (at + 8L) &&& 0x1FFFF
            if report.Length > length then failwithf "report of %d bytes babbles over %d" report.Length length
            if e.Type = 7 && word (at + 12L) &&& 0x24 <> 0x24 then failwith "transfer reports neither its end nor a short packet"
            Memory.write (address (word at) (word (at + 4L))) report
            // A halted endpoint keeps the failed transfer at its head.
            if not halts then
                e.Dequeue <- at + 16L
                e.Cycle <- cycle
            if code = 1 then passed e report.Length
            let code = if code = 1 && report.Length < length then 13 else code
            this.Event slot dci (at + dmaOffset) code (length - report.Length)
            at + dmaOffset
