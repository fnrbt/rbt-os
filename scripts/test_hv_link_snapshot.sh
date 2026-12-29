#!/usr/bin/env bash
# Run the VM link's production engine over host byte storage: its snapshot copies,
# then the reuse of window frames on either side, with a guest and a host on the
# same pages.
set -euo pipefail
cd "$(dirname "$0")/.."
gen=$(tools/build/b path protocolgen)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
dotnet "$gen" --out "$work" lib/protocols/Graphics.protocol.fs lib/protocols/EnvWindow.protocol.fs \
    lib/protocols/Environment.protocol.fs
testfile=$work/test_hv_link_snapshot.fsx
{
printf '#load "%s"\n' "$PWD/lib/protocols/Wire.fs" "$work/Graphics.protocol.g.fs" \
    "$work/EnvWindow.protocol.g.fs" "$work/Environment.protocol.g.fs" \
    "$PWD/services/virtualization/hv_link_abi.fs"
cat <<'FS'
open System
[<Measure>] type bytes
[<Measure>] type endpointctl
[<Measure>] type sendendpoint
[<Measure>] type recvendpoint
type KPtr = int
type EndpointCtl = int64<endpointctl>
type SendEndpoint = int64<sendendpoint>
type RecvEndpoint = int64<recvendpoint>
let check condition msg = if not condition then failwith msg
let kernelPanic (msg: string) : unit = failwith msg

// One arena: a null page, four lanes, the bulk aperture, then local memory. The
// aperture pages are permuted, so no two logical neighbors are adjacent.
let page = 4096
let chunk = 2 * 1024 * 1024
let linkPages = 4 * HvLinkAbi.lanePages
let frames = Array.init linkPages (fun i -> (1 + (i * 37 + 11) % linkPages) * page)
let bulk = Array.init 4096 (fun i -> (1 + linkPages + (i * 1237 + 5) % 4096) * page)
let localBase = (1 + linkPages + 4096) * page
// Local memory is six 2 MiB slots and a short one, with a guard page around each.
let pristine = Array.zeroCreate<byte> (localBase + page + 6 * (chunk + page) + 16 * page)
Random(1).NextBytes pristine
let memory = Array.copy pristine
let roundUp size = (size + page - 1) / page * page
let scatter (slots: int[]) capacity : struct (int * int * KPtr)[] =
    [| for i in 0 .. (capacity - 1) / chunk ->
        struct (i * chunk, min chunk (capacity - i * chunk), localBase + page + slots.[i] * (chunk + page)) |]

// The local buffer: extents of (offset, length, address). Pointers to bytes at
// or beyond denied are refused, although bufSpan still reports them.
let handle = 7
let mutable extents : struct (int * int * KPtr)[] = [||]
let mutable sourceBytes = 0
let mutable denied = Int32.MaxValue
let mutable lookups = 0
let mutable copied = 0  // all bytes, of which into local memory:
let mutable imports = 0 //   from the aperture
let mutable repairs = 0 //   from other local memory
let grants = ResizeArray<struct (KPtr * int)>()
let extentIn (layout: struct (int * int * KPtr)[]) offset =
    layout |> Array.tryFind (fun (struct (start, length, _)) -> offset >= start && offset < start + length)
let extentAt offset = extentIn extents offset

// The buffers the receiving side allocates: two large ones in the slots which the
// split source leaves unused, and one small.
let largeImports, smallImports = [ 8; 9 ], [ 10 ]
let allImports = largeImports @ smallImports
let importSlots = [| [| 2; 1 |]; [| 5; 4 |]; [| 6 |] |]
let refs = Array.zeroCreate<int> 11
let lengths = Array.zeroCreate<int> 11
let layouts : struct (int * int * KPtr)[][] = Array.create 11 [||]
let idle () = allImports |> List.forall (fun buffer -> refs.[buffer] = 0)
let layoutOf buffer =
    if buffer = handle then extents
    else
        check (List.contains buffer allImports && refs.[buffer] > 0) "wrong or dead buffer"
        layouts.[buffer]
let bufAllocTry (size: int) : int =
    match (if HvLinkAbi.isBulk size then largeImports else smallImports) |> List.tryFind (fun b -> refs.[b] = 0) with
    | None -> failwith "more live imports than credits"
    | Some buffer ->
        refs.[buffer] <- 1
        lengths.[buffer] <- size
        layouts.[buffer] <- scatter importSlots.[buffer - 8] (roundUp size)
        buffer
let bufAllocFrameTry (size: int) : int = bufAllocTry size
let bufRefs (buffer: int) : int = refs.[buffer]
let bufRetain (buffer: int) : unit = refs.[buffer] <- refs.[buffer] + 1
let bufRelease (buffer: int) : unit =
    check (refs.[buffer] > 0) "buffer released twice"
    refs.[buffer] <- refs.[buffer] - 1
let bufCap (buffer: int) : int = layoutOf buffer |> Array.sumBy (fun (struct (_, length, _)) -> length)
let bufLen (buffer: int) : int =
    if buffer = handle then sourceBytes
    else
        check (refs.[buffer] > 0) "length of a dead buffer"
        lengths.[buffer]
let bufSetLen (buffer: int) (size: int) : unit =
    check (buffer <> handle && refs.[buffer] = 1) "length of a held buffer changed"
    lengths.[buffer] <- max 0 (min size (bufCap buffer))

let kptrNull = 0
let kIsNull (p: KPtr) = p = 0
let kAdd (p: KPtr) (off: int<bytes>) : KPtr = p + int off
let bufSpan (buffer: int) (offset: int) : int =
    lookups <- lookups + 1
    match extentIn (layoutOf buffer) offset with
    | Some (struct (start, length, _)) -> start + length - offset
    | None -> 0
let bufAtPtr (buffer: int) (offset: int) (count: int) : KPtr =
    lookups <- lookups + 1
    match extentIn (layoutOf buffer) offset with
    | Some (struct (start, length, address)) when count > 0 && offset + count <= min denied (start + length) ->
        let p = address + offset - start
        grants.Add(struct (p, count))
        p
    | _ -> kptrNull
// Local bytes need a granted pointer; an aperture page maps only itself.
let kCopy (dst: KPtr) (src: KPtr) (size: int<bytes>) =
    let n = int size
    let mapped p =
        if p >= localBase then grants.Exists(fun (struct (start, length)) -> p >= start && p + n <= start + length)
        else p >= page && p / page = (p + n - 1) / page
    check (n > 0 && mapped dst && mapped src) (sprintf "copy of %d bytes touched unavailable memory" n)
    for buffer in allImports do
        if layouts.[buffer] |> Array.exists (fun (struct (_, length, address)) -> dst >= address && dst < address + length) then
            check (refs.[buffer] = 1) "a held or dead import was written"
    Array.Copy(memory, src, memory, dst, n)
    copied <- copied + n
    if dst >= localBase then
        if src >= localBase then repairs <- repairs + n else imports <- imports + n
let kRd32 (p: KPtr) (off: int<bytes>) : int = BitConverter.ToInt32(memory, p + int off)
let kRd64 (p: KPtr) (off: int<bytes>) : int64 = BitConverter.ToInt64(memory, p + int off)
let kWr32 (p: KPtr) (off: int<bytes>) (value: int) : unit = BitConverter.GetBytes(value).CopyTo(memory, p + int off)
let kWr64 (p: KPtr) (off: int<bytes>) (value: int64) : unit = BitConverter.GetBytes(value).CopyTo(memory, p + int off)
let dmaWmb () = ()
let dmaRmb () = ()

// Endpoint pairs with the proc that holds each half. The link runs as linkProc.
type Endpoint =
    { mutable Sender: int; mutable Receiver: int; Queue: System.Collections.Generic.Queue<Wire.Frame> }
let linkProc = 1
let client = 5
let endpoints = ResizeArray<Endpoint>()
let addEndpoint holder =
    endpoints.Add { Sender = holder; Receiver = holder; Queue = System.Collections.Generic.Queue<Wire.Frame>() }
addEndpoint 0 // the null token
// A token is four times the index, plus 1 for the sending and 2 for the receiving half.
let endpointOf (token: int64) = endpoints.[int (token / 4L)]
let ENDPOINT_CLOSED = -2
let endpointCreate (_: int) : struct (EndpointCtl * SendEndpoint * RecvEndpoint) =
    let ctl = int64 endpoints.Count * 4L
    addEndpoint linkProc
    struct (ctl * 1L<endpointctl>, (ctl + 1L) * 1L<sendendpoint>, (ctl + 2L) * 1L<recvendpoint>)
let endpointSendChannel (tx: SendEndpoint) : int64 =
    if (endpointOf (int64 tx)).Sender = linkProc then int64 tx - 1L else 0L
let endpointRecvChannel (rx: RecvEndpoint) : int64 =
    if (endpointOf (int64 rx)).Receiver = linkProc then int64 rx - 2L else 0L
let endpointReceiverForSend (tx: SendEndpoint) : int =
    let e = endpointOf (int64 tx)
    if e.Sender = linkProc then e.Receiver else 0
let endpointSenderForRecv (rx: RecvEndpoint) : int =
    let e = endpointOf (int64 rx)
    if e.Receiver = linkProc then e.Sender else 0
let endpointCloseSend (tx: SendEndpoint) : int =
    (endpointOf (int64 tx)).Sender <- 0
    1
let endpointCloseRecv (rx: RecvEndpoint) : int =
    (endpointOf (int64 rx)).Receiver <- 0
    1
let endpointRevoke (ctl: EndpointCtl) : bool =
    let e = endpointOf (int64 ctl)
    e.Sender <- 0
    e.Receiver <- 0
    true
let endpointTryRecv (rx: RecvEndpoint) : int =
    let e = endpointOf (int64 rx)
    if e.Queue.Count > 0 then 64 elif e.Sender = 0 then ENDPOINT_CLOSED else -1
module WireIpc =
FS
# The real record layout and ownership; only the local queue is a double.
sed -n '/^let share /,/^let trySend /{ /^let trySend /!s/^/    /p; }' lib/protocols/WireIpc.fs
cat <<'FS'
    let trySend (tx: SendEndpoint) (receiver: int) (frame: Wire.Frame) : bool =
        check (receiver = endpointReceiverForSend tx) "frame sent to another proc"
        (endpointOf (int64 tx)).Queue.Enqueue frame
        true
    let receive (rx: RecvEndpoint) (_: int) : Wire.Frame option = Some ((endpointOf (int64 rx)).Queue.Dequeue())
FS
# The whole engine up to the blocking request, which alone needs a clock.
sed -n '/^let private proxyRing /,/^let private request /{ /^let private request /!s/^type private /type /; /^let private request /!p; }' \
    services/virtualization/hv_link_guest.fs
# Then the teardown: close, release and drained.
sed -n '/^let close /,$p' services/virtualization/hv_link_guest.fs
cat <<'FS'
let contiguous capacity = [| struct (0, capacity, localBase + page) |]
// 2 MiB extents, out of order and with a guard page around each.
let split capacity = scatter [| 3; 0; 4; 1 |] capacity

let run succeeds name layout limit size =
    for host in [ true; false ] do
        // Lane 1: guest half at page 32, host half at page 48.
        let link = makeWithBulk host frames bulk
        let lane = link.Lanes.[1]
        check (struct (lane.OwnPage, lane.PeerPage) = (if host then struct (48, 32) else struct (32, 48))) "lane pages"
        for toWindow in [ true; false ] do
            let at msg = sprintf "%s, %d bytes, host %b, toWindow %b: %s" name size host toWindow msg
            extents <- layout
            denied <- limit
            lookups <- 0
            grants.Clear()
            Array.blit pristine 0 memory 0 memory.Length
            let result =
                try copySnapshot link lane handle size toWindow
                with e -> failwith (at e.Message)
            check (result = succeeds) (at (sprintf "returned %b" result))
            // Where each available byte belongs. The host writes the host half.
            let hostHalf = (host = toWindow)
            let pieces =
                [| for offset in 0 .. page .. size - 1 do
                    match extentAt offset with
                    | Some (struct (start, length, address)) ->
                        let count = min (min page (size - offset)) (min limit (start + length) - offset)
                        let i = offset / page
                        let window =
                            if size > 61440 then bulk.[(if hostHalf then 2048 else 0) + i]
                            else frames.[(if hostHalf then 49 else 33) + i]
                        let local = address + offset - start
                        if count > 0 then
                            if toWindow then struct (window, local, count) else struct (local, window, count)
                    | None -> () |]
            // The whole arena is compared, so every other byte is a guard. After a
            // failure, a prefix of the available bytes may have been copied.
            let expected = Array.copy pristine
            for struct (dst, src, count) in pieces do
                if succeeds then Array.blit pristine src expected dst count
                else Array.blit pristine dst memory dst count
            check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(memory), ReadOnlySpan<byte>(expected)))
                (at "wrong bytes or a guard was overwritten")
            // Lookups follow the extents, not the pages. A loose bound on purpose.
            let pages = (size + page - 1) / page
            if succeeds && pages >= 256 then
                check (lookups * 16 <= pages) (at (sprintf "%d buffer lookups for %d pages" lookups pages))

