module NtObjects

open NtStatus

type private EventState = {
    Name: byte[]
    Manual: bool
    mutable Signaled: bool
}

type Directory = private {
    Events: EventState[]
    References: int[]
    NameRights: int<access>[]
}

type Session = private {
    Directory: Directory
    CanCreate: bool
    Granted: int<access>
    Objects: int[]
    Tokens: int[]
    HandleRights: int<access>[]
    mutable Active: bool
}

type EventResult = { Status: int<status>; Handle: int<handle> }
type InheritedGrant = { SourceHandle: int<handle>; Rights: int<access> }

type SpawnResult =
    | Spawned of Session * int<handle>[]
    | SpawnFailed of int<status>

// The owner serializes operations on directories that share event state.
let newDirectory (capacity: int) : Directory =
    let size = max 0 capacity
    { Events = Array.zeroCreate size
      References = Array.zeroCreate size
      NameRights = Array.zeroCreate size }

// The NT service reserves 0x70000000 for its supplied section.
let private maxEventToken = 0x6FFFFFFF

let newSession (canCreate: bool) (directory: Directory) (capacity: int) (rights: int<access>) : Session =
    let size = min maxEventToken (max 0 capacity)
    let tokens : int[] = Array.zeroCreate size
    let mutable i = 0
    while i < size do
        tokens.[i] <- i + 1
        i <- i + 1
    { Directory = directory
      CanCreate = canCreate
      Granted = (int rights &&& int eventRights) * 1<access>
      Objects = Array.zeroCreate size
      Tokens = tokens
      HandleRights = Array.zeroCreate size
      Active = true }

let private allows (granted: int<access>) (requested: int<access>) : bool =
    (int granted &&& int requested) = int requested

let private validName (name: byte[]) : bool =
    name.Length > 0 && name.Length <= 512 && name.Length % 2 = 0

let private sameName (left: byte[]) (right: byte[]) : bool =
    if left.Length <> right.Length then false
    else
        let mutable i = 0
        while i < left.Length && left.[i] = right.[i] do
            i <- i + 1
        i = left.Length

let private findEvent (directory: Directory) (limit: int) (name: byte[]) : int =
    let references = directory.References
    let mutable i = 0
    while i < limit && (references.[i] = 0 || not (sameName directory.Events.[i].Name name)) do
        i <- i + 1
    if i = limit then -1 else i

let private freeObjectSlot (directory: Directory) : int =
    let references = directory.References
    let mutable i = 0
    while i < references.Length && references.[i] <> 0 do
        i <- i + 1
    if i = references.Length then -1 else i

let private freeHandleSlot (session: Session) : int =
    let objects = session.Objects
    let mutable i = 0
    while i < objects.Length && (objects.[i] <> 0 || session.Tokens.[i] = 0) do
        i <- i + 1
    if i = objects.Length then -1 else i

let private failure (code: int<status>) : EventResult =
    { Status = code; Handle = 0<handle> }

let private attach (session: Session) (slot: int) (eventSlot: int) (rights: int<access>) : int<handle> =
    let references = session.Directory.References
    references.[eventSlot] <- references.[eventSlot] + 1
    session.Objects.[slot] <- eventSlot + 1
    session.HandleRights.[slot] <- rights
    session.Tokens.[slot] * 1<handle>

let private attachExisting (session: Session) (eventSlot: int) (rights: int<access>) (code: int<status>) : EventResult =
    let slot = freeHandleSlot session
    if slot < 0 || session.Directory.References.[eventSlot] = 0x7FFFFFFF then failure noResources
    else { Status = code; Handle = attach session slot eventSlot rights }

let private attachNamed (session: Session) (eventSlot: int) (rights: int<access>) (code: int<status>) : EventResult =
    if rights = 0<access> || not (allows session.Directory.NameRights.[eventSlot] rights) then failure accessDenied
    else attachExisting session eventSlot rights code

let createEvent (session: Session) (name: byte[]) (rights: int<access>) (manual: bool) (initial: bool) (openIf: bool) : EventResult =
    if not session.Active then failure invalidHandle
    elif not (validName name) then failure invalidParameter
    elif not (allows session.Granted rights) then failure accessDenied
    else
        let directory = session.Directory
        let existing = findEvent directory directory.References.Length name
        if existing >= 0 then
            if openIf then attachNamed session existing rights nameExists
            else failure nameCollision
        elif not session.CanCreate then failure accessDenied
        else
            let slot = freeHandleSlot session
            if slot < 0 then failure noResources
            else
                let eventSlot = freeObjectSlot directory
                if eventSlot < 0 then failure noResources
                else
                    let copied : byte[] = Array.zeroCreate name.Length
                    let mutable i = 0
                    while i < copied.Length do
                        copied.[i] <- name.[i]
                        i <- i + 1
                    directory.Events.[eventSlot] <- { Name = copied; Manual = manual; Signaled = initial }
                    directory.NameRights.[eventSlot] <- eventRights
                    { Status = success; Handle = attach session slot eventSlot rights }

let openEvent (session: Session) (name: byte[]) (rights: int<access>) : EventResult =
    if not session.Active then failure invalidHandle
    elif not (validName name) then failure invalidParameter
    elif not (allows session.Granted rights) then failure accessDenied
    else
        let directory = session.Directory
        let eventSlot = findEvent directory directory.References.Length name
        if eventSlot < 0 then failure nameNotFound
        else attachNamed session eventSlot rights success

