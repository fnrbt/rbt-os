module NtDispatchPort

open NtStatus
open NtDispatcher
open Units

let private capacity = 8
let private handleBase = 0x71000000<handle>
let private fastHandleBase = 0x72000000<handle>
let private multipleWait = -1<handle>
let private delayWait = -2<handle>
let private mutantQuery = 1<access>
let private headerSize = 12<bytes>
let private recordLimit = 64<bytes>
// Userspace atomic fast-path futex doorbell opcodes (invoked ONLY on contention).
let opFutexWait = 17
let opFutexWake = 18

// ============================================================================
// Userspace Atomic Sync Fast-Path Model (CriticalSection, Event, Mutant, Semaphore).
// Mirrors user/nt/ntdll.c lock-free CAS/XADD state transitions:
//   - Uncontended acquire/release execute purely in userspace (0 syscalls).
//   - Contended acquire/release invoke SYS_FUTEX (0x64) doorbell ONLY when
//     a thread must park or wake parked waiters.
// ============================================================================

type FastSyncKind =
    | FastCriticalSection = 1
    | FastManualEvent = 2
    | FastAutoEvent = 3
    | FastMutant = 4
    | FastSemaphore = 5

type FastSyncCell = {
    Kind: FastSyncKind
    Limit: int
    mutable State: int         // CS/Mutant: 0=free,1=uncontended,2=contended; Event: 0/1; Sem: count
    mutable Waiters: int       // count of threads parked on SYS_FUTEX(0x64)
    mutable OwnerTid: int64    // owning thread for CS / Mutant
    mutable Recursion: int     // recursion depth for CS / Mutant
    mutable FastOps: int64     // counter of 0-syscall atomic fast-path ops
    mutable FutexWaits: int64  // counter of SYS_FUTEX WAIT doorbells
    mutable FutexWakes: int64  // counter of SYS_FUTEX WAKE doorbells
}

let newFastCriticalSection () : FastSyncCell =
    { Kind = FastSyncKind.FastCriticalSection; Limit = 1; State = 0; Waiters = 0
      OwnerTid = 0L; Recursion = 0; FastOps = 0L; FutexWaits = 0L; FutexWakes = 0L }

let newFastEvent (manual: bool) (signaled: bool) : FastSyncCell =
    { Kind = if manual then FastSyncKind.FastManualEvent else FastSyncKind.FastAutoEvent
      Limit = 1; State = (if signaled then 1 else 0); Waiters = 0
      OwnerTid = 0L; Recursion = 0; FastOps = 0L; FutexWaits = 0L; FutexWakes = 0L }

let newFastMutant (initialOwnerTid: int64) : FastSyncCell =
    { Kind = FastSyncKind.FastMutant; Limit = 1
      State = (if initialOwnerTid <> 0L then 1 else 0); Waiters = 0
      OwnerTid = initialOwnerTid; Recursion = (if initialOwnerTid <> 0L then 1 else 0)
      FastOps = 0L; FutexWaits = 0L; FutexWakes = 0L }

let newFastSemaphore (initial: int) (limit: int) : FastSyncCell =
    { Kind = FastSyncKind.FastSemaphore; Limit = limit; State = initial; Waiters = 0
      OwnerTid = 0L; Recursion = 0; FastOps = 0L; FutexWaits = 0L; FutexWakes = 0L }

