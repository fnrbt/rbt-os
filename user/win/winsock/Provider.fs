/// rbttcp.dll: an outbound IPv4 TCP client behind the Winsock 2 SPI.
///
/// provider.c holds the SPI signatures and the Win32 calls; everything a socket does is decided
/// here. The DLL has no authority: the kernel checks every transport call against the process's
/// grant, so a process without one can create sockets but never connect them.
///
/// `s` is the address of the state block in provider.c, laid out as below. Entries return
/// a result >= 0 or a negated WSA error. Nothing allocates.
///
/// Concurrency: slot fields are only used with the lock held, and nothing that can block, no upcall
/// and no transport call happens under it. An operation pins its slot (Refs), which keeps the slot
/// and its event handle. A transport call also counts in Users, and a token is only closed at
/// Users = 0, so the transport never sees a call on a closed token.
module Provider

open System.Runtime.InteropServices

type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<CompilerIntrinsic("ptr_read8")>]
let private ptrRead8 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read16")>]
let private ptrRead16 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read32")>]
let private ptrRead32 (address: int64) : int = failwith "intrinsic"
[<CompilerIntrinsic("ptr_read64")>]
let private ptrRead64 (address: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write8")>]
let private ptrWrite8 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write16")>]
let private ptrWrite16 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write32")>]
let private ptrWrite32 (address: int64) (value: int) : unit = failwith "intrinsic"
[<CompilerIntrinsic("ptr_write64")>]
let private ptrWrite64 (address: int64) (value: int64) : unit = failwith "intrinsic"

/// transport.S
[<CompilerIntrinsic("win64:RbtTcpCall")>]
let private tcp (op: int64) (buffer: int64) (length: int64) (token: int64) : int64 = failwith "intrinsic"

// provider.c. Results not described here mean nothing.
[<CompilerIntrinsic("win64:RbtWspLock")>]
let private enter (unused: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtWspUnlock")>]
let private leave (unused: int64) : int64 = failwith "intrinsic"
/// Milliseconds, 32 bits, wrapping.
[<CompilerIntrinsic("win64:RbtWspTicks")>]
let private ticks (unused: int64) : int64 = failwith "intrinsic"
/// A new manual-reset event, or 0.
[<CompilerIntrinsic("win64:RbtWspCreateEvent")>]
let private createEvent (unused: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtWspSetEvent")>]
let private setEvent (event: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtWspWait")>]
let private waitEvent (event: int64) (milliseconds: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtWspCloseHandle")>]
let private closeHandle (handle: int64) : int64 = failwith "intrinsic"
/// WPUModifyIFSHandle: the socket for this event, or a negated error.
[<CompilerIntrinsic("win64:RbtWspAdopt")>]
let private adopt (catalogId: int64) (event: int64) : int64 = failwith "intrinsic"
/// Doorbell-only wakeup (0x10B0) for zero-copy SPSC rbt_ring transfers.
[<CompilerIntrinsic("win64:RbtWspDoorbell")>]
let private doorbell (op: int64) (arg1: int64) (arg2: int64) : int64 = failwith "intrinsic"

// --- state block (provider.c reserves the space) ------------------------------

let [<Literal>] Startups = 0L
let [<Literal>] Info = 8L // WSAPROTOCOL_INFOW of the first startup.
let [<Literal>] InfoBytes = 628L
let [<Literal>] Slots = 640L
let [<Literal>] SlotBytes = 112L
let [<Literal>] SlotCount = 64L
let [<Literal>] RingBase = 7808L // Optional shared SPSC rbt_ring base pointer (0 = legacy RbtTcpCall)

// Shared SPSC rbt_ring layout (matches TcpGrant.TcpRing with ndHeadroom=128 payload slots):
let [<Literal>] RingSqHead = 0L
let [<Literal>] RingSqTail = 64L
let [<Literal>] RingSqWaiting = 128L
let [<Literal>] RingCqHead = 192L
let [<Literal>] RingCqTail = 256L
let [<Literal>] RingCqWaiting = 320L
let [<Literal>] RingMaskOff = 384L
let [<Literal>] RingPayloadOff = 392L
let [<Literal>] RingDoorbellsOff = 400L
let [<Literal>] RingTransfersOff = 408L
let [<Literal>] RingSqBase = 512L
let [<Literal>] RingCqBase = 1536L
let [<Literal>] RingEntryBytes = 32L
let [<Literal>] RingSlotBytes = 2048L
let [<Literal>] RingHeadroom = 128L

// One slot. Refs = 0 means it is free; an open socket holds one reference itself.
let [<Literal>] Refs = 0L
let [<Literal>] Handle = 8L
let [<Literal>] EventHandle = 16L
let [<Literal>] Token = 24L // 0 when there is none.
let [<Literal>] Users = 32L // Transport calls in progress on Token.
let [<Literal>] State = 40L
let [<Literal>] Flags = 48L
let [<Literal>] ConnectError = 56L // For SO_ERROR.
let [<Literal>] Peer = 64L // Address, then port, in network order.
let [<Literal>] CatalogId = 72L
let [<Literal>] RecvTimeout = 80L // Milliseconds; 0 is the default.
let [<Literal>] SendTimeout = 88L
// The error that ended each direction, or 0. It is final, whatever the transport says later.
let [<Literal>] RecvError = 96L
let [<Literal>] SendError = 104L

// State
let [<Literal>] Idle = 0L
let [<Literal>] Connecting = 1L
let [<Literal>] Connected = 2L
let [<Literal>] Failed = 3L

// Flags
let [<Literal>] Closing = 1L
let [<Literal>] NonBlocking = 2L
let [<Literal>] ShutRecv = 4L
let [<Literal>] ShutSend = 8L
let [<Literal>] Retired = 16L // Close Token as soon as nobody uses it, and start no new call.

// WSAPROTOCOL_INFOW
let [<Literal>] InfoCatalogId = 36L
let [<Literal>] InfoFamily = 76L
let [<Literal>] InfoType = 88L
let [<Literal>] InfoProtocol = 92L

// --- transport ---------------------------------------------------------------

let [<Literal>] OpConnect = 1L
let [<Literal>] OpSend = 2L
let [<Literal>] OpRecv = 3L
let [<Literal>] OpPoll = 4L
let [<Literal>] OpClose = 5L
let [<Literal>] MaxTransfer = 1460L

let [<Literal>] PollRead = 1L
let [<Literal>] PollWrite = 4L
let [<Literal>] PollEnded = 48L // Hangup or invalid: calls no longer block.

// --- errors, negated ---------------------------------------------------------

let [<Literal>] Interrupted = -10004L
let [<Literal>] Fault = -10014L
let [<Literal>] Invalid = -10022L
let [<Literal>] TooManySockets = -10024L
let [<Literal>] WouldBlock = -10035L
let [<Literal>] Already = -10037L
let [<Literal>] NotSocket = -10038L
let [<Literal>] NoProtocolOption = -10042L
let [<Literal>] ProtocolUnsupported = -10043L
let [<Literal>] TypeUnsupported = -10044L
let [<Literal>] Unsupported = -10045L
let [<Literal>] FamilyUnsupported = -10047L
let [<Literal>] AddressUnavailable = -10049L
let [<Literal>] NoBuffers = -10055L
let [<Literal>] IsConnected = -10056L
let [<Literal>] NotConnected = -10057L
let [<Literal>] IsShutdown = -10058L
let [<Literal>] TimedOut = -10060L
let [<Literal>] VersionUnsupported = -10092L
let [<Literal>] NotInitialised = -10093L
let [<Literal>] CallFailure = -10107L

/// No wait is unbounded: this limits a blocking call that has no timeout of its own.
let [<Literal>] DefaultWaitMs = 120000L
let [<Literal>] MaxBuffers = 1024L
let [<Literal>] MaxInt = 0x7FFFFFFFL

// --- helpers -----------------------------------------------------------------

let private unsigned32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let private signed32 (address: int64) : int64 = ((unsigned32 address) ^^^ 0x80000000L) - 0x80000000L
let private word16 (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL
let private byte8 (address: int64) : int64 = int64 (ptrRead8 address) &&& 0xFFL

let private load (slot: int64) (field: int64) : int64 = ptrRead64 (slot + field)
let private store (slot: int64) (field: int64) (value: int64) : unit = ptrWrite64 (slot + field) value
let private has (slot: int64) (flag: int64) : bool = (ptrRead64 (slot + Flags) &&& flag) <> 0L
let private mark (slot: int64) (flag: int64) : unit =
    ptrWrite64 (slot + Flags) (ptrRead64 (slot + Flags) ||| flag)

let private slotAt (s: int64) (index: int64) : int64 = s + Slots + index * SlotBytes

/// A transport failure as a negated WSA error. Anything else it might return is a broken contract.
let private failure (result: int64) : int64 =
    if result <= -10004L && result >= -11999L then result else CallFailure

let private elapsed (started: int64) : int64 = (ticks 0L - started) &&& 0xFFFFFFFFL

// --- slots -------------------------------------------------------------------

/// Lock held. The token to close now, if it is this caller's turn to do so.
let private takeRetired (slot: int64) : int64 =
    if has slot Retired && load slot Users = 0L then
        let token = load slot Token
        store slot Token 0L
        token
    else 0L

/// Copy `count` bytes between two raw addresses in 64-bit chunks.
let private copyMem (dst: int64) (src: int64) (count: int64) : unit =
    let mutable i = 0L
    while i + 8L <= count do
        ptrWrite64 (dst + i) (ptrRead64 (src + i))
        i <- i + 8L
    while i < count do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1L

/// Submit one socket operation directly over the shared SPSC rbt_ring + ndHeadroom=128
/// payload pages, ringing the 0x10B0 doorbell only when the peer is parked.
let private ringCall (ring: int64) (op: int64) (buffer: int64) (length: int64) (token: int64) : int64 =
    let mask = unsigned32 (ring + RingMaskOff)
    let depth = mask + 1L
    let sqHead = unsigned32 (ring + RingSqHead)
    let sqTail = unsigned32 (ring + RingSqTail)
    if ((sqHead - sqTail) &&& 0xFFFFFFFFL) >= depth then WouldBlock
    else
        let slotIdx = sqHead &&& mask
        let payloadBase = ptrRead64 (ring + RingPayloadOff)
        let slotOff = slotIdx * RingSlotBytes + RingHeadroom
        if (op = OpSend || op = OpConnect) && length > 0L then
            copyMem (payloadBase + slotOff) buffer length
        let sqe = ring + RingSqBase + slotIdx * RingEntryBytes
        ptrWrite32 sqe (int op)
        ptrWrite32 (sqe + 4L) 0
        ptrWrite64 (sqe + 8L) token
        ptrWrite32 (sqe + 16L) (int slotOff)
        ptrWrite32 (sqe + 20L) (int length)
        ptrWrite64 (sqe + 24L) 0L
        ptrWrite32 (ring + RingSqHead) (int ((sqHead + 1L) &&& 0xFFFFFFFFL))
        if unsigned32 (ring + RingSqWaiting) <> 0L then
            ptrWrite64 (ring + RingDoorbellsOff) (ptrRead64 (ring + RingDoorbellsOff) + 1L)
            doorbell 2L 0L 0L |> ignore
        let mutable cqTail = unsigned32 (ring + RingCqTail)
        let mutable spins = 0L
        while unsigned32 (ring + RingCqHead) = cqTail && spins < 4096L do
            spins <- spins + 1L
        if unsigned32 (ring + RingCqHead) = cqTail then
            ptrWrite32 (ring + RingCqWaiting) 1
            if unsigned32 (ring + RingCqHead) = cqTail then
                ptrWrite64 (ring + RingDoorbellsOff) (ptrRead64 (ring + RingDoorbellsOff) + 1L)
                doorbell 2L 0L 0L |> ignore
            ptrWrite32 (ring + RingCqWaiting) 0
        if unsigned32 (ring + RingCqHead) = cqTail then WouldBlock
        else
            let cqIdx = cqTail &&& mask
            let cqe = ring + RingCqBase + cqIdx * RingEntryBytes
            let result = ptrRead64 (cqe + 24L)
            let cqeOff = unsigned32 (cqe + 16L)
            if op = OpRecv && result > 0L && result <= length then
                copyMem buffer (payloadBase + cqeOff) result
            ptrWrite32 (ring + RingCqTail) (int ((cqTail + 1L) &&& 0xFFFFFFFFL))
            ptrWrite64 (ring + RingTransfersOff) (ptrRead64 (ring + RingTransfersOff) + 1L)
            result

/// Dispatch a transport op via SPSC rbt_ring when attached (0x10B0 doorbell only),
/// falling back to legacy RbtTcpCall when no ring is mapped.
let private transportCall (s: int64) (op: int64) (buffer: int64) (length: int64) (token: int64) : int64 =
    let ring = ptrRead64 (s + RingBase)
    if ring <> 0L then ringCall ring op buffer length token
    else tcp op buffer length token

[<UnmanagedCallersOnly(EntryPoint = "RbtWspAttachRing")>]
let attachRing (s: int64) (ring: int64) : int64 =
    enter 0L |> ignore
    ptrWrite64 (s + RingBase) ring
    leave 0L |> ignore
    0L

/// Lock not held.
let private closeToken (s: int64) (token: int64) : unit =
    if token > 0L then transportCall s OpClose 0L 0L token |> ignore

/// Find an open socket and pin it. 0 if there is none; every other result needs unpin.
let private pin (s: int64) (handle: int64) : int64 =
    enter 0L |> ignore
    let mutable found = 0L
    let mutable index = 0L
    while found = 0L && index < SlotCount do
        let slot = slotAt s index
        if load slot Refs > 0L && load slot Handle = handle && handle <> 0L && not (has slot Closing) then
            store slot Refs (load slot Refs + 1L)
            found <- slot
        index <- index + 1L
    leave 0L |> ignore
    found

let private unpin (slot: int64) : unit =
    enter 0L |> ignore
    let left = load slot Refs - 1L
    let event = load slot EventHandle
    store slot Refs left
    leave 0L |> ignore
    // At 0 the slot may already have a new owner; only the event read above is still ours.
    if left = 0L && event <> 0L then closeHandle event |> ignore

/// Close a pinned socket. Blocked calls on it wake; the last of them releases what is left.
let private closePinned (s: int64) (slot: int64) : int64 =
    enter 0L |> ignore
    if has slot Closing then
        leave 0L |> ignore
        NotSocket
    else
        mark slot (Closing ||| Retired)
        store slot Refs (load slot Refs - 1L)
        let token = takeRetired slot
        if load slot EventHandle <> 0L then setEvent (load slot EventHandle) |> ignore
        leave 0L |> ignore
        closeToken s token
        0L

/// One transport call on a pinned socket's token. NotConnected if it has none.
let private call (s: int64) (slot: int64) (op: int64) (buffer: int64) (length: int64) : int64 =
    enter 0L |> ignore
    let token = if has slot Retired then 0L else load slot Token
    if token <= 0L then
        leave 0L |> ignore
        NotConnected
    else
        store slot Users (load slot Users + 1L)
        leave 0L |> ignore
        let result = transportCall s op buffer length token
        enter 0L |> ignore
        store slot Users (load slot Users - 1L)
        let retired = takeRetired slot
        leave 0L |> ignore
        closeToken s retired
        result

/// 0 if data may flow in the direction that `shut` would end.
let private check (slot: int64) (shut: int64) : int64 =
    enter 0L |> ignore
    let result =
        if has slot Closing then Interrupted
        elif load slot State <> Connected then NotConnected
        elif has slot shut then IsShutdown
        else load slot (if shut = ShutRecv then RecvError else SendError)
    leave 0L |> ignore
    result

/// Record that a direction failed. The transport delivers received data before an error, so a
/// failed receive ends both directions, but a failed send leaves data that can still be received.
let private breakOff (slot: int64) (shut: int64) (error: int64) : unit =
    enter 0L |> ignore
    if shut = ShutRecv && load slot RecvError = 0L then store slot RecvError error
    if load slot SendError = 0L then store slot SendError error
    leave 0L |> ignore

/// Wait a little for a blocked transfer. Closing the socket ends the wait at once.
let private pause (slot: int64) (shut: int64) (started: int64) (limit: int64) : int64 =
    let waited = elapsed started
    if waited >= limit then TimedOut
    else
        let step = if waited < 20L then 1L elif waited < 200L then 4L else 10L
        let left = limit - waited
        waitEvent (load slot EventHandle) (if step < left then step else left) |> ignore
        check slot shut

let private readLocked (slot: int64) (field: int64) : int64 =
    enter 0L |> ignore
    let value = load slot field
    leave 0L |> ignore
    value

// --- startup, socket and close -----------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "RbtWspStartup")>]
let startup (s: int64) (major: int64) (minor: int64) (info: int64) : int64 =
    if major < 2L || (major = 2L && minor < 2L) then VersionUnsupported
    else
        enter 0L |> ignore
        if ptrRead64 (s + Startups) = 0L then
            let mutable offset = 0L
            while offset < InfoBytes do
                ptrWrite32 (s + Info + offset) (ptrRead32 (info + offset))
                offset <- offset + 4L
        ptrWrite64 (s + Startups) (ptrRead64 (s + Startups) + 1L)
        leave 0L |> ignore
        0L

/// Undo one startup, or with `all` every one. The last one closes all sockets.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspCleanup")>]
let cleanup (s: int64) (all: int64) : int64 =
    enter 0L |> ignore
    let count = ptrRead64 (s + Startups)
    let left = if all <> 0L || count = 0L then 0L else count - 1L
    ptrWrite64 (s + Startups) left
    leave 0L |> ignore
    if count = 0L then NotInitialised
    else
        let mutable index = 0L
        while left = 0L && index < SlotCount do
            let slot = slotAt s index
            enter 0L |> ignore
            let live = load slot Refs > 0L && not (has slot Closing)
            if live then store slot Refs (load slot Refs + 1L)
            leave 0L |> ignore
            if live then
                closePinned s slot |> ignore
                unpin slot
            index <- index + 1L
        0L

/// A cleared slot with two references: the socket's own and the caller's pin.
let private allocate (s: int64) (catalogId: int64) : int64 =
    enter 0L |> ignore
    let mutable found = if ptrRead64 (s + Startups) = 0L then NotInitialised else 0L
    let mutable index = 0L
    while found = 0L && index < SlotCount do
        let slot = slotAt s index
        if load slot Refs = 0L then
            let mutable field = 0L
            while field < SlotBytes do
                store slot field 0L
                field <- field + 8L
            store slot Refs 2L
            store slot CatalogId catalogId
            found <- slot
        index <- index + 1L
    leave 0L |> ignore
    if found = 0L then TooManySockets else found

/// The event is known to the slot before ws2_32 hears of it, so a cleanup meanwhile finds it.
let private publish (slot: int64) (catalogId: int64) : int64 =
    let event = createEvent 0L
    if event = 0L then NoBuffers
    else
        enter 0L |> ignore
        store slot EventHandle event
        store slot Handle event
        leave 0L |> ignore
        let handle = adopt catalogId event
        if handle <= 0L then handle
        else
            enter 0L |> ignore
            store slot Handle handle
            let closed = has slot Closing
            leave 0L |> ignore
            if closed then NotInitialised else handle

[<UnmanagedCallersOnly(EntryPoint = "RbtWspSocket")>]
let socket (s: int64) (family: int64) (kind: int64) (protocol: int64) (given: int64) (flags: int64) : int64 =
    let info = if given = 0L then s + Info else given
    // 0 is a wildcard and -1 is FROM_PROTOCOL_INFO.
    let family = if family = 0L || family = -1L then signed32 (info + InfoFamily) else family
    let kind = if kind = 0L || kind = -1L then signed32 (info + InfoType) else kind
    let protocol = if protocol = 0L || protocol = -1L then signed32 (info + InfoProtocol) else protocol
    if family <> 2L then FamilyUnsupported
    elif kind <> 1L then TypeUnsupported
    elif protocol <> 6L then ProtocolUnsupported
    // WSA_FLAG_OVERLAPPED is what socket() passes; overlapped calls themselves fail. The handle
    // is never inheritable, as WSA_FLAG_NO_HANDLE_INHERIT asks.
    elif (flags &&& 0xFFFFFF7EL) <> 0L then Invalid
    else
        let catalogId = unsigned32 (info + InfoCatalogId)
        let slot = allocate s catalogId
        if slot < 0L then slot
        else
            let handle = publish slot catalogId
            if handle <= 0L then closePinned s slot |> ignore
            unpin slot
            if handle = 0L then CallFailure else handle

[<UnmanagedCallersOnly(EntryPoint = "RbtWspClose")>]
let close (s: int64) (handle: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        let result = closePinned s slot
        unpin slot
        result

// --- connect -----------------------------------------------------------------

/// Idle or Failed to Connecting. A failed socket may try again.
let private beginConnect (slot: int64) : int64 =
    enter 0L |> ignore
    let state = load slot State
    let result =
        if has slot Closing then NotSocket
        elif state = Connecting then Already
        elif state = Connected then IsConnected
        elif has slot NonBlocking then Unsupported
        else
            store slot State Connecting
            store slot ConnectError 0L
            0L
    leave 0L |> ignore
    result

let private endConnect (s: int64) (slot: int64) (address: int64) (result: int64) : int64 =
    let error =
        if result > 0L then 0L
        else
            let error = failure result
            // The transport has no connect in progress to report, and the caller would wait for it.
            if error = WouldBlock || error = -10036L || error = Already then NoBuffers else error
    enter 0L |> ignore
    if error = 0L then
        store slot Token result
        store slot State Connected
        store slot Peer (ptrRead64 address)
    else
        store slot State Failed
        store slot ConnectError (0L - error)
    let closed = has slot Closing
    let retired = takeRetired slot
    leave 0L |> ignore
    closeToken s retired
    if closed then Interrupted else error

/// The transport returns once the connection is made or refused, within its own time limit. It
/// cannot connect in the background, so a nonblocking socket is refused rather than blocked: connect
/// first and set FIONBIO afterwards.
/// `extra` is nonzero if the caller gave connect data or QOS. `frame` is 8 bytes.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspConnect")>]
let connect (s: int64) (handle: int64) (name: int64) (length: int64) (extra: int64) (frame: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        let result =
            if name = 0L || length < 16L then Fault
            elif extra <> 0L then Unsupported
            elif word16 name <> 2L then FamilyUnsupported
            else
                ptrWrite64 frame 0L
                ptrWrite32 frame (ptrRead32 (name + 4L))
                ptrWrite16 (frame + 4L) (ptrRead16 (name + 2L))
                if unsigned32 frame = 0L || word16 (frame + 4L) = 0L then AddressUnavailable
                else
                    let started = beginConnect slot
                    if started < 0L then started
                    else endConnect s slot frame (transportCall s OpConnect frame 6L 0L)
        unpin slot
        result

// --- transfer ----------------------------------------------------------------

/// The total length of a WSABUF array: Length 0 (u32), Buffer 8.
let private totalLength (buffers: int64) (count: int64) : int64 =
    if buffers = 0L then Fault
    elif count < 1L || count > MaxBuffers then Invalid
    else
        let mutable total = 0L
        let mutable index = 0L
        while total >= 0L && index < count do
            let length = unsigned32 (buffers + index * 16L)
            if length > 0L && ptrRead64 (buffers + index * 16L + 8L) = 0L then total <- Fault
            else
                total <- total + length
                if total > MaxInt then total <- Invalid
            index <- index + 1L
        total

/// Move data between the buffers and the transport. Receiving returns as soon as it has something;
/// sending goes on until all is sent, or without blocking until the transport is full. Bytes already
/// moved are always reported: an error after them is left for the next call to find.
let private transfer (s: int64) (slot: int64) (op: int64) (shut: int64) (buffers: int64) (count: int64) (limit: int64) : int64 =
    let blocking = (readLocked slot Flags &&& NonBlocking) = 0L
    let mutable started = ticks 0L
    let mutable moved = 0L
    let mutable error = 0L
    let mutable index = 0L
    let mutable offset = 0L
    let mutable go = true
    while go && index < count do
        let length = unsigned32 (buffers + index * 16L)
        if offset >= length then
            index <- index + 1L
            offset <- 0L
        else
            let left = length - offset
            let want = if left < MaxTransfer then left else MaxTransfer
            let result = call s slot op (ptrRead64 (buffers + index * 16L + 8L) + offset) want
            if result > 0L && result <= want then
                moved <- moved + result
                offset <- offset + result
                started <- ticks 0L
                if op = OpRecv && result < want then go <- false
            elif result = 0L && op = OpRecv then go <- false // The peer has finished.
            elif result = 0L || result = WouldBlock then
                if op = OpRecv && moved > 0L then go <- false
                elif not blocking then
                    error <- WouldBlock
                    go <- false
                else
                    error <- pause slot shut started limit
                    if error <> 0L then go <- false
            else
                // Without a token the socket was closed or shut down meanwhile, which says more.
                error <- check slot shut
                if error = 0L then
                    error <- failure result
                    breakOff slot shut error
                go <- false
    if moved > 0L then moved else error

let private transferOn (s: int64) (handle: int64) (op: int64) (shut: int64) (buffers: int64) (count: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        let result =
            let total = totalLength buffers count
            if total < 0L then total
            else
                let ready = check slot shut
                if ready < 0L || total = 0L then ready
                else
                    let own = readLocked slot (if op = OpRecv then RecvTimeout else SendTimeout)
                    transfer s slot op shut buffers count (if own = 0L then DefaultWaitMs else own)
        unpin slot
        result

/// No flags are supported: the transport can neither peek nor send urgent data.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspSend")>]
let send (s: int64) (handle: int64) (buffers: int64) (count: int64) (flags: int64) : int64 =
    if flags <> 0L then Unsupported else transferOn s handle OpSend ShutSend buffers count

[<UnmanagedCallersOnly(EntryPoint = "RbtWspRecv")>]
let recv (s: int64) (handle: int64) (buffers: int64) (count: int64) (flags: int64) : int64 =
    if flags <> 0L then Unsupported else transferOn s handle OpRecv ShutRecv buffers count

/// The transport cannot end one direction, so SD_SEND fails rather than leave the peer waiting for
/// an end that never comes. SD_RECEIVE is local, and SD_BOTH closes the connection.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspShutdown")>]
let shutdown (s: int64) (handle: int64) (how: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        enter 0L |> ignore
        let result =
            if how < 0L || how > 2L then Invalid
            elif has slot Closing then NotSocket
            elif load slot State <> Connected then NotConnected
            elif how = 1L then Unsupported
            else
                mark slot (if how = 0L then ShutRecv else ShutRecv ||| ShutSend ||| Retired)
                0L
        let retired = takeRetired slot
        leave 0L |> ignore
        closeToken s retired
        unpin slot
        result

// --- select ------------------------------------------------------------------

/// What a pinned socket is ready for, as 1 read, 2 write, 4 except; or NotSocket once closed.
let private readiness (s: int64) (slot: int64) : int64 =
    let polled = call s slot OpPoll 0L 0L
    enter 0L |> ignore
    let state = load slot State
    let result =
        if has slot Closing then NotSocket
        elif state = Failed then 4L
        elif state <> Connected then 0L
        else
            let polled = if polled = WouldBlock then 0L else polled
            // After an error or a shutdown, calls fail at once: that is ready, too.
            let ended = polled < 0L || (polled &&& PollEnded) <> 0L
            let readable = ended || has slot ShutRecv || load slot RecvError <> 0L || (polled &&& PollRead) <> 0L
            let writable = ended || has slot ShutSend || load slot SendError <> 0L || (polled &&& PollWrite) <> 0L
            (if readable then 1L else 0L) ||| (if writable then 2L else 0L)
    leave 0L |> ignore
    result

/// fd_set: Count 0 (u32), Sockets 8 (u64 each).
let private setCount (set: int64) : int64 = if set = 0L then 0L else unsigned32 set

/// Pin one set's sockets into `pins`. False if one is not ours; those before it stay pinned.
let private pinSet (s: int64) (set: int64) (count: int64) (pins: int64) : bool =
    let mutable good = true
    let mutable index = 0L
    while good && index < count do
        let slot = pin s (ptrRead64 (set + 8L + index * 8L))
        ptrWrite64 (pins + index * 8L) slot
        good <- slot <> 0L
        index <- index + 1L
    good

let private unpinSet (count: int64) (pins: int64) : unit =
    let mutable index = 0L
    while index < count do
        let slot = ptrRead64 (pins + index * 8L)
        if slot <> 0L then unpin slot
        index <- index + 1L

/// Bit i of `mask` tells whether socket i is ready for `interest`. Returns their number or an error.
let private scanSet (s: int64) (count: int64) (pins: int64) (interest: int64) (mask: int64) : int64 =
    let mutable bits = 0L
    let mutable ready = 0L
    let mutable index = 0L
    while ready >= 0L && index < count do
        let state = readiness s (ptrRead64 (pins + index * 8L))
        if state < 0L then ready <- state
        elif (state &&& interest) <> 0L then
            bits <- bits ||| (1L <<< int index)
            ready <- ready + 1L
        index <- index + 1L
    ptrWrite64 mask bits
    ready

let private keepReady (set: int64) (count: int64) (mask: int64) : unit =
    if set <> 0L then
        let bits = ptrRead64 mask
        let mutable kept = 0L
        let mutable index = 0L
        while index < count do
            if (bits &&& (1L <<< int index)) <> 0L then
                ptrWrite64 (set + 8L + kept * 8L) (ptrRead64 (set + 8L + index * 8L))
                kept <- kept + 1L
            index <- index + 1L
        ptrWrite32 set (int kept)

/// Milliseconds of a timeval (two i32), rounded up; negative if it is invalid.
let private timeLimit (time: int64) : int64 =
    if time = 0L then DefaultWaitMs
    else
        let seconds = signed32 time
        let micros = signed32 (time + 4L)
        if seconds < 0L || micros < 0L then Invalid
        else
            let total = seconds * 1000L + (micros + 999L) / 1000L
            if total > MaxInt then MaxInt else total

// The frame: three result masks, a spare word, then the pinned slots of each set.
let [<Literal>] FramePins = 32L
let [<Literal>] FrameSet = 512L // SlotCount * 8

let private selectPinned (s: int64) (reads: int64) (writes: int64) (excepts: int64) (limit: int64) (endless: bool) (frame: int64) : int64 =
    let readCount = setCount reads
    let writeCount = setCount writes
    let exceptCount = setCount excepts
    let readPins = frame + FramePins
    let writePins = readPins + FrameSet
    let exceptPins = writePins + FrameSet
    let first =
        ptrRead64 (if readCount > 0L then readPins elif writeCount > 0L then writePins else exceptPins)
    let started = ticks 0L
    let mutable result = 0L
    let mutable go = true
    while go do
        result <- scanSet s readCount readPins 1L frame
        if result >= 0L then
            let more = scanSet s writeCount writePins 2L (frame + 8L)
            result <- if more < 0L then more else result + more
        if result >= 0L then
            let more = scanSet s exceptCount exceptPins 4L (frame + 16L)
            result <- if more < 0L then more else result + more
        let waited = elapsed started
        if result <> 0L || waited >= limit then go <- false
        else
            let step = if waited < 20L then 1L elif waited < 200L then 4L else 10L
            let left = limit - waited
            waitEvent (load first EventHandle) (if step < left then step else left) |> ignore
    if result = 0L && endless then result <- TimedOut
    // The sets are only changed on success.
    if result >= 0L then
        keepReady reads readCount frame
        keepReady writes writeCount (frame + 8L)
        keepReady excepts exceptCount (frame + 16L)
    result

/// There are only SlotCount sockets, so a larger set cannot be valid. Sockets of other providers
/// are refused: they cannot be waited for here. Without a timeout the caller may rely on a ready
/// socket, so reaching the limit is then an error and not 0. `frame` is 1568 bytes.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspSelect")>]
let select (s: int64) (reads: int64) (writes: int64) (excepts: int64) (time: int64) (frame: int64) : int64 =
    let readCount = setCount reads
    let writeCount = setCount writes
    let exceptCount = setCount excepts
    let limit = timeLimit time
    if limit < 0L then limit
    elif readCount + writeCount + exceptCount = 0L then Invalid
    elif readCount > SlotCount || writeCount > SlotCount || exceptCount > SlotCount then Invalid
    else
        let words = (FramePins + 3L * FrameSet) / 8L
        let mutable index = 0L
        while index < words do
            ptrWrite64 (frame + index * 8L) 0L
            index <- index + 1L
        let readPins = frame + FramePins
        let writePins = readPins + FrameSet
        let exceptPins = writePins + FrameSet
        let ours =
            pinSet s reads readCount readPins
            && pinSet s writes writeCount writePins
            && pinSet s excepts exceptCount exceptPins
        let result = if ours then selectPinned s reads writes excepts limit (time = 0L) frame else NotSocket
        unpinSet readCount readPins
        unpinSet writeCount writePins
        unpinSet exceptCount exceptPins
        result

// --- options and names -------------------------------------------------------

/// FIONBIO only. The input is a u_long.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspIoctl")>]
let ioctl (s: int64) (handle: int64) (code: int64) (input: int64) (length: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        let result =
            if code <> 0x8004667EL then Unsupported
            elif input = 0L || length < 4L then Fault
            else
                let on = ptrRead32 input <> 0
                enter 0L |> ignore
                if on then mark slot NonBlocking
                elif has slot NonBlocking then store slot Flags (load slot Flags - NonBlocking)
                leave 0L |> ignore
                0L
        unpin slot
        result

let private returnInt (value: int64) (target: int64) (length: int64) : int64 =
    if signed32 length < 4L then Fault
    else
        ptrWrite32 target (int value)
        ptrWrite32 length 4
        0L

let private returnInfo (s: int64) (slot: int64) (target: int64) (length: int64) : int64 =
    let room = signed32 length
    ptrWrite32 length (int InfoBytes)
    if room < InfoBytes then Fault
    else
        let mutable offset = 0L
        while offset < InfoBytes do
            ptrWrite32 (target + offset) (ptrRead32 (s + Info + offset))
            offset <- offset + 4L
        ptrWrite32 (target + InfoCatalogId) (int (readLocked slot CatalogId))
        0L

/// SO_ERROR reports a failed connect once.
let private takeConnectError (slot: int64) : int64 =
    enter 0L |> ignore
    let error = load slot ConnectError
    store slot ConnectError 0L
    leave 0L |> ignore
    error

/// `length` is the address of an int. ws2_32 asks for SO_PROTOCOL_INFOW to learn whose a socket is,
/// so NotSocket must come before every other error.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspGetOption")>]
let getOption (s: int64) (handle: int64) (level: int64) (option: int64) (target: int64) (length: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        let result =
            if target = 0L || length = 0L then Fault
            elif level <> 0xFFFFL then NoProtocolOption
            elif option = 0x1007L then
                if signed32 length < 4L then Fault else returnInt (takeConnectError slot) target length
            elif option = 0x1008L then returnInt 1L target length
            elif option = 0x1006L then returnInt (readLocked slot RecvTimeout) target length
            elif option = 0x1005L then returnInt (readLocked slot SendTimeout) target length
            elif option = 0x2005L then returnInfo s slot target length
            else NoProtocolOption
        unpin slot
        result

/// Timeouts only. An option that would have no effect fails instead of pretending.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspSetOption")>]
let setOption (s: int64) (handle: int64) (level: int64) (option: int64) (value: int64) (length: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        let result =
            if level <> 0xFFFFL || (option <> 0x1005L && option <> 0x1006L) then NoProtocolOption
            elif value = 0L || length < 4L then Fault
            else
                let time = unsigned32 value
                enter 0L |> ignore
                store slot (if option = 0x1006L then RecvTimeout else SendTimeout) time
                leave 0L |> ignore
                0L
        unpin slot
        result

let private writeAddress (target: int64) (peer: int64) : unit =
    ptrWrite16 target 2
    ptrWrite16 (target + 2L) (int ((peer >>> 32) &&& 0xFFFFL))
    ptrWrite32 (target + 4L) (int (peer &&& 0xFFFFFFFFL))
    ptrWrite64 (target + 8L) 0L

[<UnmanagedCallersOnly(EntryPoint = "RbtWspPeerName")>]
let peerName (s: int64) (handle: int64) (name: int64) (length: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        let result =
            if name = 0L || length = 0L || signed32 length < 16L then Fault
            elif readLocked slot State <> Connected then NotConnected
            else
                writeAddress name (readLocked slot Peer)
                ptrWrite32 length 16
                0L
        unpin slot
        result

/// Tell a slot that cannot do something from a handle that is no socket at all.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspUnsupported")>]
let unsupported (s: int64) (handle: int64) : int64 =
    let slot = pin s handle
    if slot = 0L then NotSocket
    else
        unpin slot
        Unsupported

// --- address text ------------------------------------------------------------
// ws2_32 sends WSAAddressToString and WSAStringToAddress for AF_INET to the first provider of that
// family in the catalog. These keep both working if that is this one.

/// Write a decimal number at `start` and return the position after it. Only constant divisors: a
/// variable one brings in the divide-by-zero exception, and with it the heap.
let private putNumber (text: int64) (start: int64) (value: int64) : int64 =
    let mutable finish = start + 1L
    let mutable rest = value / 10L
    while rest > 0L do
        finish <- finish + 1L
        rest <- rest / 10L
    let mutable at = finish
    rest <- value
    while at > start do
        at <- at - 1L
        ptrWrite16 (text + at * 2L) (0x30 + int (rest % 10L))
        rest <- rest / 10L
    finish

/// "a.b.c.d", then ":port" unless it is 0. `length` counts characters with the terminator.
/// `frame` is 48 bytes.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspAddressToText")>]
let addressToText (address: int64) (size: int64) (text: int64) (length: int64) (frame: int64) : int64 =
    if address = 0L || text = 0L || length = 0L then Fault
    elif size < 16L || word16 address <> 2L then Invalid
    else
        let mutable at = 0L
        let mutable part = 0L
        while part < 4L do
            if part > 0L then
                ptrWrite16 (frame + at * 2L) 0x2E
                at <- at + 1L
            at <- putNumber frame at (byte8 (address + 4L + part))
            part <- part + 1L
        let port = (byte8 (address + 2L) <<< 8) ||| byte8 (address + 3L)
        if port <> 0L then
            ptrWrite16 (frame + at * 2L) 0x3A
            at <- putNumber frame (at + 1L) port
        ptrWrite16 (frame + at * 2L) 0
        let needed = at + 1L
        let room = unsigned32 length
        ptrWrite32 length (int needed)
        if room < needed then Fault
        else
            let mutable index = 0L
            while index < needed do
                ptrWrite16 (text + index * 2L) (ptrRead16 (frame + index * 2L))
                index <- index + 1L
            0L

/// The number at `at` with its digit count, as value ||| (digits <<< 32); -1 if there is none, or
/// it has more than `digits` digits or exceeds `most`.
let private readNumber (text: int64) (at: int64) (digits: int64) (most: int64) : int64 =
    let mutable value = 0L
    let mutable count = 0L
    let mutable c = word16 (text + at * 2L)
    while count <= digits && c >= 0x30L && c <= 0x39L do
        value <- value * 10L + (c - 0x30L)
        count <- count + 1L
        c <- word16 (text + (at + count) * 2L)
    if count = 0L || count > digits || value > most then -1L else value ||| (count <<< 32)

/// Exactly "a.b.c.d" or "a.b.c.d:port", in decimal.
[<UnmanagedCallersOnly(EntryPoint = "RbtWspTextToAddress")>]
let textToAddress (text: int64) (family: int64) (address: int64) (length: int64) : int64 =
    if text = 0L || address = 0L || length = 0L then Fault
    elif family <> 2L then Invalid
    elif signed32 length < 16L then
        ptrWrite32 length 16
        Fault
    else
        let mutable good = true
        let mutable at = 0L
        let mutable part = 0L
        let mutable host = 0L // Network order, as in memory.
        while good && part < 4L do
            if part > 0L then
                good <- word16 (text + at * 2L) = 0x2EL
                at <- at + 1L
            if good then
                let number = readNumber text at 3L 255L
                if number < 0L then good <- false
                else
                    host <- host ||| ((number &&& 0xFFL) <<< int (part * 8L))
                    at <- at + (number >>> 32)
            part <- part + 1L
        let mutable port = 0L
        if good && word16 (text + at * 2L) = 0x3AL then
            let number = readNumber text (at + 1L) 5L 65535L
            if number < 0L then good <- false
            else
                port <- number &&& 0xFFFFL
                at <- at + 1L + (number >>> 32)
        if not good || word16 (text + at * 2L) <> 0L then Invalid
        else
            let swapped = ((port &&& 0xFFL) <<< 8) ||| (port >>> 8)
            writeAddress address (host ||| (swapped <<< 32))
            ptrWrite32 length 16
            0L