let unlimited = Int32.MaxValue
// Capacity beyond the snapshot must not be copied.
for size in [ 1; page; 5 * page + 123; 61440; 61441; 8 * 1024 * 1024 ] do
    run true "contiguous" (contiguous (roundUp size + page)) unlimited size
for size in [ chunk + page + 7; 1222 * 880 * 4 ] do
    run true "split" (split (roundUp size)) unlimited size

for size in [ 5000; 3 * 1024 * 1024 ] do
    run false "inaccessible" [||] unlimited size
    run false "first pointer denied" (contiguous (roundUp size)) 0 size
run false "truncated" (contiguous (2 * page)) unlimited 20000
run false "truncated" (split (chunk + 2 * page)) unlimited (2 * chunk)
run false "pointer denied within the span" (contiguous (5 * page)) (2 * page) 20000
run false "second extent denied" (split (2 * chunk)) chunk (2 * chunk)
printfn "PASS: snapshot copies both ways on both sides, splits, partial pages, guards, refusals and lookup count"

// ---- window frames
// image is the client's logical frame, and shadow the arena as it must be. The
// source has a 2 MiB extent boundary inside row 431 of the 1216x800 window.
extents <- split (2 * chunk)
denied <- unlimited
let image = Array.zeroCreate<byte> (2 * chunk)
let shadow = Array.copy memory
let mutable width = 1216
let mutable height = 800
let tail = 2048 // bytes behind the base, such as a scene header
let baseBytes () = width * height * 4
let size () = baseBytes () + tail

