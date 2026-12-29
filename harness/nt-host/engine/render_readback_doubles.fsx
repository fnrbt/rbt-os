// Doubles for render_readback_test.sh, which places them before the production code:
// physical memory, page tables, buffers, endpoints and the supervision records.
[<Measure>] type bytes
[<Measure>] type kva
[<Measure>] type paddr
[<Measure>] type userva
[<Measure>] type bufh
[<Measure>] type ms
[<Measure>] type tsc
type KPtr = int64<kva>
type PAddr = int64<paddr>
type UserVa = int64<userva>

let check condition msg = if not condition then failwith msg
let memory = Array.zeroCreate<byte> (32 <<< 20)
let kptrNull = 0L<kva>
let kIsNull (p: KPtr) = p = kptrNull
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int64 off * 1L<kva>
let at p off = int (kAdd p off)
let kRd32 p off = System.BitConverter.ToInt32(memory, at p off)
let kRd64 p off = System.BitConverter.ToInt64(memory, at p off)
let kWr32 p off (value: int) = System.BitConverter.GetBytes(value).CopyTo(memory, at p off)
let kWr64 p off (value: int64) = System.BitConverter.GetBytes(value).CopyTo(memory, at p off)
let mutable copies = 0
let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) =
    check (int (dst / 4096L<kva>) = int ((kAdd dst (n - 1<bytes>)) / 4096L<kva>)) "a copy crossed its destination page"
    copies <- copies + 1
    System.Array.Copy(memory, int src, memory, int dst, int n)
let paddrOf (raw: int64) : PAddr = raw * 1L<paddr>
let kvaOfPaddr (p: PAddr) : KPtr = int64 p * 1L<kva>
let mutable nextPage = 4096L<kva>
/// Pages of released buffers, which the next owner overwrites.
let freePages = System.Collections.Generic.Stack<KPtr>()
/// A page of stale bytes, never next to another one.
let page () : KPtr =
    let p =
        if freePages.Count > 0 then freePages.Pop()
        else
            let fresh = nextPage
            check (int fresh + 4096 <= memory.Length) "the test ran out of modeled memory"
            nextPage <- nextPage + 8192L<kva>
            fresh
    System.Array.Fill(memory, 0xEEuy, int p, 4096)
    p

let umPageAddressMask = 0x000FFFFFFFFFF000L
let umUserWindowBase = 0x8000000000L<userva>
module NtSparse =
    let contains (va: int64) = va >= 0x8100000000L && va < 0x8300000000L
// One leaf entry per mapped page of each root.
let leaves = System.Collections.Generic.Dictionary<struct (KPtr * int64), KPtr>()
let mutable leafStorage = page ()
let umLeafSlot (root: KPtr) (va: UserVa) : KPtr =
    match leaves.TryGetValue(struct (root, int64 va &&& ~~~4095L)) with
    | true, slot -> slot
    | _ -> kptrNull
let protect root va (flags: int64) =
    let slot = umLeafSlot root (va * 1L<userva>)
    kWr64 slot 0<bytes> ((kRd64 slot 0<bytes> &&& umPageAddressMask) ||| flags)
let mapFrame root va (frame: KPtr) flags =
    // The count numbers the slots, so an address is mapped once. A frame may have several.
    check (not (leaves.ContainsKey(struct (root, va)))) "an address was mapped twice"
    if leaves.Count > 0 && leaves.Count % 512 = 0 then leafStorage <- page ()
    let slot = kAdd leafStorage (leaves.Count % 512 * 8<bytes>)
    leaves.[struct (root, va)] <- slot
    kWr64 slot 0<bytes> (int64 frame ||| flags)
let mapPage root va flags : KPtr =
    let frame = page ()
    mapFrame root va frame flags
    frame

// The serial log.
let wire = System.Text.StringBuilder()
let putS (text: string) = wire.Append(text) |> ignore
let putd (value: int) = wire.Append(value) |> ignore
let putdU (value: int64) = wire.Append(value) |> ignore
let nl () = wire.Append('\n') |> ignore
let selfPid () = 5
let pageTryFreeK (_: KPtr) = true

// Deadlines and timestamps run on a clock, in ms, that only a wait or produce moves.
type Deadline = int64
let mutable clock = 0L
let tscPerUs = 3
let mutable timestamps = 0
let cycles () : int64<tsc> =
    timestamps <- timestamps + 1
    clock * 1000L * int64 tscPerUs * 1L<tsc>
let deadlineInMs (delay: int64<ms>) : Deadline = clock + int64 delay
let deadlinePassed (deadline: Deadline) = clock >= deadline

// Every page of a buffer is a chunk of its own, and holds stale bytes past Len.
type Buffer = { Pages: KPtr[]; Len: int; mutable Refs: int; mutable Frozen: bool; Meta: int[] }
let buffers = ResizeArray<Buffer>()
let buf h : Buffer =
    check (h > 0 && buffers.[h - 1].Refs > 0) "use of a released buffer"
    buffers.[h - 1]
