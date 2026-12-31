module SystemNtSvc

// ============================================================================
// Stateless System NT + Ephemeral NT Capability Service ("SystemNt/1")
//
// Manages:
//   - Exactly one stateless "system" NT instance (Id = 0) backed by an
//     immutable read-only system image digest, resettable cleanly to a fresh
//     generation with zero persistent state and verified 100% budget recovery.
//   - Up to maxEphemeral (8) independent ephemeral NT instances (Id >= 1),
//     each with its own root UserProcess.Domain and NtCapBridge.JobObject.
//   - Per-app isolated NtCapBridge.CapSession (private \BaseNamedObjects
//     directory, zero ambient cross-app leakage) and nested JobObject carved
//     from the owning instance's RootJob.
//   - Deny-by-default virtual \Device\RbtCap\* service mounts:
//       \Device\RbtCap\Net       -> NetCap.NetBackend (bounded IOCTLs + revoke)
//       \Device\RbtCap\Log       -> LogSink (Log/1 write sink)
//       \Device\RbtCap\Fonts     -> FontCatalog (Fonts/1 handler)
//       \Device\RbtCap\Packages  -> Packages (Packages/1 handler)
//       \Device\RbtCap\Clipboard -> Clipboard (Clipboard/1 handler)
//   - Powerbox single-file VfsScope grant injection & live revocation.
//   - Explicit attenuated cross-session SharedEventGrant strictly within the
//     same instance (cross-instance sharing is always rejected).
//
// Zero module-level mutable state. Compiles under both rbtc (#if !HOST_TEST)
// and dotnet fsi (--define:HOST_TEST --define:VFS_SCOPE_HOST).
// ============================================================================

open NtStatus

[<Literal>]
let maxSessions = 32

[<Literal>]
let maxEphemeral = 8

[<Literal>]
let defaultRootThreads = 64

[<Literal>]
let defaultEphemeralThreads = 16

[<Literal>]
let defaultAppThreads = 2

[<Literal>]
let maxAppNameLen = 48

[<Literal>]
let maxTrackedNetSockets = 16

[<Literal>]
let maxDeviceGrantsPerSession = 8

// \Device\RbtCap\Net IOCTL codes
[<Literal>]
let netIoctlDescribe = 0

[<Literal>]
let netIoctlStatus = 1

[<Literal>]
let netIoctlListen = 2

[<Literal>]
let netIoctlClose = 3

[<Literal>]
let netIoctlSend = 4

[<Literal>]
let netIoctlRecv = 5

[<Literal>]
let netIoctlPoll = 6

// \Device\RbtCap\Log IOCTL codes
[<Literal>]
let logIoctlDescribe = 0

[<Literal>]
let logIoctlWrite = 1

// CapRpc error constants matching os/cap_rpc.fs (available on HOST_TEST too).
[<Literal>]
let private rpcClosed = 1

[<Literal>]
let private rpcUnknown = 2

[<Literal>]
let private rpcBadType = 3

[<Literal>]
let private rpcExhausted = 4

[<Literal>]
let private rpcDenied = 5

// ----------------------------------------------------------------------------
// Core types
// ----------------------------------------------------------------------------

type NtInstanceKind =
    | SystemNt
    | EphemeralNt

type NtSubsystem =
    | NativeSubsystem
    | Win32GuiSubsystem

type AppSpec = {
    Name: string
    Subsystem: NtSubsystem
    PageBudget: int
    ThreadBudget: int
}

type ServiceGrants = {
    NetBackend: NetCap.NetBackend option
    LogSink: (string -> unit) option
    FontCatalog: (int -> byte[] -> NtCapBridge.CapResult<byte[]>) option
    Clipboard: (int -> byte[] -> NtCapBridge.CapResult<byte[]>) option
    Packages: (int -> byte[] -> NtCapBridge.CapResult<byte[]>) option
}

let noGrants : ServiceGrants = {
    NetBackend = None
    LogSink = None
    FontCatalog = None
    Clipboard = None
    Packages = None
}

type MountedDeviceRecord = {
    Name: string
    Grant: NtCapBridge.DeviceGrant
    RevokeHook: (unit -> unit) option
    mutable Revoked: bool
}

type AppSession = {
    SessionId: int
    InstanceId: int
    InstanceGen: int
    InstanceKind: NtInstanceKind
    AppName: string
    Subsystem: NtSubsystem
    PageBudget: int
    ThreadBudget: int
    CapSession: NtCapBridge.CapSession
    Job: NtCapBridge.JobObject
    Devices: MountedDeviceRecord option[]
    mutable DeviceCount: int
    mutable Active: bool
}

type NtInstance = {
    Id: int
    Kind: NtInstanceKind
    Name: string
    SystemImageDigest: string
    RootDomain: UserProcess.Domain
    RootJob: NtCapBridge.JobObject
    Sessions: AppSession option[]
    mutable Active: bool
    Generation: int
}

type SystemNtManager = {
    Launcher: NtCapBridge.Launcher
    Rootless: NtRootlessSurface.Manager
    SystemImageDigest: string
    SystemPages: int
    SystemThreads: int
    EphemeralDefaultPages: int
    EphemeralDefaultThreads: int
    mutable System: NtInstance
    Ephemerals: NtInstance option[]
    mutable NextInstanceId: int
    mutable NextSessionId: int
    mutable SystemGeneration: int
}

type SystemStatus = {
    SystemActive: bool
    SystemSessions: int
    EphemeralCount: int
    TotalPagesUsed: int
    Stateless: bool
    SystemGeneration: int
}

type SessionSnapshot = {
    SessionId: int
    InstanceId: int
    InstanceKind: string
    Name: string
    Subsystem: string
    PageBudget: int
    ThreadBudget: int
    Active: bool
}

// ----------------------------------------------------------------------------
// Pure rbtc-safe string / byte / numeric helpers (no System.*, no sprintf)
// ----------------------------------------------------------------------------

let private emitLine (msg: string) : unit =
#if HOST_TEST
    printfn "%s" msg
#else
    putS msg
    nl ()
#endif

let private asciiToBytes (s: string) : byte[] =
    let n = s.Length
    let out = Array.zeroCreate<byte> n
    let mutable i = 0
    while i < n do
        out.[i] <- byte (int s.[i] &&& 0x7F)
        i <- i + 1
    out

let private bytesToAscii (data: byte[]) : string =
    let n = data.Length
    if n <= 0 then ""
    else
#if HOST_TEST
        let chars = Array.zeroCreate<char> n
        let mutable i = 0
        while i < n do
            chars.[i] <- char (int data.[i])
            i <- i + 1
        System.String(chars)
#else
        let h = bufAllocPrivate (n * 1<bytes>)
        if h = 0 then ""
        else
            let p = bufAtPtr h 0 n
            kCopyArrayBytes p data 0 n
            let s = strFromBytes p (n * 1<bytes>)
            bufRelease h
            s
#endif

let private asciiLower (c: int) : int =
    if c >= 65 && c <= 90 then c + 32 else c

let private sameAsciiCI (a: string) (b: string) : bool =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable eq = true
        while eq && i < a.Length do
            if asciiLower (int a.[i]) <> asciiLower (int b.[i]) then
                eq <- false
            i <- i + 1
        eq

let private copyBytes (src: byte[]) (srcOff: int) (dst: byte[]) (dstOff: int) (len: int) : unit =
    if len > 0 then
        Array.blit src srcOff dst dstOff len

let private uint64ToDec (v: uint64) : string =
    if v = 0UL then "0"
    else
        let buf = Array.zeroCreate<byte> 24
        let mutable n = v
        let mutable pos = 24
        while n > 0UL && pos > 0 do
            pos <- pos - 1
            buf.[pos] <- byte (48UL + (n % 10UL))
            n <- n / 10UL
        let len = 24 - pos
        let out = Array.zeroCreate<byte> len
        copyBytes buf pos out 0 len
        bytesToAscii out

let private int64ToDec (v: int64) : string =
    if v = 0L then "0"
    elif v < 0L then
        if v = -9223372036854775808L then "-9223372036854775808"
        else "-" + uint64ToDec (uint64 (-v))
    else uint64ToDec (uint64 v)

let private intToDec (v: int) : string =
    int64ToDec (int64 v)

let private uint32ToDec (v: uint32) : string =
    uint64ToDec (uint64 v)

let private parseIntRange (s: string) (startIdx: int) (endIdx: int) : int option =
    if endIdx <= startIdx then None
    else
        let mutable acc = 0L
        let mutable i = startIdx
        let mutable ok = true
        while ok && i < endIdx do
            let c = int s.[i]
            if c < 48 || c > 57 then ok <- false
            else
                acc <- acc * 10L + int64 (c - 48)
                if acc > 0x7FFFFFFFL then ok <- false
            i <- i + 1
        if ok then Some (int acc) else None

let private parsePositiveInt (s: string) : int option =
    match parseIntRange s 0 s.Length with
    | Some v when v > 0 -> Some v
    | _ -> None

let private parseNonNegInt (s: string) : int option =
    parseIntRange s 0 s.Length

let private parseInt64Positive (s: string) : int64 option =
    if s.Length = 0 then None
    else
        let mutable acc = 0L
        let mutable i = 0
        let mutable ok = true
        while ok && i < s.Length do
            let c = int s.[i]
            if c < 48 || c > 57 then ok <- false
            else
                let d = int64 (c - 48)
                if acc > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                else acc <- acc * 10L + d
            i <- i + 1
        if ok && acc > 0L then Some acc else None

let private parseInt64PositiveBytes (data: byte[]) (startIdx: int) (endIdx: int) : int64 option =
    if endIdx <= startIdx || startIdx < 0 || endIdx > data.Length then None
    else
        let mutable acc = 0L
        let mutable i = startIdx
        let mutable ok = true
        while ok && i < endIdx do
            let c = int data.[i]
            if c < 48 || c > 57 then ok <- false
            else
                let d = int64 (c - 48)
                if acc > (0x7FFFFFFFFFFFFFFFL - d) / 10L then ok <- false
                else acc <- acc * 10L + d
            i <- i + 1
        if ok && acc > 0L then Some acc else None