let private handleSlot (session: Session) (value: int<handle>) : int =
    let token = int value
    let size = session.Objects.Length
    if not session.Active || token <= 0 || size = 0 then -1
    else
        let slot = (token - 1) % size
        if session.Objects.[slot] <> 0 && session.Tokens.[slot] = token then slot else -1

let queryHandleAccess (session: Session) (value: int<handle>) : struct (int<status> * int<access>) =
    let slot = handleSlot session value
    if slot < 0 then struct (invalidHandle, 0<access>)
    else struct (success, session.HandleRights.[slot])

let private sameDirectory (left: Directory) (right: Directory) : bool =
#if RBT
    Addr.kptrOfObj left = Addr.kptrOfObj right
#else
    System.Object.ReferenceEquals(left, right)
#endif

let duplicateHandle (source: Session) (target: Session) (value: int<handle>) (rights: int<access>) : EventResult =
    let slot = handleSlot source value
    if slot < 0 || not target.Active then failure invalidHandle
    elif not (sameDirectory source.Directory target.Directory) then failure accessDenied
    elif not (allows source.HandleRights.[slot] rights && allows target.Granted rights) then failure accessDenied
    else attachExisting target (source.Objects.[slot] - 1) rights success

// The list opts handles into inheritance. Bindings carry only the explicitly
// granted rights for each name, while all bindings refer to the original event.
let spawnChild (parent: Session) (directoryCapacity: int) (handleCapacity: int) (grants: InheritedGrant[]) : SpawnResult =
    if not parent.Active then SpawnFailed invalidHandle
    elif directoryCapacity < 0 || handleCapacity < 0 then SpawnFailed invalidParameter
    elif grants.Length > min maxEventToken handleCapacity then SpawnFailed noResources
    else
        // Only private child tables change until the entire composition succeeds.
        let directory = newDirectory directoryCapacity
        let child = newSession false directory handleCapacity parent.Granted
        let handles : int<handle>[] = Array.zeroCreate grants.Length
        let mutable count = 0
        let mutable distinct = 0
        let mutable code = success
        while count < grants.Length && code = success do
            let grant = grants.[count]
            let sourceSlot = handleSlot parent grant.SourceHandle
            if sourceSlot < 0 then code <- invalidHandle
            elif not (allows parent.HandleRights.[sourceSlot] grant.Rights) then code <- accessDenied
            else
                let event = parent.Directory.Events.[parent.Objects.[sourceSlot] - 1]
                let existing = findEvent directory distinct event.Name
                if existing < 0 && distinct = directoryCapacity then code <- noResources
                else
                    let eventSlot = if existing >= 0 then existing else distinct
                    if existing < 0 then
                        directory.Events.[eventSlot] <- event
                        distinct <- distinct + 1
                    let combined = int directory.NameRights.[eventSlot] ||| int grant.Rights
                    directory.NameRights.[eventSlot] <- combined * 1<access>
                    handles.[count] <- attach child count eventSlot grant.Rights
                    count <- count + 1
        if code = success then Spawned (child, handles) else SpawnFailed code

let private setSignal (session: Session) (value: int<handle>) (signal: bool) : int<status> =
    let slot = handleSlot session value
    if slot < 0 then invalidHandle
    elif not (allows session.HandleRights.[slot] modify) then accessDenied
    else
        session.Directory.Events.[session.Objects.[slot] - 1].Signaled <- signal
        success

let setEvent (session: Session) (value: int<handle>) : int<status> =
    setSignal session value true

let resetEvent (session: Session) (value: int<handle>) : int<status> =
    setSignal session value false

let private waitAccess (session: Session) (slot: int) : int<status> =
    if slot < 0 then invalidHandle
    elif not (allows session.HandleRights.[slot] synchronize) then accessDenied
    else success

let validWait (session: Session) (value: int<handle>) : int<status> =
    waitAccess session (handleSlot session value)

let pollEvent (session: Session) (value: int<handle>) : int<status> =
    let slot = handleSlot session value
    let code = waitAccess session slot
    if code <> success then code
    else
        let event = session.Directory.Events.[session.Objects.[slot] - 1]
        if not event.Signaled then timeout
        else
            if not event.Manual then event.Signaled <- false
            success

let private release (session: Session) (slot: int) : unit =
    let directory = session.Directory
    let eventSlot = session.Objects.[slot] - 1
    session.Objects.[slot] <- 0
    let token = session.Tokens.[slot]
    let stride = session.Tokens.Length
    // Every generation has the same slot residue. Retire before leaving the range.
    session.Tokens.[slot] <- if token <= maxEventToken - stride then token + stride else 0
    let remaining = directory.References.[eventSlot] - 1
    directory.References.[eventSlot] <- remaining
    if remaining = 0 then directory.Events.[eventSlot] <- Unchecked.defaultof<EventState>

let closeHandle (session: Session) (value: int<handle>) : int<status> =
    let slot = handleSlot session value
    if slot < 0 then invalidHandle
    else
        release session slot
        success

let rundown (session: Session) : unit =
    if session.Active then
        session.Active <- false
        let mutable slot = 0
        while slot < session.Objects.Length do
            if session.Objects.[slot] <> 0 then release session slot
            slot <- slot + 1