let liveBuffers () = buffers |> Seq.filter (fun b -> b.Refs > 0) |> Seq.length
let livePages () = buffers |> Seq.sumBy (fun b -> if b.Refs > 0 then b.Pages.Length else 0)
/// Page of a result which cannot be read, or -1.
let mutable lostChunk = -1
let bufAllocTry length =
    buffers.Add { Pages = Array.init ((length + 4095) / 4096) (fun _ -> page ()); Len = length; Refs = 1; Frozen = false; Meta = [| 0; 0 |] }
    buffers.Count
let bufLen h = (buf h).Len
let bufMetaGet h i = (buf h).Meta.[i]
let bufH (h: int) = h * 1<bufh>
let bufSpan h off = if off < 0 || off >= (buf h).Pages.Length * 4096 then 0 else 4096 - off % 4096
let bufAtK (h: int<bufh>) off n : KPtr =
    let h = int h
    if n > bufSpan h off || off / 4096 = lostChunk then kptrNull
    else kAdd (buf h).Pages.[off / 4096] (off % 4096 * 1<bytes>)
/// Give back one reference. The last one returns the pages, whose next owner overwrites them.
let bufDrop h =
    let b = buf h
    b.Refs <- b.Refs - 1
    if b.Refs = 0 then
        for p in b.Pages do freePages.Push p
let bufRelease h =
    check (not (buf h).Frozen) "a frozen buffer released as an ordinary one"
    bufDrop h
type FrozenBuf = FrozenBuf of int
let noFrozenBuf = FrozenBuf 0
let bufFreeze h =
    check ((buf h).Refs = 1) "a shared buffer was frozen"
    (buf h).Frozen <- true
    FrozenBuf h
let bufFrozenRelease (FrozenBuf h) =
    if h > 0 then
        check (buf h).Frozen "an ordinary buffer released as a frozen one"
        bufDrop h
let bufFrozenLength (FrozenBuf h) = if h > 0 then bufLen h else 0

// A lane's two rings, and the worker behind them. A queued request holds a reference to
// its frozen commands, which the worker reads and gives back only when it starts the
// batch. It runs one batch at a time, for Delay ms each. The reply ring has room for one
// completion: while that is unread, the worker keeps the next one and starts nothing.
//
// The worker only gets a turn while the client waits or computes, or at once if Fast.
// Answer returns the completion's kind and buffer, or None to stay silent for good.
type Lane() =
    member val Fast = false with get, set
    member val Delay = 0L with get, set
    /// Added to the serial of a completion.
    member val Skew = 0 with get, set
    member val Answer : byte[] -> struct (int * int) option = (fun _ -> None) with get, set
    /// The client's halves.
    member val Open = true with get, set
    member val Listening = true with get, set
    /// Serial, time of submission and commands.
    member val Queue = System.Collections.Generic.Queue<struct (int * int64 * int)>() with get
    /// Serial, commands and end of the batch that runs.
    member val Running : struct (int * byte[] * int64) option = None with get, set
    member val Owed : struct (int * int * int) option = None with get, set
    member val Reply : struct (int * int * int) option = None with get, set
    /// When the worker could last start a batch.
    member val Since = 0L with get, set
    member val Hung = false with get, set
    member val Ended = false with get, set
type SendEndpoint = Lane
type RecvEndpoint = Lane
let NOT_READY = -11
let ENDPOINT_CLOSED = -5
let dropReply (reply: struct (int * int * int) option) =
    match reply with
    | Some (struct (_, _, h)) when h > 0 -> bufDrop h
    | _ -> ()
/// The worker's halves close. A completion already sent stays readable.
let endWorker (l: Lane) =
    l.Ended <- true
    dropReply l.Owed
    l.Owed <- None
    l.Running <- None
    while l.Queue.Count > 0 do
        let struct (_, _, h) = l.Queue.Dequeue()
        bufDrop h
// Requests already queued outlive the client's sending half.
let endpointCloseSend (l: Lane) =
    l.Open <- false
    1
let endpointCloseRecv (l: Lane) =
    l.Listening <- false
    dropReply l.Reply
    l.Reply <- None
    1