/// Attempt uncontended userspace atomic acquire. Returns `struct (status, needFutexWait)`.
/// When `needFutexWait = false`, zero syscalls were issued.
let tryAcquireFast (cell: FastSyncCell) (tid: int64) : struct (int<status> * bool) =
    match cell.Kind with
    | FastSyncKind.FastCriticalSection | FastSyncKind.FastMutant ->
        if cell.OwnerTid = tid && tid <> 0L then
            cell.Recursion <- cell.Recursion + 1
            cell.FastOps <- cell.FastOps + 1L
            struct (success, false)
        elif cell.State = 0 then
            // Uncontended CAS 0 -> 1: 0 syscalls!
            cell.State <- 1
            cell.OwnerTid <- tid
            cell.Recursion <- 1
            cell.FastOps <- cell.FastOps + 1L
            struct (success, false)
        else
            // Contended: escalate state to 2 and signal caller to invoke SYS_FUTEX(WAIT).
            cell.State <- 2
            cell.Waiters <- cell.Waiters + 1
            cell.FutexWaits <- cell.FutexWaits + 1L
            struct (pending, true)
    | FastSyncKind.FastManualEvent ->
        if cell.State <> 0 then
            cell.FastOps <- cell.FastOps + 1L
            struct (success, false)
        else
            cell.Waiters <- cell.Waiters + 1
            cell.FutexWaits <- cell.FutexWaits + 1L
            struct (pending, true)
    | FastSyncKind.FastAutoEvent ->
        if cell.State <> 0 then
            // Uncontended CAS 1 -> 0: 0 syscalls!
            cell.State <- 0
            cell.FastOps <- cell.FastOps + 1L
            struct (success, false)
        else
            cell.Waiters <- cell.Waiters + 1
            cell.FutexWaits <- cell.FutexWaits + 1L
            struct (pending, true)
    | FastSyncKind.FastSemaphore ->
        if cell.State > 0 then
            // Uncontended CAS count -> count - 1: 0 syscalls!
            cell.State <- cell.State - 1
            cell.FastOps <- cell.FastOps + 1L
            struct (success, false)
        else
            cell.Waiters <- cell.Waiters + 1
            cell.FutexWaits <- cell.FutexWaits + 1L
            struct (pending, true)
    | _ -> struct (invalidParameter, false)

/// Attempt userspace atomic release. Returns `struct (status, previousCount, wakeCount)`.
/// When `wakeCount = 0`, zero syscalls are needed; when `wakeCount > 0`, invoke SYS_FUTEX(WAKE).
let tryReleaseFast (cell: FastSyncCell) (tid: int64) (count: int) : struct (int<status> * int * int) =
    match cell.Kind with
    | FastSyncKind.FastCriticalSection | FastSyncKind.FastMutant ->
        if cell.OwnerTid <> tid || cell.Recursion <= 0 then struct (mutantNotOwned, 0, 0)
        else
            let prev = 1 - cell.Recursion
            cell.Recursion <- cell.Recursion - 1
            if cell.Recursion > 0 then
                cell.FastOps <- cell.FastOps + 1L
                struct (success, prev, 0)
            else
                cell.OwnerTid <- 0L
                let prevState = cell.State
                cell.State <- 0
                if prevState = 1 && cell.Waiters = 0 then
                    // Pure uncontended release: 0 syscalls!
                    cell.FastOps <- cell.FastOps + 1L
                    struct (success, prev, 0)
                else
                    let woken = if cell.Waiters > 0 then 1 else 0
                    if woken > 0 then cell.Waiters <- cell.Waiters - 1
                    cell.FutexWakes <- cell.FutexWakes + 1L
                    struct (success, prev, 1)
    | FastSyncKind.FastManualEvent | FastSyncKind.FastAutoEvent ->
        let prev = cell.State
        cell.State <- 1
        if cell.Waiters = 0 then
            cell.FastOps <- cell.FastOps + 1L
            struct (success, prev, 0)
        else
            let wakeCount =
                if cell.Kind = FastSyncKind.FastManualEvent then cell.Waiters
                else 1
            cell.Waiters <- cell.Waiters - wakeCount
            cell.FutexWakes <- cell.FutexWakes + 1L
            struct (success, prev, wakeCount)
    | FastSyncKind.FastSemaphore ->
        if count <= 0 then struct (invalidParameter, 0, 0)
        elif count > cell.Limit - cell.State then struct (semaphoreLimitExceeded, 0, 0)
        else
            let prev = cell.State
            cell.State <- prev + count
            if cell.Waiters = 0 then
                cell.FastOps <- cell.FastOps + 1L
                struct (success, prev, 0)
            else
                let wakeCount = min count cell.Waiters
                cell.Waiters <- cell.Waiters - wakeCount
                cell.FutexWakes <- cell.FutexWakes + 1L
                struct (success, prev, wakeCount)
    | _ -> struct (invalidParameter, 0, 0)

[<Struct>]
type private HandleEntry =
    { Token: int<handle>; Target: int<objectId>; Rights: int<access>; IsSemaphore: bool }

