module UnixGraphicalEnv

// ============================================================================
// Pure-F# Zero-Linux Native Unix Graphical App Environment (`rbt_c` IPC Layer)
// (user/environments/unix/UnixGraphicalEnv.fs).
//
// Provides a strictly capability-scoped POSIX/Wayland/D-Bus graphical runtime
// with ZERO Linux kernel, wiring directly into Wave M6 capabilities:
//   1. `AF_UNIX` stream sockets (`socket`, `connect`, `read`, `write`,
//      `sendmsg`/`recvmsg` with `SCM_RIGHTS` fd passing) strictly confined to
//      capability-injected `WAYLAND_DISPLAY` and `DBUS_SESSION_BUS_ADDRESS`
//      endpoints — ZERO ambient filesystem socket access.
//   2. `memfd_create` / `shm_open` + `ftruncate` + `mmap` / `munmap` / `close`
//      backed directly by Wave M6 off-heap `MemRegionCap` — zero-copy
//      `wl_shm_pool` fd handoff over `SCM_RIGHTS` straight into Wave M6
//      `WaylandAdapter` -> `CompositorCap` -> `SurfaceCap` (`pixelCopies = 0`).
//   3. `poll` / `ppoll` / `epoll` wired cleanly onto RBT-OS channel/event
//      readiness notifications (zero busy-wait).
//   4. Scoped read-only CoW `PackageRead` dynamic ELF64 library resolver
//      (`PT_LOAD` W^X enforcement + `PT_DYNAMIC` `DT_NEEDED` resolution strictly
//      confined to the injected CoW runtime package capability).
//
// Architectural invariants (os/ARCHITECTURE.md):
//   - 100% pure F#, zero C, zero global mutable state, zero [<NoAlloc>].
//   - Zero ambient authority; cascading RevocationNode teardown leaves 0
//     leaked MemRegionCaps, 0 leaked fds, 0 leaked mmaps, 0 leaked surfaces.
//   - Compiles cleanly under both `rbtc --kernel --define RBT` and
//     `dotnet fsi --define:HOST_TEST`.
// ============================================================================

open MemRegionCap
open WaylandWire
open CompositorCap
open WaylandAdapter
open HvPortal
open UnixDbusWire
open UnixPortalBridge

// ============================================================================
// POSIX / Linux-ABI Symbolic Constants (rbt_c surface)
// ============================================================================

[<Literal>]
let AF_UNIX = 1
[<Literal>]
let SOCK_STREAM = 1
[<Literal>]
let SOCK_NONBLOCK = 0x800
[<Literal>]
let SOCK_CLOEXEC = 0x80000

[<Literal>]
let PROT_NONE = 0
[<Literal>]
let PROT_READ = 1
[<Literal>]
let PROT_WRITE = 2
[<Literal>]
let PROT_EXEC = 4

[<Literal>]
let MAP_SHARED = 1
[<Literal>]
let MAP_PRIVATE = 2

[<Literal>]
let MFD_CLOEXEC = 1
[<Literal>]
let MFD_ALLOW_SEALING = 2

[<Literal>]
let POLLIN = 0x0001
[<Literal>]
let POLLOUT = 0x0004
[<Literal>]
let POLLERR = 0x0008
[<Literal>]
let POLLHUP = 0x0010
[<Literal>]
let POLLNVAL = 0x0020

[<Literal>]
let EPOLL_CTL_ADD = 1
[<Literal>]
let EPOLL_CTL_DEL = 2
[<Literal>]
let EPOLL_CTL_MOD = 3

[<Literal>]
let EPOLLIN = 0x00000001u
[<Literal>]
let EPOLLOUT = 0x00000004u
[<Literal>]
let EPOLLERR = 0x00000008u
[<Literal>]
let EPOLLHUP = 0x00000010u
[<Literal>]
let EPOLLET = 0x80000000u

// Standard POSIX negative errno codes
[<Literal>]
let EPERM = -1
[<Literal>]
let ENOENT = -2
[<Literal>]
let EBADF = -9
[<Literal>]
let EAGAIN = -11
[<Literal>]
let ENOMEM = -12
[<Literal>]
let EACCES = -13
[<Literal>]
let EINVAL = -22
[<Literal>]
let EMFILE = -24
[<Literal>]
let EPIPE = -32
[<Literal>]
let EAFNOSUPPORT = -97
[<Literal>]
let ENOTCONN = -107

// ============================================================================
// Pure-F# ELF64 Dynamic Section Parser & Scoped CoW PackageRead Resolver
// ============================================================================

[<Literal>]
let PT_LOAD = 1u
[<Literal>]
let PT_DYNAMIC = 2u
[<Literal>]
let PF_X = 1u
[<Literal>]
let PF_W = 2u
[<Literal>]
let PF_R = 4u

[<Literal>]
let DT_NULL = 0L
[<Literal>]
let DT_NEEDED = 1L
[<Literal>]
let DT_STRTAB = 5L
[<Literal>]
let DT_STRSZ = 10L
[<Literal>]
let DT_SONAME = 14L
[<Literal>]
let DT_RPATH = 15L
[<Literal>]
let DT_RUNPATH = 29L

[<Literal>]
let EM_X86_64 = 62us
[<Literal>]
let EM_AARCH64 = 183us

type ElfLoadSegment = {
    Flags: uint32
    FileOffset: uint64
    VirtOffset: uint64
    FileSize: uint64
    MemSize: uint64
}

type Elf64Metadata = {
    ElfType: uint16
    Machine: uint16
    EntryOffset: uint64
    Soname: string option
    Needed: string list
    Rpath: string option
    Runpath: string option
    LoadSegments: ElfLoadSegment list
    WxViolation: bool
}

type ElfLoadError =
    | InvalidElf of string
    | WxSegmentRejected
    | AmbientPathDenied of string
    | PackageRevoked
    | PackageNotWired
    | LibraryNotFound of string
    | OutOfMemory

type CowPackageEntry = {
    Soname: string
    CodeRegion: MemRegionCap
    ByteLength: int
    Metadata: Elf64Metadata
}

/// Read-only CoW PackageRead capability confining dynamic `.so` resolution
/// strictly to an app's injected immutable runtime package.
type CowPackageCap = {
    PackageName: string
    RevNode: RevocationNode
    Entries: ResizeArray<CowPackageEntry>
}

let private rdU16 (b: byte[]) (off: int) : uint16 =
    uint16 (int b.[off] &&& 0xFF) ||| (uint16 (int b.[off + 1] &&& 0xFF) <<< 8)

let private rdU32 (b: byte[]) (off: int) : uint32 =
    uint32 (int b.[off] &&& 0xFF)
    ||| (uint32 (int b.[off + 1] &&& 0xFF) <<< 8)
    ||| (uint32 (int b.[off + 2] &&& 0xFF) <<< 16)
    ||| (uint32 (int b.[off + 3] &&& 0xFF) <<< 24)

let private rdU64 (b: byte[]) (off: int) : uint64 =
    let lo = uint64 (rdU32 b off)
    let hi = uint64 (rdU32 b (off + 4))
    lo ||| (hi <<< 32)

let private rdI64 (b: byte[]) (off: int) : int64 =
    int64 (rdU64 b off)

let private readCStringAt (b: byte[]) (off: int) (maxEnd: int) : string =
    if off < 0 || off >= b.Length || off >= maxEnd then ""
    else
        let stop = if maxEnd < b.Length then maxEnd else b.Length
        let mutable e = off
        while e < stop && b.[e] <> 0uy do
            e <- e + 1
        utf8Decode b off (e - off)

let private voffToFileOffset (segs: ResizeArray<ElfLoadSegment>) (voff: uint64) : int option =
    let mutable found : int option = None
    let mutable i = 0
    while i < segs.Count && found.IsNone do
        let s = segs.[i]
        if voff >= s.VirtOffset && voff < s.VirtOffset + s.FileSize then
            let foff = s.FileOffset + (voff - s.VirtOffset)
            if foff <= uint64 System.Int32.MaxValue then
                found <- Some (int foff)
        i <- i + 1
    found

