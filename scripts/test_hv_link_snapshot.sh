#!/usr/bin/env bash
# Run the VM link's production engine over host byte storage: its snapshot copies,
# then the reuse of window frames, with a guest and a host on the same pages.
set -euo pipefail
cd "$(dirname "$0")/.."
gen=$(tools/build/b path protocolgen)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
dotnet "$gen" --out "$work" lib/protocols/Graphics.protocol.fs lib/protocols/EnvWindow.protocol.fs
testfile=$work/test_hv_link_snapshot.fsx
{
printf '#load "%s"\n' "$PWD/lib/protocols/Wire.fs" "$work/Graphics.protocol.g.fs" \
    "$work/EnvWindow.protocol.g.fs" "$PWD/services/virtualization/hv_link_abi.fs"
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
let pristine = Array.zeroCreate<byte> (localBase + page + 5 * (chunk + page))
Random(1).NextBytes pristine
let memory = Array.copy pristine

// The local buffer: extents of (offset, length, address). Pointers to bytes at
// or beyond denied are refused, although bufSpan still reports them.
let handle = 7
let mutable extents : struct (int * int * KPtr)[] = [||]
let mutable sourceBytes = 0
let mutable denied = Int32.MaxValue
let mutable lookups = 0
let mutable copied = 0
let grants = ResizeArray<struct (KPtr * int)>()
let extentIn (layout: struct (int * int * KPtr)[]) offset =
    layout |> Array.tryFind (fun (struct (start, length, _)) -> offset >= start && offset < start + length)
let extentAt offset = extentIn extents offset

// The one buffer the receiving side allocates, in the unused slots 1 and 2 of split.
let imported = 8
let importBase = localBase + page + (chunk + page)
let mutable importBytes = 0
let refs = Array.zeroCreate<int> 9
let layoutOf buffer =
    if buffer = imported && refs.[imported] > 0 then [| struct (0, importBytes, importBase) |]
    else
        check (buffer = handle) "wrong buffer"
        extents
let bufAllocTry (size: int) : int =
    check (refs.[imported] = 0) "second import while the first is alive"
    refs.[imported] <- 1
    importBytes <- size
    imported
let bufAllocFrameTry (size: int) : int = bufAllocTry size
let bufRefs (buffer: int) : int = refs.[buffer]
let bufRetain (buffer: int) : unit = refs.[buffer] <- refs.[buffer] + 1
let bufRelease (buffer: int) : unit =
    check (refs.[buffer] > 0) "buffer released twice"
    refs.[buffer] <- refs.[buffer] - 1
let bufLen (buffer: int) : int =
    check (buffer = handle) "wrong buffer"
    sourceBytes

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
    Array.Copy(memory, src, memory, dst, n)
    copied <- copied + n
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
cat <<'FS'
let contiguous capacity = [| struct (0, capacity, localBase + page) |]
// 2 MiB extents, out of order and with a guard page around each.
let split capacity =
    [| for i in 0 .. (capacity - 1) / chunk ->
        struct (i * chunk, min chunk (capacity - i * chunk), localBase + page + [| 3; 0; 4; 1 |].[i] * (chunk + page)) |]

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
let roundUp size = (size + page - 1) / page * page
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

// The host grants a channel over slot 1, whose payload means nothing to the link.
let grantClient () =
    let struct (_, tx, _) = endpointCreate 1
    let struct (_, _, rx) = endpointCreate 1
    let offer = Wire.create 1L 1 0
    Wire.attachChannel offer (WireIpc.pair<unit> tx rx)
    check (trySend host 1 offer) "channel not granted"
    match tryRecv guest 1 with
    | None -> failwith "grant not received"
    | Some frame ->
        let channel = Wire.channel<unit> frame
        let struct (request, _) = WireIpc.endpoints channel
        { Channel = channel
          Index = guest.Lanes |> Array.findIndex (fun lane -> int64 lane.RequestCtl = endpointSendChannel request) }
let connect () =
    Array.Clear(memory, page, linkPages * page)
    host <- makeWithBulk true frames bulk
    guest <- makeWithBulk false frames bulk
    let first = grantClient ()
    struct (first, grantClient ())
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
// The host imports the record and its complete snapshot, then releases both.
let take (c: Client) request bytes what =
    copied <- 0
    match receiveFrame host c.Index false with
    | None -> failwith (what + ": record not received")
    | Some frame ->
        let sent = Graphics.RequestCodec.encode request
        let words f = [ for i in 0 .. Wire.count f - 1 -> Wire.word f i ]
        check (Wire.abi frame = Wire.abi sent && Wire.id frame = Wire.id sent && Wire.kind frame = Wire.kind sent &&
               words frame = words sent && (Graphics.RequestCodec.tryDecode frame).IsSome) (what + ": request changed")
        copiedExactly bytes (what + ", import")
        Array.blit image 0 shadow importBase bytes
        verify what
        WireIpc.discard frame
        reclaimAll host
        check (refs.[imported] = 0) (what + ": import leaked")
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
FS
} > "$testfile"
dotnet fsi --exec "$testfile"