// Everything outside the link's own pages, so other lanes, both bulk halves, the
// source and the guards around the buffers.
let verify what =
    let from = (1 + linkPages) * page
    let count = memory.Length - from
    check (MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(memory, from, count), ReadOnlySpan<byte>(shadow, from, count)))
        (what + ": wrong bytes or a guard was overwritten")

// Each pixel depends on its place in the rectangle, so a move carries its content.
let fill (struct (l, t, r, b)) color =
    for y in t .. b - 1 do
        for x in l .. r - 1 do
            BitConverter.TryWriteBytes(Span<byte>(image, (y * width + x) * 4, 4), color + (y - t) * width + x - l) |> ignore
let mutable stamp = 0
// Change every byte behind the base, also those beyond the snapshot, and store it.
let load () =
    stamp <- stamp + 1
    for i in baseBytes () .. image.Length - 1 do image.[i] <- byte (i * 7 + stamp)
    for struct (start, length, address) in extents do
        Array.blit image start memory address length
        Array.blit image start shadow address length
// Draw the complete frame, bottom window first.
let draw windows =
    fill (struct (0, 0, width, height)) 0x30000000
    for struct (rect, color) in windows do fill rect color
    load ()
let spot = struct (180, 425, 260, 440) // across the extent boundary
let partial = 80 * 15 * 4 + tail
let touch () =
    fill spot ((stamp + 1) <<< 20)
    load ()

let pack (struct (l, t, r, b)) = int64 l ||| (int64 t <<< 16) ||| (int64 r <<< 32) ||| (int64 b <<< 48)
let area boxes = boxes |> List.sumBy (fun (struct (l, t, r, b)) -> (r - l) * (b - t) * 4)
let payload sid serial (boxes: int64 list) : Graphics.Regions =
    let at i = if i < boxes.Length then boxes.[i] else 0L
    { Sid = sid; Serial = serial; A = at 0; B = at 1; C = at 2; D = at 3; E = at 4; Image = WireIpc.share handle }
let regions sid serial boxes = Graphics.PresentRegions (payload sid serial boxes)
let repair serial boxes = regions 0 serial (List.map pack boxes)

type Client = { Channel: Wire.Channel<unit>; Index: int }
let mutable host = makeWithBulk true frames bulk
let mutable guest = makeWithBulk false frames bulk

// The host grants a channel over slot 1. The payload of a plain offer means nothing
// to the link, so its lane has no role on the host.
let plainOffer (channel: Wire.Channel<unit>) : Wire.Frame =
    let offer = Wire.create 1L 1 0
    Wire.attachChannel offer channel
    offer
let grantClient (offer: Wire.Channel<unit> -> Wire.Frame) =
    let struct (_, tx, _) = endpointCreate 1
    let struct (_, _, rx) = endpointCreate 1
    check (trySend host 1 (offer (WireIpc.pair<unit> tx rx))) "channel not granted"
    match tryRecv guest 1 with
    | None -> failwith "grant not received"
    | Some frame ->
        let channel = Wire.channel<unit> frame
        let struct (request, _) = WireIpc.endpoints channel
        { Channel = channel
          Index = guest.Lanes |> Array.findIndex (fun lane -> int64 lane.RequestCtl = endpointSendChannel request) }
