module PrintGrant

// ============================================================================
// Raw print output for one guest process.
//
// The guest builds one job at a time in a fixed staging buffer. Commit moves
// the job to a one-slot mailbox that only the owner can empty; the guest never
// names a file or device. The owner decides where the bytes go.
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

// ---------------------------------------------------------------- state
type private State = {
    Quota: int                          // payload bytes per job
    mutable Staging: byte[]
    mutable Used: int
    mutable Active: int64               // 0 = no job
    mutable LastJob: int64
    mutable Mailbox: byte[] option
    mutable Revoked: bool
}

/// The ID after `last`, or 0 once all IDs are spent. IDs never wrap.
let nextJob (last: int64) : int64 = if last >= maxJob then 0L else last + 1L

let private discard (s: State) =
    s.Active <- 0L
    s.Used <- 0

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
            for i = 0 to 3 do
                kWr8 buffer (i * 1<bytes>) (int ((job >>> (8 * i)) &&& 0xFFL))
            4L

let private append (s: State) (buffer: KPtr) (count: int) =
    if not (isActive s buffer) then errStaleJob
    elif count > s.Quota - s.Used then
        // Drop the whole job, so that a truncated one can never be committed.
        discard s
        errQuota
    else
        for i = 0 to count - 1 do
            s.Staging.[s.Used + i] <- byte (kRd8 buffer ((4 + i) * 1<bytes>))
        s.Used <- s.Used + count
        0L

// The mailbox is empty here: begin required it, and only commit fills it.
let private commit (s: State) (buffer: KPtr) =
    if not (isActive s buffer) then errStaleJob
    else
        let output = Array.zeroCreate<byte> s.Used
        for i = 0 to s.Used - 1 do output.[i] <- s.Staging.[i]
        s.Mailbox <- Some output
        discard s
        0L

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
let private take (s: State) : byte[] option =
    let output = s.Mailbox
    s.Mailbox <- None
    output

/// The provider goes to the guest's broker. The second result takes the
/// committed job and stays with the owner; it still works after Close.
/// Close is permanent and cancels an unfinished job.
let create (quota: int) : NtResources.Provider * (unit -> byte[] option) =
    if quota < 1 || quota > maxQuota then failwith "PrintGrant: invalid quota"
    let s : State =
        { Quota = quota; Staging = Array.zeroCreate<byte> quota; Used = 0
          Active = 0L; LastJob = 0L; Mailbox = None; Revoked = false }
    let close () =
        s.Revoked <- true
        discard s
        s.Staging <- Array.zeroCreate<byte> 0
    let provider : NtResources.Provider =
        { Call = (fun op buffer length -> call s op buffer length)
          Close = close }
    provider, (fun () -> take s)