type Port = private {
    State: Dispatcher
    Handles: HandleEntry[]
    Targets: int<objectId>[]
    mutable PeerId: int<peerId>
    mutable LastToken: int<handle>
    mutable DelayUntil: int64<us>
}

let private emptyEntry () : HandleEntry =
    { Token = 0<handle>; Target = 0<objectId>; Rights = 0<access>; IsSemaphore = false }

// Each endpoint owns its entire authority table. The only peer that can
// acquire these anonymous objects is the one that created their wire handles.
let newPort () : Port =
    let state = newDispatcher capacity 1
    { State = state; Handles = Array.init capacity (fun _ -> emptyEntry ()); Targets = Array.zeroCreate capacity
      PeerId = registerPeer state; LastToken = handleBase; DelayUntil = 0L<us> }

let private findHandle (port: Port) (value: int<handle>) : int =
    if value <= handleBase then -1
    else
        let mutable i = 0
        while i < capacity && port.Handles.[i].Token <> value do i <- i + 1
        if i = capacity then -1 else i

let private hasAccess (rights: int<access>) (required: int<access>) : bool =
    (int rights &&& int required) = int required

let private statusOnly (code: int<status>) = struct (code, 0)

let private create (port: Port) (rights: int<access>) (isSemaphore: bool) (initial: int) (limit: int) : struct (int<status> * int) =
    let validRights = (int synchronize ||| int (if isSemaphore then modify else mutantQuery)) * 1<access>
    if not (hasAccess validRights rights) then statusOnly accessDenied
    elif isSemaphore && (initial < 0 || limit <= 0 || initial > limit) then statusOnly invalidParameter
    elif port.LastToken = 0x7FFFFFFF<handle> then statusOnly noResources
    else
        let mutable slot = 0
        while slot < capacity && port.Handles.[slot].Token <> 0<handle> do slot <- slot + 1
        if slot = capacity then statusOnly noResources
        else
            let result =
                if isSemaphore then createSemaphore port.State initial limit
                else createMutant port.State (if initial = 0 then noPeer else port.PeerId)
            if result.Status <> success then statusOnly result.Status
            else
                let token = port.LastToken + 1<handle>
                port.Handles.[slot] <- { Token = token; Target = result.ObjectId; Rights = rights; IsSemaphore = isSemaphore }
                port.LastToken <- token
                struct (success, int token)

let private dispatcherMiss session value =
    let struct (code, _) = NtObjects.queryHandleAccess session value
    if code = success then typeMismatch else code

let private waitTarget port session value : struct (int<status> * int<objectId>) =
    let slot = findHandle port value
    if slot < 0 then struct (dispatcherMiss session value, 0<objectId>)
    else
        let entry = port.Handles.[slot]
        if not (hasAccess entry.Rights synchronize) then struct (accessDenied, 0<objectId>)
        else struct (success, entry.Target)

let private withPending code (marker: int<handle>) =
    // A pending result is internal to the endpoint and is never on the wire.
    if code = pending then struct (code, int marker) else statusOnly code

let private single port session value wait now =
    if value > handleBase then
        let struct (code, target) = waitTarget port session value
        if code <> success then statusOnly code
        else
            port.Targets.[0] <- target
            let deadline = if wait then infiniteDeadline else now
            withPending (beginWaitCount port.State port.PeerId false port.Targets 1 now deadline) value
    elif wait then
        let code = NtObjects.validWait session value
        // Named event waits are admitted before they start polling, as before.
        if code = success then withPending pending value else statusOnly code
    else statusOnly (NtObjects.pollEvent session value)

let private close port session value now =
    if value <= handleBase then NtObjects.closeHandle session value
    else
        let slot = findHandle port value
        if slot < 0 then invalidHandle
        else
            let target = port.Handles.[slot].Target
            port.Handles.[slot] <- emptyEntry ()
            closeObject port.State target now

let private release port session value count isSemaphore now =
    let slot = findHandle port value
    if slot < 0 then statusOnly (dispatcherMiss session value)
    else
        let entry = port.Handles.[slot]
        if entry.IsSemaphore <> isSemaphore then statusOnly typeMismatch
        elif not isSemaphore then releaseMutantWithState port.State port.PeerId entry.Target now
        elif not (hasAccess entry.Rights modify) then statusOnly accessDenied
        else
            let result = releaseSemaphore port.State entry.Target count now
            struct (result.Status, result.PreviousCount)

