module NtFileWire

// File call ABI between an NT executive and the file service that owns its volume.
// A call has a 128-byte header with little endian fields, and a payload: Name
// (UTF-16LE) and then Data. Two transports carry it. Production uses the shared
// rings described above Window below. transact replaces a request with its reply in
// one 4 KiB frame, header first, and remains for callers which hold the client. A
// frame reaches only that client's volume, so its Volume must be 0.
//
//   request                              reply
//    0 u32 magic       40 u32 Disposition    0 u32 magic        40 u64 Allocation
//    4 u32 op          44 u32 Options        4 u32 Status       48 u64 Creation
//    8 u64 Handle      48 u32 Attributes     8 u32 Information  56 u64 LastAccess
//   16 u64 Related     52 u32 Flag          12 u32 Attributes   64 u64 LastWrite
//   24 u32 NameBytes   56 u64 Creation      16 u64 Handle       72 u64 Change
//   28 u32 DataBytes   64 u64 LastAccess    24 u64 Id           80 u32 Links
//   32 u32 Access      72 u64 LastWrite     32 u64 Size         84 u32 Pending
//   36 u32 Share       80 u64 Change                            88 u32 NameBytes
//                      88 u64 Offset                            92 u32 DataBytes
//                      96 u32 Length
//
//  100 u32 Volume, an index into the grants: 0 W:, 1 D:, 2 P:, 3 the hives
//
// Used only in the rings:
//  104 u32 Bulk, the payload's offset in the window
//  108 u32 BulkBytes, its capacity in both directions
//  112 u64 Cookie                         112 u64 Cookie, copied from the request
//
// NtFileService defines the operations: 1 to 32, and 40 to 43 for sections. Any other
// is malformed. Op 18 queries volume space. It takes no Handle, and its reply gives the
// total in Size and the free space in Allocation. Op 32 sets the allocation of a file
// to Offset bytes. Ops 3 and 4 move file data, as much as BulkBytes allows, and 42 and
// 43 up to 1 MiB. The request of any other call has at most 64 KiB of payload. A Length
// above what the call can carry is cut to that.
//
// For ops 3, 4, 19, 20 and 30, which take, drop or heed byte range locks, Access is the
// key and Related the id of the process that asks, or 0 if there is none to name. The
// two and the file object behind Handle are the owner of a lock. The executive gets the
// id from its own process object, and keeps it from being reused while such a lock is
// held or waited for. The service only compares it. For ops 24 and 25 Related is a
// ticket, and for the others which use it a handle.
//
// Each call is one request to NtFileService, and at most one transaction. A write is
// committed as a whole or, whatever the error, not at all. A read which meets the end
// of the file is short.
//
// Each Volume is a client of its own at the service. A handle or ticket from one means
// nothing in another, even where all of them are parts of one CowFs volume.

[<Literal>]
let FrameBytes = 4096
[<Literal>]
let HeaderBytes = 128
/// Most that Name and Data can occupy together in a frame.
[<Literal>]
let PayloadBytes = 3968
[<Literal>]
let Magic = 0x3146544Eu

[<Literal>]
let private OpRead = 3u
[<Literal>]
let private OpWrite = 4u
[<Literal>]
let private OpPageIn = 42u
[<Literal>]
let private OpPageOut = 43u

/// Most payload in a request which does not move file data, and most of any Name.
[<Literal>]
let private CallBytes = 65536u

/// Most file data in one paging call. The kernel's own are at most 64 KiB. The service
/// copies what such a write brings, so this keeps one within ServiceHeapBytes.
[<Literal>]
let private PagingBytes = 1048576u

[<Literal>]
let private StatusInvalidParameter = 0xC000000Du
[<Literal>]
let private StatusVolumeDismounted = 0xC000026Eu
[<Literal>]
let private StatusBufferOverflow = 0x80000005u

let private get32 (b: byte[]) (at: int) : uint32 =
    uint32 b.[at] ||| (uint32 b.[at + 1] <<< 8) ||| (uint32 b.[at + 2] <<< 16) ||| (uint32 b.[at + 3] <<< 24)

let private get64 (b: byte[]) (at: int) : uint64 =
    uint64 (get32 b at) ||| (uint64 (get32 b (at + 4)) <<< 32)

