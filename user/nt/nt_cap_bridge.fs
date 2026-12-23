module NtCapBridge

// ============================================================================
// Native NT Capability Symbiosis Bridge
//
// Eliminates NT ambient global state by binding every NT session strictly to:
//   1. A per-domain isolated NT Object Manager namespace (no ambient
//      \BaseNamedObjects leakage; cross-namespace sharing requires an explicit
//      launcher-mounted revocable grant with monotonic rights attenuation).
//   2. An NT Job Object backed directly by UserProcess.Domain (nested monotonic
//      page/session/thread budgets + atomic cascade teardown with exact budget
//      conservation).
//   3. Virtual NT capability devices (\Device\RbtCap\<name>) translating
//      openDevice/ioControl on explicit granted handles into CapRpc-style
//      service dispatch (e.g. Fonts/1, Packages/1, Clipboard/1), rejecting
//      ungranted or revoked devices with STATUS_ACCESS_DENIED.
//   4. Powerbox VfsScope single-file grant injection modeling trusted
//      GetOpenFileName / GetSaveFileName dialogs without ambient C:\ access.
//
// Zero global mutable state, zero ambient lookups, zero raw IPC.
// Compiles under both rbtc (#if !HOST_TEST) and dotnet fsi (--define:HOST_TEST).
// ============================================================================

open NtStatus

// Additional NTSTATUS values (standard Windows / ReactOS codes).
let statusInvalidInfoClass : int<status> = -1073741821<status>     // 0xC0000003
let statusInvalidDeviceRequest : int<status> = -1073741808<status> // 0xC0000010
let statusBufferTooSmall : int<status> = -1073741789<status>       // 0xC0000023
let statusObjectNameInvalid : int<status> = -1073741773<status>    // 0xC0000033
let statusQuotaExceeded : int<status> = -1073741756<status>        // 0xC0000044
let statusProcessIsTerminating : int<status> = -1073741558<status> // 0xC000010A
let statusNotFound : int<status> = -1073741275<status>             // 0xC0000225

// Access right bitmasks for capability devices, Powerbox files, and Job Objects.
let rightRead : int<access> = 0x0001<access>
let rightWrite : int<access> = 0x0002<access>
let rightIoctl : int<access> = 0x0004<access>
let rightQuery : int<access> = 0x0008<access>
let rightAssign : int<access> = 0x0010<access>
let rightTerminate : int<access> = 0x0020<access>
let rightAllDevice : int<access> = 0x000F<access>
let rightAllJob : int<access> = 0x0038<access>

// Bounds per namespace / session / job (deterministic, no unbounded registries).
[<Literal>]
let maxNamespaceEvents = 32
[<Literal>]
let maxSessionEventHandles = 32
[<Literal>]
let maxSharedMounts = 16
[<Literal>]
let maxDeviceMounts = 16
[<Literal>]
let maxFileMounts = 16
[<Literal>]
let maxOpenDeviceHandles = 16
[<Literal>]
let maxOpenFileHandles = 16
[<Literal>]
let maxOpenSharedHandles = 16
[<Literal>]
let maxJobChildren = 16
[<Literal>]
let maxJobSessions = 32
[<Literal>]
let maxCapPayloadBytes = 65536

// Disjoint handle token spaces:
//   0x00000001..0x6FFFFFFF : NtObjects event handles
//   0x70000000             : NtSession supplied section
//   0x71000001..0x71FFFFFF : NtDispatchPort handles
//   0x52000001..0x52FFFFFF : Virtual \Device\RbtCap\* handles
//   0x53000001..0x53FFFFFF : Powerbox single-file handles
//   0x54000001..0x54FFFFFF : Cross-namespace shared event handles
let private deviceHandleBase = 0x52000000
let private fileHandleBase = 0x53000000
let private sharedHandleBase = 0x54000000
let private handleSlotMask = 0xFF
let private handleGenShift = 8
let private maxHandleGen = 0xFFFF

// ----------------------------------------------------------------------------
// Common result & helper types
// ----------------------------------------------------------------------------

type CapResult<'T> =
    | CapOk of 'T
    | CapErr of int<status>

type HandleResult = { Status: int<status>; Handle: int<handle> }
type IoResult = { Status: int<status>; Data: byte[] }
type WriteResult = { Status: int<status>; BytesWritten: int }

type CapServiceHandler = int -> byte[] -> CapResult<byte[]>

let private allows (granted: int<access>) (requested: int<access>) : bool =
    requested <> 0<access> && (int granted &&& int requested) = int requested

let private intersectRights (a: int<access>) (b: int<access>) : int<access> =
    (int a &&& int b) * 1<access>