let private parseNonNegIntBytes (data: byte[]) (startIdx: int) (endIdx: int) : int option =
    if endIdx <= startIdx || startIdx < 0 || endIdx > data.Length then None
    else
        let mutable acc = 0L
        let mutable i = startIdx
        let mutable ok = true
        while ok && i < endIdx do
            let c = int data.[i]
            if c < 48 || c > 57 then ok <- false
            else
                acc <- acc * 10L + int64 (c - 48)
                if acc > 0x7FFFFFFFL then ok <- false
            i <- i + 1
        if ok then Some (int acc) else None

let private splitBytesAtFirst (data: byte[]) (sep: byte) : int =
    let mutable i = 0
    let mutable found = -1
    while i < data.Length && found < 0 do
        if data.[i] = sep then found <- i
        i <- i + 1
    found

let private sliceBytes (data: byte[]) (off: int) (len: int) : byte[] =
    if len <= 0 then [||]
    else
        let out = Array.zeroCreate<byte> len
        copyBytes data off out 0 len
        out

let private splitPipe (s: string) : string[] =
    let mutable count = 1
    let mutable i = 0
    while i < s.Length do
        if s.[i] = '|' then count <- count + 1
        i <- i + 1
    let out = Array.create count ""
    let mutable idx = 0
    let mutable start = 0
    let mutable pos = 0
    while pos <= s.Length do
        if pos = s.Length || s.[pos] = '|' then
            let len = pos - start
            out.[idx] <- if len > 0 then s.Substring(start, len) else ""
            idx <- idx + 1
            start <- pos + 1
        pos <- pos + 1
    out

let isValidAppName (name: string) : bool =
    let n = name.Length
    if n = 0 || n > maxAppNameLen then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < n do
            let c = int name.[i]
            // Printable ASCII excluding separators, pipes, quotes, control chars.
            if c <= 32 || c >= 127 || c = 92 || c = 47 || c = 124 || c = 58 ||
               c = 42 || c = 63 || c = 60 || c = 62 || c = 34 then
                ok <- false
            i <- i + 1
        if ok && (name = "." || name = "..") then false
        else ok

let subsystemToString (sub: NtSubsystem) : string =
    match sub with
    | NativeSubsystem -> "native"
    | Win32GuiSubsystem -> "win32"

let instanceKindToString (kind: NtInstanceKind) : string =
    match kind with
    | SystemNt -> "system"
    | EphemeralNt -> "ephemeral"

let parseLaunchAppSpec (raw: string) : Result<AppSpec, string> =
    let parts = splitPipe raw
    if parts.Length <> 3 then Error "expected appName|native|pages or appName|win32|pages"
    elif not (isValidAppName parts.[0]) then Error "invalid app name"
    else
        let subRes =
            if sameAsciiCI parts.[1] "native" then Ok NativeSubsystem
            elif sameAsciiCI parts.[1] "win32" then Ok Win32GuiSubsystem
            else Error "invalid subsystem"
        match subRes, parsePositiveInt parts.[2] with
        | Error e, _ -> Error e
        | _, None -> Error "invalid page budget"
        | Ok sub, Some pages ->
            Ok { Name = parts.[0]; Subsystem = sub; PageBudget = pages; ThreadBudget = defaultAppThreads }

let parseLaunchEphemeralSpec (raw: string) : Result<string * int, string> =
    let parts = splitPipe raw
    if parts.Length <> 2 then Error "expected appName|pages"
    elif not (isValidAppName parts.[0]) then Error "invalid ephemeral name"
    else
        match parsePositiveInt parts.[1] with
        | None -> Error "invalid page budget"
        | Some pages -> Ok (parts.[0], pages)

// ----------------------------------------------------------------------------
// Virtual \Device\RbtCap\* service adapters
// ----------------------------------------------------------------------------

type private NetSockSlot = {
    mutable Active: bool
    mutable LocalHandle: int64
    mutable BackendId: int64
}

let private makeNetDeviceHandler
    (backend: NetCap.NetBackend)
    : NtCapBridge.CapServiceHandler * (unit -> unit) =
    let slots = Array.init maxTrackedNetSockets (fun _ -> { Active = false; LocalHandle = 0L; BackendId = -1L })
    let mutable nextSock = 1L
    let mutable revoked = false

    let findSlot (localHandle: int64) : int =
        if localHandle <= 0L then -1
        else
            let mutable i = 0
            let mutable found = -1
            while i < slots.Length && found < 0 do
                if slots.[i].Active && slots.[i].LocalHandle = localHandle then found <- i
                i <- i + 1
            found

    let allocSlot (backendId: int64) : int64 =
        let mutable i = 0
        let mutable free = -1
        while i < slots.Length && free < 0 do
            if not slots.[i].Active then free <- i
            i <- i + 1
        if free < 0 then -1L
        else
            let h = nextSock
            nextSock <- nextSock + 1L
            slots.[free].Active <- true
            slots.[free].LocalHandle <- h
            slots.[free].BackendId <- backendId
            h

    let revokeAll () : unit =
        if not revoked then
            revoked <- true
            let mutable i = 0
            while i < slots.Length do
                if slots.[i].Active then
                    slots.[i].Active <- false
                    let bid = slots.[i].BackendId
                    slots.[i].BackendId <- -1L
                    slots.[i].LocalHandle <- 0L
                    backend.TcpClose bid
                i <- i + 1
            backend.CloseAll ()

    let handler (ioctl: int) (payload: byte[]) : NtCapBridge.CapResult<byte[]> =
        if revoked then NtCapBridge.CapErr accessDenied
        elif payload.Length > NtCapBridge.maxCapPayloadBytes then NtCapBridge.CapErr NtCapBridge.statusBufferTooSmall
        else
            match ioctl with
            | 0 ->
                NtCapBridge.CapOk (asciiToBytes "Net/1")
            | 1 ->
                match backend.Status () with
                | NetCap.Err _ -> NtCapBridge.CapErr noResources
                | NetCap.Ok st ->
                    let cfgStr = if st.Configured then "1" else "0"
                    let txt =
                        "ip=" + uint32ToDec st.LocalIp
                        + "|gw=" + uint32ToDec st.GatewayIp
                        + "|configured=" + cfgStr
                        + "|mbps=" + intToDec st.LinkMbps
                    NtCapBridge.CapOk (asciiToBytes txt)
            | 2 ->
                match parsePositiveInt (bytesToAscii payload) with
                | None -> NtCapBridge.CapErr invalidParameter
                | Some port when port < 1 || port > 65535 -> NtCapBridge.CapErr invalidParameter
                | Some port ->
                    match backend.TcpListen port with
                    | NetCap.Err _ -> NtCapBridge.CapErr accessDenied
                    | NetCap.Ok rawId ->
                        let h = allocSlot rawId
                        if h <= 0L then
                            backend.TcpClose rawId
                            NtCapBridge.CapErr noResources
                        else
                            NtCapBridge.CapOk (asciiToBytes (int64ToDec h))
            | 3 ->
                match parseInt64Positive (bytesToAscii payload) with
                | None -> NtCapBridge.CapErr invalidParameter
                | Some localH ->
                    let idx = findSlot localH
                    if idx < 0 then NtCapBridge.CapErr invalidHandle
                    else
                        let bid = slots.[idx].BackendId
                        slots.[idx].Active <- false
                        slots.[idx].LocalHandle <- 0L
                        slots.[idx].BackendId <- -1L
                        backend.TcpClose bid
                        NtCapBridge.CapOk [| 1uy |]
            | 4 ->
                let colon = splitBytesAtFirst payload 58uy // ':'
                if colon <= 0 then NtCapBridge.CapErr invalidParameter
                else
                    let dataLen = payload.Length - colon - 1
                    if dataLen > NetCap.maxSendBytes then NtCapBridge.CapErr NtCapBridge.statusBufferTooSmall
                    else
                        match parseInt64PositiveBytes payload 0 colon with
                        | None -> NtCapBridge.CapErr invalidParameter
                        | Some localH ->
                            let idx = findSlot localH
                            if idx < 0 then NtCapBridge.CapErr invalidHandle
                            else
                                let data = sliceBytes payload (colon + 1) dataLen
                                match backend.TcpSend slots.[idx].BackendId data with
                                | NetCap.Err _ -> NtCapBridge.CapErr accessDenied
                                | NetCap.Ok sent -> NtCapBridge.CapOk (asciiToBytes (intToDec sent))
            | 5 ->
                let colon = splitBytesAtFirst payload 58uy
                if colon <= 0 || colon >= payload.Length - 1 then NtCapBridge.CapErr invalidParameter
                else
                    match parseInt64PositiveBytes payload 0 colon, parseNonNegIntBytes payload (colon + 1) payload.Length with
                    | Some localH, Some maxLen when maxLen <= NetCap.maxRecvBytes ->
                        let idx = findSlot localH
                        if idx < 0 then NtCapBridge.CapErr invalidHandle
                        else
                            match backend.TcpRecv slots.[idx].BackendId maxLen with
                            | NetCap.Err _ -> NtCapBridge.CapErr accessDenied
                            | NetCap.Ok None -> NtCapBridge.CapOk [||]
                            | NetCap.Ok (Some data) -> NtCapBridge.CapOk data
                    | _ -> NtCapBridge.CapErr invalidParameter
            | 6 ->
                let colon = splitBytesAtFirst payload 58uy
                if colon <= 0 || colon >= payload.Length - 1 then NtCapBridge.CapErr invalidParameter
                else
                    match parseInt64PositiveBytes payload 0 colon, parseNonNegIntBytes payload (colon + 1) payload.Length with
                    | Some localH, Some mask ->
                        let idx = findSlot localH
                        if idx < 0 then NtCapBridge.CapErr invalidHandle
                        else
                            let rev = backend.TcpPoll slots.[idx].BackendId mask
                            NtCapBridge.CapOk (asciiToBytes (intToDec rev))
                    | _ -> NtCapBridge.CapErr invalidParameter
            | _ ->
                NtCapBridge.CapErr NtCapBridge.statusInvalidDeviceRequest

    (handler, revokeAll)

let private makeLogDeviceHandler (sink: string -> unit) : NtCapBridge.CapServiceHandler =
    fun ioctl payload ->
        match ioctl with
        | 0 -> NtCapBridge.CapOk (asciiToBytes "Log/1")
        | 1 ->
            sink (bytesToAscii payload)
            NtCapBridge.CapOk [| 1uy |]
        | _ -> NtCapBridge.CapErr NtCapBridge.statusInvalidDeviceRequest

