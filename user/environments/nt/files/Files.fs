/// Synchronous file calls on HANDLEs which the NT file service issued, over the one
/// NtFileWire frame of EnvironmentRuntime. The service decides every right.
///
/// Every argument and result is int64. A ULONG, DWORD or BOOL argument is its low 32
/// bits, and an NTSTATUS result is sign-extended. The caller keeps its memory mapped
/// for the call; no pointer outlives it. Statuses are unsigned inside this module.
module NtEnvironmentFiles

open EnvironmentRuntime

// NtFileWire
[<Literal>]
let private FrameBytes = 4096L
[<Literal>]
let private HeaderBytes = 128L
[<Literal>]
let private PayloadBytes = 3968L
[<Literal>]
let private Magic = 0x3146544EL
[<Literal>]
let private OpRead = 3
[<Literal>]
let private OpWrite = 4
[<Literal>]
let private OpClose = 13

[<Literal>]
let private Low32 = 0xFFFFFFFFL
[<Literal>]
let private MaxInt64 = 0x7FFFFFFFFFFFFFFFL

[<Literal>]
let private AccessViolation = 0xC0000005L
[<Literal>]
let private InvalidHandle = 0xC0000008L
[<Literal>]
let private InvalidParameter = 0xC000000DL
[<Literal>]
let private EndOfFile = 0xC0000011L
[<Literal>]
let private InsufficientResources = 0xC000009AL
[<Literal>]
let private DeviceNotReady = 0xC00000A3L
[<Literal>]
let private NotSupported = 0xC00000BBL
[<Literal>]
let private UnexpectedIoError = 0xC00000E9L
[<Literal>]
let private InvalidBufferSize = 0xC0000206L

// Values of a byte offset which are not positions.
[<Literal>]
let private AtEnd = -1L
[<Literal>]
let private AtCursor = -2L

/// Writable is false if the caller's result block lies in the service frame.
type Outcome = { Status: int64; Count: int64; Writable: bool }

let private failed (status: int64) : Outcome = { Status = status; Count = 0L; Writable = true }

let private validRange (address: int64) (extent: int64) : bool =
    address > 0L && address <= MaxInt64 - extent

let private inFrame (frame: int64) (address: int64) (extent: int64) : bool =
    extent > 0L && address < frame + FrameBytes && frame < address + extent

let private load32 (address: int64) : int64 = int64 (ptrRead32 address) &&& Low32

let private copy (target: int64) (source: int64) (count: int64) : unit =
    let mutable i = 0L
    while i + 8L <= count do
        ptrWrite64 (target + i) (ptrRead64 (source + i))
        i <- i + 8L
    while i < count do
        ptrWrite8 (target + i) (ptrRead8 (source + i))
        i <- i + 1L

// ---- cursors ----------------------------------------------------------------
// Entries below cursorCount are in use, in no order. A handle without one is at 0.
// Used only while the frame is leased: other threads run during a transaction.

[<Literal>]
let private MaxCursors = 4096

let private cursorHandles : int64[] = Array.zeroCreate MaxCursors
let private cursorOffsets : int64[] = Array.zeroCreate MaxCursors
let mutable private cursorCount = 0

/// The entry of a handle, or cursorCount if it has none.
let private findCursor (handle: int64) : int =
    let mutable i = 0
    while i < cursorCount && cursorHandles.[i] <> handle do
        i <- i + 1
    i

let private forgetCursor (handle: int64) : unit =
    let slot = findCursor handle
    if slot < cursorCount then
        let last = cursorCount - 1
        cursorHandles.[slot] <- cursorHandles.[last]
        cursorOffsets.[slot] <- cursorOffsets.[last]
        cursorCount <- last

// ---- transactions, on a leased frame ----------------------------------------

let private startRequest (frame: int64) (op: int) (handle: int64) : unit =
    let mutable i = 0L
    while i < HeaderBytes do
        ptrWrite64 (frame + i) 0L
        i <- i + 8L
    ptrWrite32 frame (int Magic)
    ptrWrite32 (frame + 4L) op
    ptrWrite64 (frame + 8L) handle