let connectWith offer =
    Array.Clear(memory, page, linkPages * page)
    host <- makeWithBulk true frames bulk
    guest <- makeWithBulk false frames bulk
    let first = grantClient offer
    struct (first, grantClient plainOffer)
let connect () = connectWith plainOffer
let moveSend (c: Client) proc =
    let struct (tx, _) = WireIpc.endpoints c.Channel
    (endpointOf (int64 tx)).Sender <- proc
let moveRecv (c: Client) proc =
    let struct (_, rx) = WireIpc.endpoints c.Channel
    (endpointOf (int64 rx)).Receiver <- proc
let hand c =
    moveSend c client
    moveRecv c client

// Queue one request and let the guest forward it, if it can.
let submit (c: Client) (request: Graphics.Request) bytes =
    let frame = Graphics.RequestCodec.encode request
    if Wire.kind frame = 1 then bufRetain handle
    let struct (tx, _) = WireIpc.endpoints c.Channel
    (endpointOf (int64 tx)).Queue.Enqueue frame
    sourceBytes <- bytes
    lookups <- 0
    copied <- 0
    grants.Clear()
    pump guest |> ignore
let copiedExactly expected what =
    check (copied = expected) (sprintf "%s: copied %d bytes instead of %d" what copied expected)
// The guest's bulk half must now hold the complete image, however little was copied.
let arrived bytes =
    if HvLinkAbi.isBulk bytes then
        for offset in 0 .. page .. bytes - 1 do
            Array.blit image offset shadow bulk.[offset / page] (min page (bytes - offset))
// The host takes one record. The caller owns the frame.
let receive (c: Client) request what =
    copied <- 0
    imports <- 0
    repairs <- 0
    grants.Clear()
    match receiveFrame host c.Index false with
    | None -> failwith (what + ": record not received")
    | Some frame ->
        let sent = Graphics.RequestCodec.encode request
        let words f = [ for i in 0 .. Wire.count f - 1 -> Wire.word f i ]
        check (Wire.abi frame = Wire.abi sent && Wire.id frame = Wire.id sent && Wire.kind frame = Wire.kind sent &&
               words frame = words sent && (Graphics.RequestCodec.tryDecode frame).IsSome) (what + ": request changed")
        frame
// The import must now hold the complete image, and nothing else has changed.
let holds frame bytes what =
    let buffer = WireIpc.handle (Wire.buffer frame)
    check (bufLen buffer = bytes) (sprintf "%s: import has %d bytes instead of %d" what (bufLen buffer) bytes)
    for struct (start, length, address) in layouts.[buffer] do
        Array.blit image start shadow address (max 0 (min length (bytes - start)))
    verify what
// The host imports the record and its complete snapshot, then releases both.
let take c request bytes what =
    let frame = receive c request what
    copiedExactly bytes (what + ", import")
    if Wire.kind frame = 1 then holds frame bytes what else verify what
    WireIpc.discard frame
    reclaimAll host
    check (idle ()) (what + ": import leaked")
let send c request bytes expected what =
    submit c request bytes
    copiedExactly expected what
    check (lookups <= 8) (sprintf "%s: %d buffer lookups" what lookups)
    check (refs.[handle] = 0) (what + ": source reference leaked")
    arrived bytes
    take c request bytes what
// The guest must relay every record of the host, whatever it concludes from it.
let respondFrame (c: Client) frame =
    check (sendFrame host c.Index frame = 1) "response not sent"
    pump guest |> ignore
    let struct (_, rx) = WireIpc.endpoints c.Channel
    let queue = (endpointOf (int64 rx)).Queue
    check (queue.Count = 1) "response not relayed"
    EnvWindow.ResponseCodec.tryDecode (queue.Dequeue())
let respond c response =
    check (respondFrame c (EnvWindow.ResponseCodec.encode response) = Some response) "response changed"
let answer c value = respond c (EnvWindow.Reply value)
let event c = respond c (EnvWindow.Event (12, 1, 2, 0, 0, 0, 0, 0, 0, 0, 0))
let exchange c request bytes expected value what =
    send c request bytes expected what
    answer c value

let openRequest w h =
    let spec : Graphics.OpenWindow = { W = w; H = h; Flags = 0; X = 0; Y = 0; Placement = 0 }
    Graphics.Open spec
let openWindow c w h value = exchange c (openRequest w h) 0 0 value "open"
let prime c = exchange c (repair 1 [ struct (0, 0, width, height) ]) (size ()) (size ()) 1 "whole window"
// Send the same small damage. Either only that is copied, or the complete frame.
let sparse c what =
    touch ()
    exchange c (repair 1 [ spot ]) (size ()) partial 1 what
let full c what =
    touch ()
    exchange c (repair 1 [ spot ]) (size ()) (size ()) 1 what
let ready () =
    let struct (w, o) = connect ()
    bindWindow guest w.Channel
    check (guest.Window.Slot = w.Index + 1) "window lane not found"
    hand w
    hand o
    openWindow w width height 0
    prime w
    struct (w, o)

// Moves, a reveal and a covered window. Each image is drawn from nothing, so the
// damage and the old bulk contents have to add up to it.
let a0, a1, a2 = struct (100, 100, 400, 300), struct (180, 150, 480, 350), struct (300, 350, 600, 550)
let b0, b1 = struct (250, 180, 650, 480), struct (150, 400, 550, 700)
let below rect = struct (rect, 0x10000000)
let above rect = struct (rect, 0x20000000)
draw [ below a0; above b0 ]
let struct (first, _) = connect ()
bindWindow guest first.Channel
hand first
openWindow first width height 0
exchange first (repair 1 [ spot ]) (size ()) (size ()) 1 "first frame"
let step what windows boxes =
    draw windows
    exchange first (repair 1 boxes) (size ()) (area boxes + tail) 1 what
