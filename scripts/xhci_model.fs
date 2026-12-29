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

type Device =
    { Descriptor: byte[]
      Configuration: byte[]
      /// Report descriptors by interface number.
      Reports: Map<int, byte[]>
      /// Requests that this device answers in its own way.
      Special: Setup -> Answer option
      Requests: List<Setup> }

let device (descriptor: byte[]) configuration reports =
    { Descriptor = descriptor; Configuration = configuration; Reports = Map.ofList reports
      Special = (fun _ -> None); Requests = List() }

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
        | 0x00, 9, _ | 0x21, 0x0A, _ | 0x21, 0x0B, _ -> Data [||]
        | _ -> Stall

type private Endpoint =
    { mutable Dequeue: int64
      mutable Cycle: int
      Type: int
      Packet: int }

type private Slot =
    { mutable Device: Device option
      mutable Port: int
      mutable Output: int64
      /// What a storage device sends next: data, then its status wrapper.
      Bulk: Queue<byte[]>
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
    let slots = Array.init (slotCount + 1) (fun _ -> { Device = None; Port = 0; Output = 0L; Bulk = Queue(); Endpoints = Array.create 32 None })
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
          Type = (word (context + 4L) >>> 3) &&& 7; Packet = (word (context + 4L) >>> 16) &&& 0xFFFF }

    let copyContext (source: int64) (target: int64) (state: int) =
        let data = Memory.read source 32
        data.[0] <- byte (int data.[0] &&& ~~~7 ||| state)
        Memory.write target data

    member val Commands = List<int>()
    /// Completion codes for commands of a type, used once each.
    member val Refuse = Dictionary<int, int>()
    member val DisableFails = false with get, set
    /// A Configure Endpoint naming one of these fails with "no resources".
    member val Unavailable = 0 with get, set

    member private this.Configure (slot: Slot) (input: int64) =
        let drop, add = word input, word (input + 4L)
        let refused = this.Unavailable &&& add <> 0
        let present = [ for dci in 2 .. 31 do if slot.Endpoints.[dci].IsSome || add &&& (1 <<< dci) <> 0 then yield dci ]
        let context dci = input + int64 (dci + 1) * 32L
        let good dci =
            let e = endpointFrom (context dci)
            slot.Endpoints.[dci].IsNone && e.Packet > 0 && Memory.isLive e.Dequeue &&
            (e.Type >= 5) = (dci &&& 1 = 1)
        if refused then 7
        // Context Entries must still cover the endpoints that are not mentioned.
        elif drop <> 0 || add &&& 1 = 0 || entries (input + 32L) < List.max present then 17
        elif [ 2 .. 31 ] |> List.exists (fun dci -> add &&& (1 <<< dci) <> 0 && not (good dci)) then 17
        else
            for dci in 2 .. 31 do
                if add &&& (1 <<< dci) <> 0 then
                    slot.Endpoints.[dci] <- Some (endpointFrom (context dci))
                    copyContext (context dci) (slot.Output + int64 dci * 32L) 1
            Memory.write slot.Output (Memory.read (input + 32L) 32)
            1

    member private this.Command (at: int64) =
        let lo, hi, control = word at, word (at + 4L), word (at + 12L)
        let kind = (control >>> 10) &&& 63
        let id = (control >>> 24) &&& 255
        this.Commands.Add kind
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
            s.Device <- None
            Array.fill s.Endpoints 0 32 None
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
        | 16 ->
            let e = slots.[id].Endpoints.[(control >>> 16) &&& 31].Value
            e.Dequeue <- address (lo &&& ~~~15) hi
            e.Cycle <- lo &&& 1
            done' 1 id
        | 13 | 14 | 15 | 23 -> done' 1 id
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
                    match slots.[id].Device with
                    | Some d when ports.[slots.[id].Port].Attached.IsSome ->
                        match answer d setup.Value with
                        | Data bytes ->
                            if bytes.Length > 0 then Memory.write buffer bytes
                            complete 1 0
                        | Stall -> complete 6 0
                        | Silent -> ()
                    | _ -> complete 4 0
                | other -> failwithf "unexpected TRB %d on endpoint 0 (status %d)" other status

    /// Bulk-only storage of 1000 zero blocks.
    member private this.Bulk id dci =
        let slot = slots.[id]
        let e = slot.Endpoints.[dci].Value
        match take e.Dequeue e.Cycle with
        | Some (struct (at, _)) when dci &&& 1 = 0 ->
            let wrapper = Memory.read (address (word at) (word (at + 4L))) 31
            let length = BitConverter.ToInt32 (wrapper, 8)
            slot.Bulk.Clear ()
            if length > 0 then
                let capacity = [| 0uy; 0uy; 3uy; 0xE7uy; 0uy; 0uy; 2uy; 0uy |]
                slot.Bulk.Enqueue (if wrapper.[15] = 0x25uy then capacity else Array.zeroCreate length)
            slot.Bulk.Enqueue (Array.concat [ [| 0x55uy; 0x53uy; 0x42uy; 0x53uy |]; wrapper.[4..7]; Array.zeroCreate 5 ])
            e.Dequeue <- at + 16L
            this.Event id dci (at + dmaOffset) 1 0
        | Some _ when slot.Bulk.Count > 0 -> this.Complete id dci 1 (slot.Bulk.Dequeue ()) |> ignore
        | _ -> ()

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
                        s.Device <- None
                        Array.fill s.Endpoints 0 32 None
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
                if value = 1 then this.Control id
                else
                    match slots.[id].Endpoints.[value] with
                    | Some e when e.Type = 2 || e.Type = 6 -> this.Bulk id value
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
        | Some e ->
            match take e.Dequeue e.Cycle with
            | Some (struct (at, _)) -> Some (word (at + 8L) &&& 0x1FFFF)
            | None -> None
        | None -> None
    /// Post any transfer event.
    member _.Event slot dci (trb: int64) code residual =
        post (int trb) (int (trb >>> 32)) ((code <<< 24) ||| residual) ((32 <<< 10) ||| (dci <<< 16) ||| (slot <<< 24))
    /// Finish the waiting transfer with this report or error; returns its TRB.
    member this.Complete slot dci code (report: byte[]) =
        let e = slots.[slot].Endpoints.[dci].Value
        match take e.Dequeue e.Cycle with
        | None -> failwithf "slot %d endpoint %d is not armed" slot dci
        | Some (struct (at, cycle)) ->
            let length = word (at + 8L) &&& 0x1FFFF
            if report.Length > length then failwithf "report of %d bytes babbles over %d" report.Length length
            if e.Type = 7 && word (at + 12L) &&& 0x24 <> 0x24 then failwith "transfer reports neither its end nor a short packet"
            Memory.write (address (word at) (word (at + 4L))) report
            e.Dequeue <- at + 16L
            e.Cycle <- cycle
            let code = if code = 1 && report.Length < length then 13 else code
            this.Event slot dci (at + dmaOffset) code (length - report.Length)
            at + dmaOffset