/// The status of the reply. Only one which is well formed, with exactly data bytes of
/// payload, none of it a name, and none at all on failure, is believed.
let private exchange (frame: int64) : int64 =
    if not (transactFrame frame) || load32 frame <> Magic || load32 (frame + 88L) <> 0L then UnexpectedIoError
    else
        let status = load32 (frame + 4L)
        let empty = load32 (frame + 8L) = 0L && load32 (frame + 92L) = 0L
        if status <> 0L && not empty then UnexpectedIoError else status

/// Whether a successful reply can be the answer to this transfer.
let private plausible (op: int) (offset: int64) (count: int64) (moved: int64) (data: int64) (size: int64) : bool =
    if size < 0L || moved > count then false
    elif op = OpWrite then
        moved = count && data = 0L &&
        (count = 0L || (if offset = AtEnd then size >= count else offset <= size - count))
    elif data <> moved then false
    elif count = 0L then true
    // Only the end of the file makes a read short.
    else moved > 0L && offset <= size - moved && (moved = count || offset + moved = size)

let private transferIn (frame: int64) (op: int) (handle: int64) (buffer: int64) (count: int64)
                       (place: int64) (key: int64) : Outcome =
    let slot = findCursor handle
    // Refuse before the transfer, as its new position could not be kept.
    if slot = MaxCursors then failed InsufficientResources
    else
        let offset =
            if place <> AtCursor then place
            elif slot < cursorCount then cursorOffsets.[slot]
            else 0L
        startRequest frame op handle
        ptrWrite32 (frame + 32L) (int key)
        ptrWrite64 (frame + 88L) offset
        if op = OpRead then ptrWrite32 (frame + 96L) (int count)
        else
            ptrWrite32 (frame + 28L) (int count)
            copy (frame + HeaderBytes) buffer count
        let status = exchange frame
        if status <> 0L then failed status
        else
            let moved = load32 (frame + 8L)
            let size = ptrRead64 (frame + 32L)
            if not (plausible op offset count moved (load32 (frame + 92L)) size) then failed UnexpectedIoError
            else
                if op = OpRead then copy buffer (frame + HeaderBytes) moved
                // No other thread could change the table meanwhile, so slot still holds.
                if slot = cursorCount then
                    cursorHandles.[slot] <- handle
                    cursorCount <- slot + 1
                cursorOffsets.[slot] <- (if offset = AtEnd then size else offset + moved)
                { Status = 0L; Count = moved; Writable = true }

// ---- core -------------------------------------------------------------------

/// place is a position, AtEnd or AtCursor. result is where the caller will store the
/// outcome, already known to be a valid range.
let private transfer (op: int) (handle: int64) (buffer: int64) (count: int64) (place: int64) (key: int64)
                     (result: int64) (resultBytes: int64) : Outcome =
    if handle = 0L then failed InvalidHandle
    elif count > PayloadBytes then failed InvalidBufferSize
    elif count > 0L && not (validRange buffer count) then failed AccessViolation
    elif place < AtCursor || (place = AtEnd && op = OpRead) then failed InvalidParameter
    else
        let frame = acquireFrame ()
        if frame = 0L then failed DeviceNotReady
        else
            let outcome =
                if inFrame frame result resultBytes then
                    { Status = AccessViolation; Count = 0L; Writable = false }
                elif inFrame frame buffer count then failed AccessViolation
                else transferIn frame op handle buffer count place key
            releaseFrame frame
            outcome

let private closeCore (handle: int64) : int64 =
    if handle = 0L then InvalidHandle
    else
        let frame = acquireFrame ()
        if frame = 0L then DeviceNotReady
        else
            startRequest frame OpClose handle
            let status = exchange frame
            if status = 0L then forgetCursor handle
            releaseFrame frame
            status

// ---- NT ---------------------------------------------------------------------

let private ntStatus (status: int64) : int64 =
    if status >= 0x80000000L then status - 0x100000000L else status