let private mountDeviceOnSession
    (mgr: SystemNtManager)
    (sess: AppSession)
    (devName: string)
    (iface: string)
    (rights: int<access>)
    (allowedIoctls: int[])
    (handler: NtCapBridge.CapServiceHandler)
    (revokeHook: (unit -> unit) option)
    : Result<unit, string> =
    if sess.DeviceCount >= sess.Devices.Length then Error "device mount table full"
    else
        match NtCapBridge.createDeviceGrant mgr.Launcher devName iface rights allowedIoctls handler with
        | NtCapBridge.CapErr _ -> Error ("failed to create device grant for " + devName)
        | NtCapBridge.CapOk grant ->
            if NtCapBridge.mountDevice sess.CapSession grant rights <> success then
                NtCapBridge.revokeDeviceGrant grant
                match revokeHook with Some f -> f () | None -> ()
                Error ("failed to mount device " + devName)
            else
                let idx = sess.DeviceCount
                sess.Devices.[idx] <- Some { Name = devName; Grant = grant; RevokeHook = revokeHook; Revoked = false }
                sess.DeviceCount <- idx + 1
                Ok ()

let private revokeAllSessionDevices (sess: AppSession) : unit =
    let mutable i = 0
    while i < sess.DeviceCount do
        match sess.Devices.[i] with
        | Some recd when not recd.Revoked ->
            recd.Revoked <- true
            NtCapBridge.revokeDeviceGrant recd.Grant
            match recd.RevokeHook with
            | Some f -> f ()
            | None -> ()
        | _ -> ()
        i <- i + 1

// ----------------------------------------------------------------------------
// Instance lifecycle helpers
// ----------------------------------------------------------------------------

let private createInstance
    (launcher: NtCapBridge.Launcher)
    (id: int)
    (kind: NtInstanceKind)
    (name: string)
    (digest: string)
    (pageBudget: int)
    (threadBudget: int)
    (generation: int)
    : Result<NtInstance, string> =
    if pageBudget <= 0 || threadBudget <= 0 then Error "invalid instance budget"
    else
        let rootDom = UserProcess.createRootWithThreads pageBudget maxSessions threadBudget
        match NtCapBridge.createJob launcher rootDom pageBudget maxSessions threadBudget NtCapBridge.rightAllJob with
        | NtCapBridge.CapErr _ ->
            UserProcess.revokeDomain rootDom
            Error "failed to create instance root job"
        | NtCapBridge.CapOk rootJob ->
            Ok {
                Id = id
                Kind = kind
                Name = name
                SystemImageDigest = digest
                RootDomain = rootDom
                RootJob = rootJob
                Sessions = Array.create maxSessions None
                Active = true
                Generation = generation
            }

let private teardownInstance (inst: NtInstance) (rootless: NtRootlessSurface.Manager) : bool =
    if not inst.Active then true
    else
        inst.Active <- false
        let mutable i = 0
        while i < inst.Sessions.Length do
            match inst.Sessions.[i] with
            | Some sess ->
                sess.Active <- false
                NtRootlessSurface.destroySessionWindows rootless sess.SessionId |> ignore
                revokeAllSessionDevices sess
                NtCapBridge.terminateJob sess.Job NtCapBridge.statusProcessIsTerminating |> ignore
                NtCapBridge.retireSession sess.CapSession NtCapBridge.statusProcessIsTerminating
                inst.Sessions.[i] <- None
            | None -> ()
            i <- i + 1
        NtCapBridge.terminateJob inst.RootJob NtCapBridge.statusProcessIsTerminating |> ignore
        UserProcess.revokeDomain inst.RootDomain
        inst.RootDomain.UsedPages = 0 &&
        inst.RootDomain.UsedProcesses = 0 &&
        inst.RootDomain.UsedThreads = 0

let private countActiveSessions (inst: NtInstance) : int =
    if not inst.Active then 0
    else
        let mutable n = 0
        let mutable i = 0
        while i < inst.Sessions.Length do
            match inst.Sessions.[i] with
            | Some s when s.Active -> n <- n + 1
            | _ -> ()
            i <- i + 1
        n

let private instanceUsedPages (inst: NtInstance) : int =
    if not inst.Active then 0
    else
        match NtCapBridge.queryJobInfo inst.RootJob with
        | Some info -> info.UsedPages
        | None -> 0

let private findInstance (mgr: SystemNtManager) (instanceId: int) : NtInstance option =
    if instanceId = 0 then
        if mgr.System.Active then Some mgr.System else None
    elif instanceId < 0 then None
    else
        let mutable i = 0
        let mutable found = None
        while i < mgr.Ephemerals.Length && found.IsNone do
            match mgr.Ephemerals.[i] with
            | Some inst when inst.Active && inst.Id = instanceId -> found <- Some inst
            | _ -> ()
            i <- i + 1
        found

let private findSessionWithInstance (mgr: SystemNtManager) (sessionId: int) : (NtInstance * int * AppSession) option =
    if sessionId <= 0 then None
    else
        let scan (inst: NtInstance) : (NtInstance * int * AppSession) option =
            if not inst.Active then None
            else
                let mutable j = 0
                let mutable found = None
                while j < inst.Sessions.Length && found.IsNone do
                    match inst.Sessions.[j] with
                    | Some s when s.Active && s.SessionId = sessionId -> found <- Some (inst, j, s)
                    | _ -> ()
                    j <- j + 1
                found
        match scan mgr.System with
        | Some r -> Some r
        | None ->
            let mutable i = 0
            let mutable found = None
            while i < mgr.Ephemerals.Length && found.IsNone do
                match mgr.Ephemerals.[i] with
                | Some inst -> found <- scan inst
                | None -> ()
                i <- i + 1
            found

// ----------------------------------------------------------------------------
// Public SystemNtManager API
// ----------------------------------------------------------------------------

let createManagerWithBacking
    (systemImageDigest: string)
    (systemPages: int)
    (ephemeralDefaultPages: int)
    (backing: NtRootlessSurface.SurfaceBacking)
    : SystemNtManager =
    let launcher = NtCapBridge.createLauncher ()
    let rootless = NtRootlessSurface.createManager backing
    let safeSysPages = if systemPages > 0 then systemPages else 128
    let safeEphPages = if ephemeralDefaultPages > 0 then ephemeralDefaultPages else 64
    let sysInst =
        match createInstance launcher 0 SystemNt "system" systemImageDigest safeSysPages defaultRootThreads 1 with
        | Ok inst -> inst
        | Error _ ->
            // Fallback with minimal valid positive budget only if caller passed bad numbers.
            match createInstance launcher 0 SystemNt "system" systemImageDigest 128 defaultRootThreads 1 with
            | Ok inst -> inst
            | Error msg -> failwith msg
    {
        Launcher = launcher
        Rootless = rootless
        SystemImageDigest = systemImageDigest
        SystemPages = safeSysPages
        SystemThreads = defaultRootThreads
        EphemeralDefaultPages = safeEphPages
        EphemeralDefaultThreads = defaultEphemeralThreads
        System = sysInst
        Ephemerals = Array.create maxEphemeral None
        NextInstanceId = 1
        NextSessionId = 1
        SystemGeneration = 1
    }

let createManager (systemImageDigest: string) (systemPages: int) (ephemeralDefaultPages: int) : SystemNtManager =
    createManagerWithBacking systemImageDigest systemPages ephemeralDefaultPages (NtRootlessSurface.inMemoryBacking ())

/// Atomically tear down every active session on System NT, verify 100% budget
/// recovery, and recreate a fresh stateless System NT instance with a bumped
/// generation. Running Ephemeral NT instances remain untouched.
let resetSystem (mgr: SystemNtManager) : bool =
    let recovered = teardownInstance mgr.System mgr.Rootless
    let nextGen = mgr.SystemGeneration + 1
    match createInstance mgr.Launcher 0 SystemNt "system" mgr.SystemImageDigest mgr.SystemPages mgr.SystemThreads nextGen with
    | Error _ -> false
    | Ok fresh ->
        mgr.System <- fresh
        mgr.SystemGeneration <- nextGen
        recovered && fresh.Active

/// Spawn an independent Ephemeral NT instance with its own root budget.
let spawnEphemeral (mgr: SystemNtManager) (name: string) (pageBudget: int) (threadBudget: int) : Result<int, string> =
    if not (isValidAppName name) then Error "invalid ephemeral name"
    elif pageBudget <= 0 || threadBudget <= 0 then Error "invalid ephemeral budget"
    else
        let mutable free = -1
        let mutable i = 0
        while i < mgr.Ephemerals.Length && free < 0 do
            if mgr.Ephemerals.[i].IsNone then free <- i
            i <- i + 1
        if free < 0 then Error "ephemeral instance limit reached"
        else
            let instId = mgr.NextInstanceId
            match createInstance mgr.Launcher instId EphemeralNt name mgr.SystemImageDigest pageBudget threadBudget 1 with
            | Error e -> Error e
            | Ok inst ->
                mgr.NextInstanceId <- instId + 1
                mgr.Ephemerals.[free] <- Some inst
                Ok instId

/// Atomically tear down an Ephemeral NT instance and verify 100% budget recovery.
/// Refuses instanceId <= 0 (use resetSystem for System NT).
let killEphemeral (mgr: SystemNtManager) (instanceId: int) : bool =
    if instanceId <= 0 then false
    else
        let mutable i = 0
        let mutable idx = -1
        while i < mgr.Ephemerals.Length && idx < 0 do
            match mgr.Ephemerals.[i] with
            | Some inst when inst.Id = instanceId -> idx <- i
            | _ -> ()
            i <- i + 1
        if idx < 0 then false
        else
            match mgr.Ephemerals.[idx] with
            | None -> false
            | Some inst ->
                let recovered = teardownInstance inst mgr.Rootless
                mgr.Ephemerals.[idx] <- None
                recovered

