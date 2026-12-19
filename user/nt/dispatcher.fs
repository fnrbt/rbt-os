module NtDispatcher

open NtStatus
open Units

// Dispatcher IDs belong to their issuing dispatcher. The endpoint owner passes
// only the peer and object IDs it has authorized; these IDs are not wire handles.
[<Measure>] type peerId
[<Measure>] type objectId

let noPeer = 0<peerId>
let infiniteDeadline = -1L<us>
let abandonedWait = 128<status>
let pending = 259<status>
let typeMismatch = -1073741788<status>
let invalidParameterMix = -1073741776<status>
let invalidWaitCount = -1073741585<status>
let mutantNotOwned = -1073741754<status>
let semaphoreLimitExceeded = -1073741753<status>
let cancelled = -1073741536<status>
let mutantLimitExceeded = -1073741423<status>

let private manualEventKind = 1
let private autoEventKind = 2
let private semaphoreKind = 3
let private mutantKind = 4

// Free slots have Kind = 0. Count is the signal bit, semaphore count, or
// mutant signal state (one minus recursion depth). Closing changes the token.
type private ObjectSlot =
    { mutable Token: int
      mutable Kind: int
      mutable Count: int
      mutable Limit: int
      mutable Owner: int<peerId>
      mutable Abandoned: bool }

type private PeerSlot =
    { mutable Token: int
      mutable Active: bool
      mutable HasWait: bool
      mutable Result: int<status>
      mutable WaitAll: bool
      mutable Deadline: int64<us>
      mutable Targets: int<objectId>[] }

type Dispatcher = private {
    Objects: ObjectSlot[]
    Peers: PeerSlot[]
    EmptyTargets: int<objectId>[]
}

type ObjectResult = { Status: int<status>; ObjectId: int<objectId> }
type SemaphoreRelease = { Status: int<status>; PreviousCount: int }

// The endpoint owner serializes calls and supplies a monotonic time in us.
// There is at most one outstanding wait (including an unread result) per peer.
let newDispatcher (objectCapacity: int) (peerCapacity: int) : Dispatcher =
    let objects: ObjectSlot[] = Array.zeroCreate (max 0 objectCapacity)
    let peers: PeerSlot[] = Array.zeroCreate (max 0 peerCapacity)
    let empty: int<objectId>[] = [||]
    let mutable i = 0
    while i < objects.Length do
        objects.[i] <- { Token = i + 1; Kind = 0; Count = 0; Limit = 0; Owner = noPeer; Abandoned = false }
        i <- i + 1
    i <- 0
    while i < peers.Length do
        peers.[i] <-
            { Token = i + 1; Active = false; HasWait = false; Result = success
              WaitAll = false; Deadline = infiniteDeadline; Targets = empty }
        i <- i + 1
    { Objects = objects; Peers = peers; EmptyTargets = empty }

let private nextToken (token: int) (stride: int) : int =
    // A generation has the same slot residue; retire before signed overflow.
    if token <= 0x7FFFFFFF - stride then token + stride else 0

let private peerSlot (state: Dispatcher) (peer: int<peerId>) : int =
    if peer <= noPeer || state.Peers.Length = 0 then -1
    else
        let i = (int peer - 1) % state.Peers.Length
        let entry = state.Peers.[i]
        if entry.Active && entry.Token = int peer then i else -1

let private objectIndex (state: Dispatcher) (target: int<objectId>) : int =
    (int target - 1) % state.Objects.Length

let private objectSlot (state: Dispatcher) (target: int<objectId>) : int =
    if target <= 0<objectId> || state.Objects.Length = 0 then -1
    else
        let i = objectIndex state target
        let entry = state.Objects.[i]
        if entry.Kind <> 0 && entry.Token = int target then i else -1

let registerPeer (state: Dispatcher) : int<peerId> =
    let mutable i = 0
    while i < state.Peers.Length && (state.Peers.[i].Active || state.Peers.[i].Token = 0) do
        i <- i + 1
    if i = state.Peers.Length then noPeer
    else
        let entry = state.Peers.[i]
        entry.Active <- true
        entry.Token * 1<peerId>

let private objectFailure (code: int<status>) : ObjectResult =
    { Status = code; ObjectId = 0<objectId> }

let private createObject (state: Dispatcher) (kind: int) (count: int) (limit: int) (owner: int<peerId>) : ObjectResult =
    let mutable i = 0
    while i < state.Objects.Length && (state.Objects.[i].Kind <> 0 || state.Objects.[i].Token = 0) do
        i <- i + 1
    if i = state.Objects.Length then objectFailure noResources
    else
        let entry = state.Objects.[i]
        entry.Kind <- kind
        entry.Count <- count
        entry.Limit <- limit
        entry.Owner <- owner
        entry.Abandoned <- false
        { Status = success; ObjectId = entry.Token * 1<objectId> }

let createEvent (state: Dispatcher) (manual: bool) (signaled: bool) : ObjectResult =
    createObject state (if manual then manualEventKind else autoEventKind) (if signaled then 1 else 0) 0 noPeer