let private ntTransfer (op: int) (handle: int64) (event: int64) (apc: int64) (context: int64) (iosb: int64)
                       (buffer: int64) (length: int64) (byteOffset: int64) (key: int64) : int64 =
    if not (validRange iosb 16L) then ntStatus AccessViolation
    else
        let outcome =
            if event <> 0L || apc <> 0L || context <> 0L then failed NotSupported
            elif (byteOffset <> 0L && not (validRange byteOffset 8L)) || (key <> 0L && not (validRange key 4L)) then
                failed AccessViolation
            else
                let place = if byteOffset = 0L then AtCursor else ptrRead64 byteOffset
                let lockKey = if key = 0L then 0L else load32 key
                transfer op handle buffer (length &&& Low32) place lockKey iosb 16L
        if outcome.Writable then
            ptrWrite32 iosb (int outcome.Status)
            ptrWrite64 (iosb + 8L) outcome.Count
        ntStatus outcome.Status

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtReadFile")>]
let ntReadFile (handle: int64) (event: int64) (apc: int64) (context: int64) (iosb: int64)
               (buffer: int64) (length: int64) (byteOffset: int64) (key: int64) : int64 =
    ntTransfer OpRead handle event apc context iosb buffer length byteOffset key

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtWriteFile")>]
let ntWriteFile (handle: int64) (event: int64) (apc: int64) (context: int64) (iosb: int64)
                (buffer: int64) (length: int64) (byteOffset: int64) (key: int64) : int64 =
    ntTransfer OpWrite handle event apc context iosb buffer length byteOffset key

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_NtClose")>]
let ntClose (handle: int64) : int64 = ntStatus (closeCore handle)

// ---- Win32 ------------------------------------------------------------------

/// As RtlNtStatusToDosError, for what the service and this module can answer.
let private win32Error (status: int64) : int =
    if status = 0x108L then 742 // ERROR_OPLOCK_BREAK_IN_PROGRESS
    elif status = AccessViolation then 998 // ERROR_NOACCESS
    elif status = InvalidHandle || status = 0xC0000128L then 6 // also STATUS_FILE_CLOSED
    elif status = InvalidParameter then 87
    elif status = 0xC0000010L then 1 // STATUS_INVALID_DEVICE_REQUEST: ERROR_INVALID_FUNCTION
    elif status = EndOfFile then 38 // ERROR_HANDLE_EOF
    elif status = 0xC0000022L then 5 // ERROR_ACCESS_DENIED
    elif status = 0xC0000054L then 33 // STATUS_FILE_LOCK_CONFLICT: ERROR_LOCK_VIOLATION
    elif status = 0xC000007FL then 112 // ERROR_DISK_FULL
    elif status = InsufficientResources then 1450 // ERROR_NO_SYSTEM_RESOURCES
    elif status = DeviceNotReady || status = 0xC000026EL then 21 // also STATUS_VOLUME_DISMOUNTED
    elif status = NotSupported then 50
    elif status = UnexpectedIoError then 1117 // ERROR_IO_DEVICE
    elif status = 0xC0000102L then 1392 // ERROR_FILE_CORRUPT
    elif status = InvalidBufferSize then 1784 // ERROR_INVALID_USER_BUFFER
    elif status = 0xC000022DL then 1237 // ERROR_RETRY
    elif status = 0xC0000243L then 1224 // ERROR_USER_MAPPED_FILE
    else 317 // ERROR_MR_MID_NOT_FOUND, as for any status without a translation

/// BOOL. Any status but success fails, as the transfer has then not happened.
let private win32Result (status: int64) : int64 =
    if status = 0L then 1L
    else
        let address = lastErrorAddress ()
        if address <> 0L then ptrWrite32 address (win32Error status)
        0L

let private win32Transfer (op: int) (handle: int64) (buffer: int64) (length: int64)
                          (transferred: int64) (overlapped: int64) : int64 =
    // Without an OVERLAPPED, Win32 requires somewhere to put the count.
    if not (validRange transferred 4L) then win32Result AccessViolation
    else
        let outcome =
            if overlapped <> 0L then failed NotSupported
            else transfer op handle buffer (length &&& Low32) AtCursor 0L transferred 4L
        if outcome.Writable then ptrWrite32 transferred (int outcome.Count)
        // A synchronous ReadFile at the end of the file succeeds, with no bytes.
        if op = OpRead && outcome.Status = EndOfFile then 1L else win32Result outcome.Status

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_ReadFile")>]
let readFile (handle: int64) (buffer: int64) (length: int64) (transferred: int64) (overlapped: int64) : int64 =
    win32Transfer OpRead handle buffer length transferred overlapped

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_WriteFile")>]
let writeFile (handle: int64) (buffer: int64) (length: int64) (transferred: int64) (overlapped: int64) : int64 =
    win32Transfer OpWrite handle buffer length transferred overlapped

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "rbt_nt_CloseHandle")>]
let closeHandle (handle: int64) : int64 = win32Result (closeCore handle)
