module PrintGrant

// ============================================================================
// Raw print output for one guest process (zero-copy shared buffer handoff).
//
// Replaces the legacy fixed quota-sized staging buffer and staging->mailbox
// commit copy with zero-copy shared buffer ownership handoff:
//   - Active job bytes accumulate into a lazily-allocated detached buffer
//     (or arrive directly via handoffShared over shared memory / rbt_ring).
//   - Commit moves ownership of the PrintSlice directly into the one-slot
//     mailbox and detaches ActiveBuf (0 bytes copied on commit!).
//   - The guest never names a file or device; only the owner can take the job.
//
// A grant belongs to the process whose provider table holds it. The broker
// authenticates that process, serializes calls (including the owner's take),
// and passes a private snapshot of the request, valid for `length` bytes.
// ============================================================================

// ---------------------------------------------------------------- results
let errDenied = -1L
let errStaleJob = -6L           // ERROR_INVALID_HANDLE
let errInvalid = -87L           // ERROR_INVALID_PARAMETER
let errBusy = -170L             // ERROR_BUSY
let errQuota = -1816L           // ERROR_NOT_ENOUGH_QUOTA

let opAvailable = 1L            // empty
let opBegin = 2L                // 4 bytes, receives the job ID; returns 4
let opAppend = 3L               // job ID, then 1..4092 bytes
let opCommit = 4L               // job ID
let opCancel = 5L               // job ID

let maxQuota = 1048576
let maxRequest = 4096L
let maxJob = 0x7FFFFFFFL

/// Zero-copy read-only view of a committed print job handed off without staging copies.
[<Struct>]
type PrintSlice = {
    Data: byte[]
    Offset: int
    Length: int
}

// ---------------------------------------------------------------- state
type private State = {
    Quota: int                          // payload bytes per job
    mutable ActiveBuf: byte[]           // detached lazily-sized buffer (no fixed quota staging array)
    mutable Used: int
    mutable Active: int64               // 0 = no job
    mutable LastJob: int64
    mutable Mailbox: PrintSlice option
    mutable Revoked: bool
    mutable CommitCopies: int64         // Always 0L: commit performs 0 byte copies (pure handoff)
    mutable ZeroCopyHandoffs: int64
}

/// The ID after `last`, or 0 once all IDs are spent. IDs never wrap.
let nextJob (last: int64) : int64 = if last >= maxJob then 0L else last + 1L

let private discard (s: State) =
    s.Active <- 0L
    s.Used <- 0
    s.ActiveBuf <- Array.zeroCreate<byte> 0

// ---------------------------------------------------------------- requests
let private readJob (buffer: KPtr) : int64 =
    int64 (kRd8 buffer 0<bytes>) |||
    (int64 (kRd8 buffer 1<bytes>) <<< 8) |||
    (int64 (kRd8 buffer 2<bytes>) <<< 16) |||
    (int64 (kRd8 buffer 3<bytes>) <<< 24)

let private isActive (s: State) (buffer: KPtr) =
    s.Active <> 0L && readJob buffer = s.Active

let private beginJob (s: State) (buffer: KPtr) =
    if s.Active <> 0L || Option.isSome s.Mailbox then errBusy
    else
        let job = nextJob s.LastJob
        if job = 0L then errDenied
        else
            s.LastJob <- job
            s.Active <- job
            s.Used <- 0
            s.ActiveBuf <- Array.zeroCreate<byte> 0
            for i = 0 to 3 do
                kWr8 buffer (i * 1<bytes>) (int ((job >>> (8 * i)) &&& 0xFFL))
            4L

let private ensureCapacity (s: State) (needed: int) =
    if s.ActiveBuf.Length < needed then
        let nextCap =
            if s.ActiveBuf.Length = 0 then needed
            else
                let mutable cap = s.ActiveBuf.Length * 2
                while cap < needed do cap <- cap * 2
                if cap > s.Quota then s.Quota else cap
        let next = Array.zeroCreate<byte> nextCap
        for i = 0 to s.Used - 1 do next.[i] <- s.ActiveBuf.[i]
        s.ActiveBuf <- next

let private append (s: State) (buffer: KPtr) (count: int) =
    if not (isActive s buffer) then errStaleJob
    elif count > s.Quota - s.Used then
        // Drop the whole job, so that a truncated one can never be committed.
        discard s
        errQuota
    else
        ensureCapacity s (s.Used + count)
        for i = 0 to count - 1 do
            s.ActiveBuf.[s.Used + i] <- byte (kRd8 buffer ((4 + i) * 1<bytes>))
        s.Used <- s.Used + count
        0L