let private dword (data: byte[]) (offset: int<bytes>) : int =
    let i = int offset
    sx32 (int64 data.[i] ||| (int64 data.[i + 1] <<< 8) ||| (int64 data.[i + 2] <<< 16) ||| (int64 data.[i + 3] <<< 24))

let private validDuration milliseconds = milliseconds >= 0 && milliseconds <= 1000

let private multiple port session data count waitAll now deadline =
    let mutable code = success
    let mutable i = 0
    while i < count && code = success do
        let value = dword data (headerSize + i * 4<bytes>) * 1<handle>
        let struct (observed, target) = waitTarget port session value
        code <- observed
        port.Targets.[i] <- target
        i <- i + 1
    if code <> success then statusOnly code
    else
        port.DelayUntil <- deadline
        withPending (beginWaitCount port.State port.PeerId waitAll port.Targets count now deadline) multipleWait

let pendingUntil port marker =
    if marker = multipleWait || marker = delayWait then port.DelayUntil else infiniteDeadline

// The endpoint serializes dispatch and completion. The record carries neither
// a session selector nor a peer ID, and bytes past length are never read.
let dispatch (port: Port) (session: NtObjects.Session) (data: byte[]) (length: int<bytes>) (now: int64<us>) : struct (int<status> * int) =
    if port.PeerId = noPeer then statusOnly invalidHandle
    elif length < headerSize || length > recordLimit || int length > data.Length then statusOnly invalidParameter
    else
        let op = int data.[0]
        let flags = int data.[1]
        let sizeZero = data.[2] = 0uy && data.[3] = 0uy
        let fixedSize = length = headerSize && sizeZero
        let value = dword data 4<bytes> * 1<handle>
        let argument = dword data 8<bytes>
        match op with
        | 5 | 6 | 7 ->
            if not fixedSize || flags <> 0 || argument <> 0 then statusOnly invalidParameter
            elif op = 6 then statusOnly (close port session value now)
            else single port session value (op = 7) now
        | 9 | 10 ->
            if not fixedSize || flags <> 0 || (op = 10 && argument <> 0) then statusOnly invalidParameter
            elif findHandle port value >= 0 then statusOnly typeMismatch
            elif op = 9 then
                let result = NtObjects.duplicateHandle session session value (argument * 1<access>)
                struct (result.Status, int result.Handle)
            else
                let struct (code, rights) = NtObjects.queryHandleAccess session value
                struct (code, int rights)
        | 11 ->
            if not fixedSize || flags > 1 || value <> 0<handle> then statusOnly invalidParameter
            else create port (argument * 1<access>) false flags 0
        | 12 ->
            if not fixedSize || flags <> 0 || argument <> 0 then statusOnly invalidParameter
            else release port session value 0 false now
        | 13 ->
            if not sizeZero || length <> 20<bytes> || flags <> 0 || value <> 0<handle> then statusOnly invalidParameter
            else create port (argument * 1<access>) true (dword data 12<bytes>) (dword data 16<bytes>)
        | 14 ->
            if not fixedSize || flags <> 0 then statusOnly invalidParameter
            else release port session value argument true now
        | 15 ->
            let count = int value
            if not sizeZero || flags > 1 || not (validDuration argument) then statusOnly invalidParameter
            elif count < 1 || count > capacity then statusOnly invalidWaitCount
            elif length <> headerSize + count * 4<bytes> then statusOnly invalidParameter
            else multiple port session data count (flags = 0) now (now + msToUs (int64 argument * 1L<ms>))
        | 16 ->
            if not fixedSize || flags <> 0 || value <> 0<handle> || not (validDuration argument) then statusOnly invalidParameter
            elif argument = 0 then statusOnly success
            else
                port.DelayUntil <- now + msToUs (int64 argument * 1L<ms>)
                withPending pending delayWait
        | 17 ->
            // opFutexWait: contended userspace sync doorbell (argument = bounded wait ms)
            if not fixedSize || flags <> 0 || not (validDuration argument) then statusOnly invalidParameter
            elif argument = 0 then statusOnly timeout
            else
                port.DelayUntil <- now + msToUs (int64 argument * 1L<ms>)
                withPending pending delayWait
        | 18 ->
            // opFutexWake: wake doorbell acknowledgement (value = handle/token, argument = wakeCount)
            if not fixedSize || flags <> 0 || argument < 0 then statusOnly invalidParameter
            else struct (success, argument)
        | _ ->
            let result = NtService.dispatch session data 0<bytes> length
            struct (result.Status, int result.Handle)