step "overlapping move below a window" [ below a1; above b0 ] [ a0; a1 ]
step "move that reveals" [ below a1; above b1 ] [ b0; b1 ]
step "partly covered move" [ below a2; above b1 ] [ a1; a2 ]
step "raise" [ above b1; below a2 ] [ a2 ]
// Single pixels at both ends, a whole row and two pixels across the boundary, a column.
let edges =
    [ struct (0, 0, 1, 1); struct (1215, 799, 1216, 800); struct (0, 431, 1216, 432)
      struct (191, 431, 193, 432); struct (1000, 10, 1001, 700) ]
for box in edges do fill box ((stamp + 1) <<< 20)
load ()
exchange first (repair 1 edges) (size ()) (area edges + tail) 1 "edges"
// The bytes behind the base are always copied, exactly and without any damage there.
for extra in [ 0; 1; page + 7; tail ] do
    touch ()
    exchange first (repair 1 [ spot ]) (baseBytes () + extra) (partial - tail + extra) 1 (sprintf "%d bytes behind the base" extra)
printfn "PASS: 1216x800+2048 frames, first copy %d bytes, spot repair %d, moves, reveals, edges and tails" (size ()) partial

// Replies. The native words 3 and 4 are the values 1 and 2 here; 3 and 4 are nothing.
let struct (w, o) = ready ()
let sendSpot what =
    touch ()
    send w (repair 1 [ spot ]) (size ()) partial what
for value in [ 1; 2 ] do
    sendSpot "before an accepting reply"
    answer w value
    sparse w (sprintf "after reply %d" value)
for value in [ 0; -1; 3; 4 ] do
    sendSpot "before a refusal"
    answer w value
    full w (sprintf "after reply %d" value)
sendSpot "before a malformed reply"
check ((respondFrame w (Wire.create (EnvWindow.ResponseCodec.abi ^^^ 1L) 1 1)).IsNone) "malformed reply decoded"
full w "after a malformed reply"
sendSpot "before an event"
event w
answer w 1
event w
sparse w "events around the reply"
sendSpot "before a missing reply"
event w
touch ()
send w (repair 1 [ spot ]) (size ()) (size ()) "an event is no reply"
answer w 1
answer w 1
full w "after two late replies"
sparse w "after recovery"
answer w 1
full w "after a duplicate reply"
touch ()
submit w (repair 1 [ spot ]) (size ())
copiedExactly partial "before an early reply"
arrived (size ())
answer w 1
take w (repair 1 [ spot ]) (size ()) "before an early reply"
full w "after a reply to an unread frame"
sparse w "after recovery"
printfn "PASS: accepting, refusing, malformed, missing, late, duplicate and early replies, and events"

// Requests that must be copied in full, and what the same damage costs after them.
let good = pack spot
let present : Graphics.Frame =
    { Sid = 0; Serial = 1; Stride = width * 4; Dx = 180; Dy = 425; Dw = 80; Dh = 15; Image = WireIpc.share handle }
let malformed =
    [ "no box", []
      "no first box", [ 0L; good ]
      "box after the end", [ good; 0L; good ]
      "last box after the end", [ good; 0L; 0L; 0L; good ]
      "empty box", [ good; pack (struct (10, 10, 10, 20)) ]
      "flat box", [ pack (struct (10, 10, 20, 10)) ]
      "inverted box", [ pack (struct (20, 10, 10, 20)) ]
      "too wide", [ good; pack (struct (0, 0, width + 1, 1)) ]
      "too high", [ pack (struct (0, 799, 1, height + 1)) ]
      "largest corners", [ pack (struct (0, 0, 65535, 65535)) ]
      "damage as large as the window", [ pack (struct (0, 0, width, 400)); pack (struct (0, 200, width, 600)) ] ]
let whole = size ()
let refused =
    List.map (fun (what, boxes) -> what, regions 0 1 boxes, whole, partial) malformed @
    [ "other configuration", repair 2 [ spot ], whole, whole
      "negative configuration", repair -1 [ spot ], whole, whole
      "other surface", regions 1 1 [ good ], whole, whole
      "ordinary present", Graphics.Present present, whole, whole
      "shorter than the base", repair 1 [ spot ], baseBytes () - 4, whole
      "small snapshot", repair 1 [ spot ], 5000, whole ]
for what, request, bytes, next in refused do
    prime w
    touch ()
    exchange w request bytes bytes 1 what
    touch ()
    exchange w (repair 1 [ spot ]) whole next 1 ("after " + what)
prime w
for expected in [ whole; partial ] do
    touch ()
    exchange w (repair 2 [ spot ]) whole expected 1 "new configuration"

// Another lane writes the bulk half, also between a frame and its reply.
prime w
for what in [ "other lane"; "other lane again" ] do full o what
full w "after another writer"
sparse w "after recovery"
sendSpot "before another writer"
full o "other lane before the reply"
answer w 1
full w "reply after another writer"
sparse w "after recovery"
// A small snapshot travels in the pages of its own lane.
exchange o (repair 1 [ spot ]) 5000 5000 1 "small snapshot of another lane"
sparse w "after a small snapshot elsewhere"

// While a bulk record is unread, the next frame waits and copies nothing.
for holder, expected in [ w, partial; o, whole ] do
    let request = repair 1 [ spot ]
    touch ()
    submit holder request whole
    copiedExactly expected "before pressure"
    arrived whole
    submit w request whole
    pump guest |> ignore
    copiedExactly 0 "under pressure"
    check (guest.Lanes.[w.Index].ToLane.IsSome && refs.[handle] = 1) "waiting frame lost"
    take holder request whole "before pressure"
    touch ()
    copied <- 0
    grants.Clear()
    pump guest |> ignore
    copiedExactly whole "retry after pressure"
    check (refs.[handle] = 0) "retried frame leaked"
    arrived whole
    take w request whole "retry after pressure"
    answer holder 1
    answer w 1
    prime w
    sparse w "after pressure"

