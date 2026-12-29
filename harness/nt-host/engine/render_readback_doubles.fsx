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
let memory = Array.zeroCreate<byte> (16 <<< 20)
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
/// A page of stale bytes, never next to the previous one.
let page () : KPtr =
    let p = nextPage
    nextPage <- nextPage + 8192L<kva>
    System.Array.Fill(memory, 0xEEuy, int p, 4096)
    p

let umPageAddressMask = 0x000FFFFFFFFFF000L
let umUserWindowBase = 0x8000000000L<userva>
module NtSparse =
    let contains (va: int64) = va >= 0x8100000000L && va < 0x8300000000L
// One leaf entry per mapped page of each root.
let leaves = System.Collections.Generic.Dictionary<struct (KPtr * int64), KPtr>()
let leafStorage = page ()
let umLeafSlot (root: KPtr) (va: UserVa) : KPtr =
    match leaves.TryGetValue(struct (root, int64 va &&& ~~~4095L)) with
    | true, slot -> slot
    | _ -> kptrNull
let protect root va (flags: int64) =
    let slot = umLeafSlot root (va * 1L<userva>)
    kWr64 slot 0<bytes> ((kRd64 slot 0<bytes> &&& umPageAddressMask) ||| flags)
let mapPage root va flags : KPtr =
    let frame = page ()
    let slot = kAdd leafStorage (leaves.Count * 8<bytes>)
    leaves.[struct (root, va)] <- slot
    kWr64 slot 0<bytes> (int64 frame ||| flags)
    frame

// The serial log.
let wire = System.Text.StringBuilder()
let putS (text: string) = wire.Append(text) |> ignore
let putd (value: int) = wire.Append(value) |> ignore
let putdU (value: int64) = wire.Append(value) |> ignore
let nl () = wire.Append('\n') |> ignore
let selfPid () = 5
let pageTryFreeK (_: KPtr) = true

// Deadlines and timestamps run on a clock, in ms, that only a wait moves.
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
let bufRelease h =
    let b = buf h
    b.Refs <- b.Refs - 1
type FrozenBuf = FrozenBuf of int
let noFrozenBuf = FrozenBuf 0
let bufFreeze h =
    (buf h).Frozen <- true
    FrozenBuf h
let bufFrozenRelease (FrozenBuf h) = if h > 0 then bufRelease h
let bufFrozenLength (FrozenBuf h) = if h > 0 then bufLen h else 0

// A lane's two rings. The worker answers a submission when the pager first waits, which
// takes Delay ms, or at once if Fast. Answer returns the completion's kind and buffer,
// or None to stay silent.
type Lane() =
    member val Fast = false with get, set
    member val Delay = 0L with get, set
    member val Open = true with get, set
    member val Queue = System.Collections.Generic.Queue<struct (int * byte[])>() with get
    member val Reply : struct (int * int * int) option = None with get, set
    member val Answer : byte[] -> struct (int * int) option = (fun _ -> None) with get, set
type SendEndpoint = Lane
type RecvEndpoint = Lane
let NOT_READY = -11
let ENDPOINT_CLOSED = -5
let endpointCloseSend (l: Lane) =
    l.Open <- false
    1
let endpointCloseRecv (l: Lane) =
    match l.Reply with
    | Some (struct (_, _, h)) when h > 0 -> bufRelease h
    | _ -> ()
    l.Reply <- None
    1
let endpointTryRecv4 (_: Lane) = struct (NOT_READY, 0, 0, 0)
/// The worker's turn: answer the oldest submission, if there is one.
let work (l: Lane) =
    l.Reply <-
        if l.Queue.Count = 0 then None
        else
            let struct (serial, commands) = l.Queue.Dequeue()
            l.Answer commands |> Option.map (fun (struct (kind, h)) -> struct (serial, kind, h))
let mutable submitted = 0
let bufFrozenSend4 (l: Lane) tag length (FrozenBuf h) serial =
    check (l.Open && tag = 1 && (buf h).Frozen && length = bufLen h) "malformed request"
    submitted <- submitted + 1
    l.Queue.Enqueue(struct (serial, Array.init length (fun i -> memory.[int (buf h).Pages.[i / 4096] + i % 4096])))
    if l.Fast then work l
    true
let endpointTryRecv (l: Lane) = if Option.isSome l.Reply then 8 else NOT_READY
let endpointReadRecordBuf (l: Lane) body (_: int<bytes>) =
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
let syncUntil (EndpointReadable l) (deadline: Deadline) =
    work l
    clock <- if Option.isNone l.Reply then deadline else clock + l.Delay
    1
let sync event (_: int) = syncUntil event 0L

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