let private asciiLowerByte (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

let private sameAsciiIgnoreCase (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable same = true
        while same && i < a.Length do
            if asciiLowerByte (int a.[i]) <> asciiLowerByte (int b.[i]) then
                same <- false
            i <- i + 1
        same

let private startsWithAsciiIgnoreCase (s: string) (prefix: string) : bool =
    if s.Length < prefix.Length then false
    else
        let mutable i = 0
        let mutable same = true
        while same && i < prefix.Length do
            if asciiLowerByte (int s.[i]) <> asciiLowerByte (int prefix.[i]) then
                same <- false
            i <- i + 1
        same

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    for i = 0 to len - 1 do
        dst.[dstOff + i] <- src.[srcOff + i]

let private asciiToBytes (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    for i = 0 to s.Length - 1 do
        out.[i] <- byte (int s.[i] &&& 0x7F)
    out

let private bytesToAscii (data: byte[]) : string =
    let chars = Array.zeroCreate<char> data.Length
    for i = 0 to data.Length - 1 do
        chars.[i] <- char (int data.[i])
    System.String(chars)

let private utf16LeOfAscii (s: string) : byte[] =
    let out = Array.zeroCreate<byte> (s.Length * 2)
    for i = 0 to s.Length - 1 do
        out.[i * 2] <- byte (int s.[i] &&& 0x7F)
        out.[i * 2 + 1] <- 0uy
    out

let private isValidLeafName (name: string) : bool =
    if name.Length = 0 || name.Length > 64 then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < name.Length do
            let c = int name.[i]
            // Reject control chars, DEL, non-ASCII, path separators, ADS, wildcards, reserved chars.
            if c <= 32 || c >= 127 || c = 92 || c = 47 || c = 58 ||
               c = 42 || c = 63 || c = 60 || c = 62 || c = 34 || c = 124 then
                ok <- false
            i <- i + 1
        if ok && (name = "." || name = "..") then false
        else ok

let private failHandle (code: int<status>) : HandleResult =
    { Status = code; Handle = 0<handle> }

let private failIo (code: int<status>) : IoResult =
    { Status = code; Data = [||] }

let private failWrite (code: int<status>) : WriteResult =
    { Status = code; BytesWritten = 0 }

let private encodeToken (baseTag: int) (slot: int) (gen: int) : int<handle> =
    (baseTag ||| (gen <<< handleGenShift) ||| (slot + 1)) * 1<handle>

let private decodeToken (baseTag: int) (limit: int) (token: int<handle>) : struct (int * int) =
    let raw = int token
    if raw <= baseTag then struct (-1, 0)
    else
        let tag = raw &&& 0xFF000000
        if tag <> baseTag then struct (-1, 0)
        else
            let payload = raw &&& 0x00FFFFFF
            let slot = (payload &&& handleSlotMask) - 1
            let gen = payload >>> handleGenShift
            if gen <= 0 || slot < 0 || slot >= limit then struct (-1, 0)
            else struct (slot, gen)

// ----------------------------------------------------------------------------
// Core capability grant types
// ----------------------------------------------------------------------------

// Underlying shared event object used strictly for explicit cross-namespace
// launcher-mediated sharing (zero ambient \BaseNamedObjects exposure).
type private SharedEventCore = {
    Name: string
    Manual: bool
    mutable Signaled: bool
    mutable Revoked: bool
    mutable Generation: int64
}

type SharedEventGrant = private {
    Core: SharedEventCore
    MaxRights: int<access>
    CoreGen: int64
    mutable Active: bool
    mutable Generation: int64
    Parent: SharedEventGrant option
}

type DeviceGrant = private {
    Name: string
    Interface: string
    MaxRights: int<access>
    AllowedIoctls: int[]
    Handler: CapServiceHandler
    mutable Active: bool
    mutable Generation: int64
    Parent: DeviceGrant option
}

type FileGrant = private {
    Backing: VfsScope.Grant
    CanonicalPath: string
    Writable: bool
    mutable Active: bool
    mutable Generation: int64
    Parent: FileGrant option
}

type private SharedEventMount = {
    mutable Active: bool
    mutable Alias: string
    mutable Grant: SharedEventGrant option
    mutable GrantGen: int64
    mutable Rights: int<access>
    mutable MountGen: int64
}

type private DeviceMount = {
    mutable Active: bool
    mutable Name: string
    mutable Grant: DeviceGrant option
    mutable GrantGen: int64
    mutable Rights: int<access>
    mutable MountGen: int64
}

type private FileMount = {
    mutable Active: bool
    mutable NtAlias: string
    mutable Grant: FileGrant option
    mutable GrantGen: int64
    mutable Rights: int<access>
    mutable MountGen: int64
}

type private SharedEventHandleSlot = {
    mutable Active: bool
    mutable HandleGen: int
    mutable MountIndex: int
    mutable MountGen: int64
    mutable GrantGen: int64
    mutable Rights: int<access>
}

type private DeviceHandleSlot = {
    mutable Active: bool
    mutable HandleGen: int
    mutable MountIndex: int
    mutable MountGen: int64
    mutable GrantGen: int64
    mutable Rights: int<access>
}

type private FileHandleSlot = {
    mutable Active: bool
    mutable HandleGen: int
    mutable MountIndex: int
    mutable MountGen: int64
    mutable GrantGen: int64
    mutable Mode: NtVfsBridge.NtOpenMode
    mutable Cursor: int64
}

// Per-domain isolated NT Object Manager namespace.
type Namespace = private {
    Id: int64
    Directory: NtObjects.Directory
    SharedMounts: SharedEventMount[]
    DeviceMounts: DeviceMount[]
    FileMounts: FileMount[]
    mutable NextGen: int64
    mutable Active: bool
}

// Isolated NT process session bound to one private Namespace.
type CapSession = private {
    SessionId: int64
    Namespace: Namespace
    NtSession: NtObjects.Session
    SharedHandles: SharedEventHandleSlot[]
    DeviceHandles: DeviceHandleSlot[]
    FileHandles: FileHandleSlot[]
    mutable NextSharedGen: int
    mutable NextDeviceGen: int
    mutable NextFileGen: int
    mutable AssignedJobId: int64
    mutable ReservedPages: int
    mutable ReservedThreads: int
    mutable ExitStatus: int<status>
    mutable Active: bool
    mutable OnRetire: (unit -> unit) option
    mutable Mark: int
}

// NT Job Object backed directly by UserProcess.Domain.
type JobObject = private {
    JobId: int64
    Domain: UserProcess.Domain
    Rights: int<access>
    Parent: JobObject option
    Children: JobObject option[]
    Assigned: CapSession option[]
    mutable ChildCount: int
    mutable AssignedCount: int
    mutable DirectPages: int
    mutable DirectThreads: int
    mutable ExitStatus: int<status>
    mutable Active: bool
    mutable Generation: int64
}

type JobInfo = {
    JobId: int64
    Active: bool
    Generation: int64
    ExitStatus: int<status>
    MemBudgetPages: int
    UsedPages: int
    MaxSessions: int
    ActiveSessions: int
    MaxThreads: int
    UsedThreads: int
    ChildJobs: int
    Rights: int<access>
}

// Explicit launcher state (no top-level mutable globals anywhere in module).
type Launcher = private {
    mutable NextId: int64
}

let createLauncher () : Launcher =
    { NextId = 1L }

let private nextId (launcher: Launcher) : int64 =
    let id = launcher.NextId
    launcher.NextId <- id + 1L
    id

let private nextMountGen (ns: Namespace) : int64 =
    let g = ns.NextGen
    ns.NextGen <- g + 1L
    g

let private nextSlotGen (cur: int) : int =
    if cur >= maxHandleGen then 1 else cur + 1

// ----------------------------------------------------------------------------
// 1. Per-domain isolated NT Object Manager namespaces
// ----------------------------------------------------------------------------

let private emptySharedMount () : SharedEventMount =
    { Active = false; Alias = ""; Grant = None; GrantGen = 0L; Rights = 0<access>; MountGen = 0L }

let private emptyDeviceMount () : DeviceMount =
    { Active = false; Name = ""; Grant = None; GrantGen = 0L; Rights = 0<access>; MountGen = 0L }

let private emptyFileMount () : FileMount =
    { Active = false; NtAlias = ""; Grant = None; GrantGen = 0L; Rights = 0<access>; MountGen = 0L }

let private emptySharedHandle () : SharedEventHandleSlot =
    { Active = false; HandleGen = 0; MountIndex = -1; MountGen = 0L; GrantGen = 0L; Rights = 0<access> }

let private emptyDeviceHandle () : DeviceHandleSlot =
    { Active = false; HandleGen = 0; MountIndex = -1; MountGen = 0L; GrantGen = 0L; Rights = 0<access> }

let private emptyFileHandle () : FileHandleSlot =
    { Active = false; HandleGen = 0; MountIndex = -1; MountGen = 0L; GrantGen = 0L; Mode = NtVfsBridge.OpenRead; Cursor = 0L }

let createNamespace (launcher: Launcher) : Namespace =
    { Id = nextId launcher
      Directory = NtObjects.newDirectory maxNamespaceEvents
      SharedMounts = Array.init maxSharedMounts (fun _ -> emptySharedMount ())
      DeviceMounts = Array.init maxDeviceMounts (fun _ -> emptyDeviceMount ())
      FileMounts = Array.init maxFileMounts (fun _ -> emptyFileMount ())
      NextGen = 1L
      Active = true }

/// Create an NT session with its own brand-new, completely isolated Namespace.
/// Never connects to any ambient \BaseNamedObjects directory.
let createIsolatedSession (launcher: Launcher) (rights: int<access>) : CapSession =
    let ns = createNamespace launcher
    let ntSession = NtObjects.newSession true ns.Directory maxSessionEventHandles rights
    { SessionId = nextId launcher
      Namespace = ns
      NtSession = ntSession
      SharedHandles = Array.init maxOpenSharedHandles (fun _ -> emptySharedHandle ())
      DeviceHandles = Array.init maxOpenDeviceHandles (fun _ -> emptyDeviceHandle ())
      FileHandles = Array.init maxOpenFileHandles (fun _ -> emptyFileHandle ())
      NextSharedGen = 1
      NextDeviceGen = 1
      NextFileGen = 1
      AssignedJobId = 0L
      ReservedPages = 0
      ReservedThreads = 0
      ExitStatus = success
      Active = true
      OnRetire = None
      Mark = 0 }

let sessionId (s: CapSession) : int64 = s.SessionId
let namespaceId (s: CapSession) : int64 = s.Namespace.Id
let isSessionActive (s: CapSession) : bool = s.Active && s.Namespace.Active
let sessionExitStatus (s: CapSession) : int<status> = s.ExitStatus

let setOnRetire (s: CapSession) (hook: unit -> unit) : unit =
    s.OnRetire <- Some hook

let private sameSession (a: CapSession) (b: CapSession) : bool =
    let saved = a.Mark
    a.Mark <- saved + 1
    let same = b.Mark = a.Mark
    a.Mark <- saved
    same

let private clearSessionHandles (s: CapSession) : unit =
    for i = 0 to s.SharedHandles.Length - 1 do
        let h = s.SharedHandles.[i]
        h.Active <- false
        h.MountIndex <- -1
    for i = 0 to s.DeviceHandles.Length - 1 do
        let h = s.DeviceHandles.[i]
        h.Active <- false
        h.MountIndex <- -1
    for i = 0 to s.FileHandles.Length - 1 do
        let h = s.FileHandles.[i]
        h.Active <- false
        h.MountIndex <- -1
        h.Cursor <- 0L

/// Deterministically retire a single session, closing its NtObjects handles,
/// clearing all mounted capability/file handles, and invoking its retire hook.
let retireSession (s: CapSession) (exitStatus: int<status>) : unit =
    if s.Active then
        s.Active <- false
        s.ExitStatus <- exitStatus
        s.Namespace.Active <- false
        let cleanup = s.OnRetire
        s.OnRetire <- None
        clearSessionHandles s
        for i = 0 to s.Namespace.SharedMounts.Length - 1 do
            s.Namespace.SharedMounts.[i].Active <- false
            s.Namespace.SharedMounts.[i].Grant <- None
        for i = 0 to s.Namespace.DeviceMounts.Length - 1 do
            s.Namespace.DeviceMounts.[i].Active <- false
            s.Namespace.DeviceMounts.[i].Grant <- None
        for i = 0 to s.Namespace.FileMounts.Length - 1 do
            s.Namespace.FileMounts.[i].Active <- false
            s.Namespace.FileMounts.[i].Grant <- None
        NtObjects.rundown s.NtSession
        match cleanup with
        | Some f -> f ()
        | None -> ()

// Local named events live strictly inside this session's private NtObjects.Directory.
let createLocalEvent (s: CapSession) (nameAscii: string) (rights: int<access>) (manual: bool) (initial: bool) : HandleResult =
    if not (isSessionActive s) then failHandle invalidHandle
    elif not (isValidLeafName nameAscii) then failHandle statusObjectNameInvalid
    else
        let r = NtObjects.createEvent s.NtSession (utf16LeOfAscii nameAscii) rights manual initial false
        { Status = r.Status; Handle = r.Handle }

let openLocalEvent (s: CapSession) (nameAscii: string) (rights: int<access>) : HandleResult =
    if not (isSessionActive s) then failHandle invalidHandle
    elif not (isValidLeafName nameAscii) then failHandle statusObjectNameInvalid
    else
        let r = NtObjects.openEvent s.NtSession (utf16LeOfAscii nameAscii) rights
        { Status = r.Status; Handle = r.Handle }

let setLocalEvent (s: CapSession) (h: int<handle>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else NtObjects.setEvent s.NtSession h

let resetLocalEvent (s: CapSession) (h: int<handle>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else NtObjects.resetEvent s.NtSession h

let pollLocalEvent (s: CapSession) (h: int<handle>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else NtObjects.pollEvent s.NtSession h

let closeLocalEvent (s: CapSession) (h: int<handle>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else NtObjects.closeHandle s.NtSession h

// Explicit, revocable, monotonically attenuated cross-namespace shared events.
let rec private isSharedGrantLive (grant: SharedEventGrant) : bool =
    grant.Active &&
    not grant.Core.Revoked &&
    grant.CoreGen = grant.Core.Generation &&
    match grant.Parent with
    | None -> true
    | Some p -> isSharedGrantLive p

let createSharedEventGrant (launcher: Launcher) (name: string) (manual: bool) (initial: bool) (maxRights: int<access>) : CapResult<SharedEventGrant> =
    let masked = intersectRights maxRights eventRights
    if not (isValidLeafName name) then CapErr statusObjectNameInvalid
    elif masked = 0<access> then CapErr accessDenied
    else
        let coreGen = nextId launcher
        let core = { Name = name; Manual = manual; Signaled = initial; Revoked = false; Generation = coreGen }
        CapOk { Core = core; MaxRights = masked; CoreGen = coreGen; Active = true; Generation = nextId launcher; Parent = None }

let attenuateSharedEventGrant (launcher: Launcher) (parent: SharedEventGrant) (childRights: int<access>) : CapResult<SharedEventGrant> =
    if not (isSharedGrantLive parent) then CapErr accessDenied
    elif not (allows parent.MaxRights childRights) then CapErr accessDenied
    else
        CapOk {
            Core = parent.Core
            MaxRights = childRights
            CoreGen = parent.CoreGen
            Active = true
            Generation = nextId launcher
            Parent = Some parent
        }

let revokeSharedEventGrant (grant: SharedEventGrant) : unit =
    grant.Active <- false
    grant.Generation <- grant.Generation + 1L

let revokeSharedEventCore (grant: SharedEventGrant) : unit =
    grant.Core.Revoked <- true
    grant.Core.Generation <- grant.Core.Generation + 1L
    grant.Active <- false
    grant.Generation <- grant.Generation + 1L

/// Explicitly mount a shared event grant into one session's private namespace.
/// Sibling sessions cannot see it unless the launcher mounts it into them too.
let mountSharedEvent (s: CapSession) (alias: string) (grant: SharedEventGrant) (rights: int<access>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    elif not (isValidLeafName alias) then statusObjectNameInvalid
    elif not (isSharedGrantLive grant) then accessDenied
    elif not (allows grant.MaxRights rights) then accessDenied
    else
        let mounts = s.Namespace.SharedMounts
        let mutable dup = false
        let mutable free = -1
        for i = 0 to mounts.Length - 1 do
            if mounts.[i].Active then
                if sameAsciiIgnoreCase mounts.[i].Alias alias then dup <- true
            elif free < 0 then
                free <- i
        if dup then nameCollision
        elif free < 0 then noResources
        else
            let m = mounts.[free]
            m.Active <- true
            m.Alias <- alias
            m.Grant <- Some grant
            m.GrantGen <- grant.Generation
            m.Rights <- rights
            m.MountGen <- nextMountGen s.Namespace
            success

let unmountSharedEvent (s: CapSession) (alias: string) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else
        let mounts = s.Namespace.SharedMounts
        let mutable idx = -1
        let mutable i = 0
        while i < mounts.Length && idx < 0 do
            if mounts.[i].Active && sameAsciiIgnoreCase mounts.[i].Alias alias then idx <- i
            i <- i + 1
        if idx < 0 then nameNotFound
        else
            mounts.[idx].Active <- false
            mounts.[idx].Grant <- None
            mounts.[idx].MountGen <- nextMountGen s.Namespace
            success

let openSharedEvent (s: CapSession) (alias: string) (requestedRights: int<access>) : HandleResult =
    if not (isSessionActive s) then failHandle invalidHandle
    elif not (isValidLeafName alias) then failHandle statusObjectNameInvalid
    else
        let mounts = s.Namespace.SharedMounts
        let mutable idx = -1
        let mutable i = 0
        while i < mounts.Length && idx < 0 do
            if mounts.[i].Active && sameAsciiIgnoreCase mounts.[i].Alias alias then idx <- i
            i <- i + 1
        if idx < 0 then failHandle nameNotFound
        else
            let m = mounts.[idx]
            match m.Grant with
            | None -> failHandle accessDenied
            | Some grant ->
                if not (isSharedGrantLive grant) || grant.Generation <> m.GrantGen then failHandle accessDenied
                elif not (allows m.Rights requestedRights) then failHandle accessDenied
                else
                    let mutable slot = -1
                    let mutable j = 0
                    while j < s.SharedHandles.Length && slot < 0 do
                        if not s.SharedHandles.[j].Active then slot <- j
                        j <- j + 1
                    if slot < 0 then failHandle noResources
                    else
                        let gen = s.NextSharedGen
                        s.NextSharedGen <- nextSlotGen gen
                        let h = s.SharedHandles.[slot]
                        h.Active <- true
                        h.HandleGen <- gen
                        h.MountIndex <- idx
                        h.MountGen <- m.MountGen
                        h.GrantGen <- grant.Generation
                        h.Rights <- requestedRights
                        { Status = success; Handle = encodeToken sharedHandleBase slot gen }

let private resolveSharedHandle (s: CapSession) (token: int<handle>) (required: int<access>) : CapResult<SharedEventGrant> =
    if not (isSessionActive s) then CapErr invalidHandle
    else
        let struct (slot, gen) = decodeToken sharedHandleBase s.SharedHandles.Length token
        if slot < 0 then CapErr invalidHandle
        else
            let h = s.SharedHandles.[slot]
            if not h.Active || h.HandleGen <> gen then CapErr invalidHandle
            else
                let m = s.Namespace.SharedMounts.[h.MountIndex]
                if not m.Active || m.MountGen <> h.MountGen then CapErr accessDenied
                else
                    match m.Grant with
                    | None -> CapErr accessDenied
                    | Some grant ->
                        if not (isSharedGrantLive grant) || grant.Generation <> h.GrantGen then CapErr accessDenied
                        elif not (allows h.Rights required) then CapErr accessDenied
                        else CapOk grant

let setSharedEvent (s: CapSession) (token: int<handle>) : int<status> =
    match resolveSharedHandle s token modify with
    | CapErr e -> e
    | CapOk grant ->
        grant.Core.Signaled <- true
        success

let resetSharedEvent (s: CapSession) (token: int<handle>) : int<status> =
    match resolveSharedHandle s token modify with
    | CapErr e -> e
    | CapOk grant ->
        grant.Core.Signaled <- false
        success

let pollSharedEvent (s: CapSession) (token: int<handle>) : int<status> =
    match resolveSharedHandle s token synchronize with
    | CapErr e -> e
    | CapOk grant ->
        if not grant.Core.Signaled then timeout
        else
            if not grant.Core.Manual then grant.Core.Signaled <- false
            success

let closeSharedEvent (s: CapSession) (token: int<handle>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else
        let struct (slot, gen) = decodeToken sharedHandleBase s.SharedHandles.Length token
        if slot < 0 then invalidHandle
        else
            let h = s.SharedHandles.[slot]
            if not h.Active || h.HandleGen <> gen then invalidHandle
            else
                h.Active <- false
                h.MountIndex <- -1
                success

// ----------------------------------------------------------------------------
// 2. NT Job Objects backed by UserProcess.Domain
// ----------------------------------------------------------------------------

let rec private isJobChainLive (job: JobObject) : bool =
    job.Active &&
    match job.Parent with
    | None -> true
    | Some p -> isJobChainLive p

let private makeDomainRights (jobRights: int<access>) : UserProcess.DomainRights =
    let canAssign = allows jobRights rightAssign
    { CanDerive = canAssign
      CanSpawn = canAssign
      CanHandover = false }

let private jobCreateInternal
    (launcher: Launcher)
    (parentDomain: UserProcess.Domain)
    (parentJob: JobObject option)
    (memPages: int)
    (maxSessions: int)
    (maxThreads: int)
    (rights: int<access>)
    : CapResult<JobObject> =
    let masked = intersectRights rights rightAllJob
    if memPages < 0 || maxSessions < 0 || maxThreads < 0 then CapErr invalidParameter
    elif masked = 0<access> then CapErr accessDenied
    else
        let dRights = makeDomainRights masked
        match UserProcess.deriveWithThreads parentDomain memPages maxSessions maxThreads dRights with
        | Error UserProcess.Revoked -> CapErr invalidHandle
        | Error UserProcess.Denied -> CapErr accessDenied
        | Error UserProcess.BudgetExceeded
        | Error UserProcess.ProcessLimitExceeded -> CapErr statusQuotaExceeded
        | Error _ -> CapErr noResources
        | Ok dom ->
            let job = {
                JobId = nextId launcher
                Domain = dom
                Rights = masked
                Parent = parentJob
                Children = Array.create maxJobChildren None
                Assigned = Array.create maxJobSessions None
                ChildCount = 0
                AssignedCount = 0
                DirectPages = 0
                DirectThreads = 0
                ExitStatus = success
                Active = true
                Generation = nextId launcher
            }
            CapOk job

/// Create a top-level NT Job Object whose budget is strictly carved from
/// the caller-supplied UserProcess.Domain.
let createJob
    (launcher: Launcher)
    (parentDomain: UserProcess.Domain)
    (memPages: int)
    (maxSessions: int)
    (maxThreads: int)
    (rights: int<access>)
    : CapResult<JobObject> =
    jobCreateInternal launcher parentDomain None memPages maxSessions maxThreads rights

/// Create a nested child NT Job Object with strictly monotonic budget and
/// rights attenuation derived directly from parentJob.Domain.
let createNestedJob
    (launcher: Launcher)
    (parentJob: JobObject)
    (memPages: int)
    (maxSessions: int)
    (maxThreads: int)
    (childRights: int<access>)
    : CapResult<JobObject> =
    if not (isJobChainLive parentJob) then CapErr invalidHandle
    elif not (allows parentJob.Rights childRights) then CapErr accessDenied
    elif parentJob.ChildCount >= parentJob.Children.Length then CapErr noResources
    else
        let mutable free = -1
        for i = 0 to parentJob.Children.Length - 1 do
            if free < 0 && parentJob.Children.[i].IsNone then free <- i
        if free < 0 then CapErr noResources
        else
            match jobCreateInternal launcher parentJob.Domain (Some parentJob) memPages maxSessions maxThreads childRights with
            | CapErr e -> CapErr e
            | CapOk child ->
                parentJob.Children.[free] <- Some child
                parentJob.ChildCount <- parentJob.ChildCount + 1
                CapOk child

let jobDomain (job: JobObject) : UserProcess.Domain = job.Domain
let isJobLive (job: JobObject) : bool = isJobChainLive job && job.Domain.Active

/// Assign an isolated NT session to a Job Object, reserving explicit page and
/// thread budgets within the job's UserProcess.Domain limits.
let assignToJob (job: JobObject) (session: CapSession) (reservePages: int) (reserveThreads: int) : int<status> =
    if not (isJobChainLive job) then statusProcessIsTerminating
    elif not (isSessionActive session) then invalidHandle
    elif not (allows job.Rights rightAssign) then accessDenied
    elif reservePages < 0 || reserveThreads < 0 then invalidParameter
    elif session.AssignedJobId <> 0L then accessDenied
    elif job.AssignedCount >= job.Assigned.Length then noResources
    else
        let availPages = job.Domain.MemBudgetPages - job.Domain.UsedPages - job.DirectPages
        let availSessions = job.Domain.MaxProcesses - job.Domain.UsedProcesses - job.AssignedCount
        let availThreads = job.Domain.MaxThreads - job.Domain.UsedThreads - job.DirectThreads
        if reservePages > availPages || availSessions < 1 || reserveThreads > availThreads then
            statusQuotaExceeded
        else
            let mutable free = -1
            for i = 0 to job.Assigned.Length - 1 do
                if free < 0 && job.Assigned.[i].IsNone then free <- i
            if free < 0 then noResources
            else
                job.Assigned.[free] <- Some session
                job.AssignedCount <- job.AssignedCount + 1
                job.DirectPages <- job.DirectPages + reservePages
                job.DirectThreads <- job.DirectThreads + reserveThreads
                session.AssignedJobId <- job.JobId
                session.ReservedPages <- reservePages
                session.ReservedThreads <- reserveThreads
                success

let rec private terminateJobCascade (job: JobObject) (exitStatus: int<status>) : unit =
    if job.Active then
        job.Active <- false
        job.ExitStatus <- exitStatus
        job.Generation <- job.Generation + 1L
        // 1. Recursively terminate all nested child jobs first.
        for i = 0 to job.Children.Length - 1 do
            match job.Children.[i] with
            | Some child ->
                job.Children.[i] <- None
                terminateJobCascade child exitStatus
            | None -> ()
        job.ChildCount <- 0
        // 2. Retire every assigned NT session and release all its handles.
        for i = 0 to job.Assigned.Length - 1 do
            match job.Assigned.[i] with
            | Some sess ->
                job.Assigned.[i] <- None
                sess.AssignedJobId <- 0L
                sess.ReservedPages <- 0
                sess.ReservedThreads <- 0
                retireSession sess exitStatus
            | None -> ()
        job.AssignedCount <- 0
        job.DirectPages <- 0
        job.DirectThreads <- 0
        // 3. Atomically revoke the backing UserProcess.Domain so all carved
        //    budgets return to the parent domain and any user processes are reaped.
        UserProcess.revokeDomain job.Domain

/// Atomically terminate a Job Object, cascading to every nested child job and
/// every assigned session, and returning all reserved UserProcess.Domain budgets.
let terminateJob (job: JobObject) (exitStatus: int<status>) : int<status> =
    if not (allows job.Rights rightTerminate) then accessDenied
    elif not job.Active then success // Idempotent like UserProcess.revokeDomain / kill.
    else
        let parentOpt = job.Parent
        terminateJobCascade job exitStatus
        match parentOpt with
        | Some parent ->
            let mutable removed = false
            for i = 0 to parent.Children.Length - 1 do
                match parent.Children.[i] with
                | Some c when c.JobId = job.JobId ->
                    parent.Children.[i] <- None
                    removed <- true
                | _ -> ()
            if removed && parent.ChildCount > 0 then
                parent.ChildCount <- parent.ChildCount - 1
        | None -> ()
        success

let queryJobInfo (job: JobObject) : JobInfo option =
    if not (allows job.Rights rightQuery) then None
    else
        Some {
            JobId = job.JobId
            Active = isJobLive job
            Generation = job.Generation
            ExitStatus = job.ExitStatus
            MemBudgetPages = job.Domain.MemBudgetPages
            UsedPages = job.Domain.UsedPages + job.DirectPages
            MaxSessions = job.Domain.MaxProcesses
            ActiveSessions = job.Domain.UsedProcesses + job.AssignedCount
            MaxThreads = job.Domain.MaxThreads
            UsedThreads = job.Domain.UsedThreads + job.DirectThreads
            ChildJobs = job.ChildCount
            Rights = job.Rights
        }

// ----------------------------------------------------------------------------
// 3. Virtual NT Capability Device (\Device\RbtCap\<name>)
// ----------------------------------------------------------------------------

let private capDevicePrefix = @"\Device\RbtCap\"

/// Parse and strictly validate a virtual capability device path.
/// Only exact "\Device\RbtCap\<leaf>" paths are accepted.
let parseCapDevicePath (rawPath: string) : CapResult<string> =
    if not (startsWithAsciiIgnoreCase rawPath capDevicePrefix) then
        CapErr statusObjectNameInvalid
    else
        let leaf = rawPath.Substring(capDevicePrefix.Length)
        if isValidLeafName leaf then CapOk leaf
        else CapErr statusObjectNameInvalid

let rec private isDeviceGrantLive (grant: DeviceGrant) : bool =
    grant.Active &&
    match grant.Parent with
    | None -> true
    | Some p -> isDeviceGrantLive p

let private ioctlAllowed (allowed: int[]) (code: int) : bool =
    if allowed.Length = 0 then true
    else
        let mutable ok = false
        let mutable i = 0
        while not ok && i < allowed.Length do
            if allowed.[i] = code then ok <- true
            i <- i + 1
        ok

let createDeviceGrant
    (launcher: Launcher)
    (name: string)
    (iface: string)
    (maxRights: int<access>)
    (allowedIoctls: int[])
    (handler: CapServiceHandler)
    : CapResult<DeviceGrant> =
    let masked = intersectRights maxRights rightAllDevice
    if not (isValidLeafName name) then CapErr statusObjectNameInvalid
    elif masked = 0<access> then CapErr accessDenied
    else
        let copyIoctls = Array.copy allowedIoctls
        CapOk {
            Name = name
            Interface = iface
            MaxRights = masked
            AllowedIoctls = copyIoctls
            Handler = handler
            Active = true
            Generation = nextId launcher
            Parent = None
        }

let attenuateDeviceGrant (launcher: Launcher) (parent: DeviceGrant) (childRights: int<access>) (allowedIoctls: int[]) : CapResult<DeviceGrant> =
    if not (isDeviceGrantLive parent) then CapErr accessDenied
    elif not (allows parent.MaxRights childRights) then CapErr accessDenied
    else
        // Every child IOCTL must already be permitted by parent.
        let mutable valid = true
        for i = 0 to allowedIoctls.Length - 1 do
            if not (ioctlAllowed parent.AllowedIoctls allowedIoctls.[i]) then
                valid <- false
        if not valid then CapErr accessDenied
        else
            let nextIoctls = if allowedIoctls.Length = 0 then Array.copy parent.AllowedIoctls else Array.copy allowedIoctls
            CapOk {
                Name = parent.Name
                Interface = parent.Interface
                MaxRights = childRights
                AllowedIoctls = nextIoctls
                Handler = parent.Handler
                Active = true
                Generation = nextId launcher
                Parent = Some parent
            }

let revokeDeviceGrant (grant: DeviceGrant) : unit =
    grant.Active <- false
    grant.Generation <- grant.Generation + 1L

let mountDevice (s: CapSession) (grant: DeviceGrant) (rights: int<access>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    elif not (isDeviceGrantLive grant) then accessDenied
    elif not (allows grant.MaxRights rights) then accessDenied
    else
        let mounts = s.Namespace.DeviceMounts
        let mutable dup = false
        let mutable free = -1
        for i = 0 to mounts.Length - 1 do
            if mounts.[i].Active then
                if sameAsciiIgnoreCase mounts.[i].Name grant.Name then dup <- true
            elif free < 0 then
                free <- i
        if dup then nameCollision
        elif free < 0 then noResources
        else
            let m = mounts.[free]
            m.Active <- true
            m.Name <- grant.Name
            m.Grant <- Some grant
            m.GrantGen <- grant.Generation
            m.Rights <- rights
            m.MountGen <- nextMountGen s.Namespace
            success

let unmountDevice (s: CapSession) (name: string) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else
        let mounts = s.Namespace.DeviceMounts
        let mutable idx = -1
        let mutable i = 0
        while i < mounts.Length && idx < 0 do
            if mounts.[i].Active && sameAsciiIgnoreCase mounts.[i].Name name then idx <- i
            i <- i + 1
        if idx < 0 then nameNotFound
        else
            mounts.[idx].Active <- false
            mounts.[idx].Grant <- None
            mounts.[idx].MountGen <- nextMountGen s.Namespace
            success

/// Open a virtual NT capability device (\Device\RbtCap\<name>).
/// Deny-by-default: ungranted or revoked devices return STATUS_ACCESS_DENIED.
let openDevice (s: CapSession) (rawPath: string) (requestedRights: int<access>) : HandleResult =
    if not (isSessionActive s) then failHandle invalidHandle
    else
        match parseCapDevicePath rawPath with
        | CapErr e -> failHandle e
        | CapOk leaf ->
            let mounts = s.Namespace.DeviceMounts
            let mutable idx = -1
            let mutable i = 0
            while i < mounts.Length && idx < 0 do
                if mounts.[i].Active && sameAsciiIgnoreCase mounts.[i].Name leaf then idx <- i
                i <- i + 1
            if idx < 0 then failHandle accessDenied
            else
                let m = mounts.[idx]
                match m.Grant with
                | None -> failHandle accessDenied
                | Some grant ->
                    if not (isDeviceGrantLive grant) || grant.Generation <> m.GrantGen then failHandle accessDenied
                    elif not (allows m.Rights requestedRights) then failHandle accessDenied
                    else
                        let mutable slot = -1
                        let mutable j = 0
                        while j < s.DeviceHandles.Length && slot < 0 do
                            if not s.DeviceHandles.[j].Active then slot <- j
                            j <- j + 1
                        if slot < 0 then failHandle noResources
                        else
                            let gen = s.NextDeviceGen
                            s.NextDeviceGen <- nextSlotGen gen
                            let h = s.DeviceHandles.[slot]
                            h.Active <- true
                            h.HandleGen <- gen
                            h.MountIndex <- idx
                            h.MountGen <- m.MountGen
                            h.GrantGen <- grant.Generation
                            h.Rights <- requestedRights
                            { Status = success; Handle = encodeToken deviceHandleBase slot gen }

/// Dispatch an NT DeviceIoControl request to the granted CapRpc-style handler.
let ioControl (s: CapSession) (token: int<handle>) (ioctlCode: int) (input: byte[]) : IoResult =
    if not (isSessionActive s) then failIo invalidHandle
    elif input.Length > maxCapPayloadBytes then failIo statusBufferTooSmall
    else
        let struct (slot, gen) = decodeToken deviceHandleBase s.DeviceHandles.Length token
        if slot < 0 then failIo invalidHandle
        else
            let h = s.DeviceHandles.[slot]
            if not h.Active || h.HandleGen <> gen then failIo invalidHandle
            else
                let m = s.Namespace.DeviceMounts.[h.MountIndex]
                if not m.Active || m.MountGen <> h.MountGen then failIo accessDenied
                else
                    match m.Grant with
                    | None -> failIo accessDenied
                    | Some grant ->
                        if not (isDeviceGrantLive grant) || grant.Generation <> h.GrantGen then failIo accessDenied
                        elif not (allows h.Rights rightIoctl) then failIo accessDenied
                        elif not (ioctlAllowed grant.AllowedIoctls ioctlCode) then failIo accessDenied
                        else
                            match grant.Handler ioctlCode input with
                            | CapOk data -> { Status = success; Data = data }
                            | CapErr e -> failIo e

let closeDevice (s: CapSession) (token: int<handle>) : int<status> =
    if not (isSessionActive s) then invalidHandle
    else
        let struct (slot, gen) = decodeToken deviceHandleBase s.DeviceHandles.Length token
        if slot < 0 then invalidHandle
        else
            let h = s.DeviceHandles.[slot]
            if not h.Active || h.HandleGen <> gen then invalidHandle
            else
                h.Active <- false
                h.MountIndex <- -1
                success

// Pure, capability-isolated sample service handlers (no globals):
//   op 0 -> interface descriptor string (CapRpc describe convention)
//   op 1 -> list entries
//   op 2 -> read/query entry
//   op 3 -> update (clipboard only)
let fontsService (entries: string[]) : CapServiceHandler =
    let joined =
        if entries.Length = 0 then ""
        else
            let mutable acc = entries.[0]
            for i = 1 to entries.Length - 1 do
                acc <- acc + "|" + entries.[i]
            acc
    fun op _payload ->
        match op with
        | 0 -> CapOk (asciiToBytes "Fonts/1")
        | 1 -> CapOk (asciiToBytes joined)
        | 2 ->
            if entries.Length > 0 then CapOk (asciiToBytes entries.[0])
            else CapErr statusNotFound
        | _ -> CapErr statusInvalidDeviceRequest

let packagesService (names: string[]) : CapServiceHandler =
    let joined =
        if names.Length = 0 then ""
        else
            let mutable acc = names.[0]
            for i = 1 to names.Length - 1 do
                acc <- acc + "\n" + names.[i]
            acc
    fun op payload ->
        match op with
        | 0 -> CapOk (asciiToBytes "Packages/1")
        | 1 -> CapOk (asciiToBytes joined)
        | 2 ->
            let key = bytesToAscii payload
            let mutable found = false
            for i = 0 to names.Length - 1 do
                if sameAsciiIgnoreCase names.[i] key then found <- true
            if found then CapOk (asciiToBytes ("ok:" + key))
            else CapErr statusNotFound
        | _ -> CapErr statusInvalidDeviceRequest

type ClipboardState = private { mutable Content: byte[] }

let createClipboardState () : ClipboardState =
    { Content = [||] }

let clipboardService (state: ClipboardState) : CapServiceHandler =
    fun op payload ->
        match op with
        | 0 -> CapOk (asciiToBytes "Clipboard/1")
        | 1 -> CapOk (Array.copy state.Content)
        | 2 ->
            if payload.Length > maxCapPayloadBytes then CapErr statusBufferTooSmall
            else
                state.Content <- Array.copy payload
                CapOk [| 1uy |]
        | _ -> CapErr statusInvalidDeviceRequest

// ----------------------------------------------------------------------------
// 4. Powerbox VfsScope Single-File Grant Injection
// ----------------------------------------------------------------------------

let private normalizePowerboxAlias (alias: string) : CapResult<string> =
    match NtVfsBridge.normalizeNtPath alias with
    | VfsScope.Err _ -> CapErr statusObjectNameInvalid
    | VfsScope.Ok "" -> CapErr statusObjectNameInvalid
    | VfsScope.Ok p -> CapOk p

let rec private isFileGrantLive (grant: FileGrant) : bool =
    grant.Active &&
    VfsScope.isLive grant.Backing &&
    match grant.Parent with
    | None -> true
    | Some p -> isFileGrantLive p

let revokeFileGrant (grant: FileGrant) : unit =
    grant.Active <- false
    grant.Generation <- grant.Generation + 1L

let private injectSingleFileGrant
    (launcher: Launcher)
    (session: CapSession)
    (backing: VfsScope.Grant)
    (rawChosenPath: string)
    (rawNtAlias: string)
    (writable: bool)
    (requireExists: bool)
    : CapResult<FileGrant> =
    if not (isSessionActive session) then CapErr invalidHandle
    elif not (VfsScope.isLive backing) then CapErr accessDenied
    elif writable && VfsScope.grantRights backing <> VfsScope.ReadWrite then CapErr accessDenied
    else
        match NtVfsBridge.normalizeNtPath rawChosenPath with
        | VfsScope.Err _ -> CapErr statusObjectNameInvalid
        | VfsScope.Ok "" -> CapErr statusObjectNameInvalid
        | VfsScope.Ok chosenPath ->
            match normalizePowerboxAlias rawNtAlias with
            | CapErr e -> CapErr e
            | CapOk alias ->
                let statOk =
                    match VfsScope.stat backing chosenPath with
                    | VfsScope.Ok s when s.Kind = VfsScope.File -> CapOk ()
                    | VfsScope.Ok _ -> CapErr accessDenied // Never inject a directory as a single-file Powerbox grant.
                    | VfsScope.Err VfsScope.NotFound ->
                        if requireExists then CapErr nameNotFound else CapOk ()
                    | VfsScope.Err VfsScope.Revoked -> CapErr accessDenied
                    | VfsScope.Err _ -> CapErr accessDenied
                match statOk with
                | CapErr e -> CapErr e
                | CapOk () ->
                    let mounts = session.Namespace.FileMounts
                    let mutable dup = false
                    let mutable free = -1
                    for i = 0 to mounts.Length - 1 do
                        if mounts.[i].Active then
                            if sameAsciiIgnoreCase mounts.[i].NtAlias alias then dup <- true
                        elif free < 0 then
                            free <- i
                    if dup then CapErr nameCollision
                    elif free < 0 then CapErr noResources
                    else
                        let rights = if writable then (int rightRead ||| int rightWrite) * 1<access> else rightRead
                        let grant = {
                            Backing = backing
                            CanonicalPath = chosenPath
                            Writable = writable
                            Active = true
                            Generation = nextId launcher
                            Parent = None
                        }
                        let m = mounts.[free]
                        m.Active <- true
                        m.NtAlias <- alias
                        m.Grant <- Some grant
                        m.GrantGen <- grant.Generation
                        m.Rights <- rights
                        m.MountGen <- nextMountGen session.Namespace
                        CapOk grant

/// Model trusted GetOpenFileName: inject ONLY the chosen existing file into
/// session's private NT namespace (read-only or read-write, revocable).
let powerboxOpenFile
    (launcher: Launcher)
    (session: CapSession)
    (backing: VfsScope.Grant)
    (chosenPath: string)
    (ntAlias: string)
    (writable: bool)
    : CapResult<FileGrant> =
    injectSingleFileGrant launcher session backing chosenPath ntAlias writable true

/// Model trusted GetSaveFileName: inject ONLY the chosen target file path
/// (may not exist yet) as a writable revocable Powerbox grant.
let powerboxSaveFile
    (launcher: Launcher)
    (session: CapSession)
    (backing: VfsScope.Grant)
    (chosenPath: string)
    (ntAlias: string)
    : CapResult<FileGrant> =
    injectSingleFileGrant launcher session backing chosenPath ntAlias true false

let unmountFile (session: CapSession) (rawNtAlias: string) : int<status> =
    if not (isSessionActive session) then invalidHandle
    else
        match normalizePowerboxAlias rawNtAlias with
        | CapErr e -> e
        | CapOk alias ->
            let mounts = session.Namespace.FileMounts
            let mutable idx = -1
            let mutable i = 0
            while i < mounts.Length && idx < 0 do
                if mounts.[i].Active && sameAsciiIgnoreCase mounts.[i].NtAlias alias then idx <- i
                i <- i + 1
            if idx < 0 then nameNotFound
            else
                mounts.[idx].Active <- false
                mounts.[idx].Grant <- None
                mounts.[idx].MountGen <- nextMountGen session.Namespace
                success

let private modeRequiredRights (mode: NtVfsBridge.NtOpenMode) : int<access> =
    match mode with
    | NtVfsBridge.OpenRead -> rightRead
    | NtVfsBridge.OpenWriteTruncate -> rightWrite
    | NtVfsBridge.OpenReadWrite -> (int rightRead ||| int rightWrite) * 1<access>

/// Open a file strictly from the session's explicitly injected Powerbox mounts.
/// Ambient C:\, UNC, parent dirs, and sibling files are always denied.
let openMountedFile (session: CapSession) (rawNtAlias: string) (mode: NtVfsBridge.NtOpenMode) : HandleResult =
    if not (isSessionActive session) then failHandle invalidHandle
    else
        match normalizePowerboxAlias rawNtAlias with
        | CapErr _ -> failHandle accessDenied
        | CapOk alias ->
            let mounts = session.Namespace.FileMounts
            let mutable idx = -1
            let mutable i = 0
            while i < mounts.Length && idx < 0 do
                if mounts.[i].Active && sameAsciiIgnoreCase mounts.[i].NtAlias alias then idx <- i
                i <- i + 1
            if idx < 0 then failHandle accessDenied
            else
                let m = mounts.[idx]
                match m.Grant with
                | None -> failHandle accessDenied
                | Some grant ->
                    let req = modeRequiredRights mode
                    if not (isFileGrantLive grant) || grant.Generation <> m.GrantGen then failHandle accessDenied
                    elif not (allows m.Rights req) then failHandle accessDenied
                    elif (mode <> NtVfsBridge.OpenRead) && not grant.Writable then failHandle accessDenied
                    else
                        let mutable slot = -1
                        let mutable j = 0
                        while j < session.FileHandles.Length && slot < 0 do
                            if not session.FileHandles.[j].Active then slot <- j
                            j <- j + 1
                        if slot < 0 then failHandle noResources
                        else
                            let initOk =
                                match mode with
                                | NtVfsBridge.OpenWriteTruncate ->
                                    match VfsScope.write grant.Backing grant.CanonicalPath [||] with
                                    | VfsScope.Ok () -> true
                                    | VfsScope.Err _ -> false
                                | _ -> true
                            if not initOk then failHandle accessDenied
                            else
                                let gen = session.NextFileGen
                                session.NextFileGen <- nextSlotGen gen
                                let h = session.FileHandles.[slot]
                                h.Active <- true
                                h.HandleGen <- gen
                                h.MountIndex <- idx
                                h.MountGen <- m.MountGen
                                h.GrantGen <- grant.Generation
                                h.Mode <- mode
                                h.Cursor <- 0L
                                { Status = success; Handle = encodeToken fileHandleBase slot gen }

let private resolveFileHandle (session: CapSession) (token: int<handle>) (required: int<access>) : CapResult<FileHandleSlot * FileGrant> =
    if not (isSessionActive session) then CapErr invalidHandle
    else
        let struct (slot, gen) = decodeToken fileHandleBase session.FileHandles.Length token
        if slot < 0 then CapErr invalidHandle
        else
            let h = session.FileHandles.[slot]
            if not h.Active || h.HandleGen <> gen then CapErr invalidHandle
            else
                let m = session.Namespace.FileMounts.[h.MountIndex]
                if not m.Active || m.MountGen <> h.MountGen then CapErr accessDenied
                else
                    match m.Grant with
                    | None -> CapErr accessDenied
                    | Some grant ->
                        if not (isFileGrantLive grant) || grant.Generation <> h.GrantGen then CapErr accessDenied
                        elif not (allows (modeRequiredRights h.Mode) required) then CapErr accessDenied
                        elif (required = rightWrite) && not grant.Writable then CapErr accessDenied
                        else CapOk (h, grant)

let readMountedFile (session: CapSession) (token: int<handle>) (offset: int64) (len: int) : IoResult =
    match resolveFileHandle session token rightRead with
    | CapErr e -> failIo e
    | CapOk (_, grant) ->
        if offset < 0L || len < 0 then failIo invalidParameter
        else
            match VfsScope.read grant.Backing grant.CanonicalPath with
            | VfsScope.Err VfsScope.NotFound -> failIo nameNotFound
            | VfsScope.Err _ -> failIo accessDenied
            | VfsScope.Ok data ->
                if offset > int64 data.Length then failIo invalidParameter
                else
                    let avail = min len (data.Length - int offset)
                    if avail <= 0 then { Status = success; Data = [||] }
                    else
                        let out = Array.zeroCreate<byte> avail
                        copyBytes data (int offset) out 0 avail
                        { Status = success; Data = out }

let writeMountedFile (session: CapSession) (token: int<handle>) (offset: int64) (data: byte[]) : WriteResult =
    match resolveFileHandle session token rightWrite with
    | CapErr e -> failWrite e
    | CapOk (_, grant) ->
        if offset < 0L || data.Length > maxCapPayloadBytes || offset > int64 maxCapPayloadBytes - int64 data.Length then
            failWrite invalidParameter
        else
            let existing =
                match VfsScope.read grant.Backing grant.CanonicalPath with
                | VfsScope.Ok bytes -> bytes
                | VfsScope.Err VfsScope.NotFound -> [||]
                | VfsScope.Err _ -> [||]
            let endPos = int offset + data.Length
            let newLen = if endPos > existing.Length then endPos else existing.Length
            let next = Array.zeroCreate<byte> newLen
            if existing.Length > 0 then
                copyBytes existing 0 next 0 existing.Length
            if data.Length > 0 then
                copyBytes data 0 next (int offset) data.Length
            match VfsScope.write grant.Backing grant.CanonicalPath next with
            | VfsScope.Ok () -> { Status = success; BytesWritten = data.Length }
            | VfsScope.Err VfsScope.QuotaExceeded
            | VfsScope.Err VfsScope.EntryLimitExceeded -> failWrite statusQuotaExceeded
            | VfsScope.Err _ -> failWrite accessDenied

let closeMountedFile (session: CapSession) (token: int<handle>) : int<status> =
    if not (isSessionActive session) then invalidHandle
    else
        let struct (slot, gen) = decodeToken fileHandleBase session.FileHandles.Length token
        if slot < 0 then invalidHandle
        else
            let h = session.FileHandles.[slot]
            if not h.Active || h.HandleGen <> gen then invalidHandle
            else
                h.Active <- false
                h.MountIndex <- -1
                h.Cursor <- 0L
                success

// ----------------------------------------------------------------------------
// Deterministic KVM / Host boot probe
// ----------------------------------------------------------------------------

let private emitLine (msg: string) : unit =
#if HOST_TEST
    printfn "%s" msg
#else
    putS msg
    nl ()
#endif

// Minimal in-memory VfsScope backing store used strictly inside bootProbe.
type private ProbeEntry = {
    mutable Active: bool
    mutable Path: string
    mutable IsDir: bool
    mutable Data: byte[]
}

let private makeProbeBackingStore () : VfsScope.BackingStore =
    let entries = Array.init 16 (fun _ -> { Active = false; Path = ""; IsDir = false; Data = [||] })
    let join (segs: string[]) =
        if segs.Length = 0 then ""
        else
            let mutable s = segs.[0]
            for i = 1 to segs.Length - 1 do s <- s + "/" + segs.[i]
            s
    let find p =
        let mutable idx = -1
        let mutable i = 0
        while i < entries.Length && idx < 0 do
            if entries.[i].Active && entries.[i].Path = p then idx <- i
            i <- i + 1
        idx
    let containsSlash (s: string) : bool =
        let mutable found = false
        let mutable i = 0
        while not found && i < s.Length do
            if s.[i] = '/' then found <- true
            i <- i + 1
        found
    let isImmediateChild (dir: string) (p: string) : bool =
        if dir = "" then
            p.Length > 0 && not (containsSlash p)
        elif p.Length > dir.Length + 1 && p.Substring(0, dir.Length) = dir && p.[dir.Length] = '/' then
            let rest = p.Substring(dir.Length + 1)
            rest.Length > 0 && not (containsSlash rest)
        else false
    {
        Stat = fun segs ->
            let p = join segs
            if p = "" then VfsScope.Ok ({ Kind = VfsScope.Dir; Size = 0L } : VfsScope.Stat)
            else
                let idx = find p
                if idx < 0 then VfsScope.Err VfsScope.NotFound
                else
                    let e = entries.[idx]
                    VfsScope.Ok ({ Kind = (if e.IsDir then VfsScope.Dir else VfsScope.File); Size = int64 e.Data.Length } : VfsScope.Stat)
        List = fun segs ->
            let dir = join segs
            let mutable count = 0
            for i = 0 to entries.Length - 1 do
                if entries.[i].Active && isImmediateChild dir entries.[i].Path then count <- count + 1
            let out = Array.zeroCreate<VfsScope.DirEntry> count
            let mutable k = 0
            for i = 0 to entries.Length - 1 do
                if entries.[i].Active && isImmediateChild dir entries.[i].Path then
                    let e = entries.[i]
                    let name = if dir = "" then e.Path else e.Path.Substring(dir.Length + 1)
                    out.[k] <- ({ Name = name; Kind = (if e.IsDir then VfsScope.Dir else VfsScope.File); Size = int64 e.Data.Length } : VfsScope.DirEntry)
                    k <- k + 1
            VfsScope.Ok out
        ReadFile = fun segs ->
            let idx = find (join segs)
            if idx < 0 then VfsScope.Err VfsScope.NotFound
            elif entries.[idx].IsDir then VfsScope.Err VfsScope.IsDirectory
            else VfsScope.Ok (Array.copy entries.[idx].Data)
        WriteFile = fun segs data ->
            let p = join segs
            let idx = find p
            if idx >= 0 then
                if entries.[idx].IsDir then VfsScope.Err VfsScope.IsDirectory
                else
                    entries.[idx].Data <- Array.copy data
                    VfsScope.Ok ()
            else
                let mutable free = -1
                for i = 0 to entries.Length - 1 do
                    if free < 0 && not entries.[i].Active then free <- i
                if free < 0 then VfsScope.Err VfsScope.BackendError
                else
                    entries.[free].Active <- true
                    entries.[free].Path <- p
                    entries.[free].IsDir <- false
                    entries.[free].Data <- Array.copy data
                    VfsScope.Ok ()
        Delete = fun segs ->
            let idx = find (join segs)
            if idx < 0 then VfsScope.Err VfsScope.NotFound
            else
                entries.[idx].Active <- false
                entries.[idx].Path <- ""
                entries.[idx].Data <- [||]
                VfsScope.Ok ()
        Mkdir = fun segs ->
            let p = join segs
            if find p >= 0 then VfsScope.Err VfsScope.AlreadyExists
            else
                let mutable free = -1
                for i = 0 to entries.Length - 1 do
                    if free < 0 && not entries.[i].Active then free <- i
                if free < 0 then VfsScope.Err VfsScope.BackendError
                else
                    entries.[free].Active <- true
                    entries.[free].Path <- p
                    entries.[free].IsDir <- true
                    entries.[free].Data <- [||]
                    VfsScope.Ok ()
    }

/// Deterministic self-test suitable for KVM boot verification.
let bootProbe () : bool =
    let launcher = createLauncher ()
    // 1. Isolated NT namespaces + explicit attenuated sharing.
    let sA = createIsolatedSession launcher eventRights
    let sB = createIsolatedSession launcher eventRights
    let localA = createLocalEvent sA "MutexOrEvt" eventRights true false
    let leakB = openLocalEvent sB "MutexOrEvt" synchronize
    let nsOk =
        namespaceId sA <> namespaceId sB &&
        localA.Status = success &&
        leakB.Status = nameNotFound &&
        (match createSharedEventGrant launcher "SyncBus" true false eventRights with
         | CapErr _ -> false
         | CapOk g ->
             let ro = attenuateSharedEventGrant launcher g synchronize
             match ro with
             | CapErr _ -> false
             | CapOk gRo ->
                 mountSharedEvent sA "SyncBus" g eventRights = success &&
                 mountSharedEvent sB "SyncBus" gRo synchronize = success &&
                 let hA = openSharedEvent sA "SyncBus" eventRights
                 let hB = openSharedEvent sB "SyncBus" synchronize
                 let escB = openSharedEvent sB "SyncBus" modify
                 let signaled =
                     hA.Status = success && hB.Status = success && escB.Status = accessDenied &&
                     setSharedEvent sA hA.Handle = success &&
                     pollSharedEvent sB hB.Handle = success &&
                     setSharedEvent sB hB.Handle = accessDenied
                 revokeSharedEventGrant gRo
                 let revoked = pollSharedEvent sB hB.Handle = accessDenied
                 signaled && revoked)
    retireSession sA success
    retireSession sB success

    // 2. NT Job Objects backed by UserProcess.Domain with cascade teardown & budget conservation.
    let rootDom = UserProcess.createRootWithThreads 32 8 16
    let jobOk =
        match createJob launcher rootDom 20 4 8 rightAllJob with
        | CapErr _ -> false
        | CapOk parentJob ->
            let childJobRights = (int rightQuery ||| int rightAssign ||| int rightTerminate) * 1<access>
            match createNestedJob launcher parentJob 10 2 4 childJobRights with
            | CapErr _ -> false
            | CapOk childJob ->
                let s1 = createIsolatedSession launcher eventRights
                let s2 = createIsolatedSession launcher eventRights
                let a1 = assignToJob parentJob s1 4 2
                let a2 = assignToJob childJob s2 3 1
                let over = createNestedJob launcher childJob 11 1 1 rightAllJob
                let t = terminateJob parentJob statusProcessIsTerminating
                let conserved =
                    a1 = success && a2 = success &&
                    (match over with CapErr e -> e = statusQuotaExceeded | CapOk _ -> false) &&
                    t = success &&
                    not (isJobLive parentJob) && not (isJobLive childJob) &&
                    not (isSessionActive s1) && not (isSessionActive s2) &&
                    rootDom.UsedPages = 0 && rootDom.UsedProcesses = 0 && rootDom.UsedThreads = 0
                conserved

    // 3. Virtual \Device\RbtCap\* deny-by-default & CapRpc-style dispatch.
    let sDev = createIsolatedSession launcher eventRights
    let devOk =
        let denied = openDevice sDev @"\Device\RbtCap\Fonts" rightAllDevice
        let rawDenied = openDevice sDev @"\Device\PhysicalMemory" rightRead
        let devRights = (int rightRead ||| int rightIoctl) * 1<access>
        match createDeviceGrant launcher "Fonts" "Fonts/1" devRights [| 0; 1 |] (fontsService [| "DejaVu Sans"; "Inter" |]) with
        | CapErr _ -> false
        | CapOk fg ->
            mountDevice sDev fg devRights = success &&
            let h = openDevice sDev @"\Device\RbtCap\Fonts" devRights
            let r0 = ioControl sDev h.Handle 0 [||]
            let rDeny = ioControl sDev h.Handle 99 [||]
            revokeDeviceGrant fg
            let rRev = ioControl sDev h.Handle 0 [||]
            denied.Status = accessDenied &&
            rawDenied.Status = statusObjectNameInvalid &&
            h.Status = success &&
            r0.Status = success && bytesToAscii r0.Data = "Fonts/1" &&
            rDeny.Status = accessDenied &&
            rRev.Status = accessDenied
    retireSession sDev success

    // 4. Powerbox VfsScope single-file grant injection & revocation.
    let store = makeProbeBackingStore ()
    let prov = VfsScope.createProvider store
    let pboxOk =
        match VfsScope.issueRootGrant prov 1L "" VfsScope.ReadWrite 4096L 8 with
        | VfsScope.Err _ -> false
        | VfsScope.Ok vfsRoot ->
            VfsScope.write vfsRoot "allowed.txt" (asciiToBytes "hello-powerbox") |> ignore
            VfsScope.write vfsRoot "secret.txt" (asciiToBytes "top-secret") |> ignore
            let sApp = createIsolatedSession launcher eventRights
            let ambientDenied = openMountedFile sApp @"C:\secret.txt" NtVfsBridge.OpenRead
            match powerboxOpenFile launcher sApp vfsRoot "allowed.txt" @"\??\Powerbox\allowed.txt" false with
            | CapErr _ -> false
            | CapOk fg ->
                let h = openMountedFile sApp @"\??\Powerbox\allowed.txt" NtVfsBridge.OpenRead
                let hWr = openMountedFile sApp @"\??\Powerbox\allowed.txt" NtVfsBridge.OpenReadWrite
                let hSib = openMountedFile sApp @"\??\Powerbox\secret.txt" NtVfsBridge.OpenRead
                let rd = readMountedFile sApp h.Handle 0L 64
                revokeFileGrant fg
                let rdRev = readMountedFile sApp h.Handle 0L 64
                retireSession sApp success
                ambientDenied.Status = accessDenied &&
                h.Status = success &&
                hWr.Status = accessDenied &&
                hSib.Status = accessDenied &&
                rd.Status = success && bytesToAscii rd.Data = "hello-powerbox" &&
                rdRev.Status = accessDenied

    let allOk = nsOk && jobOk && devOk && pboxOk
    if allOk then emitLine "[NT-CAP-PROBE] ALL 4 INVARIANTS PASS"
    else
        emitLine "[NT-CAP-PROBE] FAIL"
    allOk