// The second extent fails once the first is copied: 6 rows and 12 pixels of the spot.
touch ()
sourceBytes <- whole
denied <- chunk
copied <- 0
grants.Clear()
check (sendFrame guest w.Index (Graphics.RequestCodec.encode (repair 1 [ spot ])) = HvLinkAbi.errFault) "fault not reported"
copiedExactly ((6 * 80 + 12) * 4) "faulting repair"
denied <- unlimited
full w "after a fault"
sparse w "after recovery"
printfn "PASS: refused damage, configurations, other writers, pressure and faults force complete copies"

// Scene requests: a replacement has child pixels and clips behind the base, a
// placement only clips. Each case starts on the base another request left.
let scenes : (string * (Graphics.Regions -> Graphics.Request) * int) list =
    [ "replacement", (fun q -> Graphics.ReplaceRegions q), 64 * 48 * 4 + 40
      "placement", (fun q -> Graphics.PlaceRegions q), 40 ]
for name, wrap, behind in scenes do
    let request serial = wrap (payload 0 serial [ good ])
    let bytes = baseBytes () + behind
    let small = area [ spot ] + behind
    let encoded = Graphics.RequestCodec.encode (request 7)
    check (Wire.kind encoded = 1 && Graphics.RequestCodec.tryDecode encoded = Some (request 7)) (name + ": codec changed the request")
    let show serial expected value what =
        touch ()
        exchange w (request serial) bytes expected value (name + ", " + what)
    show 1 small 1 "small damage"
    show 1 small 0 "refused"
    show 1 bytes 2 "after a refusal"
    show 1 small 1 "after recovery"
    show 2 bytes 1 "new configuration"
    show 2 small 1 "same configuration"
    // The second frame waits for the first to be read, then has no accepted base.
    touch ()
    submit w (request 2) bytes
    copiedExactly small (name + ", before pressure")
    arrived bytes
    submit w (request 2) bytes
    copiedExactly 0 (name + ", under pressure")
    check (refs.[handle] = 1) (name + ": waiting frame lost")
    take w (request 2) bytes (name + ", before pressure")
    copied <- 0
    grants.Clear()
    pump guest |> ignore
    copiedExactly bytes (name + ", after pressure")
    check (refs.[handle] = 0) (name + ": waiting frame leaked")
    arrived bytes
    take w (request 2) bytes (name + ", after pressure")
    answer w 1
    answer w 1
    exchange w (Graphics.Destroy 0) 0 0 1 "destroy"
    for _ in 1 .. 2 do show 2 bytes 1 "destroyed window"
    openWindow w width height 0
    show 1 bytes 1 "first frame after reset"
    show 1 small 1 "second frame after reset"
sparse w "flat frame after a placement"
printfn "PASS: scene replacements and placements, codec, small damage, refusal, configuration, pressure and reset"

// Without an open window nothing is reused, although every frame is accepted.
let neverReused c what =
    for _ in 1 .. 2 do full c what
exchange w (Graphics.Destroy 0) 0 0 1 "destroy"
neverReused w "destroyed window"
for width, height, value in [ 1216, 800, -1; 1921, 800, 0; 1216, 1081, 0; 0, 800, 0; 100, 100, 0 ] do
    openWindow w width height value
    neverReused w (sprintf "open %dx%d, reply %d" width height value)
let reopen = openRequest width height
submit w reopen 0
answer w 0
take w reopen 0 "open with an early reply"
neverReused w "open with an early reply"
// Another size, then the first again. No base survives an open.
for newWidth, newHeight in [ 1000, 700; 1216, 800 ] do
    width <- newWidth
    height <- newHeight
    draw []
    openWindow w width height 0
    full w "first frame of a new size"
    sparse w "second frame of a new size"

// Only a lane whose two halves are both held here, and still unused, is bound.
let unbound : (string * (Client -> Client -> unit)) list =
    [ "no binding", (fun _ _ -> ())
      "halves of two lanes", (fun w o ->
        let struct (tx, _) = WireIpc.endpoints w.Channel
        let struct (_, rx) = WireIpc.endpoints o.Channel
        bindWindow guest (WireIpc.pair<unit> tx rx))
      "local pair", (fun _ _ ->
        let struct (_, tx, _) = endpointCreate 1
        let struct (_, _, rx) = endpointCreate 1
        bindWindow guest (WireIpc.pair<unit> tx rx))
      "request half moved away", (fun w _ ->
        moveSend w client
        bindWindow guest w.Channel)
      "reply half moved away", (fun w _ ->
        moveRecv w client
        bindWindow guest w.Channel) ]
for what, bindTo in unbound do
    let struct (w, o) = connect ()
    bindTo w o
    check (guest.Window.Slot = 0) (what + ": lane bound")
    for c in [ w; o ] do
        hand c
        openWindow c width height 0
        neverReused c what
for request in [ true; false ] do
    let struct (w, _) = connect ()
    let lane = guest.Lanes.[w.Index]
    (if request then lane.RequestCtl else lane.ReplyCtl) |> endpointRevoke |> ignore
    bindWindow guest w.Channel
    check (guest.Window.Slot = 0) "revoked lane bound"
// A used lane, even if both halves come back.
let struct (used, _) = ready ()
moveSend used linkProc
moveRecv used linkProc
bindWindow guest used.Channel
check (guest.Window.Slot = 0) "used lane bound"
hand used
neverReused used "used lane"
// The host never reuses, even for a pair which leads to one of its unused lanes.
let hostLane = host.Lanes.[used.Index]
let struct (requestCtl, requestTx, _) = endpointCreate 1
let struct (replyCtl, _, replyRx) = endpointCreate 1
hostLane.RequestCtl <- requestCtl
hostLane.ReplyCtl <- replyCtl
hostLane.Pin <- 0
check (hostLane.State = Bridged) "host lane not bridged"
bindWindow host (WireIpc.pair<unit> requestTx replyRx)
check (host.Window.Slot = 0) "host lane bound"

