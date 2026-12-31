/// winhttp.dll: synchronous WinHTTP for one process, over the launch's Web provider (WebGrant.fs).
///
/// winhttp.c holds the signatures and the Win32 calls. This file keeps handles, options and
/// timeouts, and turns calls into provider operations. The DLL has no authority: WebGrant
/// checks every request itself and does all HTTP and TLS.
///
/// `s` is the address of the state block in winhttp.c, laid out as below. Entries return a
/// result >= 0 or a negated error. Nothing allocates.
///
/// Concurrency: slot fields are used with the lock held, or by the one operation that holds the
/// request (Busy). An operation pins its slot (Refs), so closing the handle meanwhile ends the
/// operation, which then releases the slot. No provider call or wait happens under the lock.
module WinHttp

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

/// ../resources/transport.S
[<CompilerIntrinsic("win64:RbtResourceCall")>]
let private resource (service: int64) (op: int64) (buffer: int64) (length: int64) : int64 = failwith "intrinsic"

// winhttp.c. Results not described here mean nothing.
[<CompilerIntrinsic("win64:RbtHttpLock")>]
let private enter (unused: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtHttpUnlock")>]
let private leave (unused: int64) : int64 = failwith "intrinsic"
/// Milliseconds, 32 bits, wrapping.
[<CompilerIntrinsic("win64:RbtHttpTicks")>]
let private ticks (unused: int64) : int64 = failwith "intrinsic"
[<CompilerIntrinsic("win64:RbtHttpSleep")>]
let private sleep (milliseconds: int64) : int64 = failwith "intrinsic"
/// Doorbell-only wakeup (0x10B0) for zero-copy SPSC rbt_ring WinHTTP requests.
[<CompilerIntrinsic("win64:RbtHttpDoorbell")>]
let private doorbell (op: int64) (arg1: int64) (arg2: int64) : int64 = failwith "intrinsic"

// --- state block (winhttp.c reserves the space) --------------------------------

let [<Literal>] SlotCount = 32L
let [<Literal>] SlotBytes = 4736L
let [<Literal>] RingBase = 151552L // 32 * 4736: optional shared SPSC rbt_ring base (0 = legacy RbtResourceCall)

// Shared SPSC rbt_ring layout (matches WebGrant.WebRing):
let [<Literal>] RingSqHead = 0L
let [<Literal>] RingSqTail = 64L
let [<Literal>] RingSqWaiting = 128L
let [<Literal>] RingCqHead = 192L
let [<Literal>] RingCqTail = 256L
let [<Literal>] RingCqWaiting = 320L
let [<Literal>] RingMaskOff = 384L
let [<Literal>] RingPagesOff = 392L
let [<Literal>] RingDoorbellsOff = 400L
let [<Literal>] RingSqBase = 512L
let [<Literal>] RingCqBase = 1024L
let [<Literal>] RingEntryBytes = 24L

// One slot. Refs = 0 means it is free; an open handle holds one reference itself.
let [<Literal>] Refs = 0L
let [<Literal>] Generation = 8L // Survives reuse, so an old handle stays invalid.
let [<Literal>] Kind = 16L
let [<Literal>] Busy = 24L
let [<Literal>] Closing = 32L
let [<Literal>] Token = 40L // The provider's request, or 0.
// Inherited from the session by its connections, and from them by their requests. 0 is no limit.
let [<Literal>] ConnectTimeout = 48L
let [<Literal>] SendTimeout = 56L
let [<Literal>] ReceiveTimeout = 64L
let [<Literal>] ResponseTimeout = 72L
let [<Literal>] Options = 80L // WebGrant send options.
let [<Literal>] Port = 88L
let [<Literal>] AgentBytes = 96L
let [<Literal>] HostBytes = 104L
let [<Literal>] Host = 112L // ASCII, at most HostLimit.
let [<Literal>] HostLimit = 253L
let [<Literal>] Agent = 368L // ASCII, at most AgentLimit.
let [<Literal>] AgentLimit = 256L
let [<Literal>] Buffer = 640L // One provider message.
let [<Literal>] BufferBytes = 4096L

// Kind, and WINHTTP_OPTION_HANDLE_TYPE
let [<Literal>] Session = 1L
let [<Literal>] Connection = 2L
let [<Literal>] Request = 3L

// --- provider (WebGrant.fs) ------------------------------------------------------

let [<Literal>] ServiceWeb = 5L
let [<Literal>] OpOpen = 1L
let [<Literal>] OpHeader = 2L
let [<Literal>] OpSend = 3L
let [<Literal>] OpStep = 4L
let [<Literal>] OpWrite = 5L
let [<Literal>] OpReceive = 6L
let [<Literal>] OpQuery = 7L
let [<Literal>] OpRead = 8L
let [<Literal>] OpAvailable = 9L
let [<Literal>] OpClose = 10L

let [<Literal>] ModeAdd = 1L
let [<Literal>] ModeIfNew = 2L
let [<Literal>] ModeReplace = 4L
let [<Literal>] ModeComma = 8L
let [<Literal>] ModeSemicolon = 16L
let [<Literal>] ModeContinue = 32L

let [<Literal>] Follow = 1L
let [<Literal>] Tls12 = 2L
let [<Literal>] Tls13 = 4L

let [<Literal>] Pending = -100L

// --- errors, negated ---------------------------------------------------------------

let [<Literal>] InvalidHandle = -6L
let [<Literal>] NotSupported = -50L
let [<Literal>] InvalidParameter = -87L
let [<Literal>] InsufficientBuffer = -122L
let [<Literal>] OutOfHandles = -12001L
let [<Literal>] TimedOut = -12002L
let [<Literal>] InternalError = -12004L
let [<Literal>] InvalidUrl = -12005L
let [<Literal>] InvalidOption = -12009L
let [<Literal>] Cancelled = -12017L
let [<Literal>] WrongType = -12018L
let [<Literal>] WrongState = -12019L
let [<Literal>] InvalidHeader = -12153L
let [<Literal>] InvalidQuery = -12154L

/// A provider result as a negated Win32 error.
let private failure (result: int64) : int64 =
    if result = -1L then -5L // ERROR_ACCESS_DENIED: not granted, or no longer
    elif result = -101L then InvalidParameter
    elif result = -102L || result = -103L then WrongState
    elif result = -104L then OutOfHandles
    elif result = -105L then -12029L // CANNOT_CONNECT
    elif result = -106L then -12030L // CONNECTION_ERROR
    elif result = -107L then -12175L // SECURE_FAILURE
    elif result = -108L then -12152L // INVALID_SERVER_RESPONSE
    elif result = -109L then -12156L // REDIRECT_FAILED
    elif result = -110L then -12032L // RESEND_REQUEST
    elif result = -111L then -12150L // HEADER_NOT_FOUND
    elif result = -112L then -12155L // HEADER_ALREADY_EXISTS
    elif result = -113L then TimedOut
    else InternalError

// --- helpers -------------------------------------------------------------------------

let private unsigned32 (address: int64) : int64 = int64 (ptrRead32 address) &&& 0xFFFFFFFFL
let private byte8 (address: int64) : int64 = int64 (ptrRead8 address) &&& 0xFFL
let private word16 (address: int64) : int64 = int64 (ptrRead16 address) &&& 0xFFFFL
let private put32 (address: int64) (value: int64) : unit = ptrWrite32 address (int value)
let private put8 (address: int64) (value: int64) : unit = ptrWrite8 address (int value)

let private load (slot: int64) (field: int64) : int64 = ptrRead64 (slot + field)
let private store (slot: int64) (field: int64) (value: int64) : unit = ptrWrite64 (slot + field) value
let private elapsed (started: int64) : int64 = (ticks 0L - started) &&& 0xFFFFFFFFL

let private copy (target: int64) (source: int64) (size: int64) : unit =
    let mutable i = 0L
    while i + 8L <= size do
        ptrWrite64 (target + i) (ptrRead64 (source + i))
        i <- i + 8L
    while i < size do
        ptrWrite8 (target + i) (ptrRead8 (source + i))
        i <- i + 1L

/// The length of a string, or limit + 1 if it is longer than that.
let private wideLength (text: int64) (limit: int64) : int64 =
    let mutable n = 0L
    while n <= limit && word16 (text + 2L * n) <> 0L do n <- n + 1L
    n

/// Copy characters of 1 or 2 bytes as ASCII. False if one is not visible ASCII, space or tab.
let private putText (target: int64) (source: int64) (width: int64) (count: int64) : bool =
    let mutable ok = true
    let mutable i = 0L
    while ok && i < count do
        let c = if width = 2L then word16 (source + 2L * i) else byte8 (source + i)
        if (c < 0x20L && c <> 9L) || c > 0x7EL then ok <- false
        else put8 (target + i) c
        i <- i + 1L
    ok

// --- slots ---------------------------------------------------------------------------

let private slotAt (s: int64) (index: int64) : int64 = s + index * SlotBytes
let private handleOf (s: int64) (slot: int64) : int64 =
    (load slot Generation <<< 8) ||| ((slot - s) / SlotBytes + 1L)

/// Find an open handle and pin it: the slot, or a negated error. Kind 0 accepts every kind.
let private pin (s: int64) (handle: int64) (kind: int64) : int64 =
    let index = (handle &&& 0xFFL) - 1L
    if index < 0L || index >= SlotCount then InvalidHandle
    else
        let slot = slotAt s index
        enter 0L |> ignore
        let result =
            if load slot Refs = 0L || load slot Closing <> 0L || handleOf s slot <> handle then InvalidHandle
            elif kind <> 0L && load slot Kind <> kind then WrongType
            else
                store slot Refs (load slot Refs + 1L)
                slot
        leave 0L |> ignore
        result

/// Submit a WebGrant op over the attached SPSC shared-memory ring (0x10B0 doorbell only),
/// or fall back to legacy RbtResourceCall when no ring is mapped.
let private invokeWeb (s: int64) (op: int64) (buffer: int64) (length: int64) : int64 =
    let ring = ptrRead64 (s + RingBase)
    if ring = 0L then resource ServiceWeb op buffer length
    else
        let mask = unsigned32 (ring + RingMaskOff)
        let depth = mask + 1L
        let sqHead = unsigned32 (ring + RingSqHead)
        let sqTail = unsigned32 (ring + RingSqTail)
        if ((sqHead - sqTail) &&& 0xFFFFFFFFL) >= depth then Pending
        else
            let slotIdx = sqHead &&& mask
            let pagesBase = ptrRead64 (ring + RingPagesOff)
            let sharedPage = pagesBase + slotIdx * BufferBytes
            if length > 0L then copy sharedPage buffer length
            let sqe = ring + RingSqBase + slotIdx * RingEntryBytes
            ptrWrite32 sqe (int op)
            ptrWrite32 (sqe + 4L) (int slotIdx)
            ptrWrite32 (sqe + 8L) (int length)
            ptrWrite64 (sqe + 16L) 0L
            ptrWrite32 (ring + RingSqHead) (int ((sqHead + 1L) &&& 0xFFFFFFFFL))
            if unsigned32 (ring + RingSqWaiting) <> 0L then
                ptrWrite64 (ring + RingDoorbellsOff) (ptrRead64 (ring + RingDoorbellsOff) + 1L)
                doorbell 2L 0L 0L |> ignore
            let cqTail = unsigned32 (ring + RingCqTail)
            let mutable spins = 0L
            while unsigned32 (ring + RingCqHead) = cqTail && spins < 4096L do
                spins <- spins + 1L
            if unsigned32 (ring + RingCqHead) = cqTail then
                ptrWrite32 (ring + RingCqWaiting) 1
                if unsigned32 (ring + RingCqHead) = cqTail then
                    ptrWrite64 (ring + RingDoorbellsOff) (ptrRead64 (ring + RingDoorbellsOff) + 1L)
                    doorbell 2L 0L 0L |> ignore
                ptrWrite32 (ring + RingCqWaiting) 0
            if unsigned32 (ring + RingCqHead) = cqTail then Pending
            else
                let cqIdx = cqTail &&& mask
                let cqe = ring + RingCqBase + cqIdx * RingEntryBytes
                let result = ptrRead64 (cqe + 16L)
                let replyPage = pagesBase + (unsigned32 (cqe + 4L) &&& mask) * BufferBytes
                if result > 0L && result <= BufferBytes then copy buffer replyPage result
                ptrWrite32 (ring + RingCqTail) (int ((cqTail + 1L) &&& 0xFFFFFFFFL))
                result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpAttachRing")>]
let attachRing (s: int64) (ring: int64) : int64 =
    enter 0L |> ignore
    ptrWrite64 (s + RingBase) ring
    leave 0L |> ignore
    0L

/// The last user of a closed request also ends it at the provider, before the slot is free.
let private unpin (s: int64) (slot: int64) : unit =
    enter 0L |> ignore
    let last = load slot Refs = 1L
    let token = if last then load slot Token else 0L
    if token = 0L then store slot Refs (load slot Refs - 1L)
    else store slot Token 0L
    leave 0L |> ignore
    if token <> 0L then
        put32 (slot + Buffer) token
        invokeWeb s OpClose (slot + Buffer) 4L |> ignore
        enter 0L |> ignore
        store slot Refs (load slot Refs - 1L)
        leave 0L |> ignore

/// Pin a request for an operation, which has it and its buffer alone until release.
let private acquire (s: int64) (handle: int64) : int64 =
    let slot = pin s handle Request
    if slot < 0L then slot
    else
        enter 0L |> ignore
        let busy = load slot Busy
        store slot Busy 1L
        leave 0L |> ignore
        if busy = 0L then slot
        else
            unpin s slot
            WrongState

let private release (s: int64) (slot: int64) : unit =
    enter 0L |> ignore
    store slot Busy 0L
    leave 0L |> ignore
    unpin s slot

/// A cleared slot with two references: the handle's own and the caller's pin. It inherits
/// the settings and text of the parent slot, if there is one.
let private allocate (s: int64) (kind: int64) (parent: int64) : int64 =
    enter 0L |> ignore
    let mutable found = 0L
    let mutable index = 0L
    while found = 0L && index < SlotCount do
        let slot = slotAt s index
        if load slot Refs = 0L then found <- slot
        index <- index + 1L
    if found <> 0L then
        let generation = load found Generation + 1L
        let mutable field = 0L
        while field < Buffer do
            store found field (if parent <> 0L && field >= ConnectTimeout then load parent field else 0L)
            field <- field + 8L
        store found Generation generation
        store found Kind kind
        store found Refs 2L
    leave 0L |> ignore
    if found = 0L then OutOfHandles else found

/// Drop the handle's own reference to a pinned slot. False if someone else did.
let private closePinned (slot: int64) : bool =
    enter 0L |> ignore
    let first = load slot Closing = 0L
    if first then
        store slot Closing 1L
        store slot Refs (load slot Refs - 1L)
    leave 0L |> ignore
    first

/// Finish an open: the new handle, or the error after giving the slot back.
let private finishOpen (s: int64) (slot: int64) (error: int64) : int64 =
    let handle = handleOf s slot
    if error <> 0L then closePinned slot |> ignore
    unpin s slot
    if error <> 0L then error else handle

// --- provider calls --------------------------------------------------------------------

/// Start a message in the slot's buffer. The kernel copies through the page tables, so touch
/// the last page here; writing the message touches the first.
let private message (slot: int64) : int64 =
    let buffer = slot + Buffer
    ptrWrite8 (buffer + BufferBytes - 1L) 0
    put32 buffer (load slot Token)
    buffer

/// A call that never waits: the reply's size, or a negated error.
let private call (s: int64) (slot: int64) (op: int64) (length: int64) : int64 =
    let result = invokeWeb s op (slot + Buffer) length
    if result < 0L then failure result else result

/// Repeat a call while it is pending. The message stays intact meanwhile.
let private await (s: int64) (slot: int64) (op: int64) (length: int64) (timeout: int64) : int64 =
    let started = ticks 0L
    let mutable result = Pending
    while result = Pending do
        let got = invokeWeb s op (slot + Buffer) length
        if got >= 0L then result <- got
        elif got <> Pending then result <- failure got
        else
            enter 0L |> ignore
            let closing = load slot Closing <> 0L
            leave 0L |> ignore
            let waited = elapsed started
            if closing then result <- Cancelled
            elif timeout > 0L && waited >= timeout then result <- TimedOut
            else sleep (if waited < 20L then 1L elif waited < 200L then 4L else 10L) |> ignore
    result

// --- session and connection --------------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpOpen")>]
let openSession (s: int64) (agent: int64) (access: int64) (proxy: int64) (flags: int64) : int64 =
    let length = if agent = 0L then 0L else wideLength agent AgentLimit
    // Default, none and automatic all mean no proxy here, as none is configured. A named
    // proxy, and an asynchronous session, would need what the grant does not give.
    if (access <> 0L && access <> 1L && access <> 4L) || proxy <> 0L || flags <> 0L then NotSupported
    elif length > AgentLimit then InvalidParameter
    else
        let slot = allocate s Session 0L
        if slot < 0L then slot
        else
            store slot ConnectTimeout 60000L
            store slot SendTimeout 30000L
            store slot ReceiveTimeout 30000L
            store slot ResponseTimeout 90000L
            store slot Options (Follow ||| Tls12 ||| Tls13)
            store slot AgentBytes length
            finishOpen s slot (if putText (slot + Agent) agent 2L length then 0L else InvalidParameter)

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpConnect")>]
let connect (s: int64) (session: int64) (host: int64) (port: int64) : int64 =
    let length = wideLength host HostLimit
    if length = 0L || length > HostLimit then InvalidUrl
    else
        let parent = pin s session Session
        if parent < 0L then parent
        else
            let slot = allocate s Connection parent
            unpin s parent
            if slot < 0L then slot
            else
                store slot Port port
                store slot HostBytes length
                finishOpen s slot (if putText (slot + Host) host 2L length then 0L else InvalidUrl)

// --- request --------------------------------------------------------------------------------

let private hexDigit (value: int64) : int64 = if value < 10L then value + 48L else value + 55L

/// Characters that Windows escapes in a target, apart from those above 0x7E.
let private isUnsafe (c: int64) : bool =
    c = 0x20L || c = 0x22L || c = 0x3CL || c = 0x3EL || c = 0x5CL || c = 0x5EL || c = 0x60L
    || c = 0x7BL || c = 0x7CL || c = 0x7DL

/// Write a target as ASCII, escaping what a request line cannot carry as UTF-8: the end, or 0 if
/// it is invalid or needs more room. Escapes: 1 percent signs too, 2 none, 4 none in the query.
let private putTarget (start: int64) (limit: int64) (text: int64) (escapes: int64) : int64 =
    let mutable at = start
    let mutable from = text
    let mutable inQuery = false
    if text = 0L || word16 text <> 0x2FL then
        put8 at 0x2FL
        at <- at + 1L
    while from <> 0L && at <> 0L && word16 from <> 0L do
        let first = word16 from
        from <- from + 2L
        // A lone surrogate becomes U+FFFD.
        let mutable c = first
        if first >= 0xD800L && first <= 0xDFFFL then
            let second = word16 from
            if first < 0xDC00L && second >= 0xDC00L && second <= 0xDFFFL then
                c <- 0x10000L + ((first - 0xD800L) <<< 10) + (second - 0xDC00L)
                from <- from + 2L
            else c <- 0xFFFDL
        if c = 0x3FL then inQuery <- true
        if c < 0x20L || c = 0x7FL || c = 0x23L then at <- 0L
        elif at + 12L > limit then at <- 0L
        elif (c < 0x7FL && not (isUnsafe c) && not (c = 0x25L && (escapes &&& 1L) <> 0L)) then
            put8 at c
            at <- at + 1L
        elif (escapes &&& 2L) <> 0L || (inQuery && (escapes &&& 4L) <> 0L) then at <- 0L
        else
            let size = if c < 0x80L then 1L elif c < 0x800L then 2L elif c < 0x10000L then 3L else 4L
            let mutable i = 0L
            while i < size do
                let bits = c >>> int (6L * (size - 1L - i))
                let value =
                    if size = 1L then c
                    elif i > 0L then 0x80L ||| (bits &&& 0x3FL)
                    elif size = 2L then 0xC0L ||| bits
                    elif size = 3L then 0xE0L ||| bits
                    else 0xF0L ||| bits
                put8 at 0x25L
                put8 (at + 1L) (hexDigit (value >>> 4))
                put8 (at + 2L) (hexDigit (value &&& 15L))
                at <- at + 3L
                i <- i + 1L
    at

/// Ask the provider for the request. It decides whether host, port and scheme are granted.
let private openAt (s: int64) (slot: int64) (verb: int64) (target: int64) (secure: bool) (escapes: int64) : int64 =
    let buffer = message slot
    let hostBytes = load slot HostBytes
    let verbLength = if verb = 0L then 0L else wideLength verb 32L
    let verbAt = buffer + 20L + hostBytes
    copy (buffer + 20L) (slot + Host) hostBytes
    if verbLength > 32L || not (putText verbAt verb 2L verbLength) then InvalidParameter
    else
        if verbLength = 0L then
            put8 verbAt 0x47L
            put8 (verbAt + 1L) 0x45L
            put8 (verbAt + 2L) 0x54L
        let verbBytes = if verbLength = 0L then 3L else verbLength
        let targetAt = verbAt + verbBytes
        let stop = putTarget targetAt (buffer + BufferBytes) target escapes
        if stop = 0L then InvalidUrl
        else
            let port = load slot Port
            put32 buffer (if secure then 1L else 0L)
            put32 (buffer + 4L) (if port <> 0L then port elif secure then 443L else 80L)
            put32 (buffer + 8L) hostBytes
            put32 (buffer + 12L) verbBytes
            put32 (buffer + 16L) (stop - targetAt)
            let result = call s slot OpOpen (stop - buffer)
            if result < 0L then result
            elif result <> 4L || unsigned32 buffer = 0L then InternalError
            else
                store slot Token (unsigned32 buffer)
                0L

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpOpenRequest")>]
let openRequest (s: int64) (connection: int64) (verb: int64) (target: int64) (flags: int64) : int64 =
    // Secure, the three escape flags, null codepage and bypass cache. The last two change
    // nothing: text is always UTF-8 and there is no proxy.
    if (flags &&& ~~~0x8001CCL) <> 0L then NotSupported
    else
        let parent = pin s connection Connection
        if parent < 0L then parent
        else
            let slot = allocate s Request parent
            unpin s parent
            if slot < 0L then slot
            else
                let escapes =
                    (if (flags &&& 4L) <> 0L then 1L else 0L) ||| (if (flags &&& 0x40L) <> 0L then 2L else 0L)
                    ||| (if (flags &&& 0x80L) <> 0L then 4L else 0L)
                finishOpen s slot (openAt s slot verb target ((flags &&& 0x800000L) <> 0L) escapes)

/// Give the provider one header, in parts if it is long.
let private putHeader (s: int64) (slot: int64) (mode: int64) (name: int64) (nameLength: int64)
                      (value: int64) (valueWidth: int64) (valueLength: int64) : int64 =
    if nameLength > 256L then InvalidHeader
    else
        let mutable result = 0L
        let mutable sent = 0L
        let mutable first = true
        while result = 0L && (first || sent < valueLength) do
            let buffer = message slot
            let nameBytes = if first then nameLength else 0L
            let room = BufferBytes - 16L - nameBytes
            let part = if valueLength - sent < room then valueLength - sent else room
            put32 (buffer + 4L) (if first then mode else ModeContinue)
            put32 (buffer + 8L) nameBytes
            put32 (buffer + 12L) part
            if not (putText (buffer + 16L) name 2L nameBytes)
               || not (putText (buffer + 16L + nameBytes) (value + sent * valueWidth) valueWidth part) then
                result <- InvalidHeader
            else result <- call s slot OpHeader (16L + nameBytes + part)
            sent <- sent + part
            first <- false
        result

let [<Literal>] MaxHeaderText = 32768L // As in WebGrant.fs.

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpAgent")>]
let agentHeader (s: int64) (handle: int64) (name: int64) : int64 =
    let slot = acquire s handle
    if slot < 0L then slot
    else
        let size = load slot AgentBytes
        let result = if size = 0L then 0L else putHeader s slot ModeAdd name (wideLength name 256L) (slot + Agent) 1L size
        release s slot
        result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpHeader")>]
let header (s: int64) (handle: int64) (comma: int64) (name: int64) (value: int64) : int64 =
    let slot = acquire s handle
    if slot < 0L then slot
    else
        let mode = if comma <> 0L then ModeComma else ModeAdd
        let result = putHeader s slot mode name (wideLength name 256L) value 2L (wideLength value MaxHeaderText)
        release s slot
        result

let private isBlank (c: int64) : bool = c = 0x20L || c = 9L

/// Lines "Name: value" separated by CRLF, or by either character. Earlier lines stay if one fails.
let private putLines (s: int64) (slot: int64) (lines: int64) (length: int64) (mode: int64) : int64 =
    let mutable result = 0L
    let mutable at = 0L
    while result = 0L && at < length do
        let start = at
        let mutable colon = -1L
        while at < length && word16 (lines + 2L * at) <> 13L && word16 (lines + 2L * at) <> 10L do
            if colon < 0L && word16 (lines + 2L * at) = 0x3AL then colon <- at
            at <- at + 1L
        if at > start then
            if colon <= start then result <- InvalidHeader
            else
                let mutable first = colon + 1L
                let mutable last = at
                while first < last && isBlank (word16 (lines + 2L * first)) do first <- first + 1L
                while last > first && isBlank (word16 (lines + 2L * (last - 1L))) do last <- last - 1L
                result <- putHeader s slot mode (lines + 2L * start) (colon - start) (lines + 2L * first) 2L (last - first)
        at <- at + 1L
    result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpHeaders")>]
let headers (s: int64) (handle: int64) (lines: int64) (given: int64) (modifiers: int64) : int64 =
    // Twice the limit leaves room for line ends.
    let length = if given = 0xFFFFFFFFL then wideLength lines (2L * MaxHeaderText) else given
    let mode =
        (if (modifiers &&& 0x20000000L) <> 0L then ModeAdd else 0L)
        ||| (if (modifiers &&& 0x10000000L) <> 0L then ModeIfNew else 0L)
        ||| (if (modifiers &&& 0x80000000L) <> 0L then ModeReplace else 0L)
        ||| (if (modifiers &&& 0x40000000L) <> 0L then ModeComma else 0L)
        ||| (if (modifiers &&& 0x01000000L) <> 0L then ModeSemicolon else 0L)
    if mode = 0L || (modifiers &&& ~~~0xF1000000L) <> 0L || length > 2L * MaxHeaderText then InvalidParameter
    else
        let slot = acquire s handle
        if slot < 0L then slot
        else
            let result = putLines s slot lines length mode
            release s slot
            result

// --- sending ----------------------------------------------------------------------------------

/// The size on success. Data the provider accepted before an error is lost with the connection.
let private writeAll (s: int64) (slot: int64) (data: int64) (length: int64) : int64 =
    let mutable result = 0L
    let mutable sent = 0L
    while result = 0L && sent < length do
        let buffer = message slot
        let part = if length - sent < BufferBytes - 8L then length - sent else BufferBytes - 8L
        put32 (buffer + 4L) part
        copy (buffer + 8L) (data + sent) part
        result <- await s slot OpWrite (8L + part) (load slot SendTimeout)
        if result >= 0L then sent <- sent + part
    if result < 0L then result else length

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpSend")>]
let send (s: int64) (handle: int64) (data: int64) (length: int64) (total: int64) : int64 =
    // A total of 0 can also mean that the size is unknown; it is then what is given here.
    let size = if total = 0L then length else total
    if size < length then InvalidParameter
    else
        let slot = acquire s handle
        if slot < 0L then slot
        else
            let buffer = message slot
            put32 (buffer + 4L) (load slot Options)
            put32 (buffer + 8L) size
            // The first call starts, and is always pending or an error. Only steps repeat.
            let started = invokeWeb s OpSend buffer 12L
            let result =
                if started <> Pending then (if started < 0L then failure started else InternalError)
                else
                    message slot |> ignore
                    let connected = await s slot OpStep 4L (load slot ConnectTimeout)
                    if connected < 0L then connected else writeAll s slot data length
            release s slot
            result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpWrite")>]
let write (s: int64) (handle: int64) (data: int64) (length: int64) : int64 =
    let slot = acquire s handle
    if slot < 0L then slot
    else
        let result = writeAll s slot data length
        release s slot
        result

// --- receiving --------------------------------------------------------------------------------

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpReceive")>]
let receive (s: int64) (handle: int64) : int64 =
    let slot = acquire s handle
    if slot < 0L then slot
    else
        message slot |> ignore
        let result = await s slot OpReceive 4L (load slot ResponseTimeout)
        release s slot
        result

/// Fetch part of an attribute into the buffer, at 4: the number of bytes, or a negated error.
let private fetch (s: int64) (slot: int64) (info: int64) (index: int64) (offset: int64) (name: int64) (nameLength: int64) : int64 =
    let buffer = message slot
    put32 (buffer + 4L) (info &&& 0xFFFFL)
    put32 (buffer + 8L) index
    put32 (buffer + 12L) offset
    put32 (buffer + 16L) nameLength
    if not (putText (buffer + 20L) name 2L nameLength) then InvalidParameter
    else
        let result = call s slot OpQuery BufferBytes
        if result < 0L then result elif result < 4L then InternalError else result - 4L

/// The decimal number in the buffer, at 4, or an error.
let private parseNumber (slot: int64) (size: int64) (total: int64) (limit: int64) : int64 =
    let mutable value = if size = 0L || size <> total || size > 19L then InvalidQuery else 0L
    let mutable i = 0L
    while value >= 0L && i < size do
        let digit = byte8 (slot + Buffer + 4L + i) - 48L
        if digit < 0L || digit > 9L || value > (limit - digit) / 10L then value <- InvalidQuery
        else value <- value * 10L + digit
        i <- i + 1L
    value

let private queryAt (s: int64) (slot: int64) (info: int64) (name: int64) (nameLength: int64) (target: int64)
                    (lengthAt: int64) (indexAt: int64) : int64 =
    let room = unsigned32 lengthAt
    let index = if indexAt = 0L then 0L else unsigned32 indexAt
    let first = fetch s slot info index 0L name nameLength
    if first < 0L then first
    else
        let total = unsigned32 (slot + Buffer)
        let numeric = (info &&& 0x28000000L) <> 0L
        let bytes = if (info &&& 0x20000000L) <> 0L then 4L elif numeric then 8L else 2L * total
        let needed = if numeric then bytes else bytes + 2L
        let result =
            if numeric then
                let value = parseNumber slot first total (if bytes = 4L then 0xFFFFFFFFL else 0x7FFFFFFFFFFFFFFFL)
                if value < 0L then value
                elif target = 0L || room < needed then InsufficientBuffer
                else
                    put32 target value
                    if bytes = 8L then put32 (target + 4L) (value >>> 32)
                    0L
            elif target = 0L || room < needed then InsufficientBuffer
            else
                let mutable result = 0L
                let mutable size = first
                let mutable at = 0L
                while result = 0L && at < total do
                    if size <= 0L || size > total - at then result <- InternalError
                    else
                        let mutable i = 0L
                        while i < size do
                            ptrWrite16 (target + 2L * (at + i)) (ptrRead8 (slot + Buffer + 4L + i) &&& 0xFF)
                            i <- i + 1L
                        at <- at + size
                        if at < total then size <- fetch s slot info index at name nameLength
                if result = 0L then ptrWrite16 (target + 2L * total) 0
                result
        if result = 0L then
            put32 lengthAt bytes
            let kind = info &&& 0xFFFFL
            // Only named headers can repeat.
            if indexAt <> 0L && (kind < 18L || kind > 22L) then put32 indexAt (index + 1L)
        elif result = InsufficientBuffer then put32 lengthAt needed
        result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpQuery")>]
let query (s: int64) (handle: int64) (info: int64) (name: int64) (target: int64) (lengthAt: int64) (indexAt: int64) : int64 =
    // Of the modifiers, only numbers: no dates, and no request headers.
    let modifiers = info &&& 0xFFFF0000L
    let custom = (info &&& 0xFFFFL) = 0xFFFFL
    let nameLength = if custom && name <> 0L then wideLength name 256L else 0L
    if modifiers <> 0L && modifiers <> 0x20000000L && modifiers <> 0x08000000L then NotSupported
    elif custom && (nameLength = 0L || nameLength > 256L) then InvalidParameter
    else
        let slot = acquire s handle
        if slot < 0L then slot
        else
            let result = queryAt s slot info name nameLength target lengthAt indexAt
            release s slot
            result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpAvailable")>]
let available (s: int64) (handle: int64) : int64 =
    let slot = acquire s handle
    if slot < 0L then slot
    else
        let buffer = message slot
        let result = await s slot OpAvailable 4L (load slot ReceiveTimeout)
        let size = if result = 4L then unsigned32 buffer elif result < 0L then result else InternalError
        release s slot
        size

/// Fill the target, short only at the end of the body or before an error, which the next call reports.
[<UnmanagedCallersOnly(EntryPoint = "RbtHttpRead")>]
let read (s: int64) (handle: int64) (target: int64) (length: int64) : int64 =
    let slot = acquire s handle
    if slot < 0L then slot
    else
        let mutable result = 0L
        let mutable at = 0L
        let mutable go = length > 0L
        while go do
            let buffer = message slot
            let limit = if length - at < BufferBytes then length - at else BufferBytes
            put32 (buffer + 4L) limit
            let got = await s slot OpRead (if limit < 8L then 8L else limit) (load slot ReceiveTimeout)
            if got <= 0L then
                result <- got
                go <- false
            elif got > limit then
                result <- InternalError
                go <- false
            else
                copy (target + at) buffer got
                at <- at + got
                go <- at < length
        release s slot
        if at > 0L then at else result

// --- options --------------------------------------------------------------------------------------

/// The field of a timeout option, or 0.
let private timeoutField (option: int64) : int64 =
    if option = 3L then ConnectTimeout
    elif option = 5L then SendTimeout
    elif option = 6L then ReceiveTimeout
    elif option = 7L then ResponseTimeout
    else 0L

/// 0 and -1 both mean no limit.
let private timeoutOf (value: int64) : int64 = if value = 0xFFFFFFFFL || value < 0L then 0L else value

let private setOptions (slot: int64) (clear: int64) (set: int64) : int64 =
    store slot Options ((load slot Options &&& ~~~clear) ||| set)
    0L

let private applyOption (slot: int64) (option: int64) (value: int64) : int64 =
    let field = timeoutField option
    if field <> 0L then
        store slot field (timeoutOf value)
        0L
    elif option = 2L then 0L // RESOLVE_TIMEOUT: nothing is resolved.
    elif option = 31L then // SECURITY_FLAGS could only turn checks off.
        if value = 0L then 0L else NotSupported
    elif option = 63L then // DISABLE_FEATURE: cookies, authentication and keep-alive are never on.
        if load slot Kind <> Request then WrongType
        elif (value &&& ~~~15L) <> 0L then InvalidParameter
        elif (value &&& 2L) <> 0L then setOptions slot Follow 0L
        else 0L
    elif option = 84L then // SECURE_PROTOCOLS: of those asked for, only TLS 1.2 and 1.3 are used.
        let versions = (if (value &&& 0x800L) <> 0L then Tls12 else 0L) ||| (if (value &&& 0x2000L) <> 0L then Tls13 else 0L)
        if versions = 0L then NotSupported else setOptions slot (Tls12 ||| Tls13) versions
    elif option = 88L then // REDIRECT_POLICY: "always" would allow https to http.
        if value = 0L then setOptions slot Follow 0L
        elif value = 1L then setOptions slot 0L Follow
        elif value = 2L then NotSupported
        else InvalidParameter
    else InvalidOption

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpSetOption")>]
let setOption (s: int64) (handle: int64) (option: int64) (value: int64) : int64 =
    let slot = pin s handle 0L
    if slot < 0L then slot
    else
        enter 0L |> ignore
        let result = applyOption slot option value
        leave 0L |> ignore
        unpin s slot
        result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpGetOption")>]
let getOption (s: int64) (handle: int64) (option: int64) : int64 =
    let slot = pin s handle 0L
    if slot < 0L then slot
    else
        enter 0L |> ignore
        let field = timeoutField option
        let result =
            if field <> 0L then load slot field
            elif option = 9L then load slot Kind
            elif option = 31L then 0L
            elif option = 88L then (if (load slot Options &&& Follow) <> 0L then 1L else 0L)
            else InvalidOption
        leave 0L |> ignore
        unpin s slot
        result

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpSetTimeouts")>]
let setTimeouts (s: int64) (handle: int64) (connect: int64) (send: int64) (receive: int64) : int64 =
    let slot = pin s handle 0L
    if slot < 0L then slot
    else
        enter 0L |> ignore
        let result = if load slot Kind = Connection then WrongType else 0L
        if result = 0L then
            store slot ConnectTimeout (timeoutOf connect)
            store slot SendTimeout (timeoutOf send)
            store slot ReceiveTimeout (timeoutOf receive)
        leave 0L |> ignore
        unpin s slot
        result

// --- close ----------------------------------------------------------------------------------------

/// An operation in progress on the handle ends with Cancelled. Handles made from it stay open.
[<UnmanagedCallersOnly(EntryPoint = "RbtHttpClose")>]
let close (s: int64) (handle: int64) : int64 =
    let slot = pin s handle 0L
    if slot < 0L then slot
    else
        let first = closePinned slot
        unpin s slot
        if first then 0L else InvalidHandle

[<UnmanagedCallersOnly(EntryPoint = "RbtHttpCloseAll")>]
let closeAll (s: int64) : int64 =
    let mutable index = 0L
    while index < SlotCount do
        let slot = slotAt s index
        enter 0L |> ignore
        let live = load slot Refs > 0L && load slot Closing = 0L
        if live then store slot Refs (load slot Refs + 1L)
        leave 0L |> ignore
        if live then
            closePinned slot |> ignore
            unpin s slot
        index <- index + 1L
    0L