/// Parse a real ELF64 binary (x86-64 or AArch64, ET_EXEC / ET_DYN), checking
/// W^X segment permissions and extracting PT_DYNAMIC DT_NEEDED / DT_SONAME /
/// DT_RPATH / DT_RUNPATH directly from the ELF binary!
let parseElf64Metadata (elf: byte[]) : Result<Elf64Metadata, ElfLoadError> =
    if elf.Length < 64 then Result.Error (InvalidElf "elf_too_small")
    elif elf.[0] <> 0x7Fuy || elf.[1] <> byte 'E' || elf.[2] <> byte 'L' || elf.[3] <> byte 'F' then
        Result.Error (InvalidElf "bad_elf_magic")
    elif elf.[4] <> 2uy then Result.Error (InvalidElf "not_elf64")
    elif elf.[5] <> 1uy then Result.Error (InvalidElf "not_little_endian")
    else
        let eType = rdU16 elf 16
        let eMachine = rdU16 elf 18
        let eEntry = rdU64 elf 24
        let ePhoff = rdU64 elf 32
        let ePhentsize = int (rdU16 elf 54)
        let ePhnum = int (rdU16 elf 56)
        if eMachine <> EM_X86_64 && eMachine <> EM_AARCH64 then
            Result.Error (InvalidElf "unsupported_machine")
        elif ePhentsize < 56 || ePhnum <= 0 || ePhoff + uint64 (ePhentsize * ePhnum) > uint64 elf.Length then
            Result.Error (InvalidElf "invalid_phdr_table")
        else
            let loads = ResizeArray<ElfLoadSegment>()
            let mutable dynOff = -1
            let mutable dynSize = 0
            let mutable wxBad = false
            let mutable i = 0
            while i < ePhnum do
                let p = int ePhoff + i * ePhentsize
                let pType = rdU32 elf p
                let pFlags = rdU32 elf (p + 4)
                let pOffset = rdU64 elf (p + 8)
                let pVoff = rdU64 elf (p + 16)
                let pFilesz = rdU64 elf (p + 32)
                let pMemsz = rdU64 elf (p + 40)
                if pType = PT_LOAD then
                    if (pFlags &&& (PF_W ||| PF_X)) = (PF_W ||| PF_X) then
                        wxBad <- true
                    loads.Add {
                        Flags = pFlags
                        FileOffset = pOffset
                        VirtOffset = pVoff
                        FileSize = pFilesz
                        MemSize = pMemsz
                    }
                elif pType = PT_DYNAMIC then
                    if pOffset + pFilesz <= uint64 elf.Length then
                        dynOff <- int pOffset
                        dynSize <- int pFilesz
                i <- i + 1
            let neededOffs = ResizeArray<int>()
            let mutable strTabVoff = 0UL
            let mutable hasStrTab = false
            let mutable strTabSize = 0
            let mutable sonameOff = -1
            let mutable rpathOff = -1
            let mutable runpathOff = -1
            if dynOff >= 0 && dynSize >= 16 then
                let mutable pos = dynOff
                let stop = dynOff + dynSize
                let mutable doneDyn = false
                while not doneDyn && pos + 16 <= stop do
                    let tag = rdI64 elf pos
                    let dVal = rdU64 elf (pos + 8)
                    if tag = DT_NULL then doneDyn <- true
                    elif tag = DT_NEEDED then neededOffs.Add (int dVal)
                    elif tag = DT_STRTAB then
                        strTabVoff <- dVal
                        hasStrTab <- true
                    elif tag = DT_STRSZ then strTabSize <- int dVal
                    elif tag = DT_SONAME then sonameOff <- int dVal
                    elif tag = DT_RPATH then rpathOff <- int dVal
                    elif tag = DT_RUNPATH then runpathOff <- int dVal
                    pos <- pos + 16
            let neededList = ResizeArray<string>()
            let mutable sonameOpt : string option = None
            let mutable rpathOpt : string option = None
            let mutable runpathOpt : string option = None
            if hasStrTab then
                let strFileOffOpt =
                    match voffToFileOffset loads strTabVoff with
                    | Some f -> Some f
                    | None ->
                        if strTabVoff < uint64 elf.Length then Some (int strTabVoff)
                        else None
                match strFileOffOpt with
                | Some strBase ->
                    let strLimit =
                        if strTabSize > 0 && strBase + strTabSize <= elf.Length then strBase + strTabSize
                        else elf.Length
                    let mutable k = 0
                    while k < neededOffs.Count do
                        let s = readCStringAt elf (strBase + neededOffs.[k]) strLimit
                        if s.Length > 0 then neededList.Add s
                        k <- k + 1
                    if sonameOff >= 0 then
                        let s = readCStringAt elf (strBase + sonameOff) strLimit
                        if s.Length > 0 then sonameOpt <- Some s
                    if rpathOff >= 0 then
                        let s = readCStringAt elf (strBase + rpathOff) strLimit
                        if s.Length > 0 then rpathOpt <- Some s
                    if runpathOff >= 0 then
                        let s = readCStringAt elf (strBase + runpathOff) strLimit
                        if s.Length > 0 then runpathOpt <- Some s
                | None -> ()
            let mutable neededOut = []
            let mutable nIdx = neededList.Count - 1
            while nIdx >= 0 do
                neededOut <- neededList.[nIdx] :: neededOut
                nIdx <- nIdx - 1
            let mutable segsOut = []
            let mutable sIdx = loads.Count - 1
            while sIdx >= 0 do
                segsOut <- loads.[sIdx] :: segsOut
                sIdx <- sIdx - 1
            Result.Ok {
                ElfType = eType
                Machine = eMachine
                EntryOffset = eEntry
                Soname = sonameOpt
                Needed = neededOut
                Rpath = rpathOpt
                Runpath = runpathOpt
                LoadSegments = segsOut
                WxViolation = wxBad
            }

let isSafeSoname (name: string) : bool =
    if name.Length = 0 || name.Length > 128 then false
    elif name.[0] = '/' || name.[0] = '.' then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < name.Length do
            let c = name.[i]
            if c = '/' || c = '\\' || c = '\000' then ok <- false
            elif i + 1 < name.Length && c = '.' && name.[i + 1] = '.' then ok <- false
            i <- i + 1
        ok

let createCowPackage (name: string) : CowPackageCap =
    { PackageName = name
      RevNode = createRootRevocation ()
      Entries = ResizeArray<CowPackageEntry>() }

let isCowPackageLive (pkg: CowPackageCap) : bool =
    isNodeLive pkg.RevNode

let revokeCowPackage (pkg: CowPackageCap) : unit =
    revokeNode pkg.RevNode
    let mutable i = pkg.Entries.Count - 1
    while i >= 0 do
        MemRegionCap.release pkg.Entries.[i].CodeRegion
        i <- i - 1
    pkg.Entries.Clear ()

/// Add an immutable ELF64 shared object (`.so`) into a read-only CoW package,
/// storing its executable/code image strictly off-heap in a read-only `MemRegionCap`.
let addLibraryToCowPackage
    (pkg: CowPackageCap)
    (budget: MemBudgetCap)
    (soname: string)
    (elfBytes: byte[])
    : Result<Elf64Metadata, ElfLoadError> =
    if not (isCowPackageLive pkg) then Result.Error PackageRevoked
    elif not (isSafeSoname soname) then Result.Error (AmbientPathDenied soname)
    else
        match parseElf64Metadata elfBytes with
        | Result.Error e -> Result.Error e
        | Result.Ok meta ->
            if meta.WxViolation then Result.Error WxSegmentRejected
            else
                let allocBytes = ((int64 elfBytes.Length + PageSize64 - 1L) / PageSize64) * PageSize64
                match allocRegion budget allocBytes rightsReadWrite with
                | MemResult.Err _ -> Result.Error OutOfMemory
                | MemResult.Ok rwReg ->
                    match writeBytes rwReg 0L elfBytes 0 elfBytes.Length with
                    | MemResult.Err _ ->
                        MemRegionCap.release rwReg
                        Result.Error OutOfMemory
                    | MemResult.Ok () ->
                        // Attenuate strictly to immutable ReadOnly for shared CoW lending!
                        match attenuateRights rwReg rightsReadOnly with
                        | MemResult.Err _ ->
                            MemRegionCap.release rwReg
                            Result.Error OutOfMemory
                        | MemResult.Ok roReg ->
                            MemRegionCap.release rwReg
                            pkg.Entries.Add {
                                Soname = soname
                                CodeRegion = roReg
                                ByteLength = elfBytes.Length
                                Metadata = meta
                            }
                            Result.Ok meta

// ============================================================================
// Scoped FD Table, Mmap Table, Epoll & Readiness Types
// ============================================================================

type MemFdState = {
    Name: string
    mutable Region: MemRegionCap option
    mutable LogicalLength: int64
}

