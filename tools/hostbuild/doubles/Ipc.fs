// Host IPC/netdev double: delete when the OS services are portable to the host layer.
[<AutoOpen>]
module HostIpc

open System.Collections.Generic
open HostLayer

// The host scheduler does not reuse PIDs within a boot, so they also serve as spawn serials.
type private Ring = { Capacity: int; Queue: Queue<int>; mutable Reader: int }
[<Struct>]
type private Refs = { Held: int; Pending: int }
type private Buffer = { Memory: DmaBuf; mutable Length: int; Owners: Dictionary<int, Refs> }
let private rings = Dictionary<int, Ring>()
let private buffers = Dictionary<int, Buffer>()
let private irqSeen = Dictionary<int, int>()
let private strict = HashSet<int>()
let mutable private enforce = false
let mutable private nextRing = 1
let mutable private nextBuffer = 3
let hostIpcReset () =
    rings.Clear(); buffers.Clear(); irqSeen.Clear(); strict.Clear()
    enforce <- false
    nextRing <- 1; nextBuffer <- 3
let hostIpcEnforce () = enforce <- true
let bufCapStrict () = strict.Add (int (selfPid ())) |> ignore
let ringCreate cap =
    let h = nextRing
    nextRing <- nextRing + 1
    rings.Add(h, { Capacity = cap; Queue = Queue<int>(); Reader = -1 })
    h
let ringSetReaderSerial rb serial = rings[rb].Reader <- serial
let ringSetReader rb = ringSetReaderSerial rb (int (selfPid ()))
let ringReaderSerial rb = rings[rb].Reader
let private ringFull r = r.Queue.Count >= r.Capacity - 1
let ringTryWrite rb value =
    let r = rings[rb]
    if ringFull r then 0
    else r.Queue.Enqueue value; 1
let ringTryWriteWake = ringTryWrite
let ringTryRead rb =
    let q = rings[rb].Queue
    if q.Count = 0 then -1 else q.Dequeue()
let private bearer = -1
let private refs b pid =
    match b.Owners.TryGetValue pid with
    | true, r -> r
    | _ -> { Held = 0; Pending = 0 }
let private setRefs b pid r =
    if r.Held = 0 && r.Pending = 0 then b.Owners.Remove pid |> ignore
    else b.Owners[pid] <- r
let private dropRef b pid r =
    if r.Held > 0 then setRefs b pid { r with Held = r.Held - 1 }
    else setRefs b pid { r with Pending = r.Pending - 1 }
let private owns r = r.Held > 0 || r.Pending > 0
let private canAudit pid = not enforce && not (strict.Contains pid)

// The native audit mode still accepts an implicit handoff from an unconverted
// sender. Prefer a pending grant over another process's held reference.
let private dropDonor b =
    let mutable owner = 0
    let mutable best = 0
    for KeyValue(pid, r) in b.Owners do
        let score = if r.Pending > 0 then 2 else 1
        if score > best then
            owner <- pid
            best <- score
    if best > 0 then
        let r = b.Owners[owner]
        if r.Pending > 0 then setRefs b owner { r with Pending = r.Pending - 1 }
        else dropRef b owner r

let private dropOwnedOrAudit b pid =
    let mine = refs b pid
    if owns mine then dropRef b pid mine; true
    elif canAudit pid then dropDonor b; true
    else false

let bufAlloc bytes =
    let h = nextBuffer
    nextBuffer <- nextBuffer + 1
    let mem = dmaPages (((bytes + 4095) / 4096) * 1<pages>)
    let owners = Dictionary<int, Refs>()
    owners.Add(int (selfPid ()), { Held = 1; Pending = 0 })
    buffers.Add(h, { Memory = mem; Length = 0; Owners = owners })
    h

let bufTake h =
    match buffers.TryGetValue h with
    | true, b ->
        let pid = int (selfPid ())
        let mine = refs b pid
        if mine.Pending > 0 then
            setRefs b pid { Held = mine.Held + 1; Pending = mine.Pending - 1 }
            1
        elif mine.Held > 0 then 1
        else
            let grant = refs b bearer
            if grant.Pending > 0 then
                dropRef b bearer grant
                setRefs b pid { Held = 1; Pending = 0 }
                1
            elif not enforce then
                // Even a strict receiver may accept legacy sends in audit mode.
                dropDonor b
                setRefs b pid { Held = 1; Pending = 0 }
                1
            else 0
    | _ -> 0

let ringSendBuf rb h =
    let r = rings[rb]
    // The scheduler cannot switch during this operation; check space before
    // giving away the reference so a full ring leaves it with the sender.
    if ringFull r || (enforce && r.Reader < 0) then 0
    else
        match buffers.TryGetValue h with
        | true, b when dropOwnedOrAudit b (int (selfPid ())) ->
            let dest = if r.Reader < 0 then bearer else r.Reader
            let grant = refs b dest
            setRefs b dest { grant with Pending = grant.Pending + 1 }
            r.Queue.Enqueue h
            1
        | _ -> 0

let bufRelease h =
    match buffers.TryGetValue h with
    | true, b when dropOwnedOrAudit b (int (selfPid ())) && b.Owners.Count = 0 ->
        dmaFree b.Memory
        buffers.Remove h |> ignore
    | _ -> ()

let private canUse b pid = owns (refs b pid) || canAudit pid
let bufRetain h =
    let pid = int (selfPid ())
    match buffers.TryGetValue h with
    | true, b when canUse b pid ->
        let mine = refs b pid
        setRefs b pid { mine with Held = mine.Held + 1 }
    | _ -> ()
let bufK h =
    match buffers.TryGetValue h with
    | true, b when canUse b (int (selfPid ())) -> dmaBufK b.Memory
    | _ -> kptrNull
let bufRd32 h off = kRd32 (bufK h) (off * 1<bytes>)
let bufWr32 h off value = kWr32 (bufK h) (off * 1<bytes>) value
let bufLen h =
    match buffers.TryGetValue h with
    | true, b -> b.Length
    | _ -> 0
let bufSetLen h n =
    match buffers.TryGetValue h with
    | true, b when canUse b (int (selfPid ())) -> b.Length <- n
    | _ -> ()

type Event =
    | Recv of int
    | Always of int
    | Never
    | Choose of Event * Event
    | Wrap of Event * (int -> int)
    | WaitIrq of IrqWait
let NOT_READY = -1
let private seen w =
    match irqSeen.TryGetValue (int (irqWaitVector w)) with
    | true, n -> n
    | _ -> 0
let rec private ready evt =
    match evt with
    | Recv r -> rings[r].Queue.Count > 0
    | Always _ -> true
    | Never -> false
    | Choose (a,b) -> ready a || ready b
    | Wrap (e,_) -> ready e
    | WaitIrq w -> irqWaitCount w <> seen w
let rec private take evt =
    match evt with
    | Recv r -> ringTryRead r
    | Always v -> v
    | Never -> NOT_READY
    | Choose (a,b) -> let r = take a in if r = NOT_READY then take b else r
    | Wrap (e,f) -> let r = take e in if r = NOT_READY then r else f r
    | WaitIrq w ->
        let n = irqWaitCount w
        if n = seen w then NOT_READY
        else irqSeen[int (irqWaitVector w)] <- n; 1
let syncUntil evt deadline =
    while not (ready evt) && not (deadlinePassed deadline) do
        hostPark (fun () -> ready evt || deadlinePassed deadline)
    if ready evt then take evt else NOT_READY