let createSemaphore (state: Dispatcher) (initial: int) (limit: int) : ObjectResult =
    if limit <= 0 || initial < 0 || initial > limit then objectFailure invalidParameter
    else createObject state semaphoreKind initial limit noPeer

let createMutant (state: Dispatcher) (initialOwner: int<peerId>) : ObjectResult =
    if initialOwner <> noPeer && peerSlot state initialOwner < 0 then objectFailure invalidHandle
    else createObject state mutantKind (if initialOwner = noPeer then 1 else 0) 0 initialOwner

let private probe (entry: ObjectSlot) (peer: int<peerId>) : int<status> =
    if entry.Kind <> mutantKind then
        if entry.Count > 0 then success else pending
    elif entry.Owner = noPeer then
        if entry.Abandoned then abandonedWait else success
    elif entry.Owner <> peer then pending
    elif entry.Count = -2147483648 then mutantLimitExceeded
    else success

let private consume (entry: ObjectSlot) (peer: int<peerId>) : unit =
    if entry.Kind = mutantKind then
        entry.Owner <- peer
        entry.Count <- entry.Count - 1
        entry.Abandoned <- false
    elif entry.Kind <> manualEventKind then entry.Count <- entry.Count - 1

let private attempt (state: Dispatcher) (peer: int<peerId>) (waitAll: bool) (targets: int<objectId>[]) (count: int) : int<status> =
    // Targets were validated on admission. Object teardown completes affected
    // pending waits before their slots can be reused.
    let mutable i = 0
    if waitAll then
        let mutable code = success
        while i < count && code <> pending do
            let observed = probe state.Objects.[objectIndex state targets.[i]] peer
            if observed = pending || observed = mutantLimitExceeded then code <- observed
            elif observed = abandonedWait && code = success then code <- abandonedWait
            i <- i + 1
        if code = success || code = abandonedWait then
            i <- 0
            while i < count do
                consume state.Objects.[objectIndex state targets.[i]] peer
                i <- i + 1
        code
    else
        let mutable code = pending
        while i < count && code = pending do
            let entry = state.Objects.[objectIndex state targets.[i]]
            let observed = probe entry peer
            if observed = success || observed = abandonedWait then
                consume entry peer
                code <- observed + i * 1<status>
            else code <- observed
            i <- i + 1
        code

let private expired (deadline: int64<us>) (now: int64<us>) : bool =
    deadline <> infiniteDeadline && now >= deadline

let private finish (state: Dispatcher) (entry: PeerSlot) (code: int<status>) : unit =
    entry.Result <- code
    entry.Targets <- state.EmptyTargets

let private expire (state: Dispatcher) (entry: PeerSlot) (now: int64<us>) : unit =
    if entry.HasWait && entry.Result = pending && expired entry.Deadline now then
        finish state entry timeout

let tick (state: Dispatcher) (now: int64<us>) : unit =
    let mutable i = 0
    while i < state.Peers.Length do
        expire state state.Peers.[i] now
        i <- i + 1

let private wake (state: Dispatcher) (now: int64<us>) : unit =
    let mutable i = 0
    while i < state.Peers.Length do
        let entry = state.Peers.[i]
        expire state entry now
        if entry.HasWait && entry.Result = pending then
            let code = attempt state (entry.Token * 1<peerId>) entry.WaitAll entry.Targets entry.Targets.Length
            if code <> pending then finish state entry code
        i <- i + 1

// A deadline at or before now is a poll: already-available objects can still
// satisfy it. A queued wait expires before a later signal at its deadline.
let beginWaitCount (state: Dispatcher) (peer: int<peerId>) (waitAll: bool) (targets: int<objectId>[]) (count: int) (now: int64<us>) (deadline: int64<us>) : int<status> =
    let slot = peerSlot state peer
    if slot < 0 then invalidHandle
    elif count < 1 || count > 64 || count > targets.Length then invalidWaitCount
    elif state.Peers.[slot].HasWait || deadline < infiniteDeadline then invalidParameter
    else
        let mutable i = 0
        while i < count && objectSlot state targets.[i] >= 0 do
            i <- i + 1
        let mutable code = if i = count then success else invalidHandle
        if waitAll then
            // Aliased wire handles resolve to the same dispatcher object ID.
            i <- 1
            while i < count && code = success do
                let mutable j = 0
                while j < i && targets.[j] <> targets.[i] do
                    j <- j + 1
                if j < i then code <- invalidParameterMix
                i <- i + 1
        if code <> success then code
        else
            let result = attempt state peer waitAll targets count
            if result <> pending then result
            elif expired deadline now then timeout
            else
                let saved: int<objectId>[] = Array.zeroCreate count
                i <- 0
                while i < count do
                    saved.[i] <- targets.[i]
                    i <- i + 1
                let entry = state.Peers.[slot]
                entry.Targets <- saved
                entry.WaitAll <- waitAll
                entry.Deadline <- deadline
                entry.HasWait <- true
                entry.Result <- pending
                pending