let advance port session (marker: int<handle>) now : int<status> =
    if marker = delayWait then
        if now >= port.DelayUntil then success else pending
    elif marker = multipleWait || marker > handleBase then takeWait port.State port.PeerId now
    else
        let result = NtObjects.pollEvent session marker
        if result = timeout then pending else result

// External expiry is for an indefinite single wait. Timed requests already
// carry their own deadlines. Collect canceled dispatcher waits before reuse.
let expireSingle port (marker: int<handle>) now : int<status> =
    if marker = multipleWait || marker = delayWait then pending
    elif marker > handleBase then
        cancelWait port.State port.PeerId now |> ignore
        let code = takeWait port.State port.PeerId now
        if code = cancelled then timeout else code
    else timeout

let retire port now =
    if port.PeerId <> noPeer then
        peerDied port.State port.PeerId now
        port.PeerId <- noPeer
        for i = 0 to capacity - 1 do
            let entry = port.Handles.[i]
            if entry.Token <> 0<handle> then
                closeObject port.State entry.Target now |> ignore
                port.Handles.[i] <- emptyEntry ()

#if !RBT
module Tests =
    let private request port session op flags value argument (extra: int[]) now =
        let data = Array.zeroCreate<byte> (12 + extra.Length * 4)
        let put offset word =
            for i = 0 to 3 do data.[offset + i] <- byte (word >>> (8 * i))
        put 0 (op ||| (flags <<< 8))
        put 4 value
        put 8 argument
        for i = 0 to extra.Length - 1 do put (12 + i * 4) extra.[i]
        dispatch port session data (data.Length * 1<bytes>) (now * 1L<us>)

    let private fresh () = NtObjects.newSession true (NtObjects.newDirectory 1) 3 eventRights

    let private events () =
        let session = fresh ()
        let port = newPort ()
        let send op value argument = request port session op 0 value argument [||] 0L
        let e = NtObjects.createEvent session [| 65uy; 0uy |] eventRights false true false
        let struct (duplicateCode, alias) = send 9 (int e.Handle) (int synchronize)
        if duplicateCode <> success || alias = int e.Handle then 1
        elif send 10 alias 0 <> struct (success, int synchronize) then 2
        elif send 9 alias (int modify) <> struct (accessDenied, 0) then 3
        elif send 3 alias 0 <> struct (accessDenied, 0) then 4
        elif send 6 (int e.Handle) 0 <> struct (success, 0) || send 5 alias 0 <> struct (success, 0) then 5
        elif send 5 alias 0 <> struct (timeout, 0) || send 10 (int e.Handle) 0 <> struct (invalidHandle, 0) then 6
        else 0

    let private waitAndRelease () =
        let session = fresh ()
        let port = newPort ()
        let send op flags value arg extra = request port session op flags value arg extra 0L
        let struct (sc, semaphore) = send 13 0 0 (int eventRights) [| 0; 1 |]
        let struct (mc, mutant) = send 11 1 0 (int synchronize) [||]
        if sc <> success || mc <> success then 7
        elif send 15 0 2 0 [| mutant; semaphore |] <> struct (timeout, 0) then 8
        elif send 12 0 mutant 0 [||] <> struct (success, 0) then 9
        elif send 15 0 2 0 [| mutant; mutant |] <> struct (invalidParameterMix, 0) then 10
        elif send 15 1 2 0 [| semaphore; mutant |] <> struct (1<status>, 0) then 11
        elif send 7 0 mutant 0 [||] <> struct (success, 0) then 12
        elif send 12 0 mutant 0 [||] <> struct (success, -1) || send 12 0 mutant 0 [||] <> struct (success, 0) then 13
        elif send 12 0 mutant 0 [||] <> struct (mutantNotOwned, 0) then 14
        elif send 14 0 mutant 1 [||] <> struct (typeMismatch, 0) then 15
        elif send 14 0 semaphore 1 [||] <> struct (success, 0) then 16
        elif send 14 0 semaphore 1 [||] <> struct (semaphoreLimitExceeded, 0) then 17
        elif send 5 0 semaphore 0 [||] <> struct (success, 0) then 18
        else
            let struct (code, restricted) = send 13 0 0 (int modify) [| 1; 1 |]
            if code <> success || send 5 0 restricted 0 [||] <> struct (accessDenied, 0) then 19
            elif send 15 1 2 0 [| mutant; restricted |] <> struct (accessDenied, 0) then 20
            elif send 12 0 mutant 0 [||] <> struct (mutantNotOwned, 0) then 21
            else 0

    let private framingAndTime () =
        let session = fresh ()
        let port = newPort ()
        let send op flags value arg extra = request port session op flags value arg extra 10L
        let struct (created, semaphore) = send 13 0 0 (int synchronize) [| 0; 1 |]
        if created <> success then 22
        elif send 13 0 0 0 [| 0 |] <> struct (invalidParameter, 0) then 23
        elif send 13 0 0 0 [| 0; -1 |] <> struct (invalidParameter, 0) then 24
        elif send 15 1 9 0 [||] <> struct (invalidWaitCount, 0) then 25
        elif send 15 1 2 0 [| semaphore |] <> struct (invalidParameter, 0) then 26
        elif send 15 1 1 -1 [| semaphore |] <> struct (invalidParameter, 0) then 27
        elif send 16 0 0 1001 [||] <> struct (invalidParameter, 0) then 28
        elif send 14 0 semaphore 1 [||] <> struct (accessDenied, 0) then 29
        else
            let struct (queued, marker) = send 15 1 1 50 [| semaphore |]
            let wait = marker * 1<handle>
            if queued <> pending || expireSingle port wait 1000L<us> <> pending then 30
            elif advance port session wait 50009L<us> <> pending || advance port session wait 50010L<us> <> timeout then 31
            else
                let struct (code, marker) = request port session 7 0 semaphore 0 [||] 50010L
                if code <> pending || expireSingle port (marker * 1<handle>) 50011L<us> <> timeout then 32
                elif request port session 5 0 semaphore 0 [||] 50011L <> struct (timeout, 0) then 33
                else
                    let struct (code, marker) = request port session 16 0 0 1 [||] 50011L
                    let delay = marker * 1<handle>
                    if code <> pending || expireSingle port delay 50012L<us> <> pending then 34
                    elif advance port session delay 51010L<us> <> pending || advance port session delay 51011L<us> <> success then 35
                    else 0

    let private wireWidth () =
        let session = fresh ()
        let port = newPort ()
        let data = Array.zeroCreate<byte> 64
        data.[0] <- 13uy
        data.[8] <- 2uy
        // A full-width LONG that shares the supplied section's token.
        data.[15] <- 0x70uy
        data.[16] <- 1uy
        data.[19] <- 0x70uy
        if dispatch port session data 16<bytes> 0L<us> <> struct (invalidParameter, 0) then 41
        else
            data.[3] <- 1uy
            if dispatch port session data 20<bytes> 0L<us> <> struct (invalidParameter, 0) then 42
            else
                data.[3] <- 0uy
                let struct (code, semaphore) = dispatch port session data 20<bytes> 0L<us>
                if code <> success then 43
                elif request port session 14 0 semaphore 1 [||] 0L <> struct (success, 0x70000000) then 44
                else 0

    let private tokens () =
        let session = fresh ()
        let port = newPort ()
        let send op value arg = request port session op 0 value arg [||] 0L
        let mutable ok = true
        for ordinal = 1 to 8 do
            ok <- ok && send 11 0 (int mutantQuery) = struct (success, 0x71000000 + ordinal)
        let oldest = 0x71000001
        let other = newPort ()
        if not ok || send 11 0 0 <> struct (noResources, 0) then 36
        elif request other session 6 0 oldest 0 [||] 0L <> struct (invalidHandle, 0) then 37
        elif send 6 oldest 0 <> struct (success, 0) || send 11 0 0 <> struct (success, 0x71000009) then 38
        elif send 5 oldest 0 <> struct (invalidHandle, 0) || send 10 0x71000009 0 <> struct (typeMismatch, 0) then 39
        else
            if send 6 0x71000009 0 <> struct (success, 0) then 45
            else
                let struct (created, semaphore) = request port session 13 0 0 (int synchronize) [| 0; 1 |] 0L
                let struct (code, marker) = send 7 semaphore 0
                if created <> success || code <> pending then 46
                else
                    retire port 1L<us>
                    if advance port session (marker * 1<handle>) 1L<us> <> invalidHandle then 47
                    elif send 11 0 0 <> struct (invalidHandle, 0) then 40
                    else 0

    let private fastSyncFastPath () =
        // Verify uncontended CS, Event, Mutant, Semaphore execute with 0 futex syscalls,
        // and genuinely contended acquire/release trigger SYS_FUTEX wait + wake.
        let cs = newFastCriticalSection ()
        let struct (s1, w1) = tryAcquireFast cs 10L
        let struct (s2, w2) = tryAcquireFast cs 10L // recursive
        let struct (r1, p1, k1) = tryReleaseFast cs 10L 0
        let struct (r2, p2, k2) = tryReleaseFast cs 10L 0
        if s1 <> success || w1 || s2 <> success || w2 || r1 <> success || p1 <> -1 || k1 <> 0 ||
           r2 <> success || p2 <> 0 || k2 <> 0 || cs.FutexWaits <> 0L || cs.FutexWakes <> 0L || cs.FastOps <> 4L then 48
        else
            // Contended CS: thread 10 holds lock, thread 20 contends -> SYS_FUTEX WAIT, thread 10 releases -> SYS_FUTEX WAKE
            let struct (ca1, cw1) = tryAcquireFast cs 10L
            let struct (ca2, cw2) = tryAcquireFast cs 20L
            let struct (cr1, _, ck1) = tryReleaseFast cs 10L 0
            let struct (ca3, cw3) = tryAcquireFast cs 20L
            let struct (cr2, _, ck2) = tryReleaseFast cs 20L 0
            if ca1 <> success || cw1 || ca2 <> pending || not cw2 || cr1 <> success || ck1 <> 1 ||
               ca3 <> success || cw3 || cr2 <> success || ck2 <> 0 ||
               cs.FutexWaits <> 1L || cs.FutexWakes <> 1L then 49
            else
                // Uncontended AutoEvent + Semaphore + Mutant (0 syscalls) + contended wakeup
                let ev = newFastEvent false true
                let struct (ea1, ew1) = tryAcquireFast ev 1L
                let struct (ea2, ew2) = tryAcquireFast ev 2L // now unsignaled -> wait
                let struct (er1, _, ek1) = tryReleaseFast ev 1L 0 // wakes 1 waiter
                let sem = newFastSemaphore 1 2
                let struct (sa1, sw1) = tryAcquireFast sem 1L
                let struct (sr1, sp1, sk1) = tryReleaseFast sem 1L 2
                let struct (sr2, _, _) = tryReleaseFast sem 1L 1 // exceeds limit
                let mut = newFastMutant 1L
                let struct (mrBad, _, _) = tryReleaseFast mut 2L 0
                let struct (mrOk, mp0, mk0) = tryReleaseFast mut 1L 0
                if ea1 <> success || ew1 || ea2 <> pending || not ew2 || er1 <> success || ek1 <> 1 ||
                   sa1 <> success || sw1 || sr1 <> success || sp1 <> 0 || sk1 <> 0 || sr2 <> semaphoreLimitExceeded ||
                   sem.FutexWaits <> 0L || sem.FutexWakes <> 0L ||
                   mrBad <> mutantNotOwned || mrOk <> success || mp0 <> 0 || mk0 <> 0 ||
                   mut.FutexWaits <> 0L || mut.FutexWakes <> 0L then 50
                else 0

    let check () =
        let result = events ()
        if result <> 0 then result
        else
            let result = waitAndRelease ()
            if result <> 0 then result
            else
                let result = framingAndTime ()
                if result <> 0 then result
                else
                    let result = wireWidth ()
                    if result <> 0 then result
                    else
                        let result = tokens ()
                        if result <> 0 then result else fastSyncFastPath ()
#endif