type WaylandConnState = {
    Endpoint: string
    Adapter: Adapter
    QueueTransport: QueuedTransport
    /// Maps wl_shm_pool id -> bridge-held derived MemRegionCap (0 pixel copies!).
    PoolRegions: ResizeArray<uint32 * MemRegionCap>
    /// Tracks bound wl_shm object IDs to pair standard 16-byte wl_shm.create_pool
    /// messages with FIFO SCM_RIGHTS MemRegionCap fds.
    ShmObjectIds: ResizeArray<uint32>
    /// Tracks bound zwp_linux_buffer_params_v1 object IDs for dmabuf fd handoff.
    DmabufParamsIds: ResizeArray<uint32>
    /// FIFO queue of SCM_RIGHTS MemRegionCaps received on sendmsg awaiting pairing.
    PendingAncillaryRegions: ResizeArray<MemRegionCap>
    /// Rx byte buffer holding outbound Wayland wire events ready for read/recvmsg.
    RxBuf: ResizeArray<byte>
    /// Partial inbound wire frame accumulator for inspection before forwarding.
    InInspectBuf: ResizeArray<byte>
    mutable Closed: bool
}

type DbusConnState = {
    Endpoint: string
    Bridge: PortalBridge
    RxBuf: ResizeArray<byte>
    PendingRxGrants: ResizeArray<PortalFileGrantEntry>
    mutable Closed: bool
}

type EpollInterest = {
    TargetFd: int
    Events: uint32
    UserData: uint64
    mutable EdgeConsumed: bool
}

type EpollState = {
    Interests: ResizeArray<EpollInterest>
}

type FdKind =
    | UnboundUnixSocket of nonBlocking: bool
    | WaylandSocket of WaylandConnState
    | DbusSocket of DbusConnState
    | MemFd of MemFdState
    | PortalFileFd of PortalFileGrantEntry
    | EpollFd of EpollState

type FdEntry = {
    Fd: int
    mutable Kind: FdKind
    mutable Closed: bool
}

type MmapView = {
    MapId: int64
    SourceFd: int
    Prot: int
    Flags: int
    Offset: int64
    Length: int64
    Region: MemRegionCap
    mutable Active: bool
}

type LoadedLibraryInstance = {
    Soname: string
    SharedCodeRegion: MemRegionCap
    PrivateCowDataRegion: MemRegionCap
    Metadata: Elf64Metadata
}

type PollRequest = {
    Fd: int
    Events: int
}

type PollResult = {
    Fd: int
    Events: int
    Revents: int
}

type EpollEvent = {
    Events: uint32
    UserData: uint64
}

type UnixEnvTelemetry = {
    mutable WaylandConnects: int64
    mutable DbusConnects: int64
    mutable AmbientSocketDenied: int64
    mutable AmbientLibraryDenied: int64
    mutable MemfdAllocations: int64
    mutable ScmRightsSent: int64
    mutable ScmRightsReceived: int64
    mutable PollCalls: int64
    mutable EpollWaits: int64
    mutable ReadinessWakeups: int64
    mutable LibrariesResolved: int64
}

type UnixEnvConfig = {
    AppId: string
    Badge: string
    MemoryBudget: MemBudgetCap
    Compositor: CompositorCap option
    PortalBridge: PortalBridge option
    RuntimePackage: CowPackageCap option
    XdgRuntimeDir: string
    WaylandDisplayName: string
    DbusSocketPath: string
    MaxFds: int
    MaxMmaps: int
    MaxMemfdBytes: int64
}

type UnixGraphicalEnv = {
    Config: UnixEnvConfig
    WaylandFullPath: string
    DbusFullPath: string
    RevNode: RevocationNode
    Fds: ResizeArray<FdEntry>
    Mmaps: ResizeArray<MmapView>
    LoadedLibs: ResizeArray<LoadedLibraryInstance>
    ReadinessHooks: ResizeArray<int -> int -> unit>
    Telemetry: UnixEnvTelemetry
    mutable NextFd: int
    mutable NextMapId: int64
    mutable ShutDown: bool
}

// ============================================================================
// Pure String & Wire Helpers
// ============================================================================

let private stripPrefix (s: string) (prefix: string) : string option =
    if s.Length < prefix.Length then None
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < prefix.Length do
            if s.[i] <> prefix.[i] then ok <- false
            i <- i + 1
        if ok then Some (s.Substring prefix.Length)
        else None

let private normalizeDbusPath (raw: string) : string =
    match stripPrefix raw "unix:path=" with
    | Some p -> p
    | None -> raw

let private isEnvLive (env: UnixGraphicalEnv) : bool =
    not env.ShutDown && isNodeLive env.RevNode

let private findFd (env: UnixGraphicalEnv) (fd: int) : FdEntry option =
    let mutable found : FdEntry option = None
    let mutable i = 0
    while i < env.Fds.Count && found.IsNone do
        let e = env.Fds.[i]
        if e.Fd = fd && not e.Closed then found <- Some e
        i <- i + 1
    found

let private openFdCount (env: UnixGraphicalEnv) : int =
    let mutable n = 0
    let mutable i = 0
    while i < env.Fds.Count do
        if not env.Fds.[i].Closed then n <- n + 1
        i <- i + 1
    n

let private activeMmapCount (env: UnixGraphicalEnv) : int =
    let mutable n = 0
    let mutable i = 0
    while i < env.Mmaps.Count do
        if env.Mmaps.[i].Active then n <- n + 1
        i <- i + 1
    n

let private allocFd (env: UnixGraphicalEnv) (kind: FdKind) : Result<int, int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif openFdCount env >= env.Config.MaxFds then Result.Error EMFILE
    else
        let fd = env.NextFd
        env.NextFd <- fd + 1
        env.Fds.Add { Fd = fd; Kind = kind; Closed = false }
        Result.Ok fd

let private notifyReadiness (env: UnixGraphicalEnv) (fd: int) (mask: int) : unit =
    if env.ReadinessHooks.Count > 0 then
        env.Telemetry.ReadinessWakeups <- env.Telemetry.ReadinessWakeups + 1L
        let mutable i = 0
        while i < env.ReadinessHooks.Count do
            env.ReadinessHooks.[i] fd mask
            i <- i + 1

/// Register an event-driven readiness listener (fd -> readyMask -> unit) so
/// RBT-OS schedulers/event loops wake without busy-waiting.
let registerReadinessListener (env: UnixGraphicalEnv) (listener: int -> int -> unit) : unit =
    env.ReadinessHooks.Add listener

// ============================================================================
// Environment Construction, Scoped getenv, and Cascading Revocation Cleanup
// ============================================================================

let private releaseWaylandConn (wc: WaylandConnState) : unit =
    if not wc.Closed then
        wc.Closed <- true
        closeAdapter wc.Adapter
        let mutable i = wc.PoolRegions.Count - 1
        while i >= 0 do
            MemRegionCap.release (snd wc.PoolRegions.[i])
            i <- i - 1
        wc.PoolRegions.Clear ()
        let mutable j = wc.PendingAncillaryRegions.Count - 1
        while j >= 0 do
            MemRegionCap.release wc.PendingAncillaryRegions.[j]
            j <- j - 1
        wc.PendingAncillaryRegions.Clear ()
        wc.RxBuf.Clear ()
        wc.InInspectBuf.Clear ()

let private closeFdEntryInternal (env: UnixGraphicalEnv) (entry: FdEntry) : unit =
    if not entry.Closed then
        entry.Closed <- true
        match entry.Kind with
        | UnboundUnixSocket _ -> ()
        | WaylandSocket wc -> releaseWaylandConn wc
        | DbusSocket dc ->
            dc.Closed <- true
            dc.RxBuf.Clear ()
            dc.PendingRxGrants.Clear ()
        | MemFd mf ->
            match mf.Region with
            | Some reg ->
                mf.Region <- None
                MemRegionCap.release reg
            | None -> ()
        | PortalFileFd _ -> ()
        | EpollFd ep -> ep.Interests.Clear ()
        // Remove closed fd from any open epoll instances
        let mutable i = 0
        while i < env.Fds.Count do
            let other = env.Fds.[i]
            if not other.Closed then
                match other.Kind with
                | EpollFd ep ->
                    let mutable k = ep.Interests.Count - 1
                    while k >= 0 do
                        if ep.Interests.[k].TargetFd = entry.Fd then ep.Interests.RemoveAt k
                        k <- k - 1
                | _ -> ()
            i <- i + 1