let beginWait (state: Dispatcher) (peer: int<peerId>) (waitAll: bool) (targets: int<objectId>[]) (now: int64<us>) (deadline: int64<us>) : int<status> =
    beginWaitCount state peer waitAll targets targets.Length now deadline

// A completed status is collected once. Pending remains outstanding.
let takeWait (state: Dispatcher) (peer: int<peerId>) (now: int64<us>) : int<status> =
    let slot = peerSlot state peer
    if slot < 0 then invalidHandle
    else
        let entry = state.Peers.[slot]
        if not entry.HasWait then invalidParameter
        else
            expire state entry now
            let code = entry.Result
            if code <> pending then entry.HasWait <- false
            code

let cancelWait (state: Dispatcher) (peer: int<peerId>) (now: int64<us>) : int<status> =
    let slot = peerSlot state peer
    if slot < 0 then invalidHandle
    else
        let entry = state.Peers.[slot]
        if not entry.HasWait || entry.Result <> pending then invalidParameter
        elif expired entry.Deadline now then
            finish state entry timeout
            timeout
        else
            finish state entry cancelled
            success

let private setSignal (state: Dispatcher) (target: int<objectId>) (signal: bool) : int<status> =
    let slot = objectSlot state target
    if slot < 0 then invalidHandle
    else
        let entry = state.Objects.[slot]
        if entry.Kind <> manualEventKind && entry.Kind <> autoEventKind then typeMismatch
        else
            entry.Count <- if signal then 1 else 0
            success

let setEvent (state: Dispatcher) (target: int<objectId>) (now: int64<us>) : int<status> =
    let code = setSignal state target true
    if code = success then wake state now
    code

let resetEvent (state: Dispatcher) (target: int<objectId>) : int<status> =
    setSignal state target false

let releaseSemaphore (state: Dispatcher) (target: int<objectId>) (count: int) (now: int64<us>) : SemaphoreRelease =
    let slot = objectSlot state target
    if slot < 0 then { Status = invalidHandle; PreviousCount = 0 }
    else
        let entry = state.Objects.[slot]
        let previous = entry.Count
        if entry.Kind <> semaphoreKind then { Status = typeMismatch; PreviousCount = 0 }
        elif count <= 0 then { Status = invalidParameter; PreviousCount = 0 }
        elif count > entry.Limit - previous then { Status = semaphoreLimitExceeded; PreviousCount = 0 }
        else
            entry.Count <- previous + count
            wake state now
            { Status = success; PreviousCount = previous }

let releaseMutantWithState (state: Dispatcher) (peer: int<peerId>) (target: int<objectId>) (now: int64<us>) : struct (int<status> * int) =
    let slot = objectSlot state target
    if slot < 0 || peerSlot state peer < 0 then struct (invalidHandle, 0)
    else
        let entry = state.Objects.[slot]
        if entry.Kind <> mutantKind then struct (typeMismatch, 0)
        elif entry.Owner <> peer then struct (mutantNotOwned, 0)
        else
            let previous = entry.Count
            entry.Count <- previous + 1
            if entry.Count = 1 then
                entry.Owner <- noPeer
                wake state now
            struct (success, previous)

let releaseMutant (state: Dispatcher) (peer: int<peerId>) (target: int<objectId>) (now: int64<us>) : int<status> =
    let struct (code, _) = releaseMutantWithState state peer target now
    code

// This is final object teardown, not close of an individual wire handle.
let closeObject (state: Dispatcher) (target: int<objectId>) (now: int64<us>) : int<status> =
    let slot = objectSlot state target
    if slot < 0 then invalidHandle
    else
        let mutable i = 0
        while i < state.Peers.Length do
            let entry = state.Peers.[i]
            expire state entry now
            if entry.HasWait && entry.Result = pending then
                let mutable j = 0
                while j < entry.Targets.Length && entry.Targets.[j] <> target do
                    j <- j + 1
                if j < entry.Targets.Length then finish state entry invalidHandle
            i <- i + 1
        let entry = state.Objects.[slot]
        entry.Kind <- 0
        entry.Token <- nextToken entry.Token state.Objects.Length
        success

let peerDied (state: Dispatcher) (peer: int<peerId>) (now: int64<us>) : unit =
    let slot = peerSlot state peer
    if slot >= 0 then
        let entry = state.Peers.[slot]
        entry.Active <- false
        entry.HasWait <- false
        entry.Targets <- state.EmptyTargets
        entry.Token <- nextToken entry.Token state.Peers.Length
        let mutable i = 0
        let mutable abandoned = false
        while i < state.Objects.Length do
            let target = state.Objects.[i]
            if target.Kind = mutantKind && target.Owner = peer then
                target.Owner <- noPeer
                target.Count <- 1
                target.Abandoned <- true
                abandoned <- true
            i <- i + 1
        if abandoned then wake state now