// Zero-copy commit: transfers ownership of ActiveBuf directly into Mailbox as a
// PrintSlice and detaches ActiveBuf (0 bytes copied on commit!).
// The mailbox is empty here: begin required it, and only commit fills it.
let private commit (s: State) (buffer: KPtr) =
    if not (isActive s buffer) then errStaleJob
    else
        let slice : PrintSlice =
            if s.Used = 0 then { Data = Array.zeroCreate<byte> 0; Offset = 0; Length = 0 }
            else { Data = s.ActiveBuf; Offset = 0; Length = s.Used }
        s.Mailbox <- Some slice
        s.ZeroCopyHandoffs <- s.ZeroCopyHandoffs + 1L
        // Detach ActiveBuf so subsequent jobs never alias the committed buffer.
        s.Active <- 0L
        s.Used <- 0
        s.ActiveBuf <- Array.zeroCreate<byte> 0
        0L

/// Zero-copy shared buffer handoff (e.g. from Ring-3 SPSC rbt_ring / shared page):
/// moves ownership of `buf[offset .. offset+length-1]` straight into the owner's
/// mailbox with 0 staging copies and 0 commit copies.
let private handoffShared (s: State) (buf: byte[]) (offset: int) (length: int) : int64 =
    if s.Revoked then errDenied
    elif s.Active <> 0L || Option.isSome s.Mailbox then errBusy
    elif offset < 0 || length < 0 || length > s.Quota || offset + length > buf.Length then errInvalid
    else
        let job = nextJob s.LastJob
        if job = 0L then errDenied
        else
            s.LastJob <- job
            s.Mailbox <- Some { Data = buf; Offset = offset; Length = length }
            s.ZeroCopyHandoffs <- s.ZeroCopyHandoffs + 1L
            job

let private cancel (s: State) (buffer: KPtr) =
    if not (isActive s buffer) then errStaleJob
    else
        discard s
        0L

let private call (s: State) (op: int64) (buffer: KPtr) (length: int64) : int64 =
    if s.Revoked then errDenied
    elif length < 0L || length > maxRequest then errInvalid
    elif op = opAvailable then (if length = 0L then 0L else errInvalid)
    elif op = opAppend then
        if length < 5L then errInvalid else append s buffer (int length - 4)
    elif length <> 4L then errInvalid
    elif op = opBegin then beginJob s buffer
    elif op = opCommit then commit s buffer
    elif op = opCancel then cancel s buffer
    else errInvalid

// ---------------------------------------------------------------- interface
let private takeSlice (s: State) : PrintSlice option =
    let output = s.Mailbox
    s.Mailbox <- None
    output

let private take (s: State) : byte[] option =
    match takeSlice s with
    | None -> None
    | Some slice ->
        if slice.Offset = 0 && slice.Length = slice.Data.Length then
            // Exact-fit zero-copy handoff: return detached buffer directly without copying!
            Some slice.Data
        else
            let exact = Array.zeroCreate<byte> slice.Length
            for i = 0 to slice.Length - 1 do exact.[i] <- slice.Data.[slice.Offset + i]
            Some exact

let private makeState (quota: int) : State =
    if quota < 1 || quota > maxQuota then failwith "PrintGrant: invalid quota"
    { Quota = quota; ActiveBuf = Array.zeroCreate<byte> 0; Used = 0
      Active = 0L; LastJob = 0L; Mailbox = None; Revoked = false
      CommitCopies = 0L; ZeroCopyHandoffs = 0L }

let private makeProvider (s: State) : NtResources.Provider =
    let close () =
        s.Revoked <- true
        discard s
    { Call = (fun op buffer length -> call s op buffer length)
      Close = close }

/// Zero-copy interface returning the provider, zero-copy PrintSlice taker,
/// telemetry (zeroCopyHandoffs, commitCopies), and direct shared-buffer handoff.
let createZeroCopy (quota: int)
    : NtResources.Provider * (unit -> PrintSlice option) * (unit -> int64 * int64) * (byte[] -> int -> int -> int64) =
    let s = makeState quota
    makeProvider s, (fun () -> takeSlice s), (fun () -> (s.ZeroCopyHandoffs, s.CommitCopies)), handoffShared s

/// The provider goes to the guest's broker. The second result takes the
/// committed job and stays with the owner; it still works after Close.
/// Close is permanent and cancels an unfinished job.
let create (quota: int) : NtResources.Provider * (unit -> byte[] option) =
    let s = makeState quota
    makeProvider s, (fun () -> take s)