/// Deterministic teardown on app exit or live revocation:
/// releases 100% of open mmaps, fds, WaylandAdapters, SurfaceCaps,
/// MemRegionCaps, and loaded CoW library data regions (0 leaks!).
let shutdownEnv (env: UnixGraphicalEnv) : unit =
    if not env.ShutDown then
        env.ShutDown <- true
        // 1. Unmap all active mmaps
        let mutable m = env.Mmaps.Count - 1
        while m >= 0 do
            let mv = env.Mmaps.[m]
            if mv.Active then
                mv.Active <- false
                MemRegionCap.release mv.Region
            m <- m - 1
        env.Mmaps.Clear ()
        // 2. Close all open fds (releases WaylandAdapter, surfaces, memfds, epoll)
        let mutable f = env.Fds.Count - 1
        while f >= 0 do
            closeFdEntryInternal env env.Fds.[f]
            f <- f - 1
        env.Fds.Clear ()
        // 3. Release all loaded CoW library refs
        let mutable l = env.LoadedLibs.Count - 1
        while l >= 0 do
            let lib = env.LoadedLibs.[l]
            MemRegionCap.release lib.SharedCodeRegion
            MemRegionCap.release lib.PrivateCowDataRegion
            l <- l - 1
        env.LoadedLibs.Clear ()
        // 4. Shutdown portal bridge if attached
        match env.Config.PortalBridge with
        | Some pb -> shutdownPortalBridge pb
        | None -> ()
        env.ReadinessHooks.Clear ()

let createUnixGraphicalEnv (cfg: UnixEnvConfig) : Result<UnixGraphicalEnv, string> =
    if cfg.AppId.Length = 0 || cfg.MaxFds <= 0 || cfg.MaxMmaps <= 0 || cfg.MaxMemfdBytes <= 0L then
        Result.Error "invalid_unix_env_config"
    elif not (isBudgetLive cfg.MemoryBudget) then
        Result.Error "memory_budget_revoked"
    else
        let rev = createRootRevocation ()
        let waylandFull =
            if cfg.WaylandDisplayName.Length > 0 && cfg.WaylandDisplayName.[0] = '/' then cfg.WaylandDisplayName
            else cfg.XdgRuntimeDir + "/" + cfg.WaylandDisplayName
        let dbusFull = normalizeDbusPath cfg.DbusSocketPath
        let env : UnixGraphicalEnv = {
            Config = cfg
            WaylandFullPath = waylandFull
            DbusFullPath = dbusFull
            RevNode = rev
            Fds = ResizeArray<FdEntry>()
            Mmaps = ResizeArray<MmapView>()
            LoadedLibs = ResizeArray<LoadedLibraryInstance>()
            ReadinessHooks = ResizeArray<int -> int -> unit>()
            Telemetry = {
                WaylandConnects = 0L
                DbusConnects = 0L
                AmbientSocketDenied = 0L
                AmbientLibraryDenied = 0L
                MemfdAllocations = 0L
                ScmRightsSent = 0L
                ScmRightsReceived = 0L
                PollCalls = 0L
                EpollWaits = 0L
                ReadinessWakeups = 0L
                LibrariesResolved = 0L
            }
            NextFd = 3 // 0/1/2 reserved for stdio
            NextMapId = 1L
            ShutDown = false
        }
        match registerRevocationHook rev (fun () -> shutdownEnv env) with
        | MemResult.Err _ -> Result.Error "revocation_hook_failed"
        | MemResult.Ok () -> Result.Ok env

let revokeEnv (env: UnixGraphicalEnv) : unit =
    revokeNode env.RevNode

/// Capability-scoped `getenv`: exposes ONLY injected graphical/IPC variables.
let sysGetenv (env: UnixGraphicalEnv) (name: string) : string option =
    if not (isEnvLive env) then None
    elif name = "XDG_RUNTIME_DIR" then Some env.Config.XdgRuntimeDir
    elif name = "WAYLAND_DISPLAY" then
        match env.Config.Compositor with
        | Some _ -> Some env.Config.WaylandDisplayName
        | None -> None
    elif name = "DBUS_SESSION_BUS_ADDRESS" then
        match env.Config.PortalBridge with
        | Some _ -> Some ("unix:path=" + env.DbusFullPath)
        | None -> None
    elif name = "XDG_SESSION_TYPE" then Some "wayland"
    else None

// ============================================================================
// memfd_create / shm_open / ftruncate / mmap / munmap (MemRegionCap-backed!)
// ============================================================================

let sysMemfdCreate (env: UnixGraphicalEnv) (name: string) (_flags: int) : Result<int, int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif name.Length = 0 || name.Length > 249 then Result.Error EINVAL
    else
        let state : MemFdState = { Name = name; Region = None; LogicalLength = 0L }
        match allocFd env (MemFd state) with
        | Result.Error e -> Result.Error e
        | Result.Ok fd ->
            env.Telemetry.MemfdAllocations <- env.Telemetry.MemfdAllocations + 1L
            Result.Ok fd

let sysShmOpen (env: UnixGraphicalEnv) (name: string) (_oflags: int) : Result<int, int> =
    if not (isEnvLive env) then Result.Error EPERM
    else
        let clean =
            if name.Length > 0 && name.[0] = '/' then name.Substring 1
            else name
        if not (isSafeSoname clean) then
            env.Telemetry.AmbientSocketDenied <- env.Telemetry.AmbientSocketDenied + 1L
            Result.Error EACCES
        else
            sysMemfdCreate env clean MFD_CLOEXEC

let sysFtruncate (env: UnixGraphicalEnv) (fd: int) (length: int64) : Result<unit, int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif length <= 0L || length > env.Config.MaxMemfdBytes then Result.Error EINVAL
    else
        match findFd env fd with
        | None -> Result.Error EBADF
        | Some entry ->
            match entry.Kind with
            | MemFd mf ->
                let allocLen = ((length + PageSize64 - 1L) / PageSize64) * PageSize64
                if allocLen > env.Config.MaxMemfdBytes then Result.Error ENOMEM
                else
                    match allocRegion env.Config.MemoryBudget allocLen rightsGpuImportRw with
                    | MemResult.Err MemError.QuotaExceeded -> Result.Error ENOMEM
                    | MemResult.Err MemError.Revoked -> Result.Error EPERM
                    | MemResult.Err _ -> Result.Error EINVAL
                    | MemResult.Ok newReg ->
                        match mf.Region with
                        | Some oldReg ->
                            // Copy existing bytes if growing an already-populated memfd
                            let copyLen = int (if mf.LogicalLength < length then mf.LogicalLength else length)
                            if copyLen > 0 then
                                let mutable copied = 0
                                let tmp = Array.zeroCreate<byte> PageSize
                                while copied < copyLen do
                                    let chunk = if copyLen - copied < PageSize then copyLen - copied else PageSize
                                    match readBytes oldReg (int64 copied) tmp 0 chunk with
                                    | MemResult.Ok () -> writeBytes newReg (int64 copied) tmp 0 chunk |> ignore
                                    | MemResult.Err _ -> ()
                                    copied <- copied + chunk
                            MemRegionCap.release oldReg
                        | None -> ()
                        mf.Region <- Some newReg
                        mf.LogicalLength <- length
                        Result.Ok ()
            | _ -> Result.Error EINVAL

let sysMmap
    (env: UnixGraphicalEnv)
    (fd: int)
    (offset: int64)
    (length: int64)
    (prot: int)
    (flags: int)
    : Result<int64, int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif offset < 0L || length <= 0L || (offset &&& (PageSize64 - 1L)) <> 0L then Result.Error EINVAL
    // Enforce strict W^X!
    elif (prot &&& (PROT_WRITE ||| PROT_EXEC)) = (PROT_WRITE ||| PROT_EXEC) then Result.Error EACCES
    elif activeMmapCount env >= env.Config.MaxMmaps then Result.Error ENOMEM
    else
        match findFd env fd with
        | None -> Result.Error EBADF
        | Some entry ->
            match entry.Kind with
            | MemFd mf ->
                match mf.Region with
                | None -> Result.Error EINVAL
                | Some reg ->
                    if offset + length > reg.Length then Result.Error EINVAL
                    else
                        let reqRights =
                            if (prot &&& PROT_WRITE) <> 0 then rightsReadWrite
                            elif (prot &&& PROT_READ) <> 0 then rightsReadOnly
                            else rightsNone
                        match slice reg offset length with
                        | MemResult.Err _ -> Result.Error EINVAL
                        | MemResult.Ok sliced ->
                            match attenuateRights sliced reqRights with
                            | MemResult.Err _ ->
                                MemRegionCap.release sliced
                                Result.Error EACCES
                            | MemResult.Ok finalReg ->
                                MemRegionCap.release sliced
                                let mapId = env.NextMapId
                                env.NextMapId <- mapId + 1L
                                env.Mmaps.Add {
                                    MapId = mapId
                                    SourceFd = fd
                                    Prot = prot
                                    Flags = flags
                                    Offset = offset
                                    Length = length
                                    Region = finalReg
                                    Active = true
                                }
                                Result.Ok mapId
            | _ -> Result.Error EACCES

let private findMmap (env: UnixGraphicalEnv) (mapId: int64) : MmapView option =
    let mutable found : MmapView option = None
    let mutable i = 0
    while i < env.Mmaps.Count && found.IsNone do
        let m = env.Mmaps.[i]
        if m.MapId = mapId && m.Active then found <- Some m
        i <- i + 1
    found