// The role moves to the other lane. Neither client gets pixels of the other.
let struct (old, next) = connect ()
bindWindow guest old.Channel
hand old
openWindow old width height 0
prime old
sparse old "before the role moves"
bindWindow guest next.Channel
check (guest.Window.Slot = next.Index + 1) "role not moved"
hand next
openWindow next width height 0
full next "first frame of the new lane"
sparse next "second frame of the new lane"
neverReused old "lane without the role"
full next "after the old lane"
sparse next "after recovery"
printfn "PASS: window lifetime and sizes, mismatched, moved, revoked and used pairs, host side and role moves"

// ---- retained imports
// The host trusts only the lane it granted with the Window role. Its receiver keeps
// the shown frame until the next one is accepted. The other copy takes only the damage
// and the tail from the aperture. It gets the rest from the shown copy: the whole base
// at first, then what it missed. All expected pixels come from image, never from either.
module Retained =
    type Import =
        | Full   // everything from the aperture
        | Seed   // only the damage and the tail, and at most the whole base repaired
        | Sparse // only the damage and the tail, and at most the previous damage repaired

    let roleOffer id version rights (channel: Wire.Channel<unit>) : Wire.Frame =
        let role : Environment.Role = { Id = id; Version = version; Rights = rights }
        Environment.BootstrapCodec.encode (Environment.Bootstrap.Grant (role, channel))

    // Requests with the bytes behind their base: a scene header, and for a
    // replacement the pixels of the child. Only replaceLarger needs more pages.
    let replace = (fun q -> Graphics.ReplaceRegions q), 2048 + 16 * 16 * 4
    let replaceSmaller = (fun q -> Graphics.ReplaceRegions q), 2048 + 8 * 8 * 4
    let replaceLarger = (fun q -> Graphics.ReplaceRegions q), 2048 + 64 * 48 * 4
    let place = (fun q -> Graphics.PlaceRegions q), 2048
    let flat = (fun q -> Graphics.PresentRegions q), 0

    let dot, farDot = struct (3, 3, 4, 4), struct (900, 690, 901, 691)
    let entropy = Random 2
    let paint boxes =
        for struct (l, t, r, b) in boxes do
            for y in t .. b - 1 do entropy.NextBytes(Span<byte>(image, (y * width + l) * 4, (r - l) * 4))
        load ()
    let offsets boxes =
        [ for struct (l, t, r, b) in boxes do
            for y in t .. b - 1 do
                for x in l .. r - 1 -> (y * width + x) * 4 ]
    // The guest changes a byte of its bulk half behind the link's back, or back again.
    let flip offset =
        let at = bulk.[offset / page] + offset % page
        for arena in [ memory; shadow ] do arena.[at] <- arena.[at] ^^^ 0xFFuy

    let mutable shown : Wire.Frame option = None
    let mutable previous : struct (int * int * int * int) list = [] // damage of the shown frame
    let drop () =
        shown |> Option.iter WireIpc.discard
        shown <- None

    let post c ((wrap: Graphics.Regions -> Graphics.Request), behind) serial boxes =
        paint boxes
        let request = wrap (payload 0 serial (List.map pack boxes))
        let bytes = baseBytes () + behind
        submit c request bytes
        arrived bytes
        struct (request, bytes)

    let import c (struct (request, bytes)) boxes mode what =
        // Unless the import is full, first spoil the previous damage and some other pixels.
        let before =
            if mode = Full then []
            else
                let current = System.Collections.Generic.HashSet<int>(offsets boxes)
                [ 0; baseBytes () / 8 * 4; baseBytes () - 4 ] @ offsets previous
                |> List.distinct |> List.filter (fun offset -> not (current.Contains offset))
        List.iter flip before
        let frame = receive c request what
        let warm = imports = area boxes + bytes - baseBytes ()
        let bounded =
            match mode with
            | Full -> imports = bytes && repairs = 0
            | Seed -> warm && repairs <= baseBytes ()
            | Sparse -> warm && repairs <= area previous
        check bounded (sprintf "%s: %A import took %d bytes from the guest and repaired %d" what mode imports repairs)
        // After any import, the damage and the last byte.
        let after = (bytes - 1) :: [ for struct (l, t, _, _) in boxes -> (t * width + l) * 4 ]
        List.iter flip after
        holds frame bytes what // also compares the shown copy
        List.iter flip (before @ after)
        frame

    let show c shape serial boxes mode what = import c (post c shape serial boxes) boxes mode what
    let commit c frame boxes =
        answer c 1
        drop ()
        shown <- Some frame
        previous <- boxes
        pump host |> ignore // an idle pump must not lose the spare
    let update c shape serial boxes mode what = commit c (show c shape serial boxes mode what) boxes
    let refuse c shape boxes mode value what =
        let frame = show c shape 1 boxes mode what
        answer c value
        WireIpc.discard frame
        pump host |> ignore
        verify (what + ", refused")
    // Only a replacement can start a scene, so placements follow one.
    let sequence c serial modes what =
        modes |> List.iteri (fun i mode ->
            let shape = if i = 0 then replace else place
            update c shape serial [ [| spot; dot; farDot |].[i % 3] ] mode (sprintf "%s, frame %d" what (i + 1)))
    // Whatever was in doubt, one full copy, then one seed.
    let recover c serial what = sequence c serial [ Full; Seed; Sparse ] ("after " + what)

    let command c request value =
        submit c request 0
        WireIpc.discard (receive c request "command")
        answer c value
    let start offer =
        let struct (c, other) = connectWith offer
        bindWindow guest c.Channel
        hand c
        hand other
        command c (openRequest width height) 0
        struct (c, other)
    let teardown what =
        release host
        check (not (drained host)) (what + ": drained while a frame is shown")
        verify (what + ", released")
        drop ()
        check (drained host && idle () && drained host) (what + ": imports leaked")

    let struct (win, other) = start (roleOffer 20 1 1)
    update win replace 1 [ spot ] Full "first import"
    update win place 1 [ dot ] Seed "second import, while the first is shown"
    let pixel = post win place 1 [ farDot ]
    let sent = copied
    copiedExactly (4 + 2048) "one pixel"
    let frame = import win pixel [ farDot ] Sparse "one pixel"
    let imported, repaired = imports, repairs
    commit win frame [ farDot ]
    let steps =
        [ "alternate pixel", place, [ dot ]
          "first pixel again", place, [ farDot ]
          "across a page", place, [ struct (1023, 0, 1026, 1) ]
          "across 2 MiB", place, [ struct (191, 431, 193, 432) ]
          "over the previous damage", place, [ spot ]
          "within the previous damage", place, [ struct (190, 430, 200, 433) ]
          "partly over the previous damage", place, [ struct (195, 431, 205, 436) ]
          "disjoint boxes", place, [ struct (0, 0, 1, 1); struct (1215, 799, 1216, 800); struct (0, 431, 1216, 432)
                                     struct (1000, 10, 1001, 400); struct (500, 500, 516, 516) ]
          "longer tail", replace, [ dot ]
          "shorter tail", replaceSmaller, [ farDot ]
          "header only", place, [ dot ] ]
    for what, shape, boxes in steps do update win shape 1 boxes Sparse what
    // The spare is too small for this child. The placements then take the smaller
    // copy, which still fits, and the larger one, which must get a shorter length.
    update win replaceLarger 1 [ farDot ] Seed "larger child"
    update win place 1 [ dot ] Sparse "placement in the smaller copy"
    update win place 1 [ spot ] Sparse "placement in the larger copy"
    event win
    update win place 1 [ farDot ] Sparse "after an event"
    for box in [ spot; dot; farDot ] do update win flat 1 [ box ] Sparse "flat"
    sequence win 1 [ Sparse; Sparse; Sparse ] "scene after flat"
    printfn "PASS: retained imports, one pixel placed: guest wrote %d bytes, host read %d and repaired %d privately" sent imported repaired

    for value in [ 0; -1 ] do
        refuse win place [ dot ] Sparse value (sprintf "reply %d" value)
        recover win 1 "a refusal"
    refuse win place [ dot; struct (0, 0, width + 1, 1) ] Full 0 "invalid damage"
    recover win 1 "invalid damage"
    answer win 1
    recover win 1 "a duplicate reply"
    WireIpc.discard (show win place 1 [ dot ] Sparse "frame without a reply")
    update win replace 1 [ farDot ] Full "frame before the missing reply"
    answer win 1
    recover win 1 "a late reply"
    recover win 2 "a new configuration"
    recover win 1 "a stale configuration"
    // Another lane takes the spare's credit and the bulk half for a picture of its own.
    // The guest then has to write everything, but the shown copy is still good.
    let picture = Array.copy image
    for what in [ "other lane"; "other lane again" ] do
        let frame = show other replace 1 [ struct (0, 0, width, height) ] Full what
        answer other 1
        WireIpc.discard frame
        pump host |> ignore
    Array.blit picture 0 image 0 image.Length
    let struct (_, bytes) as rewritten = post win place 1 [ dot ]
    copiedExactly bytes "window after another lane"
    commit win (import win rewritten [ dot ] Seed "window after another lane") [ dot ]
    update win place 1 [ farDot ] Sparse "second frame after another lane"

    // Both copies are held, so a third snapshot waits in the ring.
    let next = show win place 1 [ dot ] Sparse "second held frame"
    answer win 1
    let waiting = post win place 1 [ farDot ]
    copied <- 0
    check ((receiveFrame host win.Index false).IsNone && copied = 0) "third import did not wait"
    verify "third import waits"
    drop ()
    shown <- Some next
    previous <- [ dot ]
    commit win (import win waiting [ farDot ] Sparse "resumed import") [ farDot ]
    recover win 2 "pressure"

    for newWidth, newHeight in [ 1000, 700; 1216, 800 ] do
        width <- newWidth
        height <- newHeight
        draw []
        command win (openRequest width height) 0
        recover win 1 "a resize"
    command win (Graphics.Destroy 0) 1
    sequence win 1 [ Full; Full; Full ] "destroyed window"
    command win (openRequest width height) 0
    recover win 1 "a reset"
    printfn "PASS: refusals, doubtful replies, configurations and resizes force one full import; other lanes and pressure none"

    // A failed import closes the lane, but not the frame that is shown.
    post win place 1 [ dot ] |> ignore
    denied <- 0
    check (receiveFrame host win.Index false).IsNone "inaccessible import delivered"
    denied <- unlimited
    verify "failed import"
    teardown "window lane"

    let offers =
        [ "plain offer", plainOffer
          "another role", roleOffer 21 1 1
          "another version", roleOffer 20 2 1
          "other rights", roleOffer 20 1 3 ]
    for what, offer in offers do
        let struct (c, _) = start offer
        sequence c 1 [ Full; Full; Full; Full ] what
        teardown what
    // The guest cannot claim the role with a grant of its own.
    connect () |> ignore
    let struct (_, requestTx, requestRx) = endpointCreate 1
    let struct (_, replyTx, replyRx) = endpointCreate 1
    check (trySend guest 1 (roleOffer 20 1 1 (WireIpc.pair<unit> replyTx requestRx))) "guest grant not sent"
    check (tryRecv host 1).IsSome "guest grant not received"
    let claimed = { Channel = WireIpc.pair<unit> requestTx replyRx; Index = 2 }
    command claimed (openRequest width height) 0
    sequence claimed 1 [ Full; Full; Full; Full ] "role claimed by the guest"
    teardown "role claimed by the guest"
    printfn "PASS: only the host's exact Window grant retains imports, and teardown waits for the shown frame"
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
