/// Synchronous Render/1 lane for a static native image, over a dedicated ring to the GPU worker.
/// The wire format is that of user/gpu-worker/render_client.h and user/dotnet-pal/rbt_ring.h.
/// Runs before Start.fs: no heap and no module data, only one native cell and the caller's page.
/// Calls are serialized by the loader, which also owns the scratch holding each envelope.
/// Peer pages are hostile: every shared word is loaded once per use, then validated.
module NativeRender

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

type NativeCallableAttribute() =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let ptrRead8 (address: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read32")>]
let ptrRead32 (address: int64) : int = failwith "intrinsic"

[<CompilerIntrinsic("ptr_read64")>]
let ptrRead64 (address: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write8")>]
let ptrWrite8 (address: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write32")>]
let ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"

[<CompilerIntrinsic("ptr_write64")>]
let ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

[<CompilerIntrinsic("cpu_mfence")>]
let fence () : unit = failwith "intrinsic"

/// Holds 0 before connect, the private page while connected, and Closed from then on.
[<CompilerIntrinsic("nativeCell:ringAddress")>]
let ringAddress () : int64 = failwith "intrinsic"

[<CompilerIntrinsic("sysv:rbt_pal_ring_syscall")>]
let ring (op: int64) (arg: int64) (arg2: int64) : int64 = failwith "intrinsic"

/// Returns the payload byte count sent, or a negative error.
[<CompilerIntrinsic("sysv:rbt_pal_chan_send")>]
let chanSend (cap: int64) (tag: int64) (buffer: int64) (length: int64) : int64 = failwith "intrinsic"

/// Blocks for one message and returns its byte count, or a negative error.
[<CompilerIntrinsic("sysv:rbt_pal_chan_recv")>]
let chanRecv (cap: int64) (tagOut: int64) (buffer: int64) (capacity: int64) : int64 = failwith "intrinsic"

[<CompilerIntrinsic("nativeFunctionPointer")>]
let nativeFunctionPointer (fn: 'T) : nativeint = failwith "intrinsic"

// Ring syscall operations.
[<Literal>]
let private OpWait = 1L
[<Literal>]
let private OpNotify = 2L
[<Literal>]
let private OpClose = 3L
[<Literal>]
let private OpGrant = 4L
[<Literal>]
let private OpConsume = 5L
[<Literal>]
let private OpPeek = 6L
[<Literal>]
let private OpCancel = 7L

[<Literal>]
let private EAgain = -11L
[<Literal>]
let private ENoMem = -12L
[<Literal>]
let private EPipe = -32L

// The fixed 35-page mapping: own control, peer control, kernel status, 16 tx and 16 rx slots.
[<Literal>]
let private RingBase = 0x803e000000L
[<Literal>]
let private RingBytes = 0x23000L
[<Literal>]
let private OwnHead = 0x803e000000L
[<Literal>]
let private OwnTail = 0x803e000040L
[<Literal>]
let private OwnWaiting = 0x803e000080L
[<Literal>]
let private PeerHead = 0x803e001000L
[<Literal>]
let private PeerTail = 0x803e001040L
[<Literal>]
let private PeerWaiting = 0x803e001080L
[<Literal>]
let private StatusDisconnected = 0x803e002000L
[<Literal>]
let private StatusLane = 0x803e002004L
[<Literal>]
let private TxSlots = 0x803e003000L
[<Literal>]
let private RxSlots = 0x803e013000L

[<Literal>]
let private PageBytes = 4096L
[<Literal>]
let private MaxBytes = 4194304L
[<Literal>]
let private MaxInline = 4076L
[<Literal>]
let private MaxU32 = 0xffffffffL
[<Literal>]
let private Closed = 1L

// PalEnv/1 over the existing PAL channel, used only by connect to ask the host for Window/1.
[<Literal>]
let private PalEnvChannel = 10L
[<Literal>]
let private TagCall = 1L
[<Literal>]
let private TagReply = 2L
[<Literal>]
let private RValMagic = 0x314c5652L
[<Literal>]
let private OpenRequest = 0x7e570001L
[<Literal>]
let private ExtentRequest = 0x7e570002L
[<Literal>]
let private FirstHandle = 100L
[<Literal>]
let private MaxSide = 4096L

// Private page: +0 completed requests, which is also every idle cursor; +8 the backend, or 0
// before the first completion, failed ones included; +16 nonzero while a request is active;
// +24 the backend of the first successful completion, or 0 before it;
// +32 the host's window extent, width << 32 | height, or 0 when presents are not authorized;
// +40 the image ticket of the last successful present, or 0 before it.
// +64..191 is connect's RPC scratch: +64 reply tag, +72 request (35 bytes), +128 reply (64 bytes).
// +4000..4023 belongs to the caller's diagnostic before close and is never accessed here.

let private readU32 (address: int64) : int64 =
    int64 (ptrRead32 address) &&& MaxU32

let private readU8 (address: int64) : int64 =
    int64 (ptrRead8 address) &&& 255L

let private validRange (address: int64) (length: int64) : bool =
    address > 0L && length > 0L && address <= 0x7fffffffffffffffL - length

/// Both ranges must satisfy validRange, so the additions cannot overflow.
let private overlaps (a: int64) (aLength: int64) (b: int64) (bLength: int64) : bool =
    a < b + bLength && b < a + aLength

let private validPage (page: int64) : bool =
    validRange page PageBytes
    && (page &&& 4095L) = 0L
    && not (overlaps page PageBytes RingBase RingBytes)

let private validBuffer (page: int64) (address: int64) (length: int64) : bool =
    length <= MaxBytes
    && validRange address length
    && not (overlaps address length page PageBytes)
    && not (overlaps address length RingBase RingBytes)

/// Classifies an RND1 header whose declared contents fit the envelope: 1 for an authorized
/// present without readback, 0 for a non-presenting request, -1 for anything inadmissible.
/// Requires a readable, aligned envelope of at least 16 bytes. The page is read only for presents.
let private headerKind (page: int64) (envelope: int64) (length: int64) (capacity: int64) : int64 =
    let commandBytes = readU32 (envelope + 4L)
    let counts = readU32 (envelope + 8L)
    let presentLow = readU32 (envelope + 12L)
    // Bit 31 marks a wide present, whose id has a high word at +16, before the grant lengths.
    let wide = counts > 0x7fffffffL
    let grants = if wide then counts - 0x80000000L else counts
    let lengths = if wide then 20L else 16L
    let present = wide || presentLow <> 0L
    if readU32 envelope <> 0x31444e52L
       || commandBytes = 0L
       || grants > 1024L
       || lengths + grants * 4L > length
       || (wide && readU32 (envelope + 16L) = 0L)
       || (present && (capacity <> 0L || ptrRead64 (page + 32L) <= 0L)) then
        -1L
    else
        let mutable used = lengths + grants * 4L + commandBytes
        let mutable i = 0L
        while i < grants do
            used <- used + readU32 (envelope + lengths + i * 4L)
            i <- i + 1L
        if used > length then -1L
        elif present then 1L
        else 0L

/// Complete admission check, made before anything is published, with headerKind's result.
/// Zero capacity means no readback, and the readback address is then ignored.
let private admit (page: int64) (envelope: int64) (length: int64) (readback: int64) (capacity: int64) : int64 =
    if validPage page
       && length >= 16L
       && (length &&& 3L) = 0L
       && (envelope &&& 3L) = 0L
       && validBuffer page envelope length
       && (capacity = 0L
           || (validBuffer page readback capacity
               && not (overlaps readback capacity envelope length))) then
        headerKind page envelope length capacity
    else
        -1L

/// Whether submit would admit these buffers. Presents need the extent at page + 32.
let validBuffers (page: int64) (envelope: int64) (length: int64) (readback: int64) (capacity: int64) : bool =
    admit page envelope length readback capacity >= 0L

/// Fills one tx slot. A zero ticket sends the envelope inline, which requires
/// length <= 4076; otherwise the ticket carries it and only the serial is inline.
let writeRequest (slot: int64) (serial: int64) (envelope: int64) (length: int64) (ticket: int64) : unit =
    let inlineBytes = if ticket = 0L then length else 0L
    ptrWrite32 slot 1
    ptrWrite32 (slot + 4L) (int (4L + inlineBytes))
    ptrWrite32 (slot + 8L) (int ticket)
    ptrWrite32 (slot + 12L) 0
    ptrWrite32 (slot + 16L) (int serial)
    let mutable offset = 0L
    while offset < inlineBytes do
        ptrWrite32 (slot + 20L + offset) (ptrRead32 (envelope + offset))
        offset <- offset + 4L

/// Checks the already loaded framing words of a completion.
let validReply (tag: int64) (length: int64) (reserved: int64) (serial: int64) (expected: int64) : bool =
    tag = 1L && length = 16L && reserved = 0L && serial = expected

/// Classifies already loaded completion words: 0 success, a positive readback size,
/// -1 a well-formed service failure, -2 a protocol violation.
/// knownBackend is 0 when any backend is acceptable. For non-presenting requests only.
let replyResult (kind: int64) (backend: int64) (value: int64) (ticket: int64) (knownBackend: int64) (capacity: int64) : int64 =
    if (backend <> 1L && backend <> 2L) || (knownBackend <> 0L && backend <> knownBackend) then -2L
    elif kind = 0L && value = 0L && ticket = 0L then -1L
    elif kind = 3L && value = 0L && ticket = 0L then 0L
    elif kind = 1L && ticket <> 0L && value > 0L && value <= capacity && value <= MaxBytes then value
    else -2L

/// Classifies already loaded completion words of a present: 0 success, -1 a well-formed
/// service failure, -2 a protocol violation. Success carries no grant, only an image ticket in
/// `value` above `previous`, the last successful one or 0. The host has already admitted that image
/// to the compositor. Readback and no-image completions are violations, never a fallback.
/// The host's image tickets are positive int32 values, so anything above 0x7fffffff is a violation.
let imageResult (backend: int64) (kind: int64) (value: int64) (ticket: int64) (knownBackend: int64) (previous: int64) : int64 =
    if backend <> 2L || (knownBackend <> 0L && knownBackend <> 2L) then -2L
    elif kind = 0L && value = 0L && ticket = 0L then -1L
    elif kind = 2L && ticket = 0L && previous >= 0L && value > previous && value <= 0x7fffffffL then 0L
    else -2L

/// Writes one PalEnv/1 call and returns its length. Target 0 opens the "window" service;
/// any other target is that service's handle, asked for its extent. Both are method 2.
let windowRequest (frame: int64) (request: int64) (target: int64) : int64 =
    ptrWrite32 frame (int request)
    ptrWrite64 (frame + 4L) target
    ptrWrite32 (frame + 12L) 2
    ptrWrite32 (frame + 16L) 0
    ptrWrite32 (frame + 20L) (int RValMagic)
    if target = 0L then
        ptrWrite8 (frame + 24L) 2
        ptrWrite32 (frame + 25L) 6
        ptrWrite32 (frame + 29L) 0x646e6977 // "wind"
        ptrWrite8 (frame + 33L) 0x6f // "o"
        ptrWrite8 (frame + 34L) 0x77 // "w"
        35L
    else
        ptrWrite8 (frame + 24L) 0
        25L

let private validSide (side: int64) : bool = side >= 1L && side <= MaxSide

/// Checks the reply to windowRequest with the same target. Returns the handle or the extent,
/// 0 when open reports the service unknown, or -1 for everything else.
/// The frame must be private memory and is read only when count is at least 17.
let windowReply (frame: int64) (count: int64) (tag: int64) (expected: int64) (target: int64) : int64 =
    if tag <> TagReply
       || (count <> 17L && count <> 21L)
       || readU32 frame <> expected
       || readU32 (frame + 4L) <> 0L
       || readU32 (frame + 8L) <> RValMagic then
        -1L
    else
        let kind = readU8 (frame + 12L)
        if count = 17L then
            if target = 0L && kind = 6L && readU32 (frame + 13L) = 2L then 0L else -1L
        else
            let value = ptrRead64 (frame + 13L)
            if target = 0L then
                if kind = 4L && value >= FirstHandle then value else -1L
            elif kind = 1L && validSide (readU32 (frame + 17L)) && validSide (readU32 (frame + 13L)) then
                value
            else
                -1L

let private windowCall (page: int64) (request: int64) (target: int64) : int64 =
    let frame = page + 72L
    let length = windowRequest frame request target
    if chanSend PalEnvChannel TagCall frame length <> length then
        -1L
    else
        ptrWrite64 (page + 64L) 0L
        let count = chanRecv PalEnvChannel (page + 64L) (page + 128L) 64L
        windowReply (page + 128L) count (ptrRead64 (page + 64L)) request target

/// Asks the host for this process's window: its extent, 0 when the host offers none, or -1.
/// The handle is not kept; the service lives until the process exits.
let private queryWindow (page: int64) : int64 =
    let handle = windowCall page OpenRequest 0L
    if handle <= 0L then handle else windowCall page ExtentRequest handle

let private disconnected () : bool = readU32 StatusDisconnected <> 0L

/// Disconnects once. The cell is retired first, so stale callbacks never reach the page or ring.
let close () : unit =
    let state = ptrRead64 (ringAddress ())
    if state <> 0L && state <> Closed then
        ptrWrite64 (ringAddress ()) Closed
        let _ = ring OpClose 0L 0L
        ()

/// The backend, 1 or 2, that has completed at least one request successfully, or 0 if none has
/// or the lane is unconnected, disconnected or closed. For the loader's diagnostic before close.
/// The cell is checked first, so a retired page is never read.
let observedBackend () : int64 =
    let page = ptrRead64 (ringAddress ())
    if page = 0L || page = Closed then 0L
    elif disconnected () then 0L
    else ptrRead64 (page + 24L)

/// One 32-bit half of the authorized extent, or 0 without a live, authorized lane.
let private extentWord (offset: int64) : int =
    let page = ptrRead64 (ringAddress ())
    if page = 0L || page = Closed then 0
    elif disconnected () then 0
    else ptrRead32 (page + offset)

/// The host window's width, or 0 when presents are not authorized or the lane is gone.
let presentWidth () : int = extentWord 36L

/// The host window's height, or 0 when presents are not authorized or the lane is gone.
let presentHeight () : int = extentWord 32L

let private fail () : int64 =
    close ()
    -1L

/// Stores an own cursor, then wakes the peer if it advertised a wait. The fence pairs with
/// the peer's fence between storing its mask and rechecking the cursor.
/// A disconnect is not an error here: the status page reports it.
let private publish (cursor: int64) (value: int64) : bool =
    ptrWrite32 cursor (int value)
    fence ()
    if readU32 PeerWaiting = 0L then
        true
    else
        let result = ring OpNotify 0L 0L
        result >= 0L || result = EPipe

/// 1 when the reply after `count` is ready, 0 when pending, -1 when it can never arrive.
let private pollReply (count: int64) : int =
    // Status before head: once a disconnect is seen, the head is final.
    let gone = disconnected ()
    let head = readU32 PeerHead
    if head = count + 1L then 1
    elif head = count && not gone then 0
    else -1

let private awaitReply (count: int64) : bool =
    let mutable state = pollReply count
    while state = 0 do
        ptrWrite32 OwnWaiting 1
        fence ()
        state <- pollReply count
        // The kernel latches a notification that lands between the recheck and the sleep.
        let waited = if state = 0 then ring OpWait 1L 0L else 0L
        ptrWrite32 OwnWaiting 0
        if state = 0 then
            state <- pollReply count
            if state = 0 && waited < 0L && waited <> EAgain then state <- -1
    state = 1

/// The kernel stores a grant only into mapped writable pages, so fault each one in.
let private touch (address: int64) (length: int64) : unit =
    let mutable offset = 0L
    while offset < length do
        ptrWrite8 (address + offset) (ptrRead8 (address + offset))
        offset <- offset + PageBytes
    let last = address + length - 1L
    ptrWrite8 last (ptrRead8 last)

/// Moves exactly `bytes` bytes of an immutable grant into the readback buffer.
let private takeReadback (ticket: int64) (readback: int64) (bytes: int64) : bool =
    if ring OpPeek ticket 0L <> bytes then
        false
    else
        touch readback bytes
        ring OpConsume ticket readback = bytes

let private receive (page: int64) (serial: int64) (readback: int64) (capacity: int64) (isPresent: bool) : int64 =
    let slot = RxSlots + ((serial - 1L) &&& 15L) * PageBytes
    let consumed = readU32 PeerTail
    let tag = readU32 slot
    let length = readU32 (slot + 4L)
    let ticket = readU32 (slot + 8L)
    let reserved = readU32 (slot + 12L)
    let replySerial = readU32 (slot + 16L)
    let kind = readU32 (slot + 20L)
    let backend = readU32 (slot + 24L)
    let value = readU32 (slot + 28L)
    if consumed <> serial || not (validReply tag length reserved replySerial serial) then
        fail ()
    else
        // A window lane requires backend 2 from its first reply on, presenting or not.
        let known = if ptrRead64 (page + 32L) <> 0L then 2L else ptrRead64 (page + 8L)
        let result =
            if isPresent then imageResult backend kind value ticket known (ptrRead64 (page + 40L))
            else replyResult kind backend value ticket known capacity
        if result = -2L || (result > 0L && not (takeReadback ticket readback result)) then
            fail ()
        else
            ptrWrite64 (page + 8L) backend
            ptrWrite64 page serial
            if publish OwnTail serial then
                // Only a success counts as observed, and only once its slot is released.
                if result >= 0L then ptrWrite64 (page + 24L) backend
                if isPresent && result = 0L then ptrWrite64 (page + 40L) value
                result
            else
                fail ()

let private exchange (page: int64) (envelope: int64) (length: int64) (readback: int64) (capacity: int64) (isPresent: bool) : int64 =
    let count = ptrRead64 page
    // Between requests every cursor equals count. Serials are never reused, so they may run out.
    if disconnected ()
       || count >= MaxU32
       || readU32 PeerHead <> count
       || readU32 PeerTail <> count then
        fail ()
    else
        let large = length > MaxInline
        let ticket = if large then ring OpGrant envelope length else 0L
        if ticket = EAgain || ticket = ENoMem then
            -1L // nothing was published, so the lane stays usable
        elif ticket < 0L || ticket > MaxU32 || (large && ticket = 0L) then
            fail ()
        elif large && disconnected () then
            let _ = ring OpCancel ticket 0L
            fail ()
        else
            let serial = count + 1L
            writeRequest (TxSlots + (count &&& 15L) * PageBytes) serial envelope length ticket
            if publish OwnHead serial && awaitReply count then
                receive page serial readback capacity isPresent
            else
                fail ()

/// Runs one envelope to completion. Returns 0 on success, the exact positive number of
/// readback bytes stored, or -1. A published request is never retried.
/// A present returns 0 only once the host has admitted its image to the compositor.
[<NativeCallable>]
let submit (envelope: int64) (length: int64) (readback: int64) (capacity: int64) : int64 =
    let page = ptrRead64 (ringAddress ())
    if page = 0L || page = Closed then
        -1L
    elif ptrRead64 (page + 16L) <> 0L then
        -1L
    else
        // The header is classified once, before publication, and never consulted again.
        let kind = admit page envelope length readback capacity
        if kind < 0L then
            -1L
        else
            ptrWrite64 (page + 16L) 1L
            let result = exchange page envelope length readback capacity (kind = 1L)
            ptrWrite64 (page + 16L) 0L
            result

/// Binds the dedicated ring once per process and returns submit's native address, or 0.
/// The page must be zeroed, 4 KiB aligned, and reserved for this lane until after close.
/// NOTIFY proves the grant before ring memory is touched: without one the host denies it.
/// A ring that fails the later checks may belong to someone else, so it is left connected.
/// The verified lane then asks PalEnv/1 for a window, once: an unknown service leaves the lane
/// headless, and any other failure closes it. Must run before any other use of the PAL channel.
let connect (privatePage: int64) : int64 =
    if ptrRead64 (ringAddress ()) <> 0L || not (validPage privatePage) then
        0L
    elif ptrRead64 privatePage <> 0L
         || ptrRead64 (privatePage + 8L) <> 0L
         || ptrRead64 (privatePage + 16L) <> 0L
         || ptrRead64 (privatePage + 24L) <> 0L
         || ptrRead64 (privatePage + 32L) <> 0L
         || ptrRead64 (privatePage + 40L) <> 0L then
        0L
    elif ring OpNotify 0L 0L <> 0L then
        0L
    elif disconnected ()
         || readU32 StatusLane <> 1L
         || readU32 OwnHead <> 0L
         || readU32 OwnTail <> 0L
         || readU32 OwnWaiting <> 0L
         || readU32 PeerHead <> 0L
         || readU32 PeerTail <> 0L then
        0L
    else
        // Owning the cell first lets close retire the lane for good if the query fails.
        ptrWrite64 (ringAddress ()) privatePage
        let extent = queryWindow privatePage
        if extent < 0L then
            close ()
            0L
        else
            ptrWrite64 (privatePage + 32L) extent
            int64 (nativeFunctionPointer submit)
