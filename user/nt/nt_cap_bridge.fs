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
//   4. Per-session Powerbox file mounts. A mount holds one opaque VfsScope
//      Document or SaveTarget, never a provider, grant or path. Writes stage in
//      private drafts and publish atomically on close or replace.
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
let statusCancelled : int<status> = -1073741536<status>            // 0xC0000120
let statusDeviceBusy : int<status> = -2147483631<status>           // 0x80000011
let statusSharingViolation : int<status> = -1073741757<status>     // 0xC0000043
let statusIoDeviceError : int<status> = -1073741435<status>        // 0xC0000185

// Document commit outcomes, each distinct from every other status above.
let statusDocumentChanged : int<status> = -1073741672<status>      // 0xC0000098 FILE_INVALID
let statusDocumentConflict : int<status> = -1073741740<status>     // 0xC0000054 FILE_LOCK_CONFLICT
let statusDocumentUncertain : int<status> = -1073741278<status>    // 0xC0000222 LOST_WRITEBEHIND_DATA
let statusDocumentUnsupported : int<status> = -1073741637<status>  // 0xC00000BB NOT_SUPPORTED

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
// File tokens carry a launcher-wide serial instead of a slot. It never wraps.
let private maxFileSerial = 0xFFFFFF
// Index of the scratch draft, after one draft per file handle slot.
let private scratchDraft = maxOpenFileHandles
let private rightReadWrite : int<access> = 0x0003<access>
let private pickerName = "Picker"
let private ioctlChoose = 0x222018
let private pickerReplyBytes = 128
// normalizeNtPath never yields ':', so opaque keys cannot match a legacy alias.
let private opaqueKeyPrefix = "P:/"
let private scratchSuffix = ".tmp"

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

let private scopeStatus (error: VfsScope.ScopeError) : int<status> =
    match error with
    | VfsScope.NotFound -> nameNotFound
    | VfsScope.AlreadyExists -> nameCollision
    | VfsScope.InvalidPath -> statusObjectNameInvalid
    | VfsScope.InvalidRange -> invalidParameter
    | VfsScope.QuotaExceeded
    | VfsScope.EntryLimitExceeded -> statusQuotaExceeded
    | VfsScope.BackendError -> statusIoDeviceError
    | VfsScope.Changed -> statusDocumentChanged
    | VfsScope.Conflict -> statusDocumentConflict
    | VfsScope.Uncertain -> statusDocumentUncertain
    | VfsScope.Unsupported -> statusDocumentUnsupported
    | _ -> accessDenied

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

type private FileObject =
    | DocumentObject of VfsScope.Document
    | TargetObject of VfsScope.SaveTarget

// One selected file, mounted in one session. It owns every draft staged through
// it, so releasing the grant aborts them all.
type FileGrant = private {
    Id: int64
    Object: FileObject
    Drafts: VfsScope.Draft option[]
    mutable ScratchOpen: bool
    mutable Active: bool
}