let endpointTryRecv4 (_: Lane) = struct (NOT_READY, 0, 0, 0)
/// Everything the worker does up to this time.
let rec work (l: Lane) (now: Deadline) : unit =
    match l.Owed, l.Running with
    | Some _, _ ->
        if not l.Listening then endWorker l
        elif Option.isNone l.Reply then
            l.Reply <- l.Owed
            l.Owed <- None
            work l now
    | None, Some (struct (serial, commands, finish)) ->
        if finish <= now then
            l.Running <- None
            l.Since <- finish
            match l.Answer commands with
            | Some (struct (kind, h)) ->
                l.Owed <- Some (struct (serial + l.Skew, kind, h))
                work l now
            | None -> l.Hung <- true
    | None, None ->
        if l.Hung then ()
        elif l.Queue.Count > 0 then
            let struct (serial, sent, h) = l.Queue.Dequeue()
            let b = buf h
            let commands = Array.zeroCreate<byte> b.Len
            for i in 0 .. b.Pages.Length - 1 do
                System.Array.Copy(memory, int b.Pages.[i], commands, i * 4096, min 4096 (b.Len - i * 4096))
            bufDrop h
            let finish = max l.Since sent + (if l.Fast then 0L else l.Delay)
            l.Running <- Some (struct (serial, commands, finish))
            work l now
        elif not l.Open then endWorker l
/// The client computes for some ms, beside this lane's worker.
let produce (l: Lane) (ms: int64) =
    clock <- clock + ms
    work l clock
let mutable submitted = 0
let mutable sentBytes = 0L
let bufFrozenSend4 (l: Lane) tag length (FrozenBuf h) serial =
    check (l.Open && tag = 1 && (buf h).Frozen && length = bufLen h) "malformed request"
    if l.Ended then false
    else
        submitted <- submitted + 1
        sentBytes <- sentBytes + int64 length
        (buf h).Refs <- (buf h).Refs + 1
        l.Queue.Enqueue(struct (serial, clock, h))
        if l.Fast then work l clock
        true
let endpointTryRecv (l: Lane) =
    if Option.isSome l.Reply then 8
    elif l.Ended || not l.Listening then ENDPOINT_CLOSED
    else NOT_READY
let endpointReadRecordBuf (l: Lane) body (_: int<bytes>) =
    // A batch that ended before now has found the ring full, and the worker idle since.
    work l clock
    if Option.isSome l.Owed then l.Since <- clock
    let struct (serial, kind, h) = l.Reply.Value
    l.Reply <- None
    kWr32 body 0<bytes> serial
    kWr32 body 4<bytes> kind
    struct (1, h)
let message = page ()
let msgAlloc (_: int) = 1
let msgPayloadK (_: int) = message
let msgRelease (_: int) = ()
type Event = EndpointReadable of Lane
/// Waits that found nothing to read, and the time that all waits took.
let mutable blocked = 0
let mutable blockedMs = 0L
let syncUntil (EndpointReadable l) (deadline: Deadline) =
    let start = clock
    if endpointTryRecv l = NOT_READY then blocked <- blocked + 1
    work l clock
    while endpointTryRecv l = NOT_READY && clock < deadline do
        // Until the running batch ends. Without one, nothing will come.
        let next =
            match l.Running with
            | Some (struct (_, _, finish)) -> min finish deadline
            | None -> deadline
        clock <- next
        work l clock
    blockedMs <- blockedMs + (clock - start)
    1
let sync event (_: int) = syncUntil event System.Int64.MaxValue

// Supervision: one stop has one ticket and gives one service.
type ProcIdentity = int
module RingLink =
    type End = int
module UserProcess =
    type DelegatedSupervisor = int
    type DelegatedChild = { mutable Live: bool; Serial: int64 }
    type DelegatedThread = { State: KPtr; mutable Ticket: int64; mutable Served: bool }
    let delegatedChildLive child = child.Live
    let delegatedChildSerial child = child.Serial
    let delegatedThreadState thread = thread.State
    let delegatedTrapOpen thread ticket = thread.Ticket = ticket
    let retireDelegatedThread (thread: DelegatedThread) = thread.Ticket <- 0L
    let accountDelegatedPages (_: DelegatedChild) (_: int) (_: int) = ()
    let revokeDelegatedChild (child: DelegatedChild) = child.Live <- false
    let takeDelegatedService thread ticket =
        let ok = thread.Ticket = ticket && not thread.Served
        if ok then thread.Served <- true
        ok

// The compositor: the one bound surface, and the frames it was shown.
type DesktopScreen = { Client: int }
let mutable shown = 0
let mutable surface = struct (7, 77, 32, 16) // root, surface, width, height
module RawSurface =
    let childReady (_: int) root sid width height = surface = struct (root, sid, width, height)
    let presentChild client root sid width height (_: int) =
        let ok = childReady client root sid width height
        if ok then shown <- shown + 1
        ok
    let detachChild (_: int) (_: int) = ()
let vgpuImageFits (_: int) (w: int) (h: int) = w > 0 && h > 0
module UmSection =
    let mutable root = kptrNull
    let activeRoot (_: int) = root

// The private word between the host and its pager, which runs submitRender.
let mutable pager : unit -> bool = fun () -> false
/// Set to end the session after the pager's work but before its reply.
let mutable lostReply = false
let umCall () word =
    check (word = 0x60000000L) "unexpected pager word"
    let served = pager ()
    if lostReply then -1L elif served then 0L else 1L