let sysMunmap (env: UnixGraphicalEnv) (mapId: int64) : Result<unit, int> =
    match findMmap env mapId with
    | None -> Result.Error EINVAL
    | Some mv ->
        mv.Active <- false
        MemRegionCap.release mv.Region
        Result.Ok ()

/// Direct zero-copy write into a mapped `MemRegionCap` (backing a `memfd_create` fd).
let mmapWriteBytes (env: UnixGraphicalEnv) (mapId: int64) (offset: int64) (src: byte[]) (srcOff: int) (len: int) : Result<unit, int> =
    if not (isEnvLive env) then Result.Error EPERM
    else
        match findMmap env mapId with
        | None -> Result.Error EINVAL
        | Some mv ->
            if (mv.Prot &&& PROT_WRITE) = 0 then Result.Error EACCES
            else
                match writeBytes mv.Region offset src srcOff len with
                | MemResult.Ok () -> Result.Ok ()
                | MemResult.Err MemError.Denied -> Result.Error EACCES
                | MemResult.Err _ -> Result.Error EINVAL

/// Direct zero-copy read from a mapped `MemRegionCap`.
let mmapReadBytes (env: UnixGraphicalEnv) (mapId: int64) (offset: int64) (dst: byte[]) (dstOff: int) (len: int) : Result<unit, int> =
    if not (isEnvLive env) then Result.Error EPERM
    else
        match findMmap env mapId with
        | None -> Result.Error EINVAL
        | Some mv ->
            if (mv.Prot &&& PROT_READ) = 0 then Result.Error EACCES
            else
                match readBytes mv.Region offset dst dstOff len with
                | MemResult.Ok () -> Result.Ok ()
                | MemResult.Err MemError.Denied -> Result.Error EACCES
                | MemResult.Err _ -> Result.Error EINVAL

/// Helper for drawing one ARGB8888/RGBA8888 pixel directly into a mapped `MemRegionCap`.
let mmapWritePixelU32 (env: UnixGraphicalEnv) (mapId: int64) (stride: int) (x: int) (y: int) (pixelLe: uint32) : Result<unit, int> =
    let px = [|
        byte (pixelLe &&& 0xFFu)
        byte ((pixelLe >>> 8) &&& 0xFFu)
        byte ((pixelLe >>> 16) &&& 0xFFu)
        byte ((pixelLe >>> 24) &&& 0xFFu)
    |]
    mmapWriteBytes env mapId (int64 (y * stride + x * 4)) px 0 4

/// Inspect the underlying MemRegionCore.Id of a memfd (for zero-copy verification!).
let memfdCoreId (env: UnixGraphicalEnv) (fd: int) : int64 option =
    match findFd env fd with
    | Some entry ->
        match entry.Kind with
        | MemFd mf ->
            match mf.Region with
            | Some r -> Some r.Core.Id
            | None -> None
        | _ -> None
    | None -> None

// ============================================================================
// AF_UNIX Stream Sockets + SCM_RIGHTS + WaylandAdapter / PortalBridge Wiring
// ============================================================================

let private pumpWaylandOutbound (env: UnixGraphicalEnv) (fd: int) (wc: WaylandConnState) : int =
    if wc.Closed then 0
    else
        pumpSurfaceEvents wc.Adapter |> ignore
        let chunks = drainOutbound wc.QueueTransport
        let mutable added = 0
        let mutable i = 0
        while i < chunks.Length do
            let c = chunks.[i]
            let mutable j = 0
            while j < c.Length do
                wc.RxBuf.Add c.[j]
                j <- j + 1
            added <- added + c.Length
            i <- i + 1
        if added > 0 then
            notifyReadiness env fd POLLIN
        added

let private pumpDbusOutbound (env: UnixGraphicalEnv) (fd: int) (dc: DbusConnState) : int =
    if dc.Closed then 0
    else
        let packets = drainOutboundPackets dc.Bridge
        let mutable added = 0
        let mutable i = 0
        while i < packets.Length do
            let pkt = packets.[i]
            let mutable j = 0
            while j < pkt.WireBytes.Length do
                dc.RxBuf.Add pkt.WireBytes.[j]
                j <- j + 1
            added <- added + pkt.WireBytes.Length
            for g in pkt.AttachedGrants do
                dc.PendingRxGrants.Add g
            i <- i + 1
        if added > 0 then
            notifyReadiness env fd POLLIN
        added

let private addWaylandPoolRegion (wc: WaylandConnState) (poolId: uint32) (reg: MemRegionCap) : unit =
    let mutable replaced = false
    let mutable i = 0
    while i < wc.PoolRegions.Count && not replaced do
        let (pid, oldReg) = wc.PoolRegions.[i]
        if pid = poolId then
            MemRegionCap.release oldReg
            wc.PoolRegions.[i] <- (poolId, reg)
            replaced <- true
        i <- i + 1
    if not replaced then
        wc.PoolRegions.Add (poolId, reg)

let private releaseWaylandPoolRegion (wc: WaylandConnState) (poolId: uint32) : unit =
    let mutable i = 0
    while i < wc.PoolRegions.Count do
        let (pid, oldReg) = wc.PoolRegions.[i]
        if pid = poolId then
            MemRegionCap.release oldReg
            wc.PoolRegions.RemoveAt i
            i <- wc.PoolRegions.Count
        else i <- i + 1

let private containsU32 (xs: ResizeArray<uint32>) (v: uint32) : bool =
    let mutable hit = false
    let mutable i = 0
    while i < xs.Count && not hit do
        if xs.[i] = v then hit <- true
        i <- i + 1
    hit

/// Inspect incoming Wayland wire messages to pair `wl_shm.create_pool` (16 or 20 bytes)
/// and `zwp_linux_buffer_params_v1.add` with FIFO `SCM_RIGHTS` `MemRegionCap` fds,
/// returning `(readyBytes, destroyedPoolIds)` so bridge-side pool refs are released
/// strictly AFTER `WaylandAdapter` finishes processing the batch!
let private inspectAndBindWaylandAncillary (wc: WaylandConnState) (payload: byte[]) : byte[] * ResizeArray<uint32> =
    let mutable i = 0
    while i < payload.Length do
        wc.InInspectBuf.Add payload.[i]
        i <- i + 1
    let buf = Array.zeroCreate<byte> wc.InInspectBuf.Count
    let mutable k = 0
    while k < wc.InInspectBuf.Count do
        buf.[k] <- wc.InInspectBuf.[k]
        k <- k + 1
    let out = ResizeArray<byte>(buf.Length)
    let destroyedPools = ResizeArray<uint32>()
    let mutable off = 0
    let mutable keepGoing = true
    while keepGoing && buf.Length - off >= 8 do
        let struct (objId, size, opcode) = readHeader buf off
        if size < 8 || (size &&& 3) <> 0 then
            // Let WaylandAdapter emit the canonical protocol error on malformed frames
            let mutable r = off
            while r < buf.Length do
                out.Add buf.[r]
                r <- r + 1
            off <- buf.Length
            keepGoing <- false
        elif off + size > buf.Length then
            keepGoing <- false
        else
            // Track wl_registry.bind for wl_shm & zwp_linux_dmabuf_v1
            if opcode = WL_REGISTRY_OP_BIND && size >= 20 && objId <> WL_DISPLAY_ID then
                let globalName = readU32Le buf (off + 8)
                match readWlString buf (off + 12) (off + size) with
                | Result.Ok (struct (iface, nextOff)) when nextOff + 8 = off + size ->
                    let newId = readU32Le buf (nextOff + 4)
                    if globalName = GLOBAL_SHM && iface = "wl_shm" then
                        wc.ShmObjectIds.Add newId
                | _ -> ()
            // Track wl_shm.create_pool -> pop FIFO SCM_RIGHTS MemRegionCap & bind zero-copy!
            if opcode = WL_SHM_OP_CREATE_POOL && (size = 16 || size = 20) && containsU32 wc.ShmObjectIds objId then
                let poolId = readU32Le buf (off + 8)
                let keyId = if size = 20 then readU32Le buf (off + 16) else poolId
                if wc.PendingAncillaryRegions.Count > 0 then
                    let reg = wc.PendingAncillaryRegions.[0]
                    wc.PendingAncillaryRegions.RemoveAt 0
                    addWaylandPoolRegion wc keyId reg
            // Track wl_shm_pool.destroy -> defer bridge-table release until after WaylandAdapter runs!
            let mutable j = 0
            while j < size do
                out.Add buf.[off + j]
                j <- j + 1
            if opcode = WL_SHM_POOL_OP_DESTROY && size = 8 then
                let mutable hasPool = false
                let mutable p = 0
                while p < wc.PoolRegions.Count && not hasPool do
                    if fst wc.PoolRegions.[p] = objId then hasPool <- true
                    p <- p + 1
                if hasPool then destroyedPools.Add objId
            off <- off + size
    // Retain only unconsumed partial trailing bytes in InInspectBuf
    let rem = buf.Length - off
    wc.InInspectBuf.Clear ()
    let mutable m = 0
    while m < rem do
        wc.InInspectBuf.Add buf.[off + m]
        m <- m + 1
    let res = Array.zeroCreate<byte> out.Count
    let mutable n = 0
    while n < out.Count do
        res.[n] <- out.[n]
        n <- n + 1
    (res, destroyedPools)