// One Picker installation. Unmount and retirement clear Open for good.
type private PickerInstall = {
    Client: Powerbox.Client
    EditOpen: bool
    RunModal: unit -> unit
    mutable Busy: bool
    mutable Open: bool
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
    mutable Key: string
    mutable Grant: FileGrant option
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

// Handles name their grant directly, so a reused mount slot cannot revive one.
type private FileHandleSlot = {
    mutable Active: bool
    mutable Token: int<handle>
    mutable Grant: FileGrant option
    mutable Mode: NtVfsBridge.NtOpenMode
    mutable DraftIndex: int
    mutable Dirty: bool
    mutable Failure: int<status>
}

// Explicit launcher state (no top-level mutable globals anywhere in module).
type Launcher = private {
    mutable NextId: int64
    mutable NextFileSerial: int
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
    Launcher: Launcher
    Namespace: Namespace
    NtSession: NtObjects.Session
    SharedHandles: SharedEventHandleSlot[]
    DeviceHandles: DeviceHandleSlot[]
    FileHandles: FileHandleSlot[]
    mutable NextSharedGen: int
    mutable NextDeviceGen: int
    mutable Picker: PickerInstall option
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

let createLauncher () : Launcher =
    { NextId = 1L; NextFileSerial = 1 }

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
    { Key = ""; Grant = None }

let private emptySharedHandle () : SharedEventHandleSlot =
    { Active = false; HandleGen = 0; MountIndex = -1; MountGen = 0L; GrantGen = 0L; Rights = 0<access> }

let private emptyDeviceHandle () : DeviceHandleSlot =
    { Active = false; HandleGen = 0; MountIndex = -1; MountGen = 0L; GrantGen = 0L; Rights = 0<access> }

let private emptyFileHandle () : FileHandleSlot =
    { Active = false; Token = 0<handle>; Grant = None; Mode = NtVfsBridge.OpenRead
      DraftIndex = 0; Dirty = false; Failure = success }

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
      Launcher = launcher
      Namespace = ns
      NtSession = ntSession
      SharedHandles = Array.init maxOpenSharedHandles (fun _ -> emptySharedHandle ())
      DeviceHandles = Array.init maxOpenDeviceHandles (fun _ -> emptyDeviceHandle ())
      FileHandles = Array.init maxOpenFileHandles (fun _ -> emptyFileHandle ())
      NextSharedGen = 1
      NextDeviceGen = 1
      Picker = None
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

let private closeFileObject (selected: FileObject) : unit =
    match selected with
    | DocumentObject doc -> VfsScope.closeDocument doc
    | TargetObject target -> VfsScope.closeSaveTarget target

/// Permanently end a file grant, aborting everything staged through it.
let private releaseFileGrant (grant: FileGrant) : unit =
    if grant.Active then
        grant.Active <- false
        grant.ScratchOpen <- false
        for i = 0 to grant.Drafts.Length - 1 do
            match grant.Drafts.[i] with
            | Some draft ->
                grant.Drafts.[i] <- None
                VfsScope.abortDraft draft
            | None -> ()
        closeFileObject grant.Object

let private dropFileHandle (h: FileHandleSlot) : unit =
    h.Active <- false
    h.Token <- 0<handle>
    h.Grant <- None
    h.Dirty <- false
    h.Failure <- success

let private closePicker (s: CapSession) : unit =
    match s.Picker with
    | Some picker ->
        s.Picker <- None
        picker.Open <- false
        Powerbox.close picker.Client
    | None -> ()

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
        dropFileHandle s.FileHandles.[i]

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
            match s.Namespace.FileMounts.[i].Grant with
            | Some grant ->
                s.Namespace.FileMounts.[i].Grant <- None
                releaseFileGrant grant
            | None -> ()
        closePicker s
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
            // While a Powerbox picker is installed, it is the only "Picker" mount.
            if sameAsciiIgnoreCase name pickerName then closePicker s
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

/// Mount key of a guest path: an opaque `P:\name`, or a legacy Powerbox alias.
let private fileMountKey (raw: string) : CapResult<string> =
    match NtVfsBridge.normalizeMountedName raw with
    | VfsScope.Ok name -> CapOk (opaqueKeyPrefix + name)
    | VfsScope.Err _ -> normalizePowerboxAlias raw

let revokeFileGrant (grant: FileGrant) : unit = releaseFileGrant grant

let private isMountLive (m: FileMount) : bool =
    match m.Grant with
    | Some grant -> grant.Active
    | None -> false

/// Equal names, or one is the other's scratch name.
let private keysOverlap (a: string) (b: string) : bool =
    sameAsciiIgnoreCase a b ||
    sameAsciiIgnoreCase (a + scratchSuffix) b ||
    sameAsciiIgnoreCase a (b + scratchSuffix)

/// Free mount slot for a new key. Slots of released grants are reusable.
let private fileMountSlot (session: CapSession) (key: string) : CapResult<int> =
    let mounts = session.Namespace.FileMounts
    let mutable overlap = false
    let mutable free = -1
    for i = 0 to mounts.Length - 1 do
        if isMountLive mounts.[i] then
            if keysOverlap mounts.[i].Key key then overlap <- true
        elif free < 0 then
            free <- i
    if overlap then CapErr nameCollision
    elif free < 0 then CapErr noResources
    else CapOk free

/// Mount a selected object, taking ownership: it is closed on every failure.
let private mountFileObject (session: CapSession) (key: string) (selected: FileObject) : CapResult<FileGrant> =
    let slot = if isSessionActive session then fileMountSlot session key else CapErr invalidHandle
    match slot with
    | CapErr e ->
        closeFileObject selected
        CapErr e
    | CapOk i ->
        let grant : FileGrant =
            { Id = nextId session.Launcher
              Object = selected
              Drafts = Array.create (maxOpenFileHandles + 1) None
              ScratchOpen = false
              Active = true }
        let m = session.Namespace.FileMounts.[i]
        m.Key <- key
        m.Grant <- Some grant
        CapOk grant

/// Resolve a launcher-chosen path once. Only the opened object is kept.
let private injectFileObject
    (session: CapSession)
    (backing: VfsScope.Grant)
    (rawChosenPath: string)
    (rawNtAlias: string)
    (writable: bool)
    (openObject: string -> VfsScope.ScopeResult<FileObject>)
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
            | CapOk key ->
                match fileMountSlot session key with
                | CapErr e -> CapErr e
                | CapOk _ ->
                    match openObject chosenPath with
                    | VfsScope.Err e -> CapErr (scopeStatus e)
                    | VfsScope.Ok selected -> mountFileObject session key selected

/// Model trusted GetOpenFileName: inject ONLY the chosen existing file into
/// session's private NT namespace (read-only or read-write, revocable).
let powerboxOpenFile
    (_launcher: Launcher)
    (session: CapSession)
    (backing: VfsScope.Grant)
    (chosenPath: string)
    (ntAlias: string)
    (writable: bool)
    : CapResult<FileGrant> =
    let rights = if writable then VfsScope.ReadWrite else VfsScope.ReadOnly
    injectFileObject session backing chosenPath ntAlias writable (fun path ->
        match VfsScope.openDocument backing session.SessionId path rights with
        | VfsScope.Ok doc -> VfsScope.Ok (DocumentObject doc)
        | VfsScope.Err e -> VfsScope.Err e)

/// Model trusted GetSaveFileName: inject ONLY a new file, write-only and
/// revocable. An existing file is a name collision, never an implicit replace.
let powerboxSaveFile
    (_launcher: Launcher)
    (session: CapSession)
    (backing: VfsScope.Grant)
    (chosenPath: string)
    (ntAlias: string)
    : CapResult<FileGrant> =
    injectFileObject session backing chosenPath ntAlias true (fun path ->
        match VfsScope.openSaveTarget backing session.SessionId path VfsScope.CreateOnly with
        | VfsScope.Ok target -> VfsScope.Ok (TargetObject target)
        | VfsScope.Err e -> VfsScope.Err e)

/// Unmount a file, invalidating its handles and aborting its drafts.
let unmountFile (session: CapSession) (rawNtAlias: string) : int<status> =
    if not (isSessionActive session) then invalidHandle
    else
        match fileMountKey rawNtAlias with
        | CapErr e -> e
        | CapOk key ->
            let mounts = session.Namespace.FileMounts
            let mutable status = nameNotFound
            for i = 0 to mounts.Length - 1 do
                match mounts.[i].Grant with
                | Some grant when sameAsciiIgnoreCase mounts.[i].Key key ->
                    mounts.[i].Grant <- None
                    releaseFileGrant grant
                    status <- success
                | _ -> ()
            status

let private modeRequiredRights (mode: NtVfsBridge.NtOpenMode) : int<access> =
    match mode with
    | NtVfsBridge.OpenRead -> rightRead
    | NtVfsBridge.OpenWriteTruncate -> rightWrite
    | NtVfsBridge.OpenReadWrite -> rightReadWrite

let private fileObjectRights (selected: FileObject) : int<access> =
    match selected with
    | TargetObject _ -> rightWrite
    | DocumentObject doc ->
        if VfsScope.documentRights doc = VfsScope.ReadWrite then rightReadWrite else rightRead

let private findFileGrant (session: CapSession) (key: string) : FileGrant option =
    let mounts = session.Namespace.FileMounts
    let mutable found = None
    for i = 0 to mounts.Length - 1 do
        if isMountLive mounts.[i] && sameAsciiIgnoreCase mounts.[i].Key key then
            found <- mounts.[i].Grant
    found

/// Resolve a guest path to a live grant, and whether it names that grant's
/// private scratch (the mounted name plus exactly one ".tmp").
let private resolveMountedName (session: CapSession) (raw: string) : CapResult<FileGrant * bool> =
    match fileMountKey raw with
    | CapErr _ -> CapErr accessDenied
    | CapOk key ->
        match findFileGrant session key with
        | Some grant -> CapOk (grant, false)
        | None ->
            let stem = key.Length - scratchSuffix.Length
            if stem <= 0 || not (sameAsciiIgnoreCase (key.Substring(stem)) scratchSuffix) then CapErr accessDenied
            else
                match findFileGrant session (key.Substring(0, stem)) with
                | Some grant -> CapOk (grant, true)
                | None -> CapErr accessDenied

let private hasScratch (grant: FileGrant) : bool =
    grant.ScratchOpen || grant.Drafts.[scratchDraft].IsSome

let private hasDraft (grant: FileGrant) : bool =
    let mutable found = false
    for i = 0 to grant.Drafts.Length - 1 do
        if grant.Drafts.[i].IsSome then found <- true
    found

let private beginFileDraft (selected: FileObject) (truncate: bool) : VfsScope.ScopeResult<VfsScope.Draft> =
    match selected with
    | TargetObject target -> VfsScope.beginSave target
    | DocumentObject doc ->
        match VfsScope.beginDraft doc with
        | VfsScope.Err e -> VfsScope.Err e
        | VfsScope.Ok draft ->
            if not truncate then VfsScope.Ok draft
            else
                match VfsScope.truncateDraft draft 0L with
                | VfsScope.Ok () -> VfsScope.Ok draft
                | VfsScope.Err e ->
                    VfsScope.abortDraft draft
                    VfsScope.Err e

/// Check the object for reading, or stage the draft this handle will write.
let private stageOpen (grant: FileGrant) (mode: NtVfsBridge.NtOpenMode) (index: int) : int<status> =
    if mode = NtVfsBridge.OpenRead then
        match grant.Object with
        | TargetObject _ -> accessDenied
        | DocumentObject doc ->
            match VfsScope.documentSize doc with
            | VfsScope.Ok _ -> success
            | VfsScope.Err e -> scopeStatus e
    else
        match beginFileDraft grant.Object (mode = NtVfsBridge.OpenWriteTruncate) with
        | VfsScope.Err e -> scopeStatus e
        | VfsScope.Ok draft ->
            if grant.Active then
                grant.Drafts.[index] <- Some draft
                success
            else
                VfsScope.abortDraft draft
                accessDenied

/// Open a file strictly from the session's explicitly injected Powerbox mounts.
/// Ambient C:\, UNC, parent dirs, and sibling files are always denied. Writes,
/// including the initial truncation, stay private until closeMountedFile.
let openMountedFile (session: CapSession) (rawNtAlias: string) (mode: NtVfsBridge.NtOpenMode) : HandleResult =
    if not (isSessionActive session) then failHandle invalidHandle
    else
        match resolveMountedName session rawNtAlias with
        | CapErr e -> failHandle e
        | CapOk (grant, scratch) ->
            if not (allows (fileObjectRights grant.Object) (modeRequiredRights mode)) then failHandle accessDenied
            elif scratch && mode <> NtVfsBridge.OpenWriteTruncate then failHandle accessDenied
            elif mode <> NtVfsBridge.OpenRead && (hasScratch grant || (scratch && hasDraft grant)) then
                failHandle statusSharingViolation // A scratch is the mount's only writer.
            else
                let mutable slot = -1
                for i = 0 to session.FileHandles.Length - 1 do
                    if slot < 0 && not session.FileHandles.[i].Active then slot <- i
                let serial = session.Launcher.NextFileSerial
                if slot < 0 || serial > maxFileSerial then failHandle noResources
                else
                    session.Launcher.NextFileSerial <- serial + 1
                    let token = (fileHandleBase ||| serial) * 1<handle>
                    let h = session.FileHandles.[slot]
                    h.Active <- true
                    h.Token <- token
                    h.Grant <- Some grant
                    h.Mode <- mode
                    h.DraftIndex <- if scratch then scratchDraft else slot
                    h.Dirty <- (mode = NtVfsBridge.OpenWriteTruncate)
                    h.Failure <- success
                    if scratch then grant.ScratchOpen <- true
                    let status = stageOpen grant mode h.DraftIndex
                    if status = success then { Status = success; Handle = token }
                    else
                        if scratch then grant.ScratchOpen <- false
                        dropFileHandle h
                        failHandle status

let private findFileHandle (session: CapSession) (token: int<handle>) : FileHandleSlot option =
    let mutable found = None
    if isSessionActive session then
        for i = 0 to session.FileHandles.Length - 1 do
            let h = session.FileHandles.[i]
            if h.Active && h.Token = token then found <- Some h
    found

let private resolveFileHandle (session: CapSession) (token: int<handle>) (required: int<access>) : CapResult<FileHandleSlot * FileGrant> =
    match findFileHandle session token with
    | None -> CapErr invalidHandle
    | Some h ->
        match h.Grant with
        | Some grant when grant.Active && allows (modeRequiredRights h.Mode) required -> CapOk (h, grant)
        | _ -> CapErr accessDenied

/// Read at most maxCapPayloadBytes. A read-write handle sees its own draft.
let readMountedFile (session: CapSession) (token: int<handle>) (offset: int64) (len: int) : IoResult =
    match resolveFileHandle session token rightRead with
    | CapErr e -> failIo e
    | CapOk (h, grant) ->
        if offset < 0L || len < 0 || len > maxCapPayloadBytes then failIo invalidParameter
        else
            let draft = grant.Drafts.[h.DraftIndex]
            let size =
                match draft, grant.Object with
                | Some d, _ -> VfsScope.draftSize d
                | None, DocumentObject doc -> VfsScope.documentSize doc
                | None, TargetObject _ -> VfsScope.Err VfsScope.Denied
            match size with
            | VfsScope.Err e -> failIo (scopeStatus e)
            | VfsScope.Ok total ->
                if offset > total then failIo invalidParameter
                else
                    let count = if total - offset < int64 len then int (total - offset) else len
                    let result =
                        if count = 0 then VfsScope.Ok [||]
                        else
                            match draft, grant.Object with
                            | Some d, _ -> VfsScope.readDraft d offset count
                            | None, DocumentObject doc -> VfsScope.readDocument doc offset count
                            | None, TargetObject _ -> VfsScope.Err VfsScope.Denied
                    match result with
                    | VfsScope.Ok data -> { Status = success; Data = data }
                    | VfsScope.Err e -> failIo (scopeStatus e)

/// Apply one change to a handle's draft. The first failure is sticky, so close
/// can never publish a file that is missing a write the guest asked for.
let private stageChange (h: FileHandleSlot) (grant: FileGrant) (valid: bool) (change: VfsScope.Draft -> VfsScope.ScopeResult<bool>) : int<status> =
    if h.Failure = success then
        if not valid then h.Failure <- invalidParameter
        else
            match grant.Drafts.[h.DraftIndex] with
            | None -> h.Failure <- accessDenied
            | Some draft ->
                match change draft with
                | VfsScope.Ok changed -> if changed then h.Dirty <- true
                | VfsScope.Err e -> h.Failure <- scopeStatus e
    h.Failure

/// Stage at most maxCapPayloadBytes at any offset the draft accepts.
let writeMountedFile (session: CapSession) (token: int<handle>) (offset: int64) (data: byte[]) : WriteResult =
    match resolveFileHandle session token rightWrite with
    | CapErr e -> failWrite e
    | CapOk (h, grant) ->
        let valid =
            offset >= 0L && data.Length <= maxCapPayloadBytes &&
            offset <= 0x7FFFFFFFFFFFFFFFL - int64 data.Length
        let status =
            stageChange h grant valid (fun draft ->
                if data.Length = 0 then VfsScope.Ok false
                else
                    match VfsScope.writeDraft draft offset data with
                    | VfsScope.Ok () -> VfsScope.Ok true
                    | VfsScope.Err e -> VfsScope.Err e)
        if status = success then { Status = success; BytesWritten = data.Length }
        else failWrite status

/// Stage a new file size.
let truncateMountedFile (session: CapSession) (token: int<handle>) (size: int64) : int<status> =
    match resolveFileHandle session token rightWrite with
    | CapErr e -> e
    | CapOk (h, grant) ->
        stageChange h grant (size >= 0L) (fun draft ->
            match VfsScope.draftSize draft with
            | VfsScope.Err e -> VfsScope.Err e
            | VfsScope.Ok current ->
                if current = size then VfsScope.Ok false
                else
                    match VfsScope.truncateDraft draft size with
                    | VfsScope.Ok () -> VfsScope.Ok true
                    | VfsScope.Err e -> VfsScope.Err e)

/// Consume a draft already removed from its grant. A save target allows one
/// draft, so its mount ends here too.
let private finishDraft (grant: FileGrant) (draft: VfsScope.Draft) (publish: bool) : int<status> =
    let status =
        if not publish then
            VfsScope.abortDraft draft
            success
        else
            match VfsScope.commitDraft draft with
            | VfsScope.Ok () -> success
            | VfsScope.Err e ->
                VfsScope.abortDraft draft
                scopeStatus e
    match grant.Object with
    | TargetObject _ -> releaseFileGrant grant
    | DocumentObject _ -> ()
    status

let private endFileHandle (session: CapSession) (token: int<handle>) (publish: bool) : int<status> =
    match findFileHandle session token with
    | None -> invalidHandle
    | Some h ->
        let owner = h.Grant
        let index = h.DraftIndex
        let dirty = h.Dirty
        let failure = h.Failure
        dropFileHandle h // The slot is reusable whatever happens to the draft.
        match owner with
        | None -> invalidHandle
        | Some grant ->
            if index = scratchDraft then grant.ScratchOpen <- false
            let keep = publish && failure = success
            match grant.Drafts.[index] with
            | None ->
                if not publish || not dirty then (if publish then failure else success)
                elif failure <> success then failure
                else accessDenied // Revoked with changes still staged.
            | Some _ when keep && index = scratchDraft -> success // Waits for replaceMountedFile.
            | Some draft ->
                grant.Drafts.[index] <- None
                let status = finishDraft grant draft (keep && dirty)
                if publish && failure <> success then failure else status

/// Close a handle, atomically publishing its changes. An unchanged read-write
/// handle writes nothing. The handle is gone even when publishing fails.
let closeMountedFile (session: CapSession) (token: int<handle>) : int<status> =
    endFileHandle session token true

/// Close a handle and drop everything it staged.
let abortMountedFile (session: CapSession) (token: int<handle>) : int<status> =
    endFileHandle session token false

/// Remove a closed scratch from its grant so that it can be used only once.
let private takeScratch (grant: FileGrant) : CapResult<VfsScope.Draft> =
    if grant.ScratchOpen then CapErr statusSharingViolation
    else
        match grant.Drafts.[scratchDraft] with
        | None -> CapErr nameNotFound
        | Some draft ->
            grant.Drafts.[scratchDraft] <- None
            CapOk draft

/// Atomically publish a closed scratch over the file it was opened beside. The
/// scratch is consumed even when the commit fails.
let replaceMountedFile (session: CapSession) (scratchNtPath: string) (destinationNtPath: string) : int<status> =
    if not (isSessionActive session) then invalidHandle
    else
        match resolveMountedName session scratchNtPath, resolveMountedName session destinationNtPath with
        | CapOk (grant, true), CapOk (destination, false) when grant.Id = destination.Id ->
            match takeScratch grant with
            | CapErr e -> e
            | CapOk draft -> finishDraft grant draft true
        | _ -> accessDenied

/// Drop a closed scratch without publishing it.
let discardMountedScratch (session: CapSession) (scratchNtPath: string) : int<status> =
    if not (isSessionActive session) then invalidHandle
    else
        match resolveMountedName session scratchNtPath with
        | CapOk (grant, true) ->
            match takeScratch grant with
            | CapErr e -> e
            | CapOk draft -> finishDraft grant draft false
        | _ -> accessDenied

// ----------------------------------------------------------------------------
// Powerbox picker (\Device\RbtCap\Picker, IOCTL_RBTCAP_CHOOSE)
// ----------------------------------------------------------------------------

let private decimalText (value: int64) : string =
    let mutable rest = value
    let mutable text = ""
    while rest > 0L do
        text <- "0123456789".Substring(int (rest % 10L), 1) + text
        rest <- rest / 10L
    text

/// Accept only the selection that was asked for, made for this client.
let private acceptSelection (picker: PickerInstall) (save: bool) (selection: Powerbox.Selection) : CapResult<FileObject> =
    let holder = Powerbox.holder picker.Client
    let rights = if picker.EditOpen then VfsScope.ReadWrite else VfsScope.ReadOnly
    match selection with
    | Powerbox.SelectedDocument doc ->
        if not save && VfsScope.documentHolder doc = holder && VfsScope.documentRights doc = rights then
            CapOk (DocumentObject doc)
        else
            VfsScope.closeDocument doc
            CapErr accessDenied
    | Powerbox.SelectedTarget target ->
        if save && VfsScope.saveTargetHolder target = holder then CapOk (TargetObject target)
        else
            VfsScope.closeSaveTarget target
            CapErr accessDenied
    | Powerbox.SelectedFolder folder ->
        VfsScope.revoke folder
        CapErr accessDenied
    | Powerbox.SelectedFile file ->
        VfsScope.closeOpenFile file
        CapErr accessDenied
    | Powerbox.Imported blob ->
        VfsScope.closeBlob blob
        CapErr accessDenied

let private runPicker (session: CapSession) (picker: PickerInstall) (save: bool) : CapResult<byte[]> =
    let alias = "rbt-" + decimalText (nextId session.Launcher) + ".dat"
    let key = opaqueKeyPrefix + alias
    let kind =
        if save then Powerbox.SaveAs
        elif picker.EditOpen then Powerbox.EditDocument
        else Powerbox.OpenDocument
    match fileMountSlot session key with
    | CapErr e -> CapErr e // Never prompt for a file that cannot be mounted.
    | CapOk _ ->
        match Powerbox.request picker.Client kind with
        | VfsScope.Err e -> CapErr (scopeStatus e)
        | VfsScope.Ok ticket ->
            picker.RunModal ()
            match Powerbox.poll ticket with
            | Powerbox.Pending ->
                Powerbox.cancel ticket
                CapErr statusCancelled
            | Powerbox.Cancelled -> CapErr statusCancelled
            | Powerbox.Failed e -> CapErr (scopeStatus e)
            | Powerbox.Granted selection ->
                match acceptSelection picker save selection with
                | CapErr e -> CapErr e
                | CapOk selected ->
                    // The pump may have unmounted, remounted or retired this Picker.
                    if not picker.Open || not (isSessionActive session) then
                        closeFileObject selected
                        CapErr accessDenied
                    else
                        match mountFileObject session key selected with
                        | CapErr e -> CapErr e
                        | CapOk _ ->
                            let reply = Array.zeroCreate<byte> pickerReplyBytes
                            let name = utf16LeOfAscii alias
                            copyBytes name 0 reply 0 name.Length
                            CapOk reply

let private choosePowerboxFile (session: CapSession) (picker: PickerInstall) (input: byte[]) : CapResult<byte[]> =
    if input.Length <> 4 || input.[0] > 1uy || input.[1] <> 0uy || input.[2] <> 0uy || input.[3] <> 0uy then
        CapErr invalidParameter
    elif not picker.Open || not (isSessionActive session) then CapErr accessDenied
    elif picker.Busy then CapErr statusDeviceBusy
    else
        picker.Busy <- true
        let result = runPicker session picker (input.[0] = 1uy)
        picker.Busy <- false
        result

/// Install the trusted chooser as this session's \Device\RbtCap\Picker. The
/// device grant never leaves this module, so it cannot be mounted elsewhere.
/// On success the session owns the client and closes it at unmount or
/// retirement. On failure the caller still owns it.
let mountPowerboxPicker
    (launcher: Launcher)
    (session: CapSession)
    (client: Powerbox.Client)
    (editOpen: bool)
    (runModal: unit -> unit)
    : int<status> =
    let picker : PickerInstall =
        { Client = client; EditOpen = editOpen; RunModal = runModal; Busy = false; Open = true }
    match createDeviceGrant launcher pickerName "Powerbox/1" rightIoctl [| ioctlChoose |] (fun _ input -> choosePowerboxFile session picker input) with
    | CapErr e -> e
    | CapOk grant ->
        let status = mountDevice session grant rightIoctl
        if status = success then session.Picker <- Some picker
        status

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
    let prov = VfsScope.createMemProvider ()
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