/// Launch an isolated NT application inside the specified instance (0 = System NT,
/// >= 1 = Ephemeral NT). Mounts ONLY the explicitly supplied ServiceGrants.
let launchApp (mgr: SystemNtManager) (instanceId: int) (spec: AppSpec) (grants: ServiceGrants) : Result<int, string> =
    if not (isValidAppName spec.Name) then Error "invalid app name"
    elif spec.PageBudget <= 0 || spec.ThreadBudget <= 0 then Error "invalid app budget"
    else
        match findInstance mgr instanceId with
        | None -> Error "instance not found"
        | Some inst ->
            let mutable slot = -1
            let mutable i = 0
            while i < inst.Sessions.Length && slot < 0 do
                if inst.Sessions.[i].IsNone then slot <- i
                i <- i + 1
            if slot < 0 then Error "session limit reached"
            else
                let capSess = NtCapBridge.createIsolatedSession mgr.Launcher eventRights
                match NtCapBridge.createNestedJob mgr.Launcher inst.RootJob spec.PageBudget 1 spec.ThreadBudget NtCapBridge.rightAllJob with
                | NtCapBridge.CapErr e ->
                    NtCapBridge.retireSession capSess e
                    if e = NtCapBridge.statusQuotaExceeded then Error "quota exceeded"
                    else Error "job creation failed"
                | NtCapBridge.CapOk job ->
                    if NtCapBridge.assignToJob job capSess 0 0 <> success then
                        NtCapBridge.terminateJob job NtCapBridge.statusProcessIsTerminating |> ignore
                        NtCapBridge.retireSession capSess accessDenied
                        Error "job assignment failed"
                    else
                        let sid = mgr.NextSessionId
                        mgr.NextSessionId <- sid + 1
                        let sess = {
                            SessionId = sid
                            InstanceId = inst.Id
                            InstanceGen = inst.Generation
                            InstanceKind = inst.Kind
                            AppName = spec.Name
                            Subsystem = spec.Subsystem
                            PageBudget = spec.PageBudget
                            ThreadBudget = spec.ThreadBudget
                            CapSession = capSess
                            Job = job
                            Devices = Array.create maxDeviceGrantsPerSession None
                            DeviceCount = 0
                            Active = true
                        }
                        let mutable mountErr = ""
                        let devRW = (int NtCapBridge.rightRead ||| int NtCapBridge.rightWrite ||| int NtCapBridge.rightIoctl) * 1<access>
                        let devRI = (int NtCapBridge.rightRead ||| int NtCapBridge.rightIoctl) * 1<access>
                        let devWI = (int NtCapBridge.rightWrite ||| int NtCapBridge.rightIoctl) * 1<access>
                        match grants.NetBackend with
                        | Some backend when mountErr = "" ->
                            let (netHandler, netRevoke) = makeNetDeviceHandler backend
                            match mountDeviceOnSession mgr sess "Net" "Net/1" devRW [| 0; 1; 2; 3; 4; 5; 6 |] netHandler (Some netRevoke) with
                            | Ok () -> ()
                            | Error e -> mountErr <- e
                        | _ -> ()
                        match grants.LogSink with
                        | Some sink when mountErr = "" ->
                            let logHandler = makeLogDeviceHandler sink
                            match mountDeviceOnSession mgr sess "Log" "Log/1" devWI [| 0; 1 |] logHandler None with
                            | Ok () -> ()
                            | Error e -> mountErr <- e
                        | _ -> ()
                        match grants.FontCatalog with
                        | Some fn when mountErr = "" ->
                            match mountDeviceOnSession mgr sess "Fonts" "Fonts/1" devRI [| 0; 1; 2 |] fn None with
                            | Ok () -> ()
                            | Error e -> mountErr <- e
                        | _ -> ()
                        match grants.Packages with
                        | Some fn when mountErr = "" ->
                            match mountDeviceOnSession mgr sess "Packages" "Packages/1" devRI [| 0; 1; 2 |] fn None with
                            | Ok () -> ()
                            | Error e -> mountErr <- e
                        | _ -> ()
                        match grants.Clipboard with
                        | Some fn when mountErr = "" ->
                            match mountDeviceOnSession mgr sess "Clipboard" "Clipboard/1" devRW [| 0; 1; 2 |] fn None with
                            | Ok () -> ()
                            | Error e -> mountErr <- e
                        | _ -> ()
                        if mountErr <> "" then
                            revokeAllSessionDevices sess
                            NtCapBridge.terminateJob sess.Job NtCapBridge.statusProcessIsTerminating |> ignore
                            NtCapBridge.retireSession sess.CapSession accessDenied
                            Error mountErr
                        else
                            inst.Sessions.[slot] <- Some sess
                            Ok sid

/// Lookup the isolated NtCapBridge.CapSession for an active application session.
let tryGetCapSession (mgr: SystemNtManager) (sessionId: int) : NtCapBridge.CapSession option =
    match findSessionWithInstance mgr sessionId with
    | Some (_, _, sess) -> Some sess.CapSession
    | None -> None

/// Explicitly revoke one mounted \Device\RbtCap\<deviceName> grant live on a
/// running session without terminating the app.
let revokeDevice (mgr: SystemNtManager) (sessionId: int) (deviceName: string) : bool =
    match findSessionWithInstance mgr sessionId with
    | None -> false
    | Some (_, _, sess) ->
        let mutable i = 0
        let mutable found = false
        while i < sess.DeviceCount && not found do
            match sess.Devices.[i] with
            | Some recd when not recd.Revoked && sameAsciiCI recd.Name deviceName ->
                recd.Revoked <- true
                NtCapBridge.revokeDeviceGrant recd.Grant
                match recd.RevokeHook with
                | Some f -> f ()
                | None -> ()
                found <- true
            | _ -> ()
            i <- i + 1
        found

/// Inject a single-file Powerbox VfsScope grant (\??\Powerbox\<alias>) into a session.
let powerboxGrantFile
    (mgr: SystemNtManager)
    (sessionId: int)
    (backing: VfsScope.Grant)
    (chosenPath: string)
    (ntAlias: string)
    (writable: bool)
    : Result<NtCapBridge.FileGrant, string> =
    match findSessionWithInstance mgr sessionId with
    | None -> Error "session not found"
    | Some (_, _, sess) ->
        match NtCapBridge.powerboxOpenFile mgr.Launcher sess.CapSession backing chosenPath ntAlias writable with
        | NtCapBridge.CapOk fg -> Ok fg
        | NtCapBridge.CapErr e when e = NtCapBridge.statusObjectNameInvalid -> Error "invalid path"
        | NtCapBridge.CapErr e when e = nameNotFound -> Error "file not found"
        | NtCapBridge.CapErr _ -> Error "access denied"

/// Inject a single-file Powerbox VfsScope save target (\??\Powerbox\<alias>).
let powerboxSaveFile
    (mgr: SystemNtManager)
    (sessionId: int)
    (backing: VfsScope.Grant)
    (chosenPath: string)
    (ntAlias: string)
    : Result<NtCapBridge.FileGrant, string> =
    match findSessionWithInstance mgr sessionId with
    | None -> Error "session not found"
    | Some (_, _, sess) ->
        match NtCapBridge.powerboxSaveFile mgr.Launcher sess.CapSession backing chosenPath ntAlias with
        | NtCapBridge.CapOk fg -> Ok fg
        | NtCapBridge.CapErr e when e = NtCapBridge.statusObjectNameInvalid -> Error "invalid path"
        | NtCapBridge.CapErr _ -> Error "access denied"

/// Mount \Device\RbtCap\Picker on one running session, backed by the trusted
/// host's Powerbox client. Host only: the app gets opaque aliases for files the
/// user approves, never the client or a VfsScope grant. `runModal` runs during the
/// app's request and must answer the prompt. Without editOpen, Open is read-only.
let bindPowerboxPicker
    (mgr: SystemNtManager)
    (sessionId: int)
    (client: Powerbox.Client)
    (editOpen: bool)
    (runModal: unit -> unit)
    : Result<unit, string> =
    match findSessionWithInstance mgr sessionId with
    | None -> Error "session not found"
    | Some (_, _, sess) ->
        let status = NtCapBridge.mountPowerboxPicker mgr.Launcher sess.CapSession client editOpen runModal
        if status = success then Ok ()
        elif status = nameCollision then Error "picker already bound"
        else Error "access denied"

/// Live-revoke a previously injected Powerbox single-file grant.
let revokeFileGrant (grant: NtCapBridge.FileGrant) : unit =
    NtCapBridge.revokeFileGrant grant

/// Create and mount an explicit attenuated SharedEventGrant between two sessions
/// inside the SAME instance. Cross-instance sharing (e.g. System NT <-> Ephemeral NT)
/// is explicitly rejected.
let shareEvent
    (mgr: SystemNtManager)
    (srcSessionId: int)
    (dstSessionId: int)
    (name: string)
    (dstRights: int<access>)
    : Result<NtCapBridge.SharedEventGrant * NtCapBridge.SharedEventGrant, string> =
    match findSessionWithInstance mgr srcSessionId, findSessionWithInstance mgr dstSessionId with
    | None, _ | _, None -> Error "session not found"
    | Some (srcInst, _, srcSess), Some (dstInst, _, dstSess) ->
        if srcInst.Id <> dstInst.Id || srcInst.Generation <> dstInst.Generation then
            Error "cross-instance event sharing denied"
        else
            match NtCapBridge.createSharedEventGrant mgr.Launcher name true false eventRights with
            | NtCapBridge.CapErr _ -> Error "invalid shared event"
            | NtCapBridge.CapOk srcGrant ->
                match NtCapBridge.attenuateSharedEventGrant mgr.Launcher srcGrant dstRights with
                | NtCapBridge.CapErr _ ->
                    NtCapBridge.revokeSharedEventCore srcGrant
                    Error "invalid attenuated rights"
                | NtCapBridge.CapOk dstGrant ->
                    if NtCapBridge.mountSharedEvent srcSess.CapSession name srcGrant eventRights <> success then
                        NtCapBridge.revokeSharedEventCore srcGrant
                        Error "failed to mount shared event on source"
                    elif NtCapBridge.mountSharedEvent dstSess.CapSession name dstGrant dstRights <> success then
                        NtCapBridge.unmountSharedEvent srcSess.CapSession name |> ignore
                        NtCapBridge.revokeSharedEventCore srcGrant
                        Error "failed to mount shared event on destination"
                    else
                        Ok (srcGrant, dstGrant)

/// Create an isolated rootless top-level or dialog window bound to an active session.
let createRootlessToplevel
    (mgr: SystemNtManager)
    (sessionId: int)
    (hwnd: int64)
    (role: NtRootlessSurface.WindowRole)
    (x: int)
    (y: int)
    (w: int)
    (h: int)
    : NtCapBridge.CapResult<NtRootlessSurface.RootlessWindow> =
    match findSessionWithInstance mgr sessionId with
    | None -> NtCapBridge.CapErr invalidHandle
    | Some (inst, _, _) ->
        let marking = NtRootlessSurface.markingForInstance inst.Id
        NtRootlessSurface.createToplevel mgr.Rootless sessionId inst.Id hwnd role x y w h marking