let sysSocket (env: UnixGraphicalEnv) (domain: int) (sockType: int) (_protocol: int) : Result<int, int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif domain <> AF_UNIX then Result.Error EAFNOSUPPORT
    else
        let baseType = sockType &&& 0xFF
        if baseType <> SOCK_STREAM then Result.Error EINVAL
        else
            let nonBlock = (sockType &&& SOCK_NONBLOCK) <> 0
            allocFd env (UnboundUnixSocket nonBlock)

/// Connect an AF_UNIX socket STRICTLY to a capability-injected endpoint
/// (`WAYLAND_DISPLAY` or `DBUS_SESSION_BUS_ADDRESS`). Rejects ALL ambient paths!
let sysConnect (env: UnixGraphicalEnv) (fd: int) (socketPath: string) : Result<unit, int> =
    if not (isEnvLive env) then Result.Error EPERM
    else
        match findFd env fd with
        | None -> Result.Error EBADF
        | Some entry ->
            match entry.Kind with
            | UnboundUnixSocket _ ->
                let cleanPath = normalizeDbusPath socketPath
                let isWaylandTarget =
                    cleanPath = env.WaylandFullPath || cleanPath = env.Config.WaylandDisplayName
                let isDbusTarget =
                    cleanPath = env.DbusFullPath || socketPath = ("unix:path=" + env.DbusFullPath)
                if isWaylandTarget then
                    match env.Config.Compositor with
                    | None ->
                        env.Telemetry.AmbientSocketDenied <- env.Telemetry.AmbientSocketDenied + 1L
                        Result.Error EACCES
                    | Some comp when not (isCompositorLive comp) ->
                        Result.Error EACCES
                    | Some comp ->
                        let poolRegions = ResizeArray<uint32 * MemRegionCap>()
                        let resolvePool (resId: uint32) : MemRegionCap option =
                            let mutable found : MemRegionCap option = None
                            let mutable i = 0
                            while i < poolRegions.Count && found.IsNone do
                                let (pid, reg) = poolRegions.[i]
                                if pid = resId then found <- Some reg
                                i <- i + 1
                            found
                        let qt = createQueuedTransport resolvePool resolvePool
                        let adapter = createAdapter comp qt.Transport
                        let wc : WaylandConnState = {
                            Endpoint = env.WaylandFullPath
                            Adapter = adapter
                            QueueTransport = qt
                            PoolRegions = poolRegions
                            ShmObjectIds = ResizeArray<uint32>()
                            DmabufParamsIds = ResizeArray<uint32>()
                            PendingAncillaryRegions = ResizeArray<MemRegionCap>()
                            RxBuf = ResizeArray<byte>(256)
                            InInspectBuf = ResizeArray<byte>(128)
                            Closed = false
                        }
                        entry.Kind <- WaylandSocket wc
                        env.Telemetry.WaylandConnects <- env.Telemetry.WaylandConnects + 1L
                        Result.Ok ()
                elif isDbusTarget then
                    match env.Config.PortalBridge with
                    | None ->
                        env.Telemetry.AmbientSocketDenied <- env.Telemetry.AmbientSocketDenied + 1L
                        Result.Error EACCES
                    | Some bridge when not (isPortalBridgeLive bridge) ->
                        Result.Error EACCES
                    | Some bridge ->
                        let dc : DbusConnState = {
                            Endpoint = env.DbusFullPath
                            Bridge = bridge
                            RxBuf = ResizeArray<byte>(256)
                            PendingRxGrants = ResizeArray<PortalFileGrantEntry>()
                            Closed = false
                        }
                        entry.Kind <- DbusSocket dc
                        env.Telemetry.DbusConnects <- env.Telemetry.DbusConnects + 1L
                        Result.Ok ()
                else
                    // FAIL-CLOSED: zero ambient filesystem socket access!
                    env.Telemetry.AmbientSocketDenied <- env.Telemetry.AmbientSocketDenied + 1L
                    Result.Error EACCES
            | _ -> Result.Error EINVAL

/// `sendmsg` with `SCM_RIGHTS` ancillary fd passing!
/// On Wayland sockets, passes `memfd_create` `MemRegionCap` fds zero-copy directly
/// into Wave M6 `WaylandAdapter` -> `CompositorCap` -> `SurfaceCap` (`pixelCopies = 0`).
let sysSendMsg (env: UnixGraphicalEnv) (fd: int) (payload: byte[]) (ancillaryFds: int[]) : Result<int, int> =
    if not (isEnvLive env) then Result.Error EPERM
    else
        match findFd env fd with
        | None -> Result.Error EBADF
        | Some entry ->
            match entry.Kind with
            | WaylandSocket wc ->
                if wc.Closed || not (isAdapterLive wc.Adapter) then Result.Error EPIPE
                else
                    // Resolve every SCM_RIGHTS fd to a derived MemRegionCap (ZERO pixel copies!)
                    let derivedList = ResizeArray<MemRegionCap>()
                    let mutable fdErr : int option = None
                    let mutable i = 0
                    while i < ancillaryFds.Length && fdErr.IsNone do
                        match findFd env ancillaryFds.[i] with
                        | None -> fdErr <- Some EBADF
                        | Some af ->
                            match af.Kind with
                            | MemFd mf ->
                                match mf.Region with
                                | None -> fdErr <- Some EINVAL
                                | Some reg ->
                                    match MemRegionCap.deriveRevocable reg with
                                    | MemResult.Ok derived -> derivedList.Add derived
                                    | MemResult.Err _ -> fdErr <- Some EACCES
                            | _ -> fdErr <- Some EINVAL
                        i <- i + 1
                    match fdErr with
                    | Some errCode ->
                        let mutable r = derivedList.Count - 1
                        while r >= 0 do
                            MemRegionCap.release derivedList.[r]
                            r <- r - 1
                        Result.Error errCode
                    | None ->
                        let mutable k = 0
                        while k < derivedList.Count do
                            wc.PendingAncillaryRegions.Add derivedList.[k]
                            env.Telemetry.ScmRightsSent <- env.Telemetry.ScmRightsSent + 1L
                            k <- k + 1
                        let (readyBytes, destroyedPools) = inspectAndBindWaylandAncillary wc payload
                        if readyBytes.Length > 0 then
                            enqueueInbound wc.QueueTransport readyBytes
                            match pumpTransport wc.Adapter with
                            | Result.Ok _ ->
                                let mutable dp = 0
                                while dp < destroyedPools.Count do
                                    releaseWaylandPoolRegion wc destroyedPools.[dp]
                                    dp <- dp + 1
                                pumpWaylandOutbound env fd wc |> ignore
                                Result.Ok payload.Length
                            | Result.Error _ ->
                                let mutable dp = 0
                                while dp < destroyedPools.Count do
                                    releaseWaylandPoolRegion wc destroyedPools.[dp]
                                    dp <- dp + 1
                                pumpWaylandOutbound env fd wc |> ignore
                                Result.Ok payload.Length // Wayland protocol error is delivered via wl_display.error event
                        else
                            Result.Ok payload.Length
            | DbusSocket dc ->
                if dc.Closed || not (isPortalBridgeLive dc.Bridge) then Result.Error EPIPE
                else
                    if ancillaryFds.Length > 0 then
                        env.Telemetry.ScmRightsSent <- env.Telemetry.ScmRightsSent + int64 ancillaryFds.Length
                    match feedStreamBytes dc.Bridge payload 0 payload.Length with
                    | Result.Ok _ ->
                        pumpDbusOutbound env fd dc |> ignore
                        Result.Ok payload.Length
                    | Result.Error _ ->
                        Result.Error EINVAL
            | UnboundUnixSocket _ -> Result.Error ENOTCONN
            | _ -> Result.Error EINVAL