let private put32 (b: byte[]) (at: int) (v: uint32) : unit =
    b.[at] <- byte (v &&& 0xFFu)
    b.[at + 1] <- byte ((v >>> 8) &&& 0xFFu)
    b.[at + 2] <- byte ((v >>> 16) &&& 0xFFu)
    b.[at + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private put64 (b: byte[]) (at: int) (v: uint64) : unit =
    put32 b at (uint32 (v &&& 0xFFFFFFFFUL))
    put32 b (at + 4) (uint32 (v >>> 32))

let private clear (b: byte[]) : unit =
    let len = b.Length
    let mutable i = 0
    let limit8 = len - 7
    while i < limit8 do
        b.[i]     <- 0uy
        b.[i + 1] <- 0uy
        b.[i + 2] <- 0uy
        b.[i + 3] <- 0uy
        b.[i + 4] <- 0uy
        b.[i + 5] <- 0uy
        b.[i + 6] <- 0uy
        b.[i + 7] <- 0uy
        i <- i + 8
    while i < len do
        b.[i] <- 0uy
        i <- i + 1

let private slice (b: byte[]) (at: int) (count: int) : byte[] =
    if count <= 0 then [||]
    else
        let part = Array.zeroCreate<byte> count
        Array.blit b at part 0 count
        part

let private place (b: byte[]) (at: int) (part: byte[]) : unit =
    if part.Length > 0 then
        Array.blit part 0 b at part.Length

let private isOperation (op: uint32) : bool = (op >= 1u && op <= 32u) || (op >= 40u && op <= 43u)

/// Most payload that a call with a range of size bytes can have.
let private payloadLimit (op: uint32) (size: uint32) : uint32 =
    if op = OpRead || op = OpWrite then size
    else
        let most = if op = OpPageIn || op = OpPageOut then PagingBytes else CallBytes
        if size < most then size else most

/// Allocates nothing until every length has been checked. The header must be private
/// to the caller. fetch copies a range of the payload, which has limit bytes. A read
/// has no use for any Data, so its Data is checked but stays empty.
let private decode (header: byte[]) (limit: uint32) (fetch: int -> int -> byte[]) : NtFileService.Request option =
    let op = get32 header 4
    let nameBytes = get32 header 24
    let dataBytes = get32 header 28
    let flag = get32 header 52
    let length = get32 header 96
    if get32 header 0 <> Magic || not (isOperation op) then None
    // Subtract instead of adding, so that the sum cannot wrap.
    elif nameBytes > limit || dataBytes > limit - nameBytes || (nameBytes &&& 1u) <> 0u then None
    elif nameBytes > CallBytes then None
    elif flag > 1u || length > 0x7FFFFFFFu then None
    else
        let name = int nameBytes
        let bounded = if length > limit then limit else length
        let request : NtFileService.Request =
            { Op = int op
              Handle = get64 header 8
              Related = get64 header 16
              Name = fetch 0 name
              Access = get32 header 32
              Share = get32 header 36
              Disposition = get32 header 40
              Options = get32 header 44
              Attributes = get32 header 48
              Creation = get64 header 56
              LastAccess = get64 header 64
              LastWrite = get64 header 72
              Change = get64 header 80
              Offset = get64 header 88
              Length = int bounded
              Data = (if op = OpRead || op = OpPageIn then [||] else fetch name (int dataBytes))
              Flag = (flag = 1u) }
        Some request

/// Only the header, into a cleared one. True if the payload fits in limit bytes: the
/// caller must then place it.
let private encode (header: byte[]) (limit: int) (reply: NtFileService.Reply) : bool =
    let name = reply.Name.Length
    let data = reply.Data.Length
    let fits = name <= limit && data <= limit - name
    put32 header 0 Magic
    // The operation has already happened, so an overflow still reports the fixed
    // fields: losing a new Handle would leak it. No payload bytes are delivered.
    put32 header 4 (if fits then reply.Status else StatusBufferOverflow)
    put32 header 8 (if fits then reply.Information else 0u)
    put32 header 12 reply.Attributes
    put64 header 16 reply.Handle
    put64 header 24 reply.Id
    put64 header 32 reply.Size
    put64 header 40 reply.Allocation
    put64 header 48 reply.Creation
    put64 header 56 reply.LastAccess
    put64 header 64 reply.LastWrite
    put64 header 72 reply.Change
    put32 header 80 reply.Links
    put32 header 84 (if reply.Pending then 1u else 0u)
    if fits then
        put32 header 88 (uint32 name)
        put32 header 92 (uint32 data)
    fits

/// Decode header + Name only (leaving Data empty) for zero-copy bulk Read/Write/PageIn/PageOut.
let private decodeMetaOnly (header: byte[]) (limit: uint32) (fetchName: int -> byte[])
                           : (NtFileService.Request * int * int) option =
    let op = get32 header 4
    let nameBytes = get32 header 24
    let dataBytes = get32 header 28
    let flag = get32 header 52
    let length = get32 header 96
    if get32 header 0 <> Magic || not (isOperation op) then None
    elif nameBytes > limit || dataBytes > limit - nameBytes || (nameBytes &&& 1u) <> 0u then None
    elif nameBytes > CallBytes then None
    elif flag > 1u || length > 0x7FFFFFFFu then None
    else
        let name = int nameBytes
        let bounded = if length > limit then limit else length
        let request : NtFileService.Request =
            { Op = int op
              Handle = get64 header 8
              Related = get64 header 16
              Name = fetchName name
              Access = get32 header 32
              Share = get32 header 36
              Disposition = get32 header 40
              Options = get32 header 44
              Attributes = get32 header 48
              Creation = get64 header 56
              LastAccess = get64 header 64
              LastWrite = get64 header 72
              Change = get64 header 80
              Offset = get64 header 88
              Length = int bounded
              Data = [||]
              Flag = (flag = 1u) }
        Some (request, name, int dataBytes)

/// Encode header when data was already placed directly into the destination buffer
/// (zero-copy direct read fast-path).
let private encodeDirect (header: byte[]) (limit: int) (reply: NtFileService.Reply) (directDataBytes: int) : bool =
    let name = reply.Name.Length
    let fits = name <= limit && directDataBytes <= limit - name
    put32 header 0 Magic
    put32 header 4 (if fits then reply.Status else StatusBufferOverflow)
    put32 header 8 (if fits then reply.Information else 0u)
    put32 header 12 reply.Attributes
    put64 header 16 reply.Handle
    put64 header 24 reply.Id
    put64 header 32 reply.Size
    put64 header 40 reply.Allocation
    put64 header 48 reply.Creation
    put64 header 56 reply.LastAccess
    put64 header 64 reply.LastWrite
    put64 header 72 reply.Change
    put32 header 80 reply.Links
    put32 header 84 (if reply.Pending then 1u else 0u)
    if fits then
        put32 header 88 (uint32 name)
        put32 header 92 (uint32 directDataBytes)
    fits

/// Run the request in frame and replace it with the reply. False, leaving frame
/// untouched, only if it is not exactly one page. A malformed request is answered
/// with STATUS_INVALID_PARAMETER and never reaches the volume.
/// Uses zero-copy direct slice dispatch for OpRead/OpWrite/OpPageIn/OpPageOut.
let transact (client: NtFileService.Client) (frame: byte[]) : bool =
    if frame.Length <> FrameBytes then false
    else
        let op = get32 frame 4
        let isDirectRead = op = OpRead || op = OpPageIn
        let isDirectWrite = op = OpWrite || op = OpPageOut
        if get32 frame 100 <> 0u then
            clear frame
            put32 frame 0 Magic
            put32 frame 4 StatusInvalidParameter
        elif isDirectRead then
            let decoded = decodeMetaOnly frame (uint32 PayloadBytes) (fun count -> slice frame HeaderBytes count)
            clear frame
            match decoded with
            | None ->
                put32 frame 0 Magic
                put32 frame 4 StatusInvalidParameter
            | Some (r, _, _) ->
                let reply = NtFileService.dispatchReadInto client r frame HeaderBytes PayloadBytes
                let dataWritten = if reply.Status = 0u then int reply.Information else 0
                encodeDirect frame PayloadBytes reply dataWritten |> ignore
        elif isDirectWrite then
            let decoded = decodeMetaOnly frame (uint32 PayloadBytes) (fun count -> slice frame HeaderBytes count)
            match decoded with
            | None ->
                clear frame
                put32 frame 0 Magic
                put32 frame 4 StatusInvalidParameter
            | Some (r, nameLen, dataLen) ->
                let reply = NtFileService.dispatchWriteFrom client r frame (HeaderBytes + nameLen) dataLen
                clear frame
                encode frame PayloadBytes reply |> ignore
        else
            let request =
                decode frame (uint32 PayloadBytes) (fun at count -> slice frame (HeaderBytes + at) count)
            clear frame
            match request with
            | None ->
                put32 frame 0 Magic
                put32 frame 4 StatusInvalidParameter
            | Some r ->
                let reply = NtFileService.dispatch client r
                if encode frame PayloadBytes reply then
                    place frame HeaderBytes reply.Name
                    place frame (HeaderBytes + reply.Name.Length) reply.Data
        true

// ---- rings ------------------------------------------------------------------
// One window of memory for all the volumes of a guest, shared with the service.
//
//      0 u32 magic, u32 version, u32 entries, u32 bulk start, u32 window bytes
//     64 u32 SubmitTail    (guest)     192 u32 CompleteTail  (service)
//    128 u32 SubmitHead    (service)   256 u32 CompleteHead  (guest)
//   4096 submission ring: 32 request headers
//   8192 completion ring: 32 reply headers
//  12288 bulk area, to the end of the window
//
// Each ring has one producer and one consumer. Indices count up and wrap at 2^32,
// and an entry's slot is its index modulo 32. The guest gives each call a range of
// the bulk area, for the payload of its request and then of its reply. Until it has
// consumed the completion, which it knows by the Cookie, the call is in flight: it
// must not reuse the range, nor have more than 32 such calls.
//
// Version 1 had the same layout, but split large transfers into several transactions,
// and a write could then succeed in part. So each side refuses a window of the other's
// version.
//
// The guest can write any of this at any time. So the service never relies on what
// it wrote there, and checks a private copy of every header it reads. A bad call is
// answered with STATUS_INVALID_PARAMETER. Impossible indices end the service.

[<Literal>]
let WindowMagic = 0x3252544Eu
[<Literal>]
let WindowVersion = 2u
[<Literal>]
let RingEntries = 32
[<Literal>]
let BulkStart = 12288
/// Most file data in one call, and so in one transaction and one managed array.
[<Literal>]
let MaxTransferBytes = 2097152
/// Even the least window can move 64 KiB in one call.
[<Literal>]
let MinWindowBytes = 131072
/// BulkStart + MaxTransferBytes: room for one call of the largest size, and no more. A
/// window of any other size is a power of two, up to MaxTransferBytes. The guest must
/// refuse a transfer for which such a window has no room.
[<Literal>]
let MaxWindowBytes = 2109440

let private windowSized (bytes: int) : bool =
    bytes = MaxWindowBytes ||
    (bytes >= MinWindowBytes && bytes <= MaxTransferBytes && (bytes &&& (bytes - 1)) = 0)

/// What serving a window can add to the live heap of the process that owns the volumes:
/// the data of the largest write, the copy which its transaction keeps until it is
/// committed, and 512 KiB for the records of both. A heap must have this much to spare
/// in each of its two semispaces, because one that cannot grow is fatal.
[<Literal>]
let ServiceHeapBytes = 4718592

[<Literal>]
let private SubmitTailAt = 64
[<Literal>]
let private SubmitHeadAt = 128
[<Literal>]
let private CompleteTailAt = 192
[<Literal>]
let private CompleteHeadAt = 256
[<Literal>]
let private SubmitRingAt = 4096
[<Literal>]
let private CompleteRingAt = 8192

/// Most volumes behind one window: W, D, P and the hives.
[<Literal>]
let MaxVolumes = 4

[<Literal>]
let private FileRights = 0x001F01FFu
/// FileRights without FILE_EXECUTE, 0x20.
[<Literal>]
let private DataRights = 0x001F01DFu

/// Revoke while the grants' live still holds, or delete-on-close files would survive.
let revokeVolumes (clients: NtFileService.Client[]) : unit =
    for i = 0 to clients.Length - 1 do NtFileService.revoke clients.[i]

/// One client for each root, in the order of Request.Volume. Only the first, W, can
/// get FILE_EXECUTE, and only if asked. All of them or, after a rollback, none.
let grantVolumes (allowWExecute: bool) (volumes: (NtFileService.Volume * byte[])[])
                 (holder: uint64) (generation: uint64) (live: unit -> bool) : NtFileService.Client[] option =
    let clients = ResizeArray<NtFileService.Client> ()
    let mutable ok = volumes.Length > 0 && volumes.Length <= MaxVolumes
    let mutable i = 0
    while ok && i < volumes.Length do
        let (volume, root) = volumes.[i]
        let result =
            if i = 0 && allowWExecute then NtFileService.grant volume holder generation live root FileRights
            else NtFileService.grantTraversable volume holder generation live root DataRights
        match result with
        | Ok client ->
            clients.Add client
            i <- i + 1
        | Error _ -> ok <- false
    let granted = Array.init clients.Count (fun n -> clients.[n])
    if ok then Some granted
    else
        revokeVolumes granted
        None

/// Access to one window, by byte offset. Callers check all bounds first.
[<NoEquality; NoComparison>]
type Window =
    { Bytes: int
      Load: int -> uint32
      /// Every earlier store becomes visible before this one.
      Publish: int -> uint32 -> unit
      /// A private copy of a range: offset, then count.
      Fetch: int -> int -> byte[]
      Store: int -> byte[] -> unit }

/// The service's own indices. Their copies in the window only inform the guest.
type Cursor = { mutable Submitted: uint32; mutable Completed: uint32 }

let newCursor () : Cursor = { Submitted = 0u; Completed = 0u }

let private distance (later: uint32) (earlier: uint32) : int64 =
    (int64 later - int64 earlier) &&& 0xFFFFFFFFL

let private following (index: uint32) : uint32 =
    uint32 ((int64 index + 1L) &&& 0xFFFFFFFFL)

let private entryAt (ring: int) (index: uint32) : int =
    ring + int (index &&& uint32 (RingEntries - 1)) * HeaderBytes

/// Serve one request header, already copied out of the ring, into a cleared reply
/// header. Returns how much of the bulk budget the call used.
let private complete (w: Window) (clients: NtFileService.Client[]) (live: unit -> bool)
                     (request: byte[]) (reply: byte[]) (budget: uint32) : uint32 =
    let op = get32 request 4
    let volume = get32 request 100
    let bulk = get32 request 104
    let size = get32 request 108
    let limit = uint32 w.Bytes
    let placed = size <= budget && bulk >= uint32 BulkStart && bulk <= limit && size <= limit - bulk
    let decoded =
        if not placed || volume >= uint32 clients.Length then None
        else decode request (payloadLimit op size) (fun at count -> w.Fetch (int bulk + at) count)
    match decoded with
    | None ->
        put32 reply 0 Magic
        put32 reply 4 StatusInvalidParameter
    // The copy may have taken a while. dispatch asks again whether the grant is alive.
    | Some _ when not (live ()) ->
        put32 reply 0 Magic
        put32 reply 4 StatusVolumeDismounted
    | Some r ->
        // Handles are looked up only among this client's own. From here on the reply
        // stands, even if the service ends before it is published.
        let result = NtFileService.dispatch clients.[int volume] r
        if encode reply (int size) result then
            w.Store (int bulk) result.Name
            w.Store (int bulk + result.Name.Length) result.Data
    put64 reply 112 (get64 request 112)
    if placed then size else 0u

/// Serve, in order, every call submitted before this began. False if the indices are
/// impossible, or once live is false: the window must then not be served again.
/// clients is indexed by Request.Volume, as from grantVolumes.
let serve (w: Window) (cursor: Cursor) (clients: NtFileService.Client[]) (live: unit -> bool) : bool =
    let count = distance (w.Load SubmitTailAt) cursor.Submitted
    // Completions which the guest has not consumed are still in flight too.
    let unread = distance cursor.Completed (w.Load CompleteHeadAt)
    if count > int64 RingEntries || unread > int64 RingEntries - count then false
    else
        // The ranges of calls in flight are disjoint, so together they fit in the bulk
        // area. This limits the work of a guest which breaks that rule.
        let mutable budget = uint32 (w.Bytes - BulkStart)
        let mutable left = int count
        let mutable ok = live ()
        let reply = Array.zeroCreate<byte> HeaderBytes
        while ok && left > 0 do
            let request = w.Fetch (entryAt SubmitRingAt cursor.Submitted) HeaderBytes
            cursor.Submitted <- following cursor.Submitted
            w.Publish SubmitHeadAt cursor.Submitted
            clear reply
            budget <- budget - complete w clients live request reply budget
            w.Store (entryAt CompleteRingAt cursor.Completed) reply
            cursor.Completed <- following cursor.Completed
            w.Publish CompleteTailAt cursor.Completed
            left <- left - 1
            ok <- live ()
        ok

/// Zero-copy direct shared-buffer window (no intermediate Fetch/Store byte[] copies
/// for bulk OpRead / OpWrite / OpPageIn / OpPageOut transfers).
[<NoEquality; NoComparison>]
type DirectWindow =
    { Buffer: byte[]
      Bytes: int
      mutable IntermediateFetchCount: int64
      mutable DirectBulkOps: int64
      mutable DirectBulkBytes: int64 }

let directWindowOverBytes (mem: byte[]) : DirectWindow =
    { Buffer = mem
      Bytes = mem.Length
      IntermediateFetchCount = 0L
      DirectBulkOps = 0L
      DirectBulkBytes = 0L }

let private completeDirect (dw: DirectWindow) (clients: NtFileService.Client[]) (live: unit -> bool)
                           (request: byte[]) (reply: byte[]) (budget: uint32) : uint32 =
    let op = get32 request 4
    let volume = get32 request 100
    let bulk = get32 request 104
    let size = get32 request 108
    let limit = uint32 dw.Bytes
    let placed = size <= budget && bulk >= uint32 BulkStart && bulk <= limit && size <= limit - bulk
    let isDirectRead = op = OpRead || op = OpPageIn
    let isDirectWrite = op = OpWrite || op = OpPageOut
    if not placed || volume >= uint32 clients.Length then
        put32 reply 0 Magic
        put32 reply 4 StatusInvalidParameter
    elif isDirectRead then
        match decodeMetaOnly request (payloadLimit op size) (fun count -> slice dw.Buffer (int bulk) count) with
        | None ->
            put32 reply 0 Magic
            put32 reply 4 StatusInvalidParameter
        | Some _ when not (live ()) ->
            put32 reply 0 Magic
            put32 reply 4 StatusVolumeDismounted
        | Some (r, _, _) ->
            let result = NtFileService.dispatchReadInto clients.[int volume] r dw.Buffer (int bulk) (int size)
            let dataWritten = if result.Status = 0u then int result.Information else 0
            encodeDirect reply (int size) result dataWritten |> ignore
            if result.Status = 0u then
                dw.DirectBulkOps <- dw.DirectBulkOps + 1L
                dw.DirectBulkBytes <- dw.DirectBulkBytes + int64 dataWritten
    elif isDirectWrite then
        match decodeMetaOnly request (payloadLimit op size) (fun count -> slice dw.Buffer (int bulk) count) with
        | None ->
            put32 reply 0 Magic
            put32 reply 4 StatusInvalidParameter
        | Some _ when not (live ()) ->
            put32 reply 0 Magic
            put32 reply 4 StatusVolumeDismounted
        | Some (r, nameLen, dataLen) ->
            let result = NtFileService.dispatchWriteFrom clients.[int volume] r dw.Buffer (int bulk + nameLen) dataLen
            encode reply (int size) result |> ignore
            if result.Status = 0u then
                dw.DirectBulkOps <- dw.DirectBulkOps + 1L
                dw.DirectBulkBytes <- dw.DirectBulkBytes + int64 result.Information
    else
        let decoded = decode request (payloadLimit op size) (fun at count ->
            if count > 0 then dw.IntermediateFetchCount <- dw.IntermediateFetchCount + 1L
            slice dw.Buffer (int bulk + at) count)
        match decoded with
        | None ->
            put32 reply 0 Magic
            put32 reply 4 StatusInvalidParameter
        | Some _ when not (live ()) ->
            put32 reply 0 Magic
            put32 reply 4 StatusVolumeDismounted
        | Some r ->
            let result = NtFileService.dispatch clients.[int volume] r
            if encode reply (int size) result then
                place dw.Buffer (int bulk) result.Name
                place dw.Buffer (int bulk + result.Name.Length) result.Data
    put64 reply 112 (get64 request 112)
    if placed then size else 0u

/// Serve every submitted call on a DirectWindow using zero-copy bulk slices for
/// OpRead/OpWrite/OpPageIn/OpPageOut (0 intermediate payload byte[] allocations).
let serveDirect (dw: DirectWindow) (cursor: Cursor) (clients: NtFileService.Client[]) (live: unit -> bool) : bool =
    let count = distance (get32 dw.Buffer SubmitTailAt) cursor.Submitted
    let unread = distance cursor.Completed (get32 dw.Buffer CompleteHeadAt)
    if count > int64 RingEntries || unread > int64 RingEntries - count then false
    else
        let mutable budget = uint32 (dw.Bytes - BulkStart)
        let mutable left = int count
        let mutable ok = live ()
        let reqHdr = Array.zeroCreate<byte> HeaderBytes
        let repHdr = Array.zeroCreate<byte> HeaderBytes
        while ok && left > 0 do
            Array.blit dw.Buffer (entryAt SubmitRingAt cursor.Submitted) reqHdr 0 HeaderBytes
            cursor.Submitted <- following cursor.Submitted
            put32 dw.Buffer SubmitHeadAt cursor.Submitted
            clear repHdr
            budget <- budget - completeDirect dw clients live reqHdr repHdr budget
            Array.blit repHdr 0 dw.Buffer (entryAt CompleteRingAt cursor.Completed) HeaderBytes
            cursor.Completed <- following cursor.Completed
            put32 dw.Buffer CompleteTailAt cursor.Completed
            left <- left - 1
            ok <- live ()
        ok

#if !HOST_TEST
// ---- transport --------------------------------------------------------------
// A direct desktop owns its volumes, and its port serves the rings in the caller of
// doorbell: see localPort. No message is sent, so it cannot wait for itself.
//
// Otherwise the volume owner's event loop serves, as in HvBlock's delegated disks. The
// volumes never leave the binding process; the worker holds only an endpoint pair.
// The worker allocates the window, one contiguous buffer, maps it into its guest and
// shares it once with the service. No file data passes through the worker. The
// worker, its guest's host and the service each hold a reference to the window.
//
// The endpoints carry only control, one request at a time:
//   [1, 0, 0, 0]        serve the submission ring
//   [2, bytes, 0, buf]  once, before any other: buf grants the window
// The answer is one word, 0. A refusal ends the service instead.

[<Literal>]
let private RingHeader = 1
[<Literal>]
let private WindowHeader = 2

type private KernelWindow = { KStart: KPtr; KBytes: int }

type Service = private {
    SvcVolumes: (NtFileService.Volume * byte[])[]
    SvcWExecute: bool
    SvcOwnerLive: unit -> bool
    SvcCleanup: unit -> unit // closes the volumes; run once, by retire
    SvcRequests: RecvEndpoint
    SvcReplies: SendEndpoint
    SvcRequestCtl: EndpointCtl
    SvcReplyCtl: EndpointCtl
    SvcCursor: Cursor
    mutable SvcBuffer: int // this process's reference to the window, 0 until granted
    mutable SvcWindow: KernelWindow option
    mutable SvcHolder: int // serial of the only worker served, 0 until moved
    mutable SvcClients: NtFileService.Client[] // by volume; empty until moved
    mutable SvcLive: bool // accepting requests; false from unbind on
    mutable SvcClientLive: bool // the clients' grants; true until all are revoked
    mutable SvcBusy: bool // the volume is running, perhaps in a nested event loop
    mutable SvcOmitted: bool // a wait was built without the event while busy
    mutable SvcRetired: bool
}

/// Kept by the binding process, and good for one move.
type Grant = private {
    GrantService: Service
    GrantRequests: SendEndpoint
    GrantReplies: RecvEndpoint
    mutable GrantUsed: bool
}

type private PortEnds = { PortRequests: SendEndpoint; PortReplies: RecvEndpoint }

type private Latch = { mutable Held: bool }

/// Volumes served by the process that uses them.
type private LocalFiles = {
    LocalClients: NtFileService.Client[]
    LocalHolder: int // serial of the only process that may use this
    LocalLease: EndpointCtl // never sent on: its ticket is the generation
    LocalGrant: Latch // what the clients call live; held until all are revoked
    LocalCursor: Cursor
    mutable LocalWindow: KernelWindow option
    mutable LocalOpened: bool // one window ever, as the cursor belongs to it
    mutable LocalServing: bool
    mutable LocalBusy: bool
    mutable LocalRetired: bool
}

/// Usable only by the worker it was moved to, or by the process localPort ran in.
type Port =
    private
    | Remote of PortEnds
    | Local of LocalFiles

// SvcLive last: the owner's callback may itself unbind.
let private current (service: Service) : bool = service.SvcOwnerLive () && service.SvcLive

let private revokePair (first: EndpointCtl) (second: EndpointCtl) : unit =
    if first <> 0L<endpointctl> then endpointRevoke first |> ignore
    if second <> 0L<endpointctl> then endpointRevoke second |> ignore

// The clients and the window may be in use further up this stack, so whoever clears
// SvcBusy must come back here. The endpoints are already fenced. The grants must still
// be live while the clients are revoked, or their delete-on-close files would survive,
// and the volumes can close only after that. SvcRetired is set first: revoking does
// I/O, and a nested event loop may unbind again.
let private retire (service: Service) : unit =
    if not service.SvcLive && not service.SvcBusy && not service.SvcRetired then
        service.SvcRetired <- true
        service.SvcWindow <- None
        if service.SvcBuffer <> 0 then
            bufRelease service.SvcBuffer
            service.SvcBuffer <- 0
        let clients = service.SvcClients
        service.SvcClients <- [||]
        revokeVolumes clients
        service.SvcClientLive <- false
        service.SvcCleanup ()
        putS "[NT-FILES] revoked\n"

/// Serve volumes to one worker for as long as live holds. Each has the root to grant,
/// and its index is the guest's Volume. allowWExecute lets files of the first, W, be
/// opened for execution; no others ever are. Each bind has fresh endpoints, with
/// nothing queued on them, so the grant can be moved. On Some the service owns cleanup,
/// and runs it exactly once, when it retires. On None the caller still owns it, and it
/// has not run.
let bindVolumesWithExec (allowWExecute: bool) (volumes: (NtFileService.Volume * byte[])[])
                        (live: unit -> bool) (cleanup: unit -> unit) : (Service * Grant) option =
    if volumes.Length < 1 || volumes.Length > MaxVolumes || not (live ()) then None
    else
        // One four-word request and one reply word fit at a time.
        let struct (requestCtl, requestTx, requestRx) = endpointCreate 8
        let struct (replyCtl, replyTx, replyRx) = endpointCreate 2
        if requestCtl = 0L<endpointctl> || replyCtl = 0L<endpointctl> then
            revokePair requestCtl replyCtl
            None
        else
            let service : Service =
                { SvcVolumes = volumes; SvcWExecute = allowWExecute
                  SvcOwnerLive = live; SvcCleanup = cleanup
                  SvcRequests = requestRx; SvcReplies = replyTx
                  SvcRequestCtl = requestCtl; SvcReplyCtl = replyCtl
                  SvcCursor = newCursor (); SvcBuffer = 0; SvcWindow = None
                  SvcHolder = 0; SvcClients = [||]
                  SvcLive = true; SvcClientLive = true
                  SvcBusy = false; SvcOmitted = false; SvcRetired = false }
            let grant : Grant =
                { GrantService = service; GrantRequests = requestTx; GrantReplies = replyRx; GrantUsed = false }
            Some (service, grant)

/// bindVolumesWithExec, with execution denied everywhere.
let bindVolumes (volumes: (NtFileService.Volume * byte[])[]) (live: unit -> bool) (cleanup: unit -> unit)
    : (Service * Grant) option =
    bindVolumesWithExec false volumes live cleanup

/// Revoke both endpoints, then every client, then close the volumes. A waiting worker
/// sees EOF. Call this while the owner is still live. Harmless when repeated, and
/// safe from inside a file call: all but the endpoints then waits for that call.
let unbind (service: Service) : unit =
    if service.SvcLive then
        service.SvcLive <- false
        // This process outlives the service, so a queued request must not leave its
        // window grant pending here. The endpoint holds at most one request.
        let sender = endpointSenderForRecv service.SvcRequests
        let struct (header, _, _, buf) = endpointTryRecv4 service.SvcRequests
        if header >= 0 && buf <> 0 && bufTakeFrom buf sender = 1 then bufRelease buf
        revokePair service.SvcRequestCtl service.SvcReplyCtl
    retire service

// Open the volumes to the worker that now holds both client ends.
let private admit (service: Service) (holder: int) : bool =
    // Endpoint tickets are never reused, so neither is this generation.
    let generation = uint64 (int64 service.SvcRequestCtl)
    // Not SvcLive: a call in progress and the final revoke both outlast unbind.
    let live () = service.SvcOwnerLive () && service.SvcClientLive
    service.SvcBusy <- true
    let admitted =
        match grantVolumes service.SvcWExecute service.SvcVolumes (uint64 holder) generation live with
        | Some clients ->
            service.SvcHolder <- holder
            service.SvcClients <- clients
            true
        | None -> false
    service.SvcBusy <- false
    admitted && service.SvcLive

/// Bind the grant to a worker, while wiring its spawn. Works once. Half the pair
/// may have moved when this fails, so a failure also ends the service.
let move (grant: Grant) (child: ProcIdentity) : Port option =
    let service = grant.GrantService
    if grant.GrantUsed || not (current service) then None
    else
        grant.GrantUsed <- true
        let tx = endpointMoveSend grant.GrantRequests child false
        let rx = endpointMoveRecv grant.GrantReplies child false
        // Name the holder from the endpoints themselves, not from the argument.
        let holder = endpointSenderForRecv service.SvcRequests
        let bound =
            tx <> 0L<sendendpoint> && rx <> 0L<recvendpoint> && holder > 0 &&
            holder = int (int64 child >>> 32) &&
            endpointReceiverForSend service.SvcReplies = holder
        if bound && admit service holder then Some (Remote { PortRequests = tx; PortReplies = rx })
        else
            unbind service
            None

let private copyFromKPtr (src: KPtr) (dst: byte[]) (dstOff: int) (count: int) : unit =
    let mutable i = 0
    let n8 = count &&& ~~~7
    while i < n8 do
        let w = kRd64 src (i * 1<bytes>)
        dst.[dstOff + i]     <- byte (w &&& 0xFFL)
        dst.[dstOff + i + 1] <- byte ((w >>> 8) &&& 0xFFL)
        dst.[dstOff + i + 2] <- byte ((w >>> 16) &&& 0xFFL)
        dst.[dstOff + i + 3] <- byte ((w >>> 24) &&& 0xFFL)
        dst.[dstOff + i + 4] <- byte ((w >>> 32) &&& 0xFFL)
        dst.[dstOff + i + 5] <- byte ((w >>> 40) &&& 0xFFL)
        dst.[dstOff + i + 6] <- byte ((w >>> 48) &&& 0xFFL)
        dst.[dstOff + i + 7] <- byte ((w >>> 56) &&& 0xFFL)
        i <- i + 8
    while i < count do
        dst.[dstOff + i] <- byte (kRd8 src (i * 1<bytes>))
        i <- i + 1

let private fetchKPtrBytes (start: KPtr) (at: int) (count: int) : byte[] =
    if count <= 0 then [||]
    else
        let out = Array.zeroCreate<byte> count
        copyFromKPtr (kAdd start (at * 1<bytes>)) out 0 count
        out

/// Serve one kernel ring call directly over the contiguous shared KPtr window:
/// OpRead/OpPageIn write cached pages straight into the shared window KPtr and
/// OpWrite/OpPageOut stream 4056-byte extents directly from KPtr (0 2 MiB heap copy).
let private completeKernel (kw: KernelWindow) (clients: NtFileService.Client[]) (live: unit -> bool)
                           (request: byte[]) (reply: byte[]) (budget: uint32) : uint32 =
    let op = get32 request 4
    let volume = get32 request 100
    let bulk = get32 request 104
    let size = get32 request 108
    let limit = uint32 kw.KBytes
    let placed = size <= budget && bulk >= uint32 BulkStart && bulk <= limit && size <= limit - bulk
    let isDirectRead = op = OpRead || op = OpPageIn
    let isDirectWrite = op = OpWrite || op = OpPageOut
    if not placed || volume >= uint32 clients.Length then
        put32 reply 0 Magic
        put32 reply 4 StatusInvalidParameter
    elif isDirectRead then
        match decodeMetaOnly request (payloadLimit op size) (fun count -> fetchKPtrBytes kw.KStart (int bulk) count) with
        | None ->
            put32 reply 0 Magic
            put32 reply 4 StatusInvalidParameter
        | Some _ when not (live ()) ->
            put32 reply 0 Magic
            put32 reply 4 StatusVolumeDismounted
        | Some (r, _, _) ->
            let dst = kAdd kw.KStart (int bulk * 1<bytes>)
            let result = NtFileService.dispatchReadIntoKPtr clients.[int volume] r dst (int size)
            let dataWritten = if result.Status = 0u then int result.Information else 0
            encodeDirect reply (int size) result dataWritten |> ignore
    elif isDirectWrite then
        match decodeMetaOnly request (payloadLimit op size) (fun count -> fetchKPtrBytes kw.KStart (int bulk) count) with
        | None ->
            put32 reply 0 Magic
            put32 reply 4 StatusInvalidParameter
        | Some _ when not (live ()) ->
            put32 reply 0 Magic
            put32 reply 4 StatusVolumeDismounted
        | Some (r, nameLen, dataLen) ->
            let src = kAdd kw.KStart ((int bulk + nameLen) * 1<bytes>)
            let result = NtFileService.dispatchWriteFromKPtr clients.[int volume] r src dataLen
            encode reply (int size) result |> ignore
    else
        let decoded = decode request (payloadLimit op size) (fun at count -> fetchKPtrBytes kw.KStart (int bulk + at) count)
        match decoded with
        | None ->
            put32 reply 0 Magic
            put32 reply 4 StatusInvalidParameter
        | Some _ when not (live ()) ->
            put32 reply 0 Magic
            put32 reply 4 StatusVolumeDismounted
        | Some r ->
            let result = NtFileService.dispatch clients.[int volume] r
            if encode reply (int size) result then
                if result.Name.Length > 0 then
                    kCopyArrayBytes (kAdd kw.KStart (int bulk * 1<bytes>)) result.Name 0 result.Name.Length
                if result.Data.Length > 0 then
                    kCopyArrayBytes (kAdd kw.KStart ((int bulk + result.Name.Length) * 1<bytes>)) result.Data 0 result.Data.Length
    put64 reply 112 (get64 request 112)
    if placed then size else 0u

let private serveKernel (kw: KernelWindow) (cursor: Cursor) (clients: NtFileService.Client[]) (live: unit -> bool) : bool =
    let load at = uint32 (kRd32 kw.KStart (at * 1<bytes>))
    let publish at value =
        cpuMfence ()
        kWr32 kw.KStart (at * 1<bytes>) (int value)
    let count = distance (load SubmitTailAt) cursor.Submitted
    let unread = distance cursor.Completed (load CompleteHeadAt)
    if count > int64 RingEntries || unread > int64 RingEntries - count then false
    else
        let mutable budget = uint32 (kw.KBytes - BulkStart)
        let mutable left = int count
        let mutable ok = live ()
        let reqHdr = Array.zeroCreate<byte> HeaderBytes
        let repHdr = Array.zeroCreate<byte> HeaderBytes
        while ok && left > 0 do
            copyFromKPtr (kAdd kw.KStart (entryAt SubmitRingAt cursor.Submitted * 1<bytes>)) reqHdr 0 HeaderBytes
            cursor.Submitted <- following cursor.Submitted
            publish SubmitHeadAt cursor.Submitted
            clear repHdr
            budget <- budget - completeKernel kw clients live reqHdr repHdr budget
            kCopyArrayBytes (kAdd kw.KStart (entryAt CompleteRingAt cursor.Completed * 1<bytes>)) repHdr 0 HeaderBytes
            cursor.Completed <- following cursor.Completed
            publish CompleteTailAt cursor.Completed
            left <- left - 1
            ok <- live ()
        ok

// The caller holds buf. On true, that reference is the service's until it retires.
let private adopt (service: Service) (buf: int) (bytes: int) : bool =
    if service.SvcBuffer <> 0 || not (windowSized bytes) || bufLen buf <> bytes || bufIsContig buf <> 1 then false
    else
        let start = bufAddrPtr buf
        if kIsNull start then false
        else
            service.SvcBuffer <- buf
            service.SvcWindow <- Some { KStart = start; KBytes = bytes }
            true

let private pump (service: Service) : unit =
    // An event kept from before an unbind can still fire. It has nothing to do.
    if service.SvcLive && not service.SvcBusy then
        service.SvcBusy <- true
        // Queued words prevent a move, so this is the author of the request.
        let sender = endpointSenderForRecv service.SvcRequests
        let struct (header, first, second, buf) = endpointTryRecv4 service.SvcRequests
        // Consume the grant even if the request is then refused.
        let granted = header >= 0 && buf <> 0 && bufTakeFrom buf sender = 1
        // Negative is EOF, revocation or a torn request, never a whole one.
        let authentic =
            header >= 0 && sender > 0 && sender = service.SvcHolder &&
            endpointReceiverForSend service.SvcReplies = sender && procSerialAlive sender = 1 &&
            current service
        let adopted =
            authentic && granted && header = WindowHeader && second = 0 && adopt service buf first
        if granted && not adopted then bufRelease buf
        let rung = authentic && header = RingHeader && first = 0 && second = 0 && buf = 0
        let ok =
            match service.SvcWindow with
            | Some window when rung ->
                serveKernel window service.SvcCursor service.SvcClients
                    (fun () -> current service && procSerialAlive sender = 1)
            | _ -> adopted
        let served = ok && current service && endpointTrySendTo service.SvcReplies sender 0 = 1
        service.SvcBusy <- false
        // Also completes an unbind made during the call.
        if not served then unbind service

/// Keep this in the owner's wait. Each firing serves at most one doorbell, whose
/// calls together move at most one window of data, and yields 0 while the event stays
/// valid. It yields 1 once the service has ended, or if a nested wait fires it
/// mid-request: ask again, and get Never.
let serviceEvent (service: Service) : Event =
    if not service.SvcLive then Never
    elif service.SvcBusy then
        // Left out of this wait, so the request in progress must report it.
        service.SvcOmitted <- true
        Never
    else
        Wrap(EndpointReadable service.SvcRequests, fun _ ->
            let stale = not service.SvcLive || service.SvcBusy
            pump service
            if stale || not service.SvcLive then 1
            elif service.SvcOmitted then
                service.SvcOmitted <- false
                1
            else 0)

// ---- in-process volumes -----------------------------------------------------

let private selfSerial () : int = int (int64 (currentProcIdentity ()) >>> 32)

// As retire: whoever clears LocalBusy must come back here.
let private endLocal (files: LocalFiles) : unit =
    files.LocalServing <- false
    if not files.LocalBusy && not files.LocalRetired then
        files.LocalRetired <- true
        files.LocalWindow <- None
        revokeVolumes files.LocalClients
        files.LocalGrant.Held <- false
        endpointRevoke files.LocalLease |> ignore

/// A port, for one window, to volumes which this process has mounted itself. Volume
/// order and allowWExecute are as in bindVolumesWithExec. The second result revokes
/// every client. Always call it, after closeRings and before closing the volumes. It is
/// harmless when repeated. On None nothing stays granted.
let localPort (allowWExecute: bool) (volumes: (NtFileService.Volume * byte[])[]) : (Port * (unit -> unit)) option =
    let holder = selfSerial ()
    let struct (lease, _, _) = endpointCreate 2
    if lease = 0L<endpointctl> then None
    else
        let grant : Latch = { Held = true }
        let granted =
            if holder <= 0 then None
            else
                // Tickets are never reused, so each port is a new generation.
                grantVolumes allowWExecute volumes (uint64 holder) (uint64 (int64 lease)) (fun () -> grant.Held)
        match granted with
        | None ->
            grant.Held <- false
            endpointRevoke lease |> ignore
            None
        | Some clients ->
            let files : LocalFiles =
                { LocalClients = clients; LocalHolder = holder; LocalLease = lease; LocalGrant = grant
                  LocalCursor = newCursor (); LocalWindow = None; LocalOpened = false
                  LocalServing = true; LocalBusy = false; LocalRetired = false }
            Some (Local files, fun () -> endLocal files)

let private openLocal (files: LocalFiles) (start: KPtr) (bytes: int) : bool =
    if files.LocalOpened || not files.LocalServing || selfSerial () <> files.LocalHolder then false
    else
        files.LocalOpened <- true
        files.LocalWindow <- Some { KStart = start; KBytes = bytes }
        true

// Runs the calls here, on this stack.
let private serveLocal (files: LocalFiles) : bool =
    match files.LocalWindow with
    | Some window when files.LocalServing && not files.LocalBusy && selfSerial () = files.LocalHolder ->
        files.LocalBusy <- true
        let served = serveKernel window files.LocalCursor files.LocalClients (fun () -> files.LocalServing)
        files.LocalBusy <- false
        // Also completes a revocation made during the calls.
        if not served then endLocal files
        served
    | _ -> false

// ---- the worker's side ------------------------------------------------------

/// The worker's end of an accepted window.
type Rings = private { RingPort: Port; RingBuffer: int; RingStart: KPtr; RingBytes: int }

// Send one request and wait for its answer. An unbind ends the wait. Never call this
// in the serving process, which would wait for its own answer.
let private ask (port: PortEnds) (header: int) (first: int) (buf: int) : bool =
    let receiver = endpointReceiverForSend port.PortRequests
    receiver > 0 &&
    endpointTrySend4To port.PortRequests receiver header first 0 buf = 1 &&
    syncUntil (endpointRecvEvent port.PortReplies) deadlineNever = 0

// The smaller windows are for when memory is short or fragmented. With one of them, the
// guest fails the transfers that do not fit.
let private allocateWindow () : struct (int * int) =
    // Exact, as the next power of two would be nearly twice as much. Without one run of
    // this size it may be a scatter list, which is no use here.
    let whole = bufAllocFrameTry MaxWindowBytes
    let mutable buf = whole
    if whole <> 0 && bufIsContig whole <> 1 then
        bufRelease whole
        buf <- 0
    let mutable bytes = MaxWindowBytes
    if buf = 0 then
        bytes <- MaxTransferBytes
        buf <- bufAllocTry bytes
    while buf = 0 && bytes > MinWindowBytes do
        bytes <- bytes / 2
        buf <- bufAllocTry bytes
    struct (buf, bytes)

// Give the service its own reference to the window, and wait until it has it.
let private offer (port: PortEnds) (buf: int) (bytes: int) : bool =
    let receiver = endpointReceiverForSend port.PortRequests
    if receiver <= 0 || bufShareTo buf receiver <> 1 then false
    elif ask port WindowHeader bytes buf then true
    else
        // Revocation can discard a queued request before the service takes the grant.
        // This only undoes a grant still pending.
        bufCancelGrant buf receiver
        false

/// Create the window and open it to the service, in the worker. Works once for each
/// port. If the service refuses, it has ended.
let openRings (port: Port) : Rings option =
    let struct (buf, bytes) = allocateWindow ()
    if buf = 0 then None
    else
        let start = if bufIsContig buf = 1 then bufAddrPtr buf else kptrNull
        let accepted =
            if kIsNull start then false
            else
                // The buffer is recycled, and the guest will see every byte of it.
                kZero start (bytes * 1<bytes>)
                kWr32 start 0<bytes> (int WindowMagic)
                kWr32 start 4<bytes> (int WindowVersion)
                kWr32 start 8<bytes> RingEntries
                kWr32 start 12<bytes> BulkStart
                kWr32 start 16<bytes> bytes
                match port with
                | Remote ends -> offer ends buf bytes
                | Local files -> openLocal files start bytes
        if accepted then Some { RingPort = port; RingBuffer = buf; RingStart = start; RingBytes = bytes }
        else
            bufRelease buf
            None

/// The window as contiguous whole pages, to map into the guest. Page tables must
/// borrow them, never free them, and be gone before closeRings.
let ringMemory (rings: Rings) : struct (KPtr * int<bytes>) =
    struct (rings.RingStart, rings.RingBytes * 1<bytes>)

/// Keep the window allocated until holder retires, even if this process fails before
/// joining it. The grant is never taken: holder's retirement drops it.
let pinRings (rings: Rings) (holder: ProcIdentity) : bool =
    bufShareTo rings.RingBuffer (int (int64 holder >>> 32)) = 1

/// Have the service complete every submitted call. 0, or 1 once the service has ended
/// for good.
let doorbell (rings: Rings) : int =
    let served =
        match rings.RingPort with
        | Remote ends -> ask ends RingHeader 0 0
        | Local files -> serveLocal files
    if served then 0 else 1

/// Wipe and release the window, once, after the guest's page tables are gone.
let closeRings (rings: Rings) : unit =
    match rings.RingPort with
    // The clients stay until localPort's revoke, but have no window any more.
    | Local files -> files.LocalWindow <- None
    | Remote _ -> ()
    kZero rings.RingStart (rings.RingBytes * 1<bytes>)
    bufRelease rings.RingBuffer
#endif