/// Create an owner-relative rootless popup bound to an owner surface in the same session.
let createRootlessPopup
    (mgr: SystemNtManager)
    (sessionId: int)
    (hwnd: int64)
    (ownerSurfaceId: int)
    (relX: int)
    (relY: int)
    (w: int)
    (h: int)
    : NtCapBridge.CapResult<NtRootlessSurface.RootlessWindow> =
    match findSessionWithInstance mgr sessionId with
    | None -> NtCapBridge.CapErr invalidHandle
    | Some _ ->
        NtRootlessSurface.createPopup mgr.Rootless sessionId hwnd ownerSurfaceId relX relY w h

/// Present a dirty rectangle for a rootless surface owned by the given session.
let presentRootless
    (mgr: SystemNtManager)
    (sessionId: int)
    (surfaceId: int)
    (dx: int)
    (dy: int)
    (dw: int)
    (dh: int)
    : NtCapBridge.CapResult<NtRootlessSurface.RootlessWindow> =
    match findSessionWithInstance mgr sessionId with
    | None -> NtCapBridge.CapErr invalidHandle
    | Some _ ->
        NtRootlessSurface.present mgr.Rootless sessionId surfaceId dx dy dw dh

/// Deliver an input event into the bounded queue of a session-owned rootless window.
let deliverRootlessInput
    (mgr: SystemNtManager)
    (sessionId: int)
    (surfaceId: int)
    (ev: NtRootlessSurface.InputEvent)
    : NtCapBridge.CapResult<unit> =
    match findSessionWithInstance mgr sessionId with
    | None -> NtCapBridge.CapErr invalidHandle
    | Some _ ->
        NtRootlessSurface.deliverInput mgr.Rootless sessionId surfaceId ev

/// Poll the next FIFO input event for a session-owned rootless window.
let pollRootlessInput
    (mgr: SystemNtManager)
    (sessionId: int)
    (surfaceId: int)
    : NtCapBridge.CapResult<NtRootlessSurface.InputEvent option> =
    match findSessionWithInstance mgr sessionId with
    | None -> NtCapBridge.CapErr invalidHandle
    | Some _ ->
        NtRootlessSurface.pollInput mgr.Rootless sessionId surfaceId

/// List all active rootless windows owned by the given session.
let listSessionWindows (mgr: SystemNtManager) (sessionId: int) : NtRootlessSurface.RootlessWindow[] =
    match findSessionWithInstance mgr sessionId with
    | None -> [||]
    | Some _ -> NtRootlessSurface.listWindows mgr.Rootless sessionId

/// Atomically terminate one application session via cascade Job teardown and
/// verify its reserved budget returns to the owning instance's RootJob.
let terminateApp (mgr: SystemNtManager) (sessionId: int) : bool =
    match findSessionWithInstance mgr sessionId with
    | None -> false
    | Some (inst, slot, sess) ->
        let beforePages = instanceUsedPages inst
        sess.Active <- false
        NtRootlessSurface.destroySessionWindows mgr.Rootless sessionId |> ignore
        revokeAllSessionDevices sess
        let t = NtCapBridge.terminateJob sess.Job NtCapBridge.statusProcessIsTerminating
        NtCapBridge.retireSession sess.CapSession NtCapBridge.statusProcessIsTerminating
        inst.Sessions.[slot] <- None
        let afterPages = instanceUsedPages inst
        t = success &&
        not (NtCapBridge.isJobLive sess.Job) &&
        not (NtCapBridge.isSessionActive sess.CapSession) &&
        afterPages = beforePages - sess.PageBudget

// ----------------------------------------------------------------------------
// Status & session listing snapshots
// ----------------------------------------------------------------------------

let statusSnapshot (mgr: SystemNtManager) : SystemStatus =
    let mutEphCount =
        let mutable n = 0
        let mutable i = 0
        while i < mgr.Ephemerals.Length do
            match mgr.Ephemerals.[i] with
            | Some inst when inst.Active -> n <- n + 1
            | _ -> ()
            i <- i + 1
        n
    let totalPages =
        let mutable p = instanceUsedPages mgr.System
        let mutable i = 0
        while i < mgr.Ephemerals.Length do
            match mgr.Ephemerals.[i] with
            | Some inst when inst.Active -> p <- p + instanceUsedPages inst
            | _ -> ()
            i <- i + 1
        p
    {
        SystemActive = mgr.System.Active
        SystemSessions = countActiveSessions mgr.System
        EphemeralCount = mutEphCount
        TotalPagesUsed = totalPages
        Stateless = true
        SystemGeneration = mgr.SystemGeneration
    }

let listSessionSnapshots (mgr: SystemNtManager) : SessionSnapshot[] =
    let countInst (inst: NtInstance) = countActiveSessions inst
    let mutable total = countInst mgr.System
    let mutable i = 0
    while i < mgr.Ephemerals.Length do
        match mgr.Ephemerals.[i] with
        | Some inst -> total <- total + countInst inst
        | None -> ()
        i <- i + 1
    let out = Array.zeroCreate<SessionSnapshot> total
    let mutable k = 0
    let fill (inst: NtInstance) =
        if inst.Active then
            let mutable j = 0
            while j < inst.Sessions.Length do
                match inst.Sessions.[j] with
                | Some s when s.Active ->
                    out.[k] <- {
                        SessionId = s.SessionId
                        InstanceId = s.InstanceId
                        InstanceKind = instanceKindToString s.InstanceKind
                        Name = s.AppName
                        Subsystem = subsystemToString s.Subsystem
                        PageBudget = s.PageBudget
                        ThreadBudget = s.ThreadBudget
                        Active = s.Active
                    }
                    k <- k + 1
                | _ -> ()
                j <- j + 1
    fill mgr.System
    i <- 0
    while i < mgr.Ephemerals.Length do
        match mgr.Ephemerals.[i] with
        | Some inst -> fill inst
        | None -> ()
        i <- i + 1
    out

// ----------------------------------------------------------------------------
// CapRpc "SystemNt/1" service surface (both RVal dispatch and native Value)
// ----------------------------------------------------------------------------

let private methodSigs () : CapRpc.Signature[] =
    [|
        { Name = "status";           Id = 2; Input = CapRpc.emptyKind; Output = CapRpc.recordKind }
        { Name = "launch_app";       Id = 3; Input = CapRpc.textKind;  Output = CapRpc.wordKind }
        { Name = "launch_ephemeral"; Id = 4; Input = CapRpc.textKind;  Output = CapRpc.wordKind }
        { Name = "list_sessions";    Id = 5; Input = CapRpc.emptyKind; Output = CapRpc.listKind }
        { Name = "kill_session";     Id = 6; Input = CapRpc.wordKind;  Output = CapRpc.emptyKind }
        { Name = "kill_ephemeral";   Id = 7; Input = CapRpc.wordKind;  Output = CapRpc.emptyKind }
        { Name = "reset_system";     Id = 8; Input = CapRpc.emptyKind; Output = CapRpc.emptyKind }
    |]

/// Pure RVal dispatch for "SystemNt/1" — identical semantics on HOST_TEST and rbtc.
let dispatchRVal
    (mgr: SystemNtManager)
    (defaultGrants: unit -> ServiceGrants)
    (methodId: int)
    (arg: CapRpc.RVal)
    : CapRpc.RVal =
    if methodId = 0 then
        let sigs = methodSigs ()
        match arg with
        | CapRpc.RWord -1L -> CapRpc.RText "SystemNt/1"
        | CapRpc.RWord n when n >= 0L && n < int64 sigs.Length -> CapRpc.RDescription sigs.[int n]
        | _ -> CapRpc.RError rpcUnknown
    elif methodId = 1 then
        CapRpc.REmpty
    elif methodId = 2 then
        match arg with
        | CapRpc.REmpty ->
            let st = statusSnapshot mgr
            CapRpc.RRecord [|
                ("system_active", CapRpc.RBool st.SystemActive)
                ("system_sessions", CapRpc.RWord (int64 st.SystemSessions))
                ("ephemeral_count", CapRpc.RWord (int64 st.EphemeralCount))
                ("total_pages_used", CapRpc.RWord (int64 st.TotalPagesUsed))
                ("stateless", CapRpc.RBool st.Stateless)
                ("system_generation", CapRpc.RWord (int64 st.SystemGeneration))
            |]
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 3 then
        match arg with
        | CapRpc.RText raw ->
            match parseLaunchAppSpec raw with
            | Error _ -> CapRpc.RError rpcBadType
            | Ok spec ->
                match launchApp mgr 0 spec (defaultGrants ()) with
                | Ok sid -> CapRpc.RWord (int64 sid)
                | Error msg when msg = "quota exceeded" -> CapRpc.RError rpcExhausted
                | Error _ -> CapRpc.RError rpcDenied
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 4 then
        match arg with
        | CapRpc.RText raw ->
            match parseLaunchEphemeralSpec raw with
            | Error _ -> CapRpc.RError rpcBadType
            | Ok (name, pages) ->
                match spawnEphemeral mgr name pages mgr.EphemeralDefaultThreads with
                | Ok iid -> CapRpc.RWord (int64 iid)
                | Error msg when msg = "ephemeral instance limit reached" -> CapRpc.RError rpcExhausted
                | Error _ -> CapRpc.RError rpcDenied
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 5 then
        match arg with
        | CapRpc.REmpty ->
            let snaps = listSessionSnapshots mgr
            let items = Array.zeroCreate<CapRpc.RVal> snaps.Length
            let mutable i = 0
            while i < snaps.Length do
                let s = snaps.[i]
                items.[i] <- CapRpc.RRecord [|
                    ("session_id", CapRpc.RWord (int64 s.SessionId))
                    ("instance_id", CapRpc.RWord (int64 s.InstanceId))
                    ("instance_kind", CapRpc.RText s.InstanceKind)
                    ("name", CapRpc.RText s.Name)
                    ("subsystem", CapRpc.RText s.Subsystem)
                    ("page_budget", CapRpc.RWord (int64 s.PageBudget))
                    ("thread_budget", CapRpc.RWord (int64 s.ThreadBudget))
                    ("active", CapRpc.RBool s.Active)
                |]
                i <- i + 1
            CapRpc.RList items
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 6 then
        match arg with
        | CapRpc.RWord sid64 ->
            if sid64 <= 0L || sid64 > 0x7FFFFFFFL then CapRpc.RError rpcBadType
            elif terminateApp mgr (int sid64) then CapRpc.REmpty
            else CapRpc.RError rpcUnknown
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 7 then
        match arg with
        | CapRpc.RWord iid64 ->
            if iid64 <= 0L || iid64 > 0x7FFFFFFFL then CapRpc.RError rpcBadType
            elif killEphemeral mgr (int iid64) then CapRpc.REmpty
            else CapRpc.RError rpcUnknown
        | _ -> CapRpc.RError rpcBadType
    elif methodId = 8 then
        match arg with
        | CapRpc.REmpty ->
            if resetSystem mgr then CapRpc.REmpty
            else CapRpc.RError rpcClosed
        | _ -> CapRpc.RError rpcBadType
    else
        CapRpc.RError rpcUnknown