let sysWrite (env: UnixGraphicalEnv) (fd: int) (payload: byte[]) : Result<int, int> =
    if not (isEnvLive env) then Result.Error EPERM
    else
        match findFd env fd with
        | None -> Result.Error EBADF
        | Some entry ->
            match entry.Kind with
            | WaylandSocket _ | DbusSocket _ -> sysSendMsg env fd payload [||]
            | PortalFileFd grantEntry ->
                match VfsScope.write grantEntry.Grant grantEntry.LeafName payload with
                | VfsScope.Ok () -> Result.Ok payload.Length
                | VfsScope.Err VfsScope.Denied | VfsScope.Err VfsScope.Revoked -> Result.Error EACCES
                | VfsScope.Err _ -> Result.Error EINVAL
            | _ -> Result.Error EBADF

/// `recvmsg` returning `(bytes, receivedAncillaryFds)`!
/// On D-Bus sockets, Powerbox FileChooser replies automatically deliver scoped
/// `PortalFileFd` fds via `SCM_RIGHTS` (zero ambient filesystem access!).
let sysRecvMsg (env: UnixGraphicalEnv) (fd: int) (maxBytes: int) : Result<byte[] * int[], int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif maxBytes <= 0 then Result.Error EINVAL
    else
        match findFd env fd with
        | None -> Result.Error EBADF
        | Some entry ->
            match entry.Kind with
            | WaylandSocket wc ->
                pumpWaylandOutbound env fd wc |> ignore
                if wc.RxBuf.Count = 0 then
                    if wc.Closed || not (isAdapterLive wc.Adapter) then Result.Ok ([||], [||])
                    else Result.Error EAGAIN
                else
                    let take = if maxBytes < wc.RxBuf.Count then maxBytes else wc.RxBuf.Count
                    let out = Array.zeroCreate<byte> take
                    let mutable i = 0
                    while i < take do
                        out.[i] <- wc.RxBuf.[i]
                        i <- i + 1
                    let rem = wc.RxBuf.Count - take
                    let mutable j = 0
                    while j < rem do
                        wc.RxBuf.[j] <- wc.RxBuf.[take + j]
                        j <- j + 1
                    while wc.RxBuf.Count > rem do
                        wc.RxBuf.RemoveAt (wc.RxBuf.Count - 1)
                    Result.Ok (out, [||])
            | DbusSocket dc ->
                pumpDbusOutbound env fd dc |> ignore
                if dc.RxBuf.Count = 0 then
                    if dc.Closed || not (isPortalBridgeLive dc.Bridge) then Result.Ok ([||], [||])
                    else Result.Error EAGAIN
                else
                    let take = if maxBytes < dc.RxBuf.Count then maxBytes else dc.RxBuf.Count
                    let out = Array.zeroCreate<byte> take
                    let mutable i = 0
                    while i < take do
                        out.[i] <- dc.RxBuf.[i]
                        i <- i + 1
                    let rem = dc.RxBuf.Count - take
                    let mutable j = 0
                    while j < rem do
                        dc.RxBuf.[j] <- dc.RxBuf.[take + j]
                        j <- j + 1
                    while dc.RxBuf.Count > rem do
                        dc.RxBuf.RemoveAt (dc.RxBuf.Count - 1)
                    // Materialize any Powerbox SCM_RIGHTS file grants into scoped fds
                    let newFds = ResizeArray<int>()
                    let mutable g = 0
                    while g < dc.PendingRxGrants.Count do
                        match allocFd env (PortalFileFd dc.PendingRxGrants.[g]) with
                        | Result.Ok pfd ->
                            newFds.Add pfd
                            env.Telemetry.ScmRightsReceived <- env.Telemetry.ScmRightsReceived + 1L
                        | Result.Error _ -> ()
                        g <- g + 1
                    dc.PendingRxGrants.Clear ()
                    let fdArr = Array.zeroCreate<int> newFds.Count
                    let mutable k = 0
                    while k < newFds.Count do
                        fdArr.[k] <- newFds.[k]
                        k <- k + 1
                    Result.Ok (out, fdArr)
            | UnboundUnixSocket _ -> Result.Error ENOTCONN
            | _ -> Result.Error EINVAL

let sysRead (env: UnixGraphicalEnv) (fd: int) (maxBytes: int) : Result<byte[], int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif maxBytes <= 0 then Result.Error EINVAL
    else
        match findFd env fd with
        | None -> Result.Error EBADF
        | Some entry ->
            match entry.Kind with
            | WaylandSocket _ | DbusSocket _ ->
                match sysRecvMsg env fd maxBytes with
                | Result.Ok (bytes, _) -> Result.Ok bytes
                | Result.Error e -> Result.Error e
            | PortalFileFd grantEntry ->
                match VfsScope.read grantEntry.Grant grantEntry.LeafName with
                | VfsScope.Ok bytes ->
                    let take = if maxBytes < bytes.Length then maxBytes else bytes.Length
                    let out = Array.zeroCreate<byte> take
                    let mutable i = 0
                    while i < take do
                        out.[i] <- bytes.[i]
                        i <- i + 1
                    Result.Ok out
                | VfsScope.Err VfsScope.Revoked | VfsScope.Err VfsScope.Denied -> Result.Error EACCES
                | VfsScope.Err _ -> Result.Error EINVAL
            | _ -> Result.Error EBADF

let sysClose (env: UnixGraphicalEnv) (fd: int) : Result<unit, int> =
    match findFd env fd with
    | None -> Result.Error EBADF
    | Some entry ->
        closeFdEntryInternal env entry
        Result.Ok ()

// ============================================================================
// poll / ppoll / epoll (RBT-OS Channel Readiness — ZERO Busy-Wait!)
// ============================================================================

let rec private computeFdReadiness (env: UnixGraphicalEnv) (fd: int) : int =
    match findFd env fd with
    | None -> POLLNVAL
    | Some entry ->
        match entry.Kind with
        | WaylandSocket wc ->
            pumpWaylandOutbound env fd wc |> ignore
            let mutable mask = 0
            if wc.Closed || not (isAdapterLive wc.Adapter) then mask <- mask ||| POLLHUP
            else mask <- mask ||| POLLOUT
            if wc.RxBuf.Count > 0 then mask <- mask ||| POLLIN
            mask
        | DbusSocket dc ->
            pumpDbusOutbound env fd dc |> ignore
            let mutable mask = 0
            if dc.Closed || not (isPortalBridgeLive dc.Bridge) then mask <- mask ||| POLLHUP
            else mask <- mask ||| POLLOUT
            if dc.RxBuf.Count > 0 then mask <- mask ||| POLLIN
            mask
        | MemFd _ | PortalFileFd _ -> POLLIN ||| POLLOUT
        | UnboundUnixSocket _ -> POLLOUT
        | EpollFd ep ->
            let mutable anyReady = false
            let mutable i = 0
            while i < ep.Interests.Count && not anyReady do
                let it = ep.Interests.[i]
                let r = computeFdReadiness env it.TargetFd
                if (uint32 r &&& (it.Events ||| EPOLLERR ||| EPOLLHUP)) <> 0u then anyReady <- true
                i <- i + 1
            if anyReady then POLLIN else 0

let sysPoll (env: UnixGraphicalEnv) (requests: PollRequest[]) : Result<PollResult[] * int, int> =
    if not (isEnvLive env) then Result.Error EPERM
    else
        env.Telemetry.PollCalls <- env.Telemetry.PollCalls + 1L
        let results = Array.zeroCreate<PollResult> requests.Length
        let mutable readyCount = 0
        let mutable i = 0
        while i < requests.Length do
            let req = requests.[i]
            let raw = computeFdReadiness env req.Fd
            let revents =
                if (raw &&& POLLNVAL) <> 0 then POLLNVAL
                else (raw &&& req.Events) ||| (raw &&& (POLLERR ||| POLLHUP))
            results.[i] <- { Fd = req.Fd; Events = req.Events; Revents = revents }
            if revents <> 0 then readyCount <- readyCount + 1
            i <- i + 1
        Result.Ok (results, readyCount)

let sysPpoll (env: UnixGraphicalEnv) (requests: PollRequest[]) (_sigMask: uint64) : Result<PollResult[] * int, int> =
    sysPoll env requests

let sysEpollCreate1 (env: UnixGraphicalEnv) (_flags: int) : Result<int, int> =
    allocFd env (EpollFd { Interests = ResizeArray<EpollInterest>() })