#if !HOST_TEST
/// Expose a SystemNtManager as a native CapRpc "SystemNt/1" service capability.
let capRpcService (mgr: SystemNtManager) (defaultGrants: unit -> ServiceGrants) : CapRpc.Value =
    CapRpc.service "SystemNt/1" [|
        CapRpc.methodOf 2 "status" CapRpc.emptyKind CapRpc.recordKind (fun _ ->
            let st = statusSnapshot mgr
            CapRpc.Record [|
                ("system_active", CapRpc.Bool st.SystemActive)
                ("system_sessions", CapRpc.Word (int64 st.SystemSessions))
                ("ephemeral_count", CapRpc.Word (int64 st.EphemeralCount))
                ("total_pages_used", CapRpc.Word (int64 st.TotalPagesUsed))
                ("stateless", CapRpc.Bool st.Stateless)
                ("system_generation", CapRpc.Word (int64 st.SystemGeneration))
            |])
        CapRpc.methodOf 3 "launch_app" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parseLaunchAppSpec raw with
                | Error _ -> CapRpc.Error CapRpc.badType
                | Ok spec ->
                    match launchApp mgr 0 spec (defaultGrants ()) with
                    | Ok sid -> CapRpc.Word (int64 sid)
                    | Error msg when msg = "quota exceeded" -> CapRpc.Error CapRpc.exhausted
                    | Error _ -> CapRpc.Error CapRpc.denied
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 4 "launch_ephemeral" CapRpc.textKind CapRpc.wordKind (fun arg ->
            match arg with
            | CapRpc.Text raw ->
                match parseLaunchEphemeralSpec raw with
                | Error _ -> CapRpc.Error CapRpc.badType
                | Ok (name, pages) ->
                    match spawnEphemeral mgr name pages mgr.EphemeralDefaultThreads with
                    | Ok iid -> CapRpc.Word (int64 iid)
                    | Error msg when msg = "ephemeral instance limit reached" -> CapRpc.Error CapRpc.exhausted
                    | Error _ -> CapRpc.Error CapRpc.denied
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 5 "list_sessions" CapRpc.emptyKind CapRpc.listKind (fun _ ->
            let snaps = listSessionSnapshots mgr
            let items = Array.zeroCreate<CapRpc.Value> snaps.Length
            let mutable i = 0
            while i < snaps.Length do
                let s = snaps.[i]
                items.[i] <- CapRpc.Record [|
                    ("session_id", CapRpc.Word (int64 s.SessionId))
                    ("instance_id", CapRpc.Word (int64 s.InstanceId))
                    ("instance_kind", CapRpc.Text s.InstanceKind)
                    ("name", CapRpc.Text s.Name)
                    ("subsystem", CapRpc.Text s.Subsystem)
                    ("page_budget", CapRpc.Word (int64 s.PageBudget))
                    ("thread_budget", CapRpc.Word (int64 s.ThreadBudget))
                    ("active", CapRpc.Bool s.Active)
                |]
                i <- i + 1
            CapRpc.List items)
        CapRpc.methodOf 6 "kill_session" CapRpc.wordKind CapRpc.emptyKind (fun arg ->
            match arg with
            | CapRpc.Word sid64 ->
                if sid64 <= 0L || sid64 > 0x7FFFFFFFL then CapRpc.Error CapRpc.badType
                elif terminateApp mgr (int sid64) then CapRpc.Empty
                else CapRpc.Error CapRpc.unknown
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 7 "kill_ephemeral" CapRpc.wordKind CapRpc.emptyKind (fun arg ->
            match arg with
            | CapRpc.Word iid64 ->
                if iid64 <= 0L || iid64 > 0x7FFFFFFFL then CapRpc.Error CapRpc.badType
                elif killEphemeral mgr (int iid64) then CapRpc.Empty
                else CapRpc.Error CapRpc.unknown
            | _ -> CapRpc.Error CapRpc.badType)
        CapRpc.methodOf 8 "reset_system" CapRpc.emptyKind CapRpc.emptyKind (fun _ ->
            if resetSystem mgr then CapRpc.Empty
            else CapRpc.Error CapRpc.closed)
    |]
#endif

// ----------------------------------------------------------------------------
// Deterministic KVM / Host boot probe
// ----------------------------------------------------------------------------

let private makeMockNetBackend () : NetCap.NetBackend * (unit -> bool) * (unit -> int) =
    let mutable nextId = 10L
    let mutable closedCount = 0
    let mutable closeAllCalled = false
    let backend : NetCap.NetBackend = {
        TcpListen = fun port ->
            if port < 1 || port > 65535 then NetCap.Err rpcBadType
            else
                let id = nextId
                nextId <- nextId + 1L
                NetCap.Ok id
        TcpAccept = fun _ -> NetCap.Ok None
        TcpRecv = fun _ _ -> NetCap.Ok (Some (asciiToBytes "PONG"))
        TcpSend = fun _ data -> NetCap.Ok data.Length
        TcpClose = fun _ -> closedCount <- closedCount + 1
        TcpPoll = fun _ mask -> mask &&& (NetCap.pollIn ||| NetCap.pollOut)
        Status = fun () ->
            NetCap.Ok {
                LocalIp = 0x0A00020Fu
                GatewayIp = 0x0A000202u
                Configured = true
                LinkMbps = 1000
            }
        CloseAll = fun () -> closeAllCalled <- true
    }
    (backend, (fun () -> closeAllCalled), (fun () -> closedCount))

let bootProbe () : bool =
    let mgr = createManager "sha256:system-nt-ro-v1" 128 64
    let (mockNet, netClosedAll, netCloseCount) = makeMockNetBackend ()
    let mutable lastLog = ""
    let logSink s = lastLog <- s
    let fontsH = NtCapBridge.fontsService [| "Inter"; "DejaVu Sans" |]
    let pkgsH = NtCapBridge.packagesService [| "rbt-calc"; "rbt-notes" |]
    let clipState = NtCapBridge.createClipboardState ()
    let clipH = NtCapBridge.clipboardService clipState

    let devRW = (int NtCapBridge.rightRead ||| int NtCapBridge.rightWrite ||| int NtCapBridge.rightIoctl) * 1<access>
    let devRI = (int NtCapBridge.rightRead ||| int NtCapBridge.rightIoctl) * 1<access>
    let devWI = (int NtCapBridge.rightWrite ||| int NtCapBridge.rightIoctl) * 1<access>

    let grantsA : ServiceGrants = {
        NetBackend = Some mockNet
        LogSink = Some logSink
        FontCatalog = Some fontsH
        Clipboard = Some clipH
        Packages = Some pkgsH
    }
    let specA : AppSpec = { Name = "appA"; Subsystem = Win32GuiSubsystem; PageBudget = 24; ThreadBudget = 4 }
    let specB : AppSpec = { Name = "appB"; Subsystem = NativeSubsystem; PageBudget = 16; ThreadBudget = 2 }

    let coreOk =
        match launchApp mgr 0 specA grantsA, launchApp mgr 0 specB noGrants with
        | Ok sidA, Ok sidB ->
            match tryGetCapSession mgr sidA, tryGetCapSession mgr sidB with
            | Some sA, Some sB ->
                // 1. Private \BaseNamedObjects isolation
                let evA = NtCapBridge.createLocalEvent sA "OnlyA" eventRights true false
                let leakB = NtCapBridge.openLocalEvent sB "OnlyA" synchronize
                let nsIso =
                    NtCapBridge.namespaceId sA <> NtCapBridge.namespaceId sB &&
                    evA.Status = success &&
                    leakB.Status = nameNotFound

                // 2. Explicit attenuated cross-session sharing + live revocation
                let shareOk =
                    match shareEvent mgr sidA sidB "AppBus" synchronize with
                    | Error _ -> false
                    | Ok (_, dstG) ->
                        let hA = NtCapBridge.openSharedEvent sA "AppBus" eventRights
                        let hB = NtCapBridge.openSharedEvent sB "AppBus" synchronize
                        let hBEsc = NtCapBridge.openSharedEvent sB "AppBus" modify
                        let sigOk =
                            hA.Status = success && hB.Status = success && hBEsc.Status = accessDenied &&
                            NtCapBridge.setSharedEvent sA hA.Handle = success &&
                            NtCapBridge.pollSharedEvent sB hB.Handle = success &&
                            NtCapBridge.setSharedEvent sB hB.Handle = accessDenied
                        NtCapBridge.revokeSharedEventGrant dstG
                        let revOk = NtCapBridge.pollSharedEvent sB hB.Handle = accessDenied
                        sigOk && revOk

                // 3. Deny-by-default ungranted devices on B; granted Net + Log + Fonts + Packages + Clipboard on A
                let ungrantedB =
                    (NtCapBridge.openDevice sB @"\Device\RbtCap\Net" devRW).Status = accessDenied &&
                    (NtCapBridge.openDevice sB @"\Device\RbtCap\Log" devWI).Status = accessDenied &&
                    (NtCapBridge.openDevice sB @"\Device\RbtCap\Fonts" devRI).Status = accessDenied &&
                    (NtCapBridge.openDevice sB @"\Device\RbtCap\Packages" devRI).Status = accessDenied &&
                    (NtCapBridge.openDevice sB @"\Device\RbtCap\Clipboard" devRW).Status = accessDenied

                let hNet = NtCapBridge.openDevice sA @"\Device\RbtCap\Net" devRW
                let nDesc = NtCapBridge.ioControl sA hNet.Handle netIoctlDescribe [||]
                let nStat = NtCapBridge.ioControl sA hNet.Handle netIoctlStatus [||]
                let nListen = NtCapBridge.ioControl sA hNet.Handle netIoctlListen (asciiToBytes "8080")
                let nBadPort = NtCapBridge.ioControl sA hNet.Handle netIoctlListen (asciiToBytes "99999")
                let nSend =
                    if nListen.Status = success then
                        NtCapBridge.ioControl sA hNet.Handle netIoctlSend (asciiToBytes (bytesToAscii nListen.Data + ":PING"))
                    else { Status = invalidHandle; Data = [||] }
                let nRecv =
                    if nListen.Status = success then
                        NtCapBridge.ioControl sA hNet.Handle netIoctlRecv (asciiToBytes (bytesToAscii nListen.Data + ":16"))
                    else { Status = invalidHandle; Data = [||] }
                let nRevokedOk = revokeDevice mgr sidA "Net"
                let nAfterRev = NtCapBridge.ioControl sA hNet.Handle netIoctlStatus [||]
                let netOk =
                    hNet.Status = success &&
                    nDesc.Status = success && bytesToAscii nDesc.Data = "Net/1" &&
                    nStat.Status = success &&
                    nListen.Status = success &&
                    nBadPort.Status = invalidParameter &&
                    nSend.Status = success && bytesToAscii nSend.Data = "4" &&
                    nRecv.Status = success && bytesToAscii nRecv.Data = "PONG" &&
                    nRevokedOk && netClosedAll () && netCloseCount () >= 1 &&
                    nAfterRev.Status = accessDenied

                let hLog = NtCapBridge.openDevice sA @"\Device\RbtCap\Log" devWI
                let lWr = NtCapBridge.ioControl sA hLog.Handle logIoctlWrite (asciiToBytes "nt-boot")
                let logOk = hLog.Status = success && lWr.Status = success && lastLog = "nt-boot"

                let hFont = NtCapBridge.openDevice sA @"\Device\RbtCap\Fonts" devRI
                let fDesc = NtCapBridge.ioControl sA hFont.Handle 0 [||]
                let hPkg = NtCapBridge.openDevice sA @"\Device\RbtCap\Packages" devRI
                let pDesc = NtCapBridge.ioControl sA hPkg.Handle 0 [||]
                let hClip = NtCapBridge.openDevice sA @"\Device\RbtCap\Clipboard" devRW
                let cDesc = NtCapBridge.ioControl sA hClip.Handle 0 [||]
                let svcOk =
                    hFont.Status = success && fDesc.Status = success && bytesToAscii fDesc.Data = "Fonts/1" &&
                    hPkg.Status = success && pDesc.Status = success && bytesToAscii pDesc.Data = "Packages/1" &&
                    hClip.Status = success && cDesc.Status = success && bytesToAscii cDesc.Data = "Clipboard/1"

                // 4. Powerbox VfsScope single-file grant + traversal rejection + live revocation
                let prov = VfsScope.createMemProvider ()
                let pboxOk =
                    match VfsScope.issueRootGrant prov 1L "" VfsScope.ReadWrite 4096L 8 with
                    | VfsScope.Err _ -> false
                    | VfsScope.Ok vfsRoot ->
                        VfsScope.write vfsRoot "doc.txt" (asciiToBytes "pbox-ok") |> ignore
                        VfsScope.write vfsRoot "secret.txt" (asciiToBytes "nope") |> ignore
                        let trav = powerboxGrantFile mgr sidA vfsRoot "../secret.txt" @"\??\Powerbox\bad.txt" false
                        let amb = NtCapBridge.openMountedFile sA @"C:\secret.txt" NtVfsBridge.OpenRead
                        match powerboxGrantFile mgr sidA vfsRoot "doc.txt" @"\??\Powerbox\doc.txt" false with
                        | Error _ -> false
                        | Ok fg ->
                            let hF = NtCapBridge.openMountedFile sA @"\??\Powerbox\doc.txt" NtVfsBridge.OpenRead
                            let hSib = NtCapBridge.openMountedFile sA @"\??\Powerbox\secret.txt" NtVfsBridge.OpenRead
                            let rd = NtCapBridge.readMountedFile sA hF.Handle 0L 32
                            revokeFileGrant fg
                            let rdRev = NtCapBridge.readMountedFile sA hF.Handle 0L 32
                            (match trav with Error _ -> true | Ok _ -> false) &&
                            amb.Status = accessDenied &&
                            hF.Status = success &&
                            hSib.Status = accessDenied &&
                            rd.Status = success && bytesToAscii rd.Data = "pbox-ok" &&
                            rdRev.Status = accessDenied

                // 5. Ephemeral NT isolation + cross-instance shareEvent rejection
                let ephOk =
                    match spawnEphemeral mgr "eph-app" 48 8 with
                    | Error _ -> false
                    | Ok ephId ->
                        match launchApp mgr ephId { Name = "sandbox"; Subsystem = NativeSubsystem; PageBudget = 20; ThreadBudget = 2 } noGrants with
                        | Error _ -> false
                        | Ok sidEph ->
                            let crossDenied =
                                match shareEvent mgr sidA sidEph "CrossBus" synchronize with
                                | Error _ -> true
                                | Ok _ -> false
                            // 5b. Rootless HWND isolation, owner-relative popups, dirty-rect present,
                            //     per-HWND input/configure/close routing, and cascade cleanup
                            let rootlessOk =
                                match createRootlessToplevel mgr sidA 0x1001L NtRootlessSurface.TopLevel 100 200 800 600 with
                                | NtCapBridge.CapErr _ -> false
                                | NtCapBridge.CapOk wA ->
                                    match createRootlessToplevel mgr sidB 0x1001L NtRootlessSurface.TopLevel 400 300 640 480 with
                                    | NtCapBridge.CapErr _ -> false
                                    | NtCapBridge.CapOk wB ->
                                        match createRootlessToplevel mgr sidEph 0x1001L NtRootlessSurface.TopLevel 50 60 500 400 with
                                        | NtCapBridge.CapErr _ -> false
                                        | NtCapBridge.CapOk wE ->
                                            let markOk =
                                                wA.Marking.Label = "SYSTEM NT" && wA.Marking.BorderRgb = 0x2E7CF6u && wA.Marking.ForceBorder &&
                                                wB.Marking.Label = "SYSTEM NT" &&
                                                wE.Marking.Label = "EPHEMERAL NT" && wE.Marking.BorderRgb = 0xF59E0Bu && wE.Marking.ForceBorder
                                            match createRootlessPopup mgr sidA 0x2001L wA.SurfaceId 24 36 200 120 with
                                            | NtCapBridge.CapErr _ -> false
                                            | NtCapBridge.CapOk pA ->
                                                let popupPosOk = pA.ScreenX = 124 && pA.ScreenY = 236 && pA.OwnerSurfaceId = wA.SurfaceId
                                                let crossWinDenied =
                                                    (match createRootlessPopup mgr sidB 0x3001L wA.SurfaceId 10 10 100 100 with
                                                     | NtCapBridge.CapErr e -> e = accessDenied | _ -> false) &&
                                                    (match presentRootless mgr sidB wA.SurfaceId 0 0 100 100 with
                                                     | NtCapBridge.CapErr e -> e = accessDenied | _ -> false) &&
                                                    (match NtRootlessSurface.lookupByHwnd mgr.Rootless sidB 0x2001L with
                                                     | NtCapBridge.CapErr e -> e = accessDenied | _ -> false) &&
                                                    (match deliverRootlessInput mgr sidB wA.SurfaceId (NtRootlessSurface.Key (65, true, 0)) with
                                                     | NtCapBridge.CapErr e -> e = accessDenied | _ -> false) &&
                                                    (match pollRootlessInput mgr sidB wA.SurfaceId with
                                                     | NtCapBridge.CapErr e -> e = accessDenied | _ -> false)
                                                let presOk =
                                                    match presentRootless mgr sidA wA.SurfaceId 10 20 120 80 with
                                                    | NtCapBridge.CapOk wp -> wp.PresentCount = 1 && wp.LastDirtyW = 120 && wp.LastDirtyH = 80
                                                    | NtCapBridge.CapErr _ -> false
                                                let ioOk =
                                                    let d1 = deliverRootlessInput mgr sidA wA.SurfaceId (NtRootlessSurface.PointerMove (12, 34))
                                                    let p1 = pollRootlessInput mgr sidA wA.SurfaceId
                                                    let cfg = NtRootlessSurface.configure mgr.Rootless sidA wA.SurfaceId 900 700
                                                    let p2 = pollRootlessInput mgr sidA wA.SurfaceId
                                                    let cls = NtRootlessSurface.requestClose mgr.Rootless sidA wA.SurfaceId
                                                    let p3 = pollRootlessInput mgr sidA wA.SurfaceId
                                                    (match d1 with NtCapBridge.CapOk () -> true | _ -> false) &&
                                                    (match p1 with NtCapBridge.CapOk (Some (NtRootlessSurface.PointerMove (12, 34))) -> true | _ -> false) &&
                                                    (match cfg with NtCapBridge.CapOk wc -> wc.Width = 900 && wc.Height = 700 | _ -> false) &&
                                                    (match p2 with NtCapBridge.CapOk (Some (NtRootlessSurface.Configure (900, 700))) -> true | _ -> false) &&
                                                    (match cls with NtCapBridge.CapOk wcl -> wcl.CloseRequested | _ -> false) &&
                                                    (match p3 with NtCapBridge.CapOk (Some NtRootlessSurface.CloseRequested) -> true | _ -> false)
                                                markOk && popupPosOk && crossWinDenied && presOk && ioOk &&
                                                wA.SurfaceId <> wB.SurfaceId && wA.SurfaceId <> wE.SurfaceId &&
                                                (listSessionWindows mgr sidA).Length = 2 &&
                                                (listSessionWindows mgr sidB).Length = 1 &&
                                                (listSessionWindows mgr sidEph).Length = 1
                            // Reset System NT while Ephemeral NT stays alive
                            let genBefore = mgr.SystemGeneration
                            let resetOk = resetSystem mgr
                            let stAfterReset = statusSnapshot mgr
                            let ephStillAlive = (tryGetCapSession mgr sidEph).IsSome
                            let sysCleared = (tryGetCapSession mgr sidA).IsNone && (tryGetCapSession mgr sidB).IsNone
                            let sysWinsCleared =
                                (listSessionWindows mgr sidA).Length = 0 &&
                                (listSessionWindows mgr sidB).Length = 0 &&
                                (listSessionWindows mgr sidEph).Length = 1
                            let ephKilled = killEphemeral mgr ephId
                            let allWinsCleared = NtRootlessSurface.countAllWindows mgr.Rootless = 0
                            let termCascadeOk =
                                match launchApp mgr 0 { Name = "termWin"; Subsystem = Win32GuiSubsystem; PageBudget = 8; ThreadBudget = 2 } noGrants with
                                | Error _ -> false
                                | Ok sidT ->
                                    match createRootlessToplevel mgr sidT 0x4001L NtRootlessSurface.TopLevel 10 10 300 200 with
                                    | NtCapBridge.CapErr _ -> false
                                    | NtCapBridge.CapOk wT ->
                                        match createRootlessPopup mgr sidT 0x4002L wT.SurfaceId 5 5 100 80 with
                                        | NtCapBridge.CapErr _ -> false
                                        | NtCapBridge.CapOk _ ->
                                            terminateApp mgr sidT &&
                                            NtRootlessSurface.countAllWindows mgr.Rootless = 0
                            let stFinal = statusSnapshot mgr
                            rootlessOk && crossDenied && resetOk &&
                            stAfterReset.SystemGeneration = genBefore + 1 &&
                            stAfterReset.SystemSessions = 0 &&
                            stAfterReset.EphemeralCount = 1 &&
                            ephStillAlive && sysCleared && sysWinsCleared && ephKilled &&
                            allWinsCleared && termCascadeOk &&
                            stFinal.EphemeralCount = 0 && stFinal.TotalPagesUsed = 0

                nsIso && shareOk && ungrantedB && netOk && logOk && svcOk && pboxOk && ephOk
            | _ -> false
        | _ -> false

    // 6. CapRpc "SystemNt/1" dispatch + RVal1 roundtrip
    let rpcOk =
        let nameRes = dispatchRVal mgr (fun () -> noGrants) 0 (CapRpc.RWord -1L)
        let launchRes = dispatchRVal mgr (fun () -> noGrants) 3 (CapRpc.RText "rpcapp|win32|16")
        let ephRes = dispatchRVal mgr (fun () -> noGrants) 4 (CapRpc.RText "rpceph|32")
        let stRes = dispatchRVal mgr (fun () -> noGrants) 2 CapRpc.REmpty
        let listRes = dispatchRVal mgr (fun () -> noGrants) 5 CapRpc.REmpty
        let rvalRoundtrip =
            match CapRpc.encodeRVal1 stRes with
            | Error _ -> false
            | Ok bytes ->
                match CapRpc.decodeRVal1 bytes with
                | Ok (CapRpc.RRecord _) -> true
                | _ -> false
        let killSessOk =
            match launchRes with
            | CapRpc.RWord sid -> dispatchRVal mgr (fun () -> noGrants) 6 (CapRpc.RWord sid) = CapRpc.REmpty
            | _ -> false
        let killEphOk =
            match ephRes with
            | CapRpc.RWord iid -> dispatchRVal mgr (fun () -> noGrants) 7 (CapRpc.RWord iid) = CapRpc.REmpty
            | _ -> false
        let resetOk = dispatchRVal mgr (fun () -> noGrants) 8 CapRpc.REmpty = CapRpc.REmpty
        let finalSt = statusSnapshot mgr
        let nativeOk =
#if HOST_TEST
            true
#else
            let cap = capRpcService mgr (fun () -> noGrants)
            let desc = CapRpc.invoke cap 0 (CapRpc.Word -1L)
            let stNative = CapRpc.invoke cap 2 CapRpc.Empty
            let rCap = NtRootlessSurface.capRpcService mgr.Rootless
            let rDesc = CapRpc.invoke rCap 0 (CapRpc.Word -1L)
            let descOk = match desc with CapRpc.Text "SystemNt/1" -> true | _ -> false
            let stOk = match stNative with CapRpc.Record _ -> true | _ -> false
            let rDescOk = match rDesc with CapRpc.Text "NtRootless/1" -> true | _ -> false
            descOk && stOk && rDescOk
#endif
        (match nameRes with CapRpc.RText "SystemNt/1" -> true | _ -> false) &&
        (match listRes with CapRpc.RList items -> items.Length = 1 | _ -> false) &&
        rvalRoundtrip && killSessOk && killEphOk && resetOk &&
        finalSt.TotalPagesUsed = 0 && finalSt.SystemSessions = 0 && finalSt.EphemeralCount = 0 &&
        nativeOk

    let allOk = coreOk && rpcOk
    if allOk then emitLine "[SYSTEM-NT] PASS"
    else emitLine "[SYSTEM-NT] FAIL"
    allOk

// ----------------------------------------------------------------------------
// Zero-copy Read-Only Shared Memory Hive View over UserProcess.SharedRegion
//
// Layout matches user/nt/hive/hive.h (`HIVE_RO_VIEW_BYTES = 12288`, 3 x 4 KiB pages):
//   Page 0: HiveSharedHeader (magic=0x4F525648, version=1, generation seqlock,
//           image_bytes=8192, root_cell, io_failed)
//   Page 1: HBASE_BLOCK (4096 B)
//   Page 2: HBIN (4096 B)
//
// NT client processes map all 3 pages strictly UserProcess.ReadOnly so
// RegQueryValueEx / NtQueryValueKey reads hive cells in-place in Ring 3
// with 0 copies and 0 syscalls. Writes go through the hive service and bump
// generation atomically by +2 (odd during publish, even when stable).
// ----------------------------------------------------------------------------

[<Literal>]
let hiveRoViewPages = 3

[<Literal>]
let hiveRoViewBytes = 12288

[<Literal>]
let hiveImageBytes = 8192

[<Literal>]
let hiveRoMagic = 0x4F525648u

[<Literal>]
let hiveRoVersion = 1u

type RoHiveView = {
    Region: UserProcess.SharedRegion
    mutable Generation: uint32
    mutable IoFailed: bool
    mutable Active: bool
}

let private writeLe32 (buf: byte[]) (off: int) (v: uint32) : unit =
    buf.[off]     <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private readLe32 (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off] |||
    (uint32 buf.[off + 1] <<< 8) |||
    (uint32 buf.[off + 2] <<< 16) |||
    (uint32 buf.[off + 3] <<< 24)

let private writeRoHiveHeader (view: RoHiveView) (rootCell: uint32) (gen: uint32) : unit =
#if HOST_TEST
    let p0 = view.Region.HostPages.[0]
    writeLe32 p0 0 hiveRoMagic
    writeLe32 p0 4 hiveRoVersion
    writeLe32 p0 8 gen
    writeLe32 p0 12 (uint32 hiveImageBytes)
    writeLe32 p0 16 rootCell
    writeLe32 p0 20 (if view.IoFailed then 1u else 0u)
#else
    let p0 = view.Region.Frames.[0]
    kWr32 p0 0<bytes> (int hiveRoMagic)
    kWr32 p0 4<bytes> (int hiveRoVersion)
    kWr32 p0 12<bytes> hiveImageBytes
    kWr32 p0 16<bytes> (int rootCell)
    kWr32 p0 20<bytes> (if view.IoFailed then 1 else 0)
    cpuMfence ()
    kWr32 p0 8<bytes> (int gen)
#endif

/// Create a 3-page UserProcess.SharedRegion backing a read-only shared hive view.
let createRoHiveView (owner: UserProcess.Domain) (hiveImage: byte[]) : Result<RoHiveView, string> =
    if hiveImage.Length <> hiveImageBytes then Error "invalid hive image size"
    else
        match UserProcess.createSharedRegion owner hiveRoViewPages with
        | Error _ -> Error "failed to allocate shared hive pages"
        | Ok sr ->
            let rootCell = readLe32 hiveImage 36
            let view = { Region = sr; Generation = 2u; IoFailed = false; Active = true }
#if HOST_TEST
            Array.blit hiveImage 0 sr.HostPages.[1] 0 4096
            Array.blit hiveImage 4096 sr.HostPages.[2] 0 4096
#else
            kCopyArrayBytes sr.Frames.[1] hiveImage 0 4096
            kCopyArrayBytes sr.Frames.[2] hiveImage 4096 4096
#endif
            writeRoHiveHeader view rootCell 2u
            Ok view

/// Publish an updated 8 KiB hive image from the hive service with seqlock generation bump (+2).
let publishRoHiveView (view: RoHiveView) (hiveImage: byte[]) : bool =
    if not view.Active || hiveImage.Length <> hiveImageBytes then false
    else
        let rootCell = readLe32 hiveImage 36
        let writingGen = view.Generation + 1u
        writeRoHiveHeader view rootCell writingGen
#if HOST_TEST
        Array.blit hiveImage 0 view.Region.HostPages.[1] 0 4096
        Array.blit hiveImage 4096 view.Region.HostPages.[2] 0 4096
#else
        kCopyArrayBytes view.Region.Frames.[1] hiveImage 0 4096
        kCopyArrayBytes view.Region.Frames.[2] hiveImage 4096 4096
#endif
        let stableGen = writingGen + 1u
        view.Generation <- stableGen
        writeRoHiveHeader view rootCell stableGen
        true

/// Map a RoHiveView read-only into an NT process (0 copies, strict RO protection).
let mapRoHiveView (proc: UserProcess.UserProc) (view: RoHiveView) (userVa: int64) : Result<int, UserProcess.UserProcessError> =
    if not view.Active then Error UserProcess.Revoked
    else UserProcess.mapSharedRegion proc view.Region userVa 0 hiveRoViewPages UserProcess.PagePerm.ReadOnly

let unmapRoHiveView (proc: UserProcess.UserProc) (userVa: int64) : Result<unit, UserProcess.UserProcessError> =
    UserProcess.unmapSharedRegion proc userVa

let releaseRoHiveView (view: RoHiveView) : unit =
    if view.Active then
        view.Active <- false
        UserProcess.releaseSharedRegion view.Region