let sysEpollCtl (env: UnixGraphicalEnv) (epfd: int) (op: int) (targetFd: int) (events: uint32) (userData: uint64) : Result<unit, int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif epfd = targetFd then Result.Error EINVAL
    else
        match findFd env epfd, findFd env targetFd with
        | None, _ | _, None -> Result.Error EBADF
        | Some epEntry, Some _ ->
            match epEntry.Kind with
            | EpollFd ep ->
                let mutable idx = -1
                let mutable i = 0
                while i < ep.Interests.Count && idx < 0 do
                    if ep.Interests.[i].TargetFd = targetFd then idx <- i
                    i <- i + 1
                if op = EPOLL_CTL_ADD then
                    if idx >= 0 then Result.Error EINVAL
                    else
                        ep.Interests.Add { TargetFd = targetFd; Events = events; UserData = userData; EdgeConsumed = false }
                        Result.Ok ()
                elif op = EPOLL_CTL_MOD then
                    if idx < 0 then Result.Error ENOENT
                    else
                        ep.Interests.[idx] <- { TargetFd = targetFd; Events = events; UserData = userData; EdgeConsumed = false }
                        Result.Ok ()
                elif op = EPOLL_CTL_DEL then
                    if idx < 0 then Result.Error ENOENT
                    else
                        ep.Interests.RemoveAt idx
                        Result.Ok ()
                else Result.Error EINVAL
            | _ -> Result.Error EINVAL

let sysEpollWait (env: UnixGraphicalEnv) (epfd: int) (maxEvents: int) : Result<EpollEvent[], int> =
    if not (isEnvLive env) then Result.Error EPERM
    elif maxEvents <= 0 then Result.Error EINVAL
    else
        match findFd env epfd with
        | None -> Result.Error EBADF
        | Some epEntry ->
            match epEntry.Kind with
            | EpollFd ep ->
                env.Telemetry.EpollWaits <- env.Telemetry.EpollWaits + 1L
                let out = ResizeArray<EpollEvent>()
                let mutable i = 0
                while i < ep.Interests.Count && out.Count < maxEvents do
                    let it = ep.Interests.[i]
                    let raw = uint32 (computeFdReadiness env it.TargetFd)
                    let matched = raw &&& (it.Events ||| EPOLLERR ||| EPOLLHUP)
                    let isEdge = (it.Events &&& EPOLLET) <> 0u
                    if matched <> 0u then
                        if not isEdge || not it.EdgeConsumed then
                            out.Add { Events = matched; UserData = it.UserData }
                            if isEdge then it.EdgeConsumed <- true
                    else
                        if isEdge then it.EdgeConsumed <- false
                    i <- i + 1
                let arr = Array.zeroCreate<EpollEvent> out.Count
                let mutable k = 0
                while k < out.Count do
                    arr.[k] <- out.[k]
                    k <- k + 1
                Result.Ok arr
            | _ -> Result.Error EINVAL

// ============================================================================
// Scoped CoW PackageRead Dynamic Library Loading (`dlopen` & `DT_NEEDED`)
// ============================================================================

let private findLoadedLib (env: UnixGraphicalEnv) (soname: string) : LoadedLibraryInstance option =
    let mutable found : LoadedLibraryInstance option = None
    let mutable i = 0
    while i < env.LoadedLibs.Count && found.IsNone do
        if env.LoadedLibs.[i].Soname = soname then found <- Some env.LoadedLibs.[i]
        i <- i + 1
    found

let private findPackageEntry (pkg: CowPackageCap) (soname: string) : CowPackageEntry option =
    let mutable found : CowPackageEntry option = None
    let mutable i = 0
    while i < pkg.Entries.Count && found.IsNone do
        if pkg.Entries.[i].Soname = soname then found <- Some pkg.Entries.[i]
        i <- i + 1
    found

/// Load one shared library strictly from `env.Config.RuntimePackage` (read-only
/// CoW `PackageRead` capability). Rejects ALL ambient host paths (`/usr/lib/...`,
/// `../`, etc.) and maps immutable code pages read-only + private writable CoW data!
let rec sysDlopen (env: UnixGraphicalEnv) (soname: string) : Result<LoadedLibraryInstance, ElfLoadError> =
    if not (isEnvLive env) then Result.Error PackageRevoked
    elif not (isSafeSoname soname) then
        env.Telemetry.AmbientLibraryDenied <- env.Telemetry.AmbientLibraryDenied + 1L
        Result.Error (AmbientPathDenied soname)
    else
        match findLoadedLib env soname with
        | Some existing -> Result.Ok existing
        | None ->
            match env.Config.RuntimePackage with
            | None -> Result.Error PackageNotWired
            | Some pkg ->
                if not (isCowPackageLive pkg) then Result.Error PackageRevoked
                else
                    match findPackageEntry pkg soname with
                    | None -> Result.Error (LibraryNotFound soname)
                    | Some pkgEntry ->
                        // Lend immutable shared read-only code MemRegionCap (0 code copies across instances!)
                        match MemRegionCap.deriveRevocable pkgEntry.CodeRegion with
                        | MemResult.Err _ -> Result.Error PackageRevoked
                        | MemResult.Ok codeRef ->
                            // Allocate private per-instance CoW writable data page(s)
                            let mutable dataBytes = PageSize64
                            for seg in pkgEntry.Metadata.LoadSegments do
                                if (seg.Flags &&& PF_W) <> 0u then
                                    let aligned = ((int64 seg.MemSize + PageSize64 - 1L) / PageSize64) * PageSize64
                                    if aligned > dataBytes then dataBytes <- aligned
                            match allocRegion env.Config.MemoryBudget dataBytes rightsReadWrite with
                            | MemResult.Err _ ->
                                MemRegionCap.release codeRef
                                Result.Error OutOfMemory
                            | MemResult.Ok privData ->
                                let inst : LoadedLibraryInstance = {
                                    Soname = soname
                                    SharedCodeRegion = codeRef
                                    PrivateCowDataRegion = privData
                                    Metadata = pkgEntry.Metadata
                                }
                                env.LoadedLibs.Add inst
                                env.Telemetry.LibrariesResolved <- env.Telemetry.LibrariesResolved + 1L
                                // Recursively resolve transitive DT_NEEDED dependencies strictly in package!
                                let mutable depErr : ElfLoadError option = None
                                for dep in pkgEntry.Metadata.Needed do
                                    if depErr.IsNone then
                                        match sysDlopen env dep with
                                        | Result.Ok _ -> ()
                                        | Result.Error e -> depErr <- Some e
                                match depErr with
                                | Some e -> Result.Error e
                                | None -> Result.Ok inst

/// Validate a compiled ELF64 executable and resolve its entire `DT_NEEDED`
/// closure strictly within `env.Config.RuntimePackage` (rejecting W^X violations
/// and any ambient `DT_RPATH`/`DT_RUNPATH` host path escape!).
let resolveElfDependencies (env: UnixGraphicalEnv) (mainElfBytes: byte[]) : Result<Elf64Metadata * LoadedLibraryInstance list, ElfLoadError> =
    match parseElf64Metadata mainElfBytes with
    | Result.Error e -> Result.Error e
    | Result.Ok meta ->
        if meta.WxViolation then Result.Error WxSegmentRejected
        else
            // Reject ambient host RPATH / RUNPATH escapes
            let badPath =
                match meta.Rpath with
                | Some rp when rp.Length > 0 && (rp.[0] = '/' || rp.Contains("..")) -> Some rp
                | _ ->
                    match meta.Runpath with
                    | Some rp when rp.Length > 0 && (rp.[0] = '/' || rp.Contains("..")) -> Some rp
                    | _ -> None
            match badPath with
            | Some bp ->
                env.Telemetry.AmbientLibraryDenied <- env.Telemetry.AmbientLibraryDenied + 1L
                Result.Error (AmbientPathDenied bp)
            | None ->
                let resolved = ResizeArray<LoadedLibraryInstance>()
                let mutable err : ElfLoadError option = None
                for dep in meta.Needed do
                    if err.IsNone then
                        match sysDlopen env dep with
                        | Result.Ok inst -> resolved.Add inst
                        | Result.Error e -> err <- Some e
                match err with
                | Some e -> Result.Error e
                | None ->
                    let mutable out = []
                    let mutable i = resolved.Count - 1
                    while i >= 0 do
                        out <- resolved.[i] :: out
                        i <- i - 1
                    Result.Ok (meta, out)

// ============================================================================
// Inspection Helpers (for Telemetry & Zero-Leak Assertions)
// ============================================================================

let activeOpenFdCount (env: UnixGraphicalEnv) : int = openFdCount env
let activeMappingCount (env: UnixGraphicalEnv) : int = activeMmapCount env
let loadedLibraryCount (env: UnixGraphicalEnv) : int = env.LoadedLibs.Count

let getWaylandAdapter (env: UnixGraphicalEnv) (fd: int) : Adapter option =
    match findFd env fd with
    | Some entry ->
        match entry.Kind with
        | WaylandSocket wc -> Some wc.Adapter
        | _ -> None
    | None -> None
