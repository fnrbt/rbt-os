module PalProbe

open UserProcess

// ============================================================================
// Live KVM / QEMU probe for freestanding ring-3 capability PAL guests
// (user/dotnet-pal/test_pal_guest.elf).
//
// Parses a standard ET_EXEC ELF64 image passed as an immutable FrozenBuf grant
// from kernel boot, maps RX/RW PT_LOAD segments into an UserProcess domain with
// strict W^X, provisions a RAM-backed Packages/1 store, and runs a cooperative
// round-robin multi-thread scheduler over UserProcess.resumeThreadWithGate
// servicing all 28 core RBT_SYS_* kernel primitives (user/dotnet-pal/rbt_pal.h),
// with Vfs/1, Packages/1, Log/1, Surface/1, Block/1, and Net/1 served as CapRpc
// (RVal1) services over the pre-granted synchronous OsChan (palChanCapDefault = 10).
// ============================================================================

// Core ring-3 capability syscall numbers matching user/dotnet-pal/rbt_pal.h byte-for-byte.
[<Literal>]
let private sysAllocPages = 0x1001L
[<Literal>]
let private sysFreePages = 0x1002L
[<Literal>]
let private sysProtectPages = 0x1003L
[<Literal>]
let private sysSpawnThread = 0x1004L
[<Literal>]
let private sysExitThread = 0x1005L
[<Literal>]
let private sysFutexWait = 0x1006L
[<Literal>]
let private sysFutexWake = 0x1007L
[<Literal>]
let private sysSetFsBase = 0x1008L
[<Literal>]
let private sysRegisterFaultUpcall = 0x1009L
[<Literal>]
let private sysClockNowNs = 0x100AL
[<Literal>]
let private sysGetRandom = 0x100BL
[<Literal>]
let private sysExit = 0x100DL
[<Literal>]
let private sysAllocDualCode = 0x100EL
[<Literal>]
let private sysWriteDualCode = 0x100FL
[<Literal>]
let private sysSealCodeRx = 0x1010L
[<Literal>]
let private sysRegisterSigHandler = 0x101FL
[<Literal>]
let private sysSigreturn = 0x1020L
[<Literal>]
let private sysThreadSignal = 0x1021L
[<Literal>]
let private sysChanCreate = 0x1031L
[<Literal>]
let private sysChanSend = 0x1032L
[<Literal>]
let private sysChanRecv = 0x1033L
[<Literal>]
let private sysChanPoll = 0x1034L
[<Literal>]
let private sysShmCreate = 0x1035L
[<Literal>]
let private sysShmMap = 0x1036L
[<Literal>]
let private sysShmUnmap = 0x1037L
[<Literal>]
let private sysShmClose = 0x1038L
[<Literal>]
let private sysChanSendCap = 0x1039L
[<Literal>]
let private sysChanRecvCap = 0x103AL
[<Literal>]
let private sysFutexWaitIo = 0x103BL
[<Literal>]
let private sysRingLink = 0x10B0L
[<Literal>]
let private ringOpPark = 1L
[<Literal>]
let private ringOpDisconnect = 3L
[<Literal>]
let private ringOpReceive = 5L
[<Literal>]
let private errRingClosed = -32L
// Fixed guest address of the RingLink view (RBT_RING_WORKER_BASE).
[<Literal>]
let private ringGuestVa = 0x803e000000L
// Marks a thread parked on the ring in chanWaitHandles. Never a guest handle.
[<Literal>]
let private ringWaitHandle = -2L
[<Literal>]
let private shmSendFlagMove = 1L
let mutable private nextChanOwnerId = 1L
[<Literal>]
let private chanCapDefault = 6L
[<Literal>]
let private palChanCapDefault = 10L
[<Literal>]
let private dynChanHandleBase = 1000L
[<Literal>]
let private palChanRingBytes = 131072
[<Literal>]
let private chanWaitSentinelVa = -1L
[<Literal>]
let private surfaceCapDefault = 7L
[<Literal>]
let private blkCapDefault = 8L
[<Literal>]
let private netCapDefault = 9L
[<Literal>]
let private gpuCapDefault = 11L
[<Literal>]
let private surfaceFmtBgra8888 = 1u
[<Literal>]
let private maxShmPages = 32768 // 128 MiB cap per Shm/1 SharedRegion

// Negated error codes matching user/dotnet-pal/rbt_pal.h.
[<Literal>]
let private errPerm = -1L
[<Literal>]
let private errNoEnt = -2L
[<Literal>]
let private errIntr = -4L
[<Literal>]
let private errIo = -5L
[<Literal>]
let private errAgain = -11L
[<Literal>]
let private errNoMem = -12L
[<Literal>]
let private errAcces = -13L
[<Literal>]
let private errInval = -22L
[<Literal>]
let private errNoSys = -38L
[<Literal>]
let private errTimedOut = -110L
[<Literal>]
let private errRevoked = -130L

// Protection flags matching user/dotnet-pal/rbt_pal.h.
[<Literal>]
let private protNoAccess = 0L
[<Literal>]
let private protReadOnly = 1L
[<Literal>]
let private protReadWrite = 2L
[<Literal>]
let private protExecRead = 3L

[<Literal>]
let private pageBytes64 = 4096L
[<Literal>]
let private maxElfPhnum = 32
[<Literal>]
let private maxSegBytes = 16777216L // 16 MiB per PT_LOAD sanity cap (pal-test)
[<Literal>]
let private runtimeMaxSegBytes = 67108864L // 64 MiB per PT_LOAD cap (runtime mode)
[<Literal>]
let private mainStackPages = 4      // 16 KiB writable main stack (pal-test)
[<Literal>]
let private heapPoolPages = 128     // 512 KiB anonymous RW/RO/NoAccess pool (pal-test)
[<Literal>]
let private dualHeadroomPages = 16  // dynamic DualCodeWx headroom (pal-test)
[<Literal>]
let private runtimeMainStackPages = 2048    // 8 MiB writable main stack (runtime, matches Linux RLIMIT_STACK)
[<Literal>]
let private runtimeMmapArenaBase = 0x600000000000L // 96 TiB (PML4[192..199]) lazy virtual reservation arena (runtime)
[<Literal>]
let private runtimeMmapArenaPages = 0x40000000    // 4 TiB virtual arena (0 eager RAM; fits .NET NativeAOT ~51 GiB GC reserve)

let private findRuntimeMmapArenaBase () : int64 =
    if isAllowedUserVaRange kptrNull runtimeMmapArenaBase runtimeMmapArenaPages then
        runtimeMmapArenaBase
    else
        let mutable found = 0L
        let mutable slot = 247
        while slot >= 2 && found = 0L do
            let candidate = int64 slot <<< 39
            if isAllowedUserVaRange kptrNull candidate runtimeMmapArenaPages then
                found <- candidate
            slot <- slot - 1
        found
[<Literal>]
let private runtimeDualHeadroomPages = 2048 // 8 MiB dynamic DualCodeWx headroom (runtime)
[<Literal>]
let private maxDualRegions = 256    // bounded DualCodeWx/CodeRx tracking table
let private maxR2rAllocPages = 16384 // 64 MiB cap per direct R2R DualCodeWx/CodeRx mapping
[<Literal>]
let private soSlotCount = 8         // contiguous RX+RW slots for -fPIC -shared .so files (runtime)
[<Literal>]
let private soSlotStride = 0x01000000L // 16 MiB per slot (matches rbt_musl_dl.h)
[<Literal>]
let private soSlotRxBytes = 0x00F00000L // 15 MiB (3840 pages) RO+RX DualCodeWx half
[<Literal>]
let private soSlotRxPages = 3840
[<Literal>]
let private soSlotRwPages = 256     // 1 MiB PrivateRwNx RW half per slot
[<Literal>]
let private maxRpkAssets = 512
[<Literal>]
let private maxRpkBytes = 100663296 // 96 MiB cap for opt/fsc/pal-pkg / dotnet-app-pkg RPK1 bundle
[<Literal>]
let private pkgIndexHashHi = 0x52504B3149445831L // "RPK1IDX1"
[<Literal>]
let private pkgIndexHashLo = 1L
[<Literal>]
let private runtimeMaxAssetReadBytes = 16777216L // 16 MiB single-read cap (fits libSkiaSharp.so 2.88.9)
[<Literal>]
let private dualStateFree = 0
[<Literal>]
let private dualStateWritable = 1
[<Literal>]
let private dualStateSealed = 2
[<Literal>]
let private dualStateRecycled = 3
[<Literal>]
let private maxStaticTrackedPages = 256
[<Literal>]
let private runtimeMaxStaticTrackedPages = 16384
[<Literal>]
let private maxSchedulerSteps = 4096
[<Literal>]
let private runtimeMaxSchedulerSteps = 2000000
[<Literal>]
let private pkgCapHandle = 1L
[<Literal>]
let private logCapHandle = 2L
[<Literal>]
let private vfsCapHandle = 3L
[<Literal>]
let private vfsChildCapHandle = 4L
[<Literal>]
let private vfsGrandchildCapHandle = 5L
[<Literal>]
let private vfsChildSubdir = "sub"
[<Literal>]
let private vfsGrandchildSubdir = "gc"
[<Literal>]
let private vfsGrandchildByteQuota = 32L
[<Literal>]
let private vfsGrandchildEntryQuota = 2
[<Literal>]
let private vfsRightRead = 1L
[<Literal>]
let private vfsRightWrite = 2L
[<Literal>]
let private maxOpenVfsFds = 16
[<Literal>]
let private runtimeMaxOpenVfsFds = 64
[<Literal>]
let private maxVfsPathBytes = 256L
[<Literal>]
let private maxVfsReadBytes = 65536L
[<Literal>]
let private maxVfsWriteBytes = 65536L
[<Literal>]
let private maxVfsFileBytes = 65536L
[<Literal>]
let private maxVfsByteQuota = 65536L
[<Literal>]
let private runtimeMaxVfsByteQuota = 16777216L // 16 MiB runtime VfsScope quota
[<Literal>]
let private maxVfsEntryQuota = 32
[<Literal>]
let private runtimeMaxVfsEntryQuota = 512
[<Literal>]
let private maxVfsListEntries = 64L
[<Literal>]
let private vfsDirentBytes = 80L
[<Literal>]
let private pkgHelloPath = "hello.txt"
[<Literal>]
let private pkgConfigPath = "config.txt"
[<Literal>]
let private maxOpenAssets = 256
[<Literal>]
let private maxAssetReadBytes = 65536L
[<Literal>]
let private maxLogWriteBytes = 256L
[<Literal>]
let private allSyscallsMask = 0x3FFFFFFF
[<Literal>]
let private maxCanonicalUserEnd = 0x0000800000000000L

let private getU16LE (buf: byte[]) (off: int) : int =
    int buf.[off] ||| (int buf.[off + 1] <<< 8)

let private getU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private getI64LE (buf: byte[]) (off: int) : int64 =
    let lo = int64 (getU32LE buf off)
    let hi = int64 (getU32LE buf (off + 4))
    lo ||| (hi <<< 32)

let private putU32LE (buf: byte[]) (off: int) (v: int64) : unit =
    buf.[off]     <- byte (v &&& 0xFFL)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFL)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFL)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFL)

let private putI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    let u = uint64 v
    let mutable i = 0
    while i < 8 do
        buf.[off + i] <- byte ((u >>> (i * 8)) &&& 0xFFUL)
        i <- i + 1

let private hexNibble (c: char) : int64 =
    let code = int c
    if code >= 48 && code <= 57 then int64 (code - 48)
    elif code >= 97 && code <= 102 then int64 (code - 87)
    elif code >= 65 && code <= 70 then int64 (code - 55)
    else -1L

let private parseHexI64 (s: string) (off: int) : Result<int64, string> =
    if off < 0 || off + 16 > s.Length then
        Error "SHA-256 hex digest truncated"
    else
        let mutable v = 0L
        let mutable ok = true
        let mutable i = 0
        while i < 16 && ok do
            let n = hexNibble s.[off + i]
            if n < 0L then ok <- false
            else v <- (v <<< 4) ||| n
            i <- i + 1
        if ok then Ok v else Error "invalid hex character in digest"

let private asciiBytes (s: string) : byte[] =
    let out = Array.zeroCreate<byte> s.Length
    let mutable i = 0
    while i < s.Length do
        out.[i] <- byte (int s.[i])
        i <- i + 1
    out

let private bytesEqual (a: byte[]) (b: byte[]) : bool =
    if a.Length <> b.Length then false
    else
        let mutable ok = true
        let mutable i = 0
        while ok && i < a.Length do
            if a.[i] <> b.[i] then ok <- false
            i <- i + 1
        ok

let private mapUserProcessErr (e: UserProcessError) : int64 =
    match e with
    | Revoked -> errRevoked
    | Denied -> errAcces
    | BudgetExceeded | ProcessLimitExceeded -> errNoMem
    | InvalidSegment | InvalidAddress -> errInval
    | NotFound -> errNoEnt
    | NotDirectChild | CycleDetected | AlreadyExists | BackendError -> errPerm

let private mapShmErr (e: Shm.ShmError) : int64 =
    match e with
    | Shm.Revoked -> errRevoked
    | Shm.Denied | Shm.ReadOnly | Shm.Sealed -> errAcces
    | Shm.OutOfBounds | Shm.InvalidArg -> errInval
    | Shm.NotFound -> errNoEnt
    | Shm.BudgetExceeded | Shm.BackendError -> errNoMem

let private mapVfsErr (e: VfsScope.ScopeError) : int64 =
    match e with
    | VfsScope.Revoked -> errRevoked
    | VfsScope.Denied -> errPerm
    | VfsScope.InvalidPath -> errInval
    | VfsScope.QuotaExceeded -> errNoMem
    | VfsScope.EntryLimitExceeded -> errNoMem
    | VfsScope.NotFound -> errNoEnt
    | VfsScope.AlreadyExists -> errPerm
    | VfsScope.IsDirectory -> errInval
    | VfsScope.NotDirectory -> errInval
    | VfsScope.NotEmpty -> errInval
    | VfsScope.BackendError -> errInval
    | VfsScope.Changed -> errAgain
    | VfsScope.Conflict -> errAgain
    | VfsScope.Closed -> errRevoked
    | VfsScope.InvalidRange -> errInval
    | VfsScope.Unsupported -> errNoSys
    | VfsScope.Uncertain -> errIo

// Strictly validate a relative VFS path byte buffer in ring-0.
// Returns 0L when valid, errPerm for leading '/' or '..' traversal escapes,
// and errInval for empty/control/backslash/length/depth/'.' violations.
let private validateVfsPathBytes (buf: byte[]) (len: int) (allowEmpty: bool) : int64 =
    if len < 0 || len > buf.Length then
        errInval
    elif len = 0 then
        if allowEmpty then 0L else errInval
    elif buf.[0] = 47uy then
        errPerm
    elif buf.[len - 1] = 47uy then
        errInval
    else
        let mutable segCount = 0
        let mutable pos = 0
        let mutable err = 0L
        while err = 0L && pos < len do
            let segStart = pos
            while err = 0L && pos < len && buf.[pos] <> 47uy do
                let c = int buf.[pos]
                if c < 32 || c >= 127 || c = 92 then
                    err <- errInval
                pos <- pos + 1
            if err = 0L then
                let segLen = pos - segStart
                if segLen <= 0 || segLen > VfsScope.maxSegmentLen then
                    err <- errInval
                elif segLen = 1 && buf.[segStart] = 46uy then
                    err <- errInval
                elif segLen = 2 && buf.[segStart] = 46uy && buf.[segStart + 1] = 46uy then
                    err <- errPerm
                else
                    segCount <- segCount + 1
                    if segCount > VfsScope.maxPathDepth then
                        err <- errInval
                if err = 0L && pos < len then
                    pos <- pos + 1
                    if pos >= len || buf.[pos] = 47uy then
                        err <- errInval
        err

let private bytesToAsciiString (buf: byte[]) (len: int) : string option =
    if len = 0 then Some ""
    elif len < 0 || len > 4096 || len > buf.Length then None
    else
        let tmp = pageAllocK ()
        if kIsNull tmp then None
        else
            let mutable i = 0
            while i < len do
                kWr8 tmp (i * 1<bytes>) (int buf.[i])
                i <- i + 1
            let s = strFromBytes tmp (len * 1<bytes>)
            pageFreeK tmp
            Some s

type private TestVfs = {
    Provider: VfsScope.Provider
    Root: VfsScope.Grant
    Child: VfsScope.Grant
    Grandchild: VfsScope.Grant
}

let private provisionTestVfs (runtimeMode: bool) : Result<TestVfs, string> =
    let byteQuota = if runtimeMode then runtimeMaxVfsByteQuota else maxVfsByteQuota
    let entryQuota = if runtimeMode then runtimeMaxVfsEntryQuota else maxVfsEntryQuota
    let provider = VfsScope.createMemProvider ()
    match VfsScope.issueRootGrant provider vfsCapHandle "" VfsScope.ReadWrite byteQuota entryQuota with
    | VfsScope.Err _ -> Error "VfsScope.issueRootGrant failed"
    | VfsScope.Ok rootGrant ->
        match VfsScope.mkdir rootGrant vfsChildSubdir with
        | VfsScope.Err _ -> Error "VfsScope.mkdir child subdir failed"
        | VfsScope.Ok () ->
            match VfsScope.narrow rootGrant vfsChildCapHandle vfsChildSubdir VfsScope.ReadWrite (byteQuota / 2L) (entryQuota / 2) with
            | VfsScope.Err _ -> Error "VfsScope.narrow child grant failed"
            | VfsScope.Ok childGrant ->
                match VfsScope.mkdir childGrant vfsGrandchildSubdir with
                | VfsScope.Err _ -> Error "VfsScope.mkdir grandchild subdir failed"
                | VfsScope.Ok () ->
                    match VfsScope.narrow childGrant vfsGrandchildCapHandle vfsGrandchildSubdir VfsScope.ReadWrite vfsGrandchildByteQuota vfsGrandchildEntryQuota with
                    | VfsScope.Err _ -> Error "VfsScope.narrow grandchild grant failed"
                    | VfsScope.Ok grandchildGrant ->
                        Ok {
                            Provider = provider
                            Root = rootGrant
                            Child = childGrant
                            Grandchild = grandchildGrant
                        }

let private protToPerm (prot: int64) : PagePerm option =
    if prot = protNoAccess then Some NoAccess
    elif prot = protReadOnly then Some ReadOnly
    elif prot = protReadWrite then Some ReadWrite
    elif prot = protExecRead then Some ExecRead
    else None

let private permToProt (perm: PagePerm) : int64 =
    match perm with
    | NoAccess -> protNoAccess
    | ReadOnly -> protReadOnly
    | ReadWrite -> protReadWrite
    | ExecRead -> protExecRead

type private PageLookup = {
    Kind: int       // 0 = unmapped, 1 = heap pool, 2 = dual region, 3 = static seg
    Perm: int64
    EverExec: bool
    Slot: int
    PageOff: int
}

let private notFoundPage : PageLookup = {
    Kind = 0
    Perm = protNoAccess
    EverExec = false
    Slot = -1
    PageOff = -1
}

let private fail (msg: string) : unit =
    putS "[PAL-PROBE] FAIL: "
    putS msg
    nl ()

let private failCode (msg: string) (code: int64) : unit =
    putS "[PAL-PROBE] FAIL: "
    putS msg
    putS " code="
    putd (int code)
    nl ()

/// Reusable ring-3 ELF worker session backed by unified OsChan (CHN1).
type ChanWorkerSession = {
    Channel: OsChan.ChanEnd
    // Host end of the direct ring, only from openRingWorker and openVirglWorker. The
    // session owns it: never close it directly, and never use it after Close.
    Ring: RingLink.End option
    // Runs the guest until the ring (or Channel, without a ring) is readable. A
    // closed or malformed ring also counts as readable.
    PumpUntilPending: int -> Result<unit, string>
    // Redeem a Gpu/1 image-export ticket from this session. A positive buf
    // handle is owned by the caller; tickets mean nothing to other sessions.
    // Always 0 for a session without Gpu/1.
    TakeImage: int -> int
    Close: unit -> unit
}

/// Reusable ring-3 GUI worker session backed by a Bgra8888 Surface/1 framebuffer and unified OsChan (CHN1) / RingLink.
type SurfaceWorkerSession = {
    Channel: OsChan.ChanEnd
    Ring: RingLink.End option
    SurfacePages: KPtr[]
    Width: int
    Height: int
    Stride: int
    // None = exited; otherwise the next guest deadline, interruptible by input.
    PumpSlice: int -> Result<Deadline option, string>
    CopySurfaceRect: int -> int -> int -> int -> int -> bool
    Close: unit -> unit
}

// A snapshot may be scatter-backed. Each grant chunk is page aligned, so
// the source page split is also a safe bound on each destination access.
// Zero-copy fast-path: skips kCopy when target aliases the same backing frame.
let private copySurfaceRect (pages: KPtr[]) width height handle x y w h =
    let stride = width * 4
    if x < 0 || y < 0 || w <= 0 || h <= 0 || w > width - x || h > height - y ||
       bufLen handle < stride * height then false
    else
        let contiguous = bufIsContig handle = 1
        let dst = if contiguous then bufAddrPtr handle else kptrNull
        let rows = if w = width then 1 else h
        let count = if w = width then stride * h else w * 4
        let mutable ok = true
        let mutable row = 0
        while ok && row < rows do
            let mutable off = (y + row) * stride + x * 4
            let stop = off + count
            while ok && off < stop do
                let within = off % int pageBytes
                let n = min (int pageBytes - within) (stop - off)
                let target = if contiguous then kAdd dst (off * 1<bytes>) else bufAtPtr handle off n
                if kIsNull target then ok <- false
                else
                    let srcPtr = kAdd pages.[off / int pageBytes] (within * 1<bytes>)
                    if paddrOfKva target <> paddrOfKva srcPtr then
                        kCopy target srcPtr (n * 1<bytes>)
                off <- off + n
            row <- row + 1
        ok

/// Reusable ring-3 ELF worker session backed by a capability-scoped VfsScope request/response channel.
type VfsWorkerSession = {
    Call: byte[] -> Result<byte[], string>
    Close: unit -> unit
}

let private rangesOverlap (aStart: int64) (aPages: int) (bStart: int64) (bPages: int) : bool =
    let aEnd = aStart + int64 aPages * pageBytes64
    let bEnd = bStart + int64 bPages * pageBytes64
    aStart < bEnd && bStart < aEnd

// Parse a standard ET_EXEC ELF64 x86-64 image into validated UserProcess SegmentSpecs.
// Rejects W+X segments, unaligned VAs, truncated offsets, and non-EXEC images.
let private parseElf64 (runtimeMode: bool) (elf: byte[]) : Result<struct (int64 * SegmentSpec[] * bool[]), string> =
    let segBytesLimit = if runtimeMode then runtimeMaxSegBytes else maxSegBytes
    if elf.Length < 64 then
        Error "ELF truncated (< 64 bytes)"
    elif elf.[0] <> 0x7Fuy || elf.[1] <> 0x45uy || elf.[2] <> 0x4Cuy || elf.[3] <> 0x46uy then
        Error "bad ELF magic"
    elif elf.[4] <> 2uy || elf.[5] <> 1uy then
        Error "ELF must be 64-bit little-endian"
    elif getU16LE elf 16 <> 2 then
        Error "ELF e_type must be ET_EXEC"
    elif getU16LE elf 18 <> 62 then
        Error "ELF e_machine must be EM_X86_64"
    else
        let entryVa = getI64LE elf 24
        let phoff = getI64LE elf 32
        let phentsize = getU16LE elf 54
        let phnum = getU16LE elf 56
        let fileLen = int64 elf.Length
        if phentsize < 56 || phnum <= 0 || phnum > maxElfPhnum then
            Error "invalid ELF program header table"
        elif phoff < 0L || phoff > fileLen - int64 phnum * int64 phentsize then
            Error "ELF program header table out of bounds"
        else
            let segs = ResizeArray<SegmentSpec>()
            let roFlags = ResizeArray<bool>()
            let mutable errMsg : string option = None
            let mutable i = 0
            while i < phnum && errMsg.IsNone do
                let off = int phoff + i * phentsize
                let pType = getU32LE elf off
                if pType = 1u then // PT_LOAD
                    let pFlags = getU32LE elf (off + 4)
                    let pOffset = getI64LE elf (off + 8)
                    let pVaddr = getI64LE elf (off + 16)
                    let pFilesz = getI64LE elf (off + 32)
                    let pMemsz = getI64LE elf (off + 40)
                    let hasX = (pFlags &&& 1u) <> 0u
                    let hasW = (pFlags &&& 2u) <> 0u
                    if hasX && hasW then
                        errMsg <- Some "ELF PT_LOAD violates W^X (both PF_W and PF_X)"
                    elif (pVaddr &&& 4095L) <> 0L then
                        errMsg <- Some "ELF PT_LOAD vaddr not page-aligned"
                    elif pMemsz <= 0L || pMemsz > segBytesLimit then
                        errMsg <- Some "ELF PT_LOAD memsz out of range"
                    elif pFilesz < 0L || pFilesz > pMemsz then
                        errMsg <- Some "ELF PT_LOAD filesz > memsz"
                    elif pOffset < 0L || pOffset > fileLen - pFilesz then
                        errMsg <- Some "ELF PT_LOAD offset/filesz out of bounds"
                    else
                        let pages = int ((pMemsz + 4095L) / 4096L)
                        let kind = if hasX then CodeRx else PrivateRwNx
                        let isReadOnly = not hasX && not hasW
                        let initBytes =
                            if pFilesz = 0L then None
                            else
                                let copyLen = int pFilesz
                                let srcOff = int pOffset
                                let dst = Array.zeroCreate<byte> copyLen
                                let mutable k = 0
                                while k < copyLen do
                                    dst.[k] <- elf.[srcOff + k]
                                    k <- k + 1
                                Some dst
                        segs.Add {
                            UserVa = pVaddr
                            Pages = pages
                            Kind = kind
                            InitialBytes = initBytes
                        }
                        roFlags.Add isReadOnly
                i <- i + 1
            match errMsg with
            | Some msg -> Error msg
            | None when segs.Count = 0 -> Error "ELF has no PT_LOAD segments"
            | None ->
                let arr = Array.zeroCreate<SegmentSpec> segs.Count
                let roArr = Array.zeroCreate<bool> segs.Count
                let mutable j = 0
                while j < segs.Count do
                    arr.[j] <- segs.[j]
                    roArr.[j] <- roFlags.[j]
                    j <- j + 1
                Ok (struct (entryVa, arr, roArr))

// Provision a minimal RAM-backed Packages/1 store with package "pal-test"
// (UntrustedArtifact) containing two synthetic assets:
//   - "hello.txt"  -> "from-packages-1"
//   - "config.txt" -> "rbt-pal-w2-config"
// bound to closure "pal-profile", and return its read-only ClosureGrant.
let private provisionTestPackage () : Result<Packages.ClosureGrant, string> =
    let ram = BlockLease.createRamBackend 128
    match Packages.createStore ram 8 with
    | Packages.Err _ -> Error "Packages.createStore failed"
    | Packages.Ok store ->
        match Packages.beginStage store "pal-test" "1.0.0" Packages.UntrustedArtifact [||] [||] with
        | Packages.Err _ -> Error "Packages.beginStage failed"
        | Packages.Ok st ->
            match Packages.addAsset st pkgHelloPath (asciiBytes "from-packages-1") with
            | Packages.Err _ -> Error "Packages.addAsset hello.txt failed"
            | Packages.Ok () ->
                match Packages.addAsset st pkgConfigPath (asciiBytes "rbt-pal-w2-config") with
                | Packages.Err _ -> Error "Packages.addAsset config.txt failed"
                | Packages.Ok () ->
                    match Packages.commitStage st with
                    | Packages.Err _ -> Error "Packages.commitStage failed"
                    | Packages.Ok pkgRef ->
                        match Packages.bindProfile store "pal-profile" [| pkgRef |] with
                        | Packages.Err _ -> Error "Packages.bindProfile failed"
                        | Packages.Ok _ ->
                            match Packages.delegateClosure store "pal-profile" with
                            | Packages.Err _ -> Error "Packages.delegateClosure failed"
                            | Packages.Ok grant -> Ok grant

type private RngFallback = {
    mutable Seed: uint64
    mutable Warned: bool
}

let private fillRandomBytes (dst: byte[]) (len: int) (rng: RngFallback) : bool =
    let h = bufAlloc len
    if h <> 0 then
        let ptr = bufAddrK (bufH h)
        let got = cryptoRandom ptr len
        if got = 1 then
            let mutable i = 0
            while i < len do
                dst.[i] <- byte (kRd8 ptr (i * 1<bytes>))
                i <- i + 1
            bufRelease h
            true
        else
            bufRelease h
            if not rng.Warned then
                rng.Warned <- true
                putS "[PAL-PROBE] note: hardware RNG unavailable, using TSC-seeded PRNG fallback\n"
            let mutable s = rng.Seed
            if s = 0UL then
                s <- uint64 (int64 (nowUs ())) ^^^ 0x9E3779B97F4A7C15UL
            let mutable i = 0
            while i < len do
                s <- s + 0x9E3779B97F4A7C15UL
                let mutable z = s
                z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
                z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
                z <- z ^^^ (z >>> 31)
                dst.[i] <- byte (z &&& 0xFFUL)
                i <- i + 1
            rng.Seed <- s
            true
    else
        false

let private freezeAssetBytes (data: byte[]) : FrozenBuf =
    let len = data.Length
    let h = bufAllocPrivate (len * 1<bytes>)
    if h = 0 then noFrozenBuf
    else
        let mutable off = 0
        while off < len do
            let n = min (len - off) (bufSpan h off)
            let p = bufAtPtr h off n
            let mutable i = 0
            while i < n do
                kWr8 p (i * 1<bytes>) (int data.[off + i])
                i <- i + 1
            off <- off + n
        bufSetLen h len
        let frozen = bufFreeze h
        if frozen = noFrozenBuf then bufRelease h
        frozen

let private emitSanitizedLog (data: byte[]) (len: int) : unit =
    putS "[PAL-LOG] "
    let mutable lastWasNl = false
    let mutable i = 0
    while i < len do
        let b = int data.[i]
        if b = 10 then
            putc 13
            putc 10
            lastWasNl <- true
        elif b = 13 || b = 9 || (b >= 32 && b <= 126) then
            putc b
            lastWasNl <- false
        else
            putc 46 // '.'
            lastWasNl <- false
        i <- i + 1
    if not lastWasNl then nl ()

let readFwStringTrimmed (name: string) (maxLen: int) : string =
    let key = fwcfgFind name
    if key = 0 then ""
    else
        fwcfgSel key
        let tmp = pageAllocK ()
        if kIsNull tmp then ""
        else
            let mutable readCount = 0
            let mutable n = 0
            let mutable trimmedLen = 0
            let mutable started = false
            let mutable stop = false
            while not stop && readCount < maxLen && n < maxLen do
                let b = fwcfgByte ()
                readCount <- readCount + 1
                if b = 0 then
                    stop <- true
                else
                    let isWs = b = 32 || b = 9 || b = 10 || b = 13
                    if not started && isWs then
                        ()
                    else
                        started <- true
                        kWr8 tmp (n * 1<bytes>) b
                        n <- n + 1
                        if not isWs then
                            trimmedLen <- n
            let s = if trimmedLen > 0 then strFromBytes tmp (trimmedLen * 1<bytes>) else ""
            pageFreeK tmp
            s

type private RuntimePkgInfo = {
    Grant: Packages.ClosureGrant
    PackageName: string
    Catalog: byte[]
    Paths: string[]
    HashHis: int64[]
    HashLos: int64[]
    Sizes: int64[]
    Assets: byte[][]
    Logged: bool[]
}

let private buildPkgCatalog (paths: string[]) (his: int64[]) (los: int64[]) (sizes: int64[]) : byte[] =
    let count = paths.Length
    let mutable total = 8
    let mutable i = 0
    while i < count do
        total <- total + 4 + paths.[i].Length + 24
        i <- i + 1
    let out = Array.zeroCreate<byte> total
    out.[0] <- 0x52uy // 'R'
    out.[1] <- 0x50uy // 'P'
    out.[2] <- 0x4Buy // 'K'
    out.[3] <- 0x49uy // 'I'
    putU32LE out 4 (int64 count)
    let mutable pos = 8
    let mutable j = 0
    while j < count do
        let p = paths.[j]
        putU32LE out pos (int64 p.Length)
        pos <- pos + 4
        let mutable k = 0
        while k < p.Length do
            out.[pos + k] <- byte (int p.[k])
            k <- k + 1
        pos <- pos + p.Length
        putI64LE out pos his.[j]
        putI64LE out (pos + 8) los.[j]
        putI64LE out (pos + 16) sizes.[j]
        pos <- pos + 24
        j <- j + 1
    out

// Parse an RPK1 multi-asset bundle and content-address every asset into a RAM-backed
// Packages/1 store under package "pal-runtime" (UntrustedArtifact).
let private provisionRuntimePackage (rpk: byte[]) : Result<RuntimePkgInfo, string> =
    if rpk.Length < 8 || rpk.Length > maxRpkBytes then
        Error "RPK1 bundle size out of bounds"
    elif rpk.[0] <> 0x52uy || rpk.[1] <> 0x50uy || rpk.[2] <> 0x4Buy || rpk.[3] <> 0x31uy then
        Error "RPK1 bad magic"
    else
        let countU = getU32LE rpk 4
        if countU = 0u || countU > uint32 maxRpkAssets then
            Error "RPK1 invalid asset count"
        else
            let count = int countU
            let paths = Array.zeroCreate<string> count
            let datas = Array.zeroCreate<byte[]> count
            let mutable pos = 8
            let mutable errMsg : string option = None
            let mutable i = 0
            while i < count && errMsg.IsNone do
                if pos > rpk.Length - 4 then
                    errMsg <- Some "RPK1 truncated nameLen"
                else
                    let nameLenU = getU32LE rpk pos
                    pos <- pos + 4
                    if nameLenU = 0u || nameLenU > uint32 maxVfsPathBytes || int nameLenU > rpk.Length - pos then
                        errMsg <- Some "RPK1 invalid asset name length"
                    else
                        let nameLen = int nameLenU
                        let nameBuf = Array.zeroCreate<byte> nameLen
                        let mutable ni = 0
                        while ni < nameLen do
                            nameBuf.[ni] <- rpk.[pos + ni]
                            ni <- ni + 1
                        pos <- pos + nameLen
                        let vErr = validateVfsPathBytes nameBuf nameLen false
                        if vErr <> 0L then
                            errMsg <- Some "RPK1 invalid asset path"
                        else
                            match bytesToAsciiString nameBuf nameLen with
                            | None -> errMsg <- Some "RPK1 asset path decode failed"
                            | Some pathStr ->
                                if pos > rpk.Length - 4 then
                                    errMsg <- Some "RPK1 truncated dataLen"
                                else
                                    let dataLenU = getU32LE rpk pos
                                    pos <- pos + 4
                                    if dataLenU > uint32 maxRpkBytes || int dataLenU > rpk.Length - pos then
                                        errMsg <- Some "RPK1 invalid asset data length"
                                    else
                                        let dataLen = int dataLenU
                                        let dataBuf = Array.zeroCreate<byte> dataLen
                                        let mutable di = 0
                                        while di < dataLen do
                                            dataBuf.[di] <- rpk.[pos + di]
                                            di <- di + 1
                                        pos <- pos + dataLen
                                        paths.[i] <- pathStr
                                        datas.[i] <- dataBuf
                i <- i + 1
            match errMsg with
            | Some m -> Error m
            | None when pos <> rpk.Length -> Error "RPK1 trailing bytes"
            | None ->
                // Keep a lightweight Packages/1 capability store for grant/resolve/revocation
                // checks without duplicating multi-tens-of-MiB runtime bundles into a second
                // RAM block backend (runtime assets are served directly from `datas`).
                let ram = BlockLease.createRamBackend 256
                match Packages.createStore ram 8 with
                | Packages.Err _ -> Error "Packages.createStore (runtime) failed"
                | Packages.Ok store ->
                    match Packages.beginStage store "pal-runtime" "1.0.0" Packages.UntrustedArtifact [||] [||] with
                    | Packages.Err _ -> Error "Packages.beginStage (runtime) failed"
                    | Packages.Ok st ->
                        let his = Array.zeroCreate<int64> count
                        let los = Array.zeroCreate<int64> count
                        let sizes = Array.zeroCreate<int64> count
                        let mutable addErr : string option = None
                        let mutable ai = 0
                        while ai < count && addErr.IsNone do
                            let data = datas.[ai]
                            let digest = Packages.sha256Hex data
                            match parseHexI64 digest 0, parseHexI64 digest 16 with
                            | Ok hi, Ok lo ->
                                his.[ai] <- hi
                                los.[ai] <- lo
                                sizes.[ai] <- int64 data.Length
                            | _ -> addErr <- Some "Packages SHA-256 digest parse failed"
                            ai <- ai + 1
                        let catalog = buildPkgCatalog paths his los sizes
                        if addErr.IsNone then
                            match Packages.addAsset st "__index__" catalog with
                            | Packages.Err _ -> addErr <- Some "Packages.addAsset (runtime index) failed"
                            | Packages.Ok () -> ()
                        match addErr with
                        | Some m -> Error m
                        | None ->
                            match Packages.commitStage st with
                            | Packages.Err _ -> Error "Packages.commitStage (runtime) failed"
                            | Packages.Ok pkgRef ->
                                match Packages.bindProfile store "pal-profile" [| pkgRef |] with
                                | Packages.Err _ -> Error "Packages.bindProfile (runtime) failed"
                                | Packages.Ok _ ->
                                    match Packages.delegateClosure store "pal-profile" with
                                    | Packages.Err _ -> Error "Packages.delegateClosure (runtime) failed"
                                    | Packages.Ok grant ->
                                        Ok {
                                            Grant = grant
                                            PackageName = "pal-runtime"
                                            Catalog = catalog
                                            Paths = paths
                                            HashHis = his
                                            HashLos = los
                                            Sizes = sizes
                                            Assets = datas
                                            Logged = Array.zeroCreate<bool> count
                                        }

// One end of a guest-to-guest ring. The launcher and the session bound to it
// share this record, so the end is closed once whichever of them cleans up.
type private OwnedRing = {
    RingEnd: RingLink.End
    mutable RingOpen: bool
    // Its SDK guest disconnected the link while it was still up.
    mutable RingLeft: bool
}

let private closeOwnedRing (ring: OwnedRing) : unit =
    if ring.RingOpen then
        ring.RingOpen <- false
        RingLink.close ring.RingEnd

type private RingMode =
    | NoRing
    // The session creates the link; the host drives the other end. Without grantGpu
    // the guest is translation-only: no Gpu/1, and no package or VFS services.
    | HostRing of grantGpu: bool
    // Surface/Avalonia worker with a direct RingLink attached to hostCh for zero-syscall IPC.
    | SurfaceRing
    // Another guest has the other end. The launcher decides whether this one gets
    // the render-only Gpu/1; without it the session has no Gpu/1 at all.
    | PeerRing of ring: OwnedRing * grantGpu: bool

type private PeerState =
    | PeerRan
    | PeerIdle of Deadline // no thread could run; the next guest deadline
    | PeerExited of int64

type private RingPeer = {
    // Run at most this many guest steps without waiting. An Error is terminal.
    StepPeer: int -> Result<PeerState, string>
    ClosePeer: unit -> unit
}

type private WorkerResult =
    | ProgramExit of int64
    | VfsWorker of VfsWorkerSession
    | ChanWorker of ChanWorkerSession
    | SurfaceWorker of SurfaceWorkerSession
    | RingPeerWorker of RingPeer

// Encode an RVal1 reply directly into an exact-size buffer with an 8-byte
// [reqId, flags] header prefix — ZERO intermediate byte[] allocation or Array.blit.
let private encodePalChanReply (reqId: uint32) (flags: uint32) (rv: CapRpc.RVal) : byte[] =
    let frame =
        match CapRpc.encodeRVal1WithPrefix 8 rv with
        | Result.Ok bytes -> bytes
        | Result.Error _ ->
            match CapRpc.encodeRVal1WithPrefix 8 (CapRpc.RError CapRpc.exhausted) with
            | Result.Ok bytes -> bytes
            | Result.Error _ -> Array.zeroCreate<byte> 8
    putU32LE frame 0 (int64 reqId)
    putU32LE frame 4 (int64 flags)
    frame

/// Whether a framed send of `len` bytes would finish without waiting for the
/// receiver: 0 if so, errAgain if it must drain first, errInval if the message can
/// never fit. A closed channel gives 0, because the send itself fails at once. The
/// answer holds until the next send, as only the caller writes to this direction.
let private chanSendRoom (ch: OsChan.ChanEnd) (len: int) (hasCap: bool) : int64 =
    let core = ch.Core
    if ch.Closed || core.ClosedA || core.ClosedB then 0L
    else
        let ring = if ch.IsB then core.BtoA else core.AtoB
        let caps = if ch.IsB then core.CapsBtoA else core.CapsAtoB
        let chunk = core.FrameChunkBytes
        let frames = if len <= 0 then 1 else (len + chunk - 1) / chunk
        let needed = len + frames * OsChan.FrameHeaderBytes
        if needed > OsChan.ringCapacity ring then errInval
        elif needed > OsChan.ringFree ring then errAgain
        elif hasCap && OsChan.capQueueCount caps >= caps.Slots.Length then errAgain
        else 0L

let rec private releasePalRpcBuffers (v: CapRpc.Value) : unit =
    match v with
    | CapRpc.Bytes fb -> bufFrozenRelease fb
    | CapRpc.Image img -> boxRelease img
    | CapRpc.TrustedCode rbo -> rboRelease rbo
    | CapRpc.Tuple items | CapRpc.List items ->
        for i = 0 to items.Length - 1 do releasePalRpcBuffers items.[i]
    | CapRpc.Record fields ->
        for i = 0 to fields.Length - 1 do releasePalRpcBuffers (snd fields.[i])
    | _ -> ()

// A project's exit status is application output, not a probe assertion.
// The SDK modes are for the two guests of a ring pair only; Virgl admits no other backend.
type private GuestMode = SyscallProbe | RuntimeGuest | ProjectGuest | SdkRenderGuest | SdkRenderVirglGuest

let private runWithPkgCore
    (gate: Ring3Gate)
    (elfBytes: byte[])
    (rpkBytesOpt: byte[] option)
    (mode: GuestMode)
    (vfsChannel: (string * string) option)
    (chanRingBytes: int)
    (surfaceCfg: (int * int) option)
    (netEpOpt: NetEndpoint option)
    (blkCapOpt: BlockCap.BlockCap option)
    (presentCallbackOpt: (byte[] -> int -> int -> bool) option)
    (pollEventCallbackOpt: (unit -> struct (int64 * int64 * int64 * int64)) option)
    (customMaxStepsOpt: int option)
    (ringMode: RingMode)
    : Result<WorkerResult option, string> =
            let useRingLink = match ringMode with NoRing -> false | HostRing _ | SurfaceRing | PeerRing _ -> true
            let isSurfaceRing = match ringMode with SurfaceRing -> true | _ -> false
            // The untrusted translation-only guest: its pumps have a wall-clock limit.
            let isVirglWorker = match ringMode with HostRing false -> true | _ -> false
            let isRingPeer = match ringMode with PeerRing _ -> true | NoRing | HostRing _ | SurfaceRing -> false
            let gpuGranted =
                match ringMode with
                | PeerRing (_, grantGpu) -> grantGpu
                | HostRing grantGpu -> grantGpu
                | SurfaceRing | NoRing -> true
            let isSdkPeer = mode = SdkRenderGuest || mode = SdkRenderVirglGuest
            // Packages/1 and Vfs/1, by name and by fixed handle. Ring peers keep them
            // even without Gpu/1, except those of an SDK pair.
            let storesGranted = not isVirglWorker && not isSdkPeer
            let runtimeMode = mode <> SyscallProbe
            let isWorker = vfsChannel.IsSome || chanRingBytes > 0 || surfaceCfg.IsSome
            let surfW, surfH, surfStride, surfBytes, surfPages =
                match surfaceCfg with
                | Some (w, h) when w > 0 && w <= 4096 && h > 0 && h <= 4096 ->
                    let st = w * 4
                    let sb = st * h
                    w, h, st, sb, (sb + 4095) / 4096
                | _ -> 0, 0, 0, 0, 0
            match parseElf64 runtimeMode elfBytes with
            | Error msg ->
                if not isWorker then fail msg
                Error msg
            | Ok _ when isSdkPeer && (not isRingPeer || rpkBytesOpt.IsSome || vfsChannel.IsSome || surfaceCfg.IsSome || netEpOpt.IsSome || blkCapOpt.IsSome) ->
                Error "SDK guest outside its ring pair"
            | Ok (struct (entryVa, elfSegs, elfReadOnly)) ->
                putS "[PAL-PROBE] parsed ELF entry=0x"
                putxL entryVa
                putS " segments="
                putd elfSegs.Length
                putS " mode="
                if runtimeMode then putS "runtime" else putS "pal-test"
                nl ()

                let stackPages = if runtimeMode then runtimeMainStackPages else mainStackPages
                let heapPages = if runtimeMode then 0 else heapPoolPages
                let dualPages = if runtimeMode then runtimeDualHeadroomPages else dualHeadroomPages
                let mmapArenaBase = if runtimeMode then findRuntimeMmapArenaBase () else 0L
                if runtimeMode then
                    putS "[PAL-PROBE] mmapArena=0x"
                    putxL mmapArenaBase
                    putS " pages="
                    putd runtimeMmapArenaPages
                    nl ()

                // Default pal-test mode keeps all 3 probe windows inside the same 2 MiB PD entry
                // (0x8002000000..0x80021FFFFF):
                //   mainStackVa = +0x000000 (16 KiB)
                //   heapPoolVa  = +0x040000 (512 KiB, ends +0x0C0000)
                //   dualVaBase  = +0x100000 (64 KiB, ends +0x110000)
                // Runtime mode (musl 1.2.5 + .NET NativeAOT + CPython) reserves 4 TiB lazily in a vacant PML4 window
                // (default PML4[192..199], 0x6000_0000_0000..0x6400_0000_0000, above 46-bit OVMF identity maps):
                //   mainStackVa = +0x10000000 (512 KiB, ends +0x10080000)
                //   dualVaBase  = +0x14400000 (8 MiB, ends +0x14C00000)
                //   soArenaBase = +0x15000000 (8 * 16 MiB = 128 MiB, ends +0x1D000000)
                //   surfVa      = +0x1F000000 (Surface/1 Bgra8888 shared framebuffer)
                //   mmapArena   = 4 TiB LazyRwNx (0 eager RAM; +2 TiB reserved for memfd aliases)
                let mainStackVa =
                    if runtimeMode then userWindowBase + 0x10000000L else userWindowBase + 0x2000000L
                let mainStackTop = mainStackVa + int64 stackPages * pageBytes64 - 16L
                let heapPoolVa =
                    if runtimeMode then mmapArenaBase else userWindowBase + 0x2040000L
                let heapArenaPages =
                    if runtimeMode then runtimeMmapArenaPages else heapPages
                let dualVaBase =
                    if runtimeMode then userWindowBase + 0x14400000L else userWindowBase + 0x2100000L
                let soArenaBase = userWindowBase + 0x15000000L
                let shmArenaBase = if runtimeMode then mmapArenaBase + 0x020000000000L else userWindowBase + 0x20000000L
                let shmArenaEnd = if runtimeMode then mmapArenaBase + 0x03F000000000L else userWindowBase + 0x30000000L

                let mutable overlap = false
                let mutable elfPages = 0
                let mutable si = 0
                while si < elfSegs.Length do
                    let s = elfSegs.[si]
                    elfPages <- elfPages + s.Pages
                    if rangesOverlap s.UserVa s.Pages mainStackVa stackPages ||
                       rangesOverlap s.UserVa s.Pages heapPoolVa heapArenaPages ||
                       rangesOverlap s.UserVa s.Pages dualVaBase dualPages then
                        overlap <- true
                    if runtimeMode then
                        let mutable slotIdx = 0
                        while slotIdx < soSlotCount do
                            let sbBase = soArenaBase + int64 slotIdx * soSlotStride
                            if rangesOverlap s.UserVa s.Pages sbBase (soSlotRxPages + soSlotRwPages) then
                                overlap <- true
                            slotIdx <- slotIdx + 1
                    si <- si + 1
                if overlap then
                    if not isWorker then fail "ELF segment overlaps probe stack, heap pool, or dual JIT window"
                    Error "ELF segment overlaps probe stack, heap pool, or dual JIT window"
                else
                    let runtimePkgRes : Result<RuntimePkgInfo option, string> =
                        match rpkBytesOpt with
                        | Some rpkBytes ->
                            match provisionRuntimePackage rpkBytes with
                            | Ok info -> Ok (Some info)
                            | Error msg -> Error msg
                        | None -> Ok None
                    let pkgRes : Result<Packages.ClosureGrant, string> =
                        match runtimePkgRes with
                        | Ok (Some info) -> Ok info.Grant
                        | Ok None -> provisionTestPackage ()
                        | Error msg -> Error msg
                    let runtimePkgInfo : RuntimePkgInfo option =
                        match runtimePkgRes with
                        | Ok opt -> opt
                        | Error _ -> None
                    let vfsRes = provisionTestVfs runtimeMode
                    let vfsFdsLimit = if runtimeMode then runtimeMaxOpenVfsFds else maxOpenVfsFds
                    let vfsFileBytesLimit = if runtimeMode then runtimeMaxVfsByteQuota else maxVfsFileBytes
                    let maxSteps =
                        match customMaxStepsOpt with
                        | Some m when m > 0 -> m
                        | _ -> if runtimeMode then runtimeMaxSchedulerSteps else maxSchedulerSteps
                    match pkgRes, vfsRes with
                    | Error msg, _ ->
                        if not isWorker then fail msg
                        Error msg
                    | _, Error msg ->
                        if not isWorker then fail msg
                        Error msg
                    | Ok pkgGrant, Ok testVfs ->
                        let vfsProvider = testVfs.Provider
                        let vfsGrant = testVfs.Root
                        let vfsChildGrant = testVfs.Child
                        let vfsGrandchildGrant = testVfs.Grandchild
                        match runtimePkgInfo with
                        | Some info ->
                            putS "[PAL-PROBE] Packages/1 runtime RPK1 ready (assets="
                            putd info.Paths.Length
                            putS " pkgCap=1 vfsCap=3)\n"
                        | None when isSdkPeer -> () // the stores are never granted
                        | None ->
                            putS "[PAL-PROBE] Packages/1 + VfsScope RAM store ready (pal-test: hello.txt, config.txt, vfsCap=3, vfsChildCap=4, vfsGcCap=5)\n"
                        let soRwTotalPages = if runtimeMode then soSlotCount * soSlotRwPages else 0
                        let budgetPages =
                            if runtimeMode then
                                // Reserve generous physical cap for demand-paged LazyRwNx + sparse page-table overhead (0 eager RAM).
                                let physCap = max 131072 (min 393216 (pageFreeCount () * 3 / 4))
                                let ptAndStateOverhead = 4096
                                elfPages + stackPages + dualPages + surfPages + soSlotRxPages * 3 + soRwTotalPages + physCap + ptAndStateOverhead
                            else
                                elfPages + stackPages + heapPages + dualPages + surfPages
                        let root = createRootWithThreads budgetPages 1 (if runtimeMode then 64 else 8)
                        match bindGate root gate with
                        | Error e ->
                            revokeDomain root
                            if not isWorker then failCode "bindGate failed" (mapUserProcessErr e)
                            Error "bindGate failed"
                        | Ok () ->
                            let extraHeapSegs = if runtimeMode then 0 else 1
                            let extraSoSegs = if runtimeMode then soSlotCount else 0
                            let allSegs = Array.zeroCreate<SegmentSpec> (elfSegs.Length + 1 + extraHeapSegs + extraSoSegs)
                            let mutable ai = 0
                            while ai < elfSegs.Length do
                                allSegs.[ai] <- elfSegs.[ai]
                                ai <- ai + 1
                            allSegs.[elfSegs.Length] <- {
                                UserVa = mainStackVa
                                Pages = stackPages
                                Kind = PrivateRwNx
                                InitialBytes = None
                            }
                            if not runtimeMode then
                                allSegs.[elfSegs.Length + 1] <- {
                                    UserVa = heapPoolVa
                                    Pages = heapPages
                                    Kind = PrivateRwNx
                                    InitialBytes = None
                                }
                            if runtimeMode then
                                let mutable soIdx = 0
                                while soIdx < soSlotCount do
                                    let rwVa = soArenaBase + int64 soIdx * soSlotStride + soSlotRxBytes
                                    allSegs.[elfSegs.Length + 1 + extraHeapSegs + soIdx] <- {
                                        UserVa = rwVa
                                        Pages = soSlotRwPages
                                        Kind = PrivateRwNx
                                        InitialBytes = None
                                    }
                                    soIdx <- soIdx + 1
                            match spawn root allSegs entryVa mainStackVa with
                            | Error e ->
                                revokeDomain root
                                if not isWorker then failCode "UserProcess.spawn failed" (mapUserProcessErr e)
                                Error "UserProcess.spawn failed"
                            | Ok sb ->
                                // Keep pal-test heap pool (and runtime soArena RW halves) NoAccess until allocated,
                                // and downgrade PF_R ELF segments (e.g. .rodata) from initial RW load to ReadOnly.
                                let mutable initProtErr : UserProcessError option =
                                    if runtimeMode then None
                                    else
                                        match protectPages sb heapPoolVa heapPages NoAccess with
                                        | Error e -> Some e
                                        | Ok () -> None
                                let mutable roIdx = 0
                                while roIdx < elfSegs.Length && initProtErr.IsNone do
                                    if elfReadOnly.[roIdx] then
                                        let seg = elfSegs.[roIdx]
                                        match protectPages sb seg.UserVa seg.Pages ReadOnly with
                                        | Error e -> initProtErr <- Some e
                                        | Ok () -> ()
                                    roIdx <- roIdx + 1
                                if runtimeMode && initProtErr.IsNone then
                                    let mutable soIdx = 0
                                    while soIdx < soSlotCount && initProtErr.IsNone do
                                        let rwVa = soArenaBase + int64 soIdx * soSlotStride + soSlotRxBytes
                                        match protectPages sb rwVa soSlotRwPages NoAccess with
                                        | Error e -> initProtErr <- Some e
                                        | Ok () -> ()
                                        soIdx <- soIdx + 1
                                match initProtErr with
                                | Some e ->
                                    revokeDomain root
                                    if not isWorker then failCode "initial heap pool NoAccess failed" (mapUserProcessErr e)
                                    Error "initial heap pool NoAccess failed"
                                | None ->
                                    // An SDK guest has no package handle to start with.
                                    match spawnThread sb entryVa mainStackTop (if isSdkPeer then 0L else pkgCapHandle) with
                                    | Error e ->
                                        revokeDomain root
                                        if not isWorker then failCode "main spawnThread failed" (mapUserProcessErr e)
                                        Error "main spawnThread failed"
                                    | Ok mainThread ->
                                        // Per-page VMA protection tracking tables.
                                        let staticCount = elfSegs.Length + 1
                                        let staticVas = Array.zeroCreate<int64> staticCount
                                        let staticPages = Array.zeroCreate<int> staticCount
                                        let staticDefaultPerms = Array.zeroCreate<int64> staticCount
                                        let staticEverExec = Array.zeroCreate<bool> staticCount
                                        let staticPermBase = Array.zeroCreate<int> staticCount
                                        let mutable totalStaticPages = 0
                                        let mutable sIdx = 0
                                        while sIdx < elfSegs.Length do
                                            let seg = elfSegs.[sIdx]
                                            let isExec = seg.Kind = CodeRx
                                            staticVas.[sIdx] <- seg.UserVa
                                            staticPages.[sIdx] <- seg.Pages
                                            staticDefaultPerms.[sIdx] <- if isExec then protExecRead elif elfReadOnly.[sIdx] then protReadOnly else protReadWrite
                                            staticEverExec.[sIdx] <- isExec
                                            staticPermBase.[sIdx] <- totalStaticPages
                                            totalStaticPages <- totalStaticPages + seg.Pages
                                            sIdx <- sIdx + 1
                                        staticVas.[elfSegs.Length] <- mainStackVa
                                        staticPages.[elfSegs.Length] <- stackPages
                                        staticDefaultPerms.[elfSegs.Length] <- protReadWrite
                                        staticEverExec.[elfSegs.Length] <- false
                                        staticPermBase.[elfSegs.Length] <- totalStaticPages
                                        totalStaticPages <- totalStaticPages + stackPages
                                        let staticTrackLimit = if runtimeMode then runtimeMaxStaticTrackedPages else maxStaticTrackedPages
                                        let trackStaticPerPage = totalStaticPages <= staticTrackLimit
                                        let staticPagePerms =
                                            if trackStaticPerPage then Array.zeroCreate<int64> totalStaticPages
                                            else [||]
                                        let staticPageExec =
                                            if trackStaticPerPage then Array.zeroCreate<bool> totalStaticPages
                                            else [||]
                                        if trackStaticPerPage then
                                            let mutable initSeg = 0
                                            while initSeg < staticCount do
                                                let baseOff = staticPermBase.[initSeg]
                                                let pDef = staticDefaultPerms.[initSeg]
                                                let eDef = staticEverExec.[initSeg]
                                                let mutable pg = 0
                                                while pg < staticPages.[initSeg] do
                                                    staticPagePerms.[baseOff + pg] <- pDef
                                                    staticPageExec.[baseOff + pg] <- eDef
                                                    pg <- pg + 1
                                                initSeg <- initSeg + 1

                                        let poolUsed = if runtimeMode then [||] else Array.zeroCreate<bool> heapPages
                                        let poolPerms = if runtimeMode then [||] else Array.create heapPages protNoAccess
                                        let poolEverExec = if runtimeMode then [||] else Array.zeroCreate<bool> heapPages
                                        let vmaAllocs = ResizeArray<struct (int64 * int)>() // sorted non-overlapping (va, pages) for runtimeMode
                                        let mutable poolPagesUsed = 0
                                        let soRwUsed = Array.zeroCreate<bool> (soSlotCount * soSlotRwPages)
                                        let soRwPerms = Array.create (soSlotCount * soSlotRwPages) protNoAccess
                                        let soRwEverExec = Array.zeroCreate<bool> (soSlotCount * soSlotRwPages)

                                        // Per-page 1-page-backed DualCodeWx/CodeRx pool (enables clean split/coalesce
                                        // of recycled unsealed ranges without ever touching sealed CodeRx pages).
                                        let dualPoolBackingRids = Array.create dualPages -1
                                        let dualPoolStates = Array.create dualPages dualStateFree
                                        let dualPoolPerms = Array.create dualPages protNoAccess
                                        let dualPoolFreeEpoch = Array.zeroCreate<int> dualPages
                                        let mutable dualFreeEpoch = 0

                                        // Logical multi-page DualCodeWx/CodeRx allocation table (monotonic regionIds
                                        // prevent stale-id writes from aliasing newly recycled allocations).
                                        let dualIds = Array.create maxDualRegions -1
                                        let dualStarts = Array.create maxDualRegions -1
                                        let dualPageCounts = Array.zeroCreate<int> maxDualRegions
                                        let dualStates = Array.create maxDualRegions dualStateFree
                                        let dualDirectRids = Array.create maxDualRegions -1
                                        let dualDirectVas = Array.zeroCreate<int64> maxDualRegions
                                        let mutable nextDualLogicalId = 1
                                        let mutable dualPagesCommitted = 0
                                        let mutable dualPagesActive = 0
                                        let mutable dualPagesSealed = 0
                                        let mutable dualPagesRecycled = 0
                                        let zeroPageBuf = Array.zeroCreate<byte> 4096

                                        let chanOwnerId =
                                            let oid = nextChanOwnerId
                                            nextChanOwnerId <- oid + 1L
                                            oid
                                        let (palHostChan, palGuestChan) =
                                            OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 palChanRingBytes OsChan.DefaultCapQueueSlots
                                        let workerHostChanOpt, workerGuestChanOpt =
                                            if chanRingBytes > 0 then
                                                let (hEnd, gEnd) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 chanRingBytes OsChan.DefaultCapQueueSlots
                                                Some hEnd, Some gEnd
                                            else None, None
                                        let lookupGuestChan (h: int64) : OsChan.ChanEnd option =
                                            if h = palChanCapDefault then Some palGuestChan
                                            elif h = chanCapDefault then workerGuestChanOpt
                                            elif h >= dynChanHandleBase then OsChan.lookupHandle chanOwnerId (h - dynChanHandleBase)
                                            else None
                                        // A ring session's guest and the reader of its channels share this host
                                        // process, so a send that waited for space could only time out. Others
                                        // keep OsChan's blocking send.
                                        let ringSendRoom (ch: OsChan.ChanEnd) (len: int) (hasCap: bool) : int64 =
                                            if useRingLink then chanSendRoom ch len hasCap else 0L
                                        // ringSendRoom for a guest's send on handle h. PAL calls are synchronous,
                                        // so a ring session must take each reply before its next call. The reply
                                        // direction is then empty at dispatch. Poll also counts a reply that a
                                        // short receive buffer left in ReadyFrames, outside the byte ring.
                                        let guestSendRoom (h: int64) (ch: OsChan.ChanEnd) (len: int) (hasCap: bool) : int64 =
                                            if useRingLink && h = palChanCapDefault && (OsChan.poll ch &&& OsChan.PollReadable) <> 0 then errAgain
                                            else ringSendRoom ch len hasCap
                                        let ringHostOpt, ringGuestOpt =
                                            match ringMode with
                                            | NoRing -> None, None
                                            | PeerRing (ring, _) -> None, Some ring.RingEnd
                                            | HostRing _ | SurfaceRing ->
                                                match RingLink.create () with
                                                | Some (hEnd, gEnd) -> Some hEnd, Some gEnd
                                                | None -> None, None
                                        // Attach host-side RingLink to SurfaceWorker OsChan so Avalonia
                                        // frames & input flow over zero-syscall RingLink transparently.
                                        if isSurfaceRing then
                                            match workerHostChanOpt, ringHostOpt with
                                            | Some hCh, Some hRing -> OsChan.attachRing hCh hRing
                                            | _ -> ()
                                        // The guest has not run yet. Binding fails if any page is already mapped.
                                        let ringBound =
                                            match ringGuestOpt with
                                            | Some g -> RingLink.bind g sb.Root (ringGuestVa * 1L<userva>)
                                            | None -> false
                                        let mutable ringHostOpen = ringHostOpt.IsSome
                                        let mutable ringGuestOpen = ringGuestOpt.IsSome
                                        let closeRingHost () : unit =
                                            if ringHostOpen then
                                                ringHostOpen <- false
                                                match ringHostOpt with
                                                | Some h -> RingLink.close h
                                                | None -> ()
                                        let closeRingGuest () : unit =
                                            if ringGuestOpen then
                                                ringGuestOpen <- false
                                                match ringMode, ringGuestOpt with
                                                | PeerRing (ring, _), _ -> closeOwnedRing ring
                                                | _, Some g -> RingLink.close g
                                                | _, None -> ()
                                        // The ring pages are not in the UserProcess manifest, so its overlap
                                        // checks cannot see them.
                                        let overlapsRing (va: int64) (pages: int64) : bool =
                                            useRingLink && va < ringGuestVa + int64 RingLink.pageCount * pageBytes64 &&
                                            va > ringGuestVa - pages * pageBytes64
                                        // The result of a park for these events (1 readable, 2 writable) that need
                                        // not wait, or 0 to keep the thread parked. Never enter RingLink's blocking
                                        // park here: whoever would wake it, the host or the other guest, runs on
                                        // this same host.
                                        let tryRingPark (g: RingLink.End) (mask: int64) : int64 =
                                            int64 (RingLink.ready g (int mask))
                                        // A ring worker sends its Channel sidecar before the ring completion, so
                                        // only the ring decides when a reply is complete.
                                        let workerHostReadable () : bool =
                                            match ringHostOpt, workerHostChanOpt with
                                            | Some h, _ -> RingLink.readable h
                                            | None, Some ch -> (OsChan.poll ch &&& OsChan.PollReadable) <> 0
                                            | None, None -> false
                                        let mutable workerRespReady = false
                                        let threads = ResizeArray<UserThread>()
                                        let threadFutexDeadlines = ResizeArray<int64>()
                                        let ioGenerations = ResizeArray<int64>()
                                        ioGenerations.Add -1L
                                        let chanWaitHandles = ResizeArray<int64>()
                                        let chanWaitMasks = ResizeArray<int>()
                                        threads.Add mainThread
                                        threadFutexDeadlines.Add 0L
                                        chanWaitHandles.Add 0L
                                        chanWaitMasks.Add 0
                                        let findThreadIndex (th: UserThread) : int =
                                            let mutable found = -1
                                            let mutable i = 0
                                            while i < threads.Count && found < 0 do
                                                if threads.[i].Id = th.Id then found <- i
                                                i <- i + 1
                                            found
                                        let clearReadyDeadlines () : unit =
                                            let mutable i = 0
                                            while i < threads.Count do
                                                match threads.[i].State with
                                                | ThreadState.BlockedOnFutex _ -> ()
                                                | _ -> threadFutexDeadlines.[i] <- 0L
                                                i <- i + 1

                                        let mutable seenMask = 0
                                        let mutable sawFaultUpcall = false
                                        let mutable sawWriteWatchUpcall = false
                                        let mutable sawOldProtReturned = false
                                        let mutable sawPkgVerified = false
                                        let mutable sawPkgSecondAsset = false
                                        let mutable sawPkgUnknownRejected = false
                                        let mutable sawPkgBadCapRejected = false
                                        let mutable sawPkgReadClosed = false
                                        let mutable sawDualJitSealed = false
                                        let mutable sawDualReused = false
                                        let mutable sawDualSplit = false
                                        let mutable sawDualCoalesced = false
                                        let mutable sawLogWrite = false
                                        let mutable sawVfsOpened = false
                                        let mutable sawVfsWrote = false
                                        let mutable sawVfsRead = false
                                        let mutable sawVfsStatted = false
                                        let mutable sawVfsClosed = false
                                        let mutable sawVfsUnlinked = false
                                        let mutable sawVfsMkdir = false
                                        let mutable sawVfsListed = false
                                        let mutable sawVfsRenamed = false
                                        let mutable sawVfsTruncated = false
                                        let mutable sawVfsRevoked = false
                                        let mutable vfsRevokedOpsMask = 0
                                        let mutable vfsGcRevokedOpsMask = 0
                                        let mutable sawVfsWriteQuotaRejected = false
                                        let mutable sawVfsTruncateQuotaRejected = false
                                        let mutable sawVfsMkdirQuotaRejected = false
                                        let mutable sawVfsBadCapRejected = false
                                        let mutable sawVfsPathEscapeRejected = false
                                        let mutable sawVfsDoubleCloseRejected = false
                                        let mutable guestExited = false
                                        let mutable exitCode = -1L
                                        let mutable lastSyscall = 0L
                                        // An SDK client's first received sidecar is still to be logged.
                                        let mutable sdkReceivePending = isSdkPeer && not gpuGranted
                                        let mutable faultInfo : (int * int64 * int64) option = None
                                        let mutable faultRip = 0L
                                        let mutable killedInfo = false
                                        let mutable deadlocked = false
                                        let rngFallback : RngFallback = { Seed = 0UL; Warned = false }
                                        let mutable shmNextVa = shmArenaBase
                                        let shmMappings = ResizeArray<struct (int64 * int * Shm.ShmCore * Shm.ShmRights)>(32)
                                        // memfd aliases can also be mapped at a caller-selected VA.
                                        let overlapsShm (va: int64) (rangeEnd: int64) =
                                            let mutable i = 0
                                            let mutable hit = false
                                            while i < shmMappings.Count && not hit do
                                                let struct (mVa, pages, _, _) = shmMappings.[i]
                                                hit <- va < mVa + int64 pages * pageBytes64 && rangeEnd > mVa
                                                i <- i + 1
                                            hit
                                        let removeShmMapping (va: int64) : unit =
                                            let mutable i = shmMappings.Count - 1
                                            while i >= 0 do
                                                let struct (mVa, _, _, _) = shmMappings.[i]
                                                if mVa = va then shmMappings.RemoveAt i
                                                i <- i - 1
                                        let checkShmProtect (va: int64) (rangeEnd: int64) (perm: PagePerm) : bool =
                                            if perm = NoAccess then true
                                            else
                                                let mutable ok = false
                                                let mutable i = 0
                                                while i < shmMappings.Count && not ok do
                                                    let struct (mVa, mPages, core, rights) = shmMappings.[i]
                                                    let mEnd = mVa + int64 mPages * pageBytes64
                                                    if va >= mVa && rangeEnd <= mEnd then
                                                        match perm with
                                                        | NoAccess -> ok <- true
                                                        | ReadOnly -> ok <- rights.CanRead
                                                        | ReadWrite -> ok <- rights.CanRead && rights.CanWrite && not core.Sealed
                                                        | ExecRead -> ok <- rights.CanRead && (core.Sealed || core.AllowDualExec)
                                                    i <- i + 1
                                                ok
                                        let surfShmCapOpt : Shm.ShmCap option =
                                            if surfPages > 0 then
                                                match Shm.create root surfPages Shm.readWriteRights with
                                                | Shm.Ok cap -> Some cap
                                                | Shm.Err _ -> None
                                            else None

                                        // Synchronous per-process PAL CapRpc environment served on palChanCapDefault (10).
                                        let palExports = ResizeArray<CapRpc.Value>(32)
                                        let palTickets = ResizeArray<int64>(32)
                                        let mutable nextPalTicket = 100L
                                        let mutable incomingSidecarShm : Shm.ShmCap option = None
                                        let mutable pendingSidecarShm : Shm.ShmCap option = None
                                        let mutable netRevokeOpt : (unit -> unit) option = None
                                        let registerPalFixed (ticket: int64) (v: CapRpc.Value) : unit =
                                            palExports.Add v
                                            palTickets.Add ticket
                                        let exportPalCap (v: CapRpc.Value) : int64 =
                                            let mutable free = 0
                                            while free < palTickets.Count && palTickets.[free] >= 0L do free <- free + 1
                                            let t = nextPalTicket
                                            nextPalTicket <- nextPalTicket + 1L
                                            if free = palTickets.Count then
                                                palExports.Add v
                                                palTickets.Add t
                                            else
                                                palExports.[free] <- v
                                                palTickets.[free] <- t
                                            t
                                        let findPalSlot (target: int64) : int =
                                            let mutable i = 0
                                            while i < palTickets.Count && palTickets.[i] <> target do i <- i + 1
                                            if i < palTickets.Count then i else -1

                                        let pkgBaseSvc = Packages.capRpcService pkgGrant
                                        let pkgSvc =
                                            CapRpc.service "Packages/1" [|
                                                CapRpc.methodOf 2 "list" CapRpc.textKind CapRpc.listKind (fun arg -> CapRpc.invoke pkgBaseSvc 2 arg)
                                                CapRpc.methodOf 3 "stat" CapRpc.tupleKind CapRpc.recordKind (fun arg -> CapRpc.invoke pkgBaseSvc 3 arg)
                                                CapRpc.methodOf 4 "open_asset" CapRpc.tupleKind CapRpc.objectKind (fun arg -> CapRpc.invoke pkgBaseSvc 4 arg)
                                                CapRpc.methodOf 5 "read_asset" CapRpc.tupleKind CapRpc.bytesKind (fun arg -> CapRpc.invoke pkgBaseSvc 5 arg)
                                                CapRpc.methodOf 6 "open_hash" CapRpc.tupleKind CapRpc.objectKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Tuple items when items.Length = 2 ->
                                                        match items.[0], items.[1] with
                                                        | CapRpc.Word hi, CapRpc.Word lo ->
                                                            match runtimePkgInfo with
                                                            | Some rtInfo ->
                                                                match Packages.resolve pkgGrant rtInfo.PackageName with
                                                                | Packages.Err Packages.Revoked -> CapRpc.Error CapRpc.denied
                                                                | Packages.Err _ -> CapRpc.Error CapRpc.unknown
                                                                | Packages.Ok _ ->
                                                                    let mutable matchedPath = ""
                                                                    let mutable matchedIdx = -1
                                                                    let mutable matchedData : byte[] = [||]
                                                                    let mutable matchedFound = false
                                                                    if hi = pkgIndexHashHi && lo = pkgIndexHashLo then
                                                                        matchedPath <- "__index__"
                                                                        matchedData <- rtInfo.Catalog
                                                                        matchedFound <- true
                                                                    else
                                                                        let mutable ai = 0
                                                                        while ai < rtInfo.Paths.Length && not matchedFound do
                                                                            if rtInfo.HashHis.[ai] = hi && rtInfo.HashLos.[ai] = lo then
                                                                                matchedPath <- rtInfo.Paths.[ai]
                                                                                matchedIdx <- ai
                                                                                matchedData <- rtInfo.Assets.[ai]
                                                                                matchedFound <- true
                                                                            ai <- ai + 1
                                                                    if not matchedFound then
                                                                        sawPkgUnknownRejected <- true
                                                                        CapRpc.Error CapRpc.unknown
                                                                    else
                                                                        if matchedIdx >= 0 && not rtInfo.Logged.[matchedIdx] then
                                                                            rtInfo.Logged.[matchedIdx] <- true
                                                                            putS "[PAL-PROBE] Packages/1 runtime asset opened: "
                                                                            putS matchedPath
                                                                            nl ()
                                                                        Blob.capRpcService (Blob.ofBytes matchedData "application/octet-stream")
                                                            | None ->
                                                                match Packages.resolve pkgGrant "pal-test" with
                                                                | Packages.Err Packages.Revoked -> CapRpc.Error CapRpc.denied
                                                                | Packages.Err _ -> CapRpc.Error CapRpc.unknown
                                                                | Packages.Ok view ->
                                                                    match Packages.listAssets view with
                                                                    | Packages.Err Packages.Revoked -> CapRpc.Error CapRpc.denied
                                                                    | Packages.Err _ -> CapRpc.Error CapRpc.unknown
                                                                    | Packages.Ok assets ->
                                                                        let mutable matchedPath = ""
                                                                        let mutable matchedData : byte[] option = None
                                                                        let mutable revErr = false
                                                                        let mutable ai = 0
                                                                        while ai < assets.Length && matchedData.IsNone && not revErr do
                                                                            let info = assets.[ai]
                                                                            match Packages.openAsset view info.Path with
                                                                            | Packages.Err Packages.Revoked -> revErr <- true
                                                                            | Packages.Err _ -> ()
                                                                            | Packages.Ok data ->
                                                                                let digest = Packages.sha256Hex data
                                                                                match parseHexI64 digest 0, parseHexI64 digest 16 with
                                                                                | Ok dhi, Ok dlo when dhi = hi && dlo = lo ->
                                                                                    matchedPath <- info.Path
                                                                                    matchedData <- Some data
                                                                                | _ -> ()
                                                                            ai <- ai + 1
                                                                        if revErr then CapRpc.Error CapRpc.denied
                                                                        else
                                                                            match matchedData with
                                                                            | None ->
                                                                                sawPkgUnknownRejected <- true
                                                                                CapRpc.Error CapRpc.unknown
                                                                            | Some data ->
                                                                                if matchedPath = pkgHelloPath then sawPkgVerified <- true
                                                                                elif matchedPath = pkgConfigPath then sawPkgSecondAsset <- true
                                                                                Blob.capRpcService (Blob.ofBytes data "application/octet-stream")
                                                        | _ -> CapRpc.Error CapRpc.badType
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                                CapRpc.methodOf 5 "poll_event" CapRpc.emptyKind CapRpc.recordKind (fun _ ->
                                                    let struct (evKind, evCode, evValue, evMods) =
                                                        match pollEventCallbackOpt with
                                                        | Some fn -> fn ()
                                                        | None -> struct (0L, 0L, 0L, 0L)
                                                    CapRpc.Record [|
                                                        ("kind", CapRpc.Word evKind)
                                                        ("code", CapRpc.Word evCode)
                                                        ("value", CapRpc.Word evValue)
                                                        ("mods", CapRpc.Word evMods)
                                                    |])
                                            |]

                                        let logSvc =
                                            CapRpc.logService (fun s ->
                                                sawLogWrite <- true
                                                putS "[PAL-LOG] "
                                                putS s
                                                nl ())

                                        let vfsBaseSvc = VfsTransport.capRpcService vfsGrant
                                        let vfsSvc =
                                            match vfsChannel with
                                            | None -> vfsBaseSvc
                                            | Some (_, respPath) ->
                                                let respFds = ResizeArray<int64>(4)
                                                CapRpc.service "Vfs/1" [|
                                                    CapRpc.methodOf 2 "open" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
                                                        let res = CapRpc.invoke vfsBaseSvc 2 arg
                                                        match arg, res with
                                                        | CapRpc.Tuple items, CapRpc.Word fd when items.Length = 2 ->
                                                            match items.[0], items.[1] with
                                                            | CapRpc.Text path, CapRpc.Word rights when path = respPath && (rights &&& vfsRightWrite) <> 0L ->
                                                                respFds.Add fd
                                                            | _ -> ()
                                                        | _ -> ()
                                                        res)
                                                    CapRpc.methodOf 3 "read" CapRpc.tupleKind CapRpc.bytesKind (fun arg -> CapRpc.invoke vfsBaseSvc 3 arg)
                                                    CapRpc.methodOf 4 "write" CapRpc.tupleKind CapRpc.wordKind (fun arg -> CapRpc.invoke vfsBaseSvc 4 arg)
                                                    CapRpc.methodOf 5 "stat" CapRpc.textKind CapRpc.recordKind (fun arg -> CapRpc.invoke vfsBaseSvc 5 arg)
                                                    CapRpc.methodOf 6 "close" CapRpc.wordKind CapRpc.emptyKind (fun arg ->
                                                        let res = CapRpc.invoke vfsBaseSvc 6 arg
                                                        match arg, res with
                                                        | CapRpc.Word fd, CapRpc.Empty ->
                                                            let mutable ri = 0
                                                            let mutable matched = false
                                                            while ri < respFds.Count && not matched do
                                                                if respFds.[ri] = fd then
                                                                    respFds.RemoveAt ri
                                                                    matched <- true
                                                                else
                                                                    ri <- ri + 1
                                                            if matched then workerRespReady <- true
                                                        | _ -> ()
                                                        res)
                                                    CapRpc.methodOf 7 "unlink" CapRpc.textKind CapRpc.emptyKind (fun arg -> CapRpc.invoke vfsBaseSvc 7 arg)
                                                    CapRpc.methodOf 8 "mkdir" CapRpc.textKind CapRpc.emptyKind (fun arg -> CapRpc.invoke vfsBaseSvc 8 arg)
                                                    CapRpc.methodOf 9 "list" CapRpc.textKind CapRpc.listKind (fun arg -> CapRpc.invoke vfsBaseSvc 9 arg)
                                                    CapRpc.methodOf 10 "revoke" CapRpc.emptyKind CapRpc.emptyKind (fun arg -> CapRpc.invoke vfsBaseSvc 10 arg)
                                                    CapRpc.methodOf 11 "rename" CapRpc.tupleKind CapRpc.emptyKind (fun arg -> CapRpc.invoke vfsBaseSvc 11 arg)
                                                    CapRpc.methodOf 12 "truncate" CapRpc.tupleKind CapRpc.emptyKind (fun arg -> CapRpc.invoke vfsBaseSvc 12 arg)
                                                    CapRpc.methodOf 13 "open_blob" CapRpc.textKind CapRpc.objectKind (fun arg -> CapRpc.invoke vfsBaseSvc 13 arg)
                                                |]
                                        let vfsChildSvc = VfsTransport.capRpcService vfsChildGrant
                                        let vfsGcSvc = VfsTransport.capRpcService vfsGrandchildGrant

                                        let surfSvcOpt : CapRpc.Value option =
                                            match surfShmCapOpt with
                                            | None -> None
                                            | Some surfCap ->
                                                Some (CapRpc.service "Surface/1" [|
                                                    CapRpc.methodOf 2 "map" CapRpc.emptyKind CapRpc.recordKind (fun _ ->
                                                        match Shm.clone surfCap with
                                                        | Shm.Err e -> CapRpc.Error (Shm.mapErrToCapRpc e)
                                                        | Shm.Ok dup ->
                                                            pendingSidecarShm <- Some dup
                                                            CapRpc.Record [|
                                                                ("width", CapRpc.Word (int64 surfW))
                                                                ("height", CapRpc.Word (int64 surfH))
                                                                ("stride", CapRpc.Word (int64 surfStride))
                                                                ("format", CapRpc.Word (int64 surfaceFmtBgra8888))
                                                                ("size_bytes", CapRpc.Word (int64 surfBytes))
                                                                ("flags", CapRpc.Word 0L)
                                                            |])
                                                |])

                                        let blkSvcOpt : CapRpc.Value option =
                                            blkCapOpt |> Option.map (BlockCap.capRpcServiceForOwner chanOwnerId)

                                        let netSvcOpt, netGeneration, netWake =
                                            match netEpOpt with
                                            | None -> None, (fun () -> -1L), Never
                                            | Some ep ->
                                                let svc, rev, generation = NetCap.ofNetEndpointWithProgress ep
                                                netRevokeOpt <- Some rev
                                                Some svc, generation, netReadableEvent ep

                                        // One table per worker launch: image tickets outlive each call, not the session.
                                        let gpuSeam = renderTableCreate 1
                                        // Persistent attachments are for ring workers with Gpu/1 only. Without
                                        // the grant the driver rejects every descriptor that names one.
                                        if useRingLink && gpuGranted then renderGrantCache gpuSeam 0 |> ignore
                                        // Slot 0 is the table above; 1..8 belong to open_session objects.
                                        // A slot is internal bookkeeping and never reaches a guest.
                                        let gpuSessionMax = 8
                                        let gpuScopes : RenderTable option[] = Array.create (gpuSessionMax + 1) None
                                        gpuScopes.[0] <- Some gpuSeam
                                        // Tickets count up across all scopes, so one ticket never names two
                                        // images. Only the newest is redeemable, whichever scope exported it:
                                        // gpuPendingSlot is that scope's slot, or -1 when none is pending.
                                        let mutable gpuLastTicket = 0
                                        let mutable gpuPendingSlot = -1
                                        // Set below for an SDK worker only. Strict: caps fails rather than report
                                        // not ready. Pending: the first scoped submission is still to be logged.
                                        let mutable gpuSdkStrict = false
                                        let mutable gpuSdkSubmitPending = false
                                        // All scopes share one worker's limits, with separate accounts for
                                        // textures and geometry leases. Run after the scope's own plan, which has
                                        // already rejected repeated keys. A submission naming any lease must also
                                        // pack its uploads in descriptor order and fill uploadLen exactly.
                                        let gpuAdmitCache (scopeSeam: RenderTable) (descs: RenderUser3dResource[]) (uploadLen: int64) : int =
                                            let mutable newSlots = 0
                                            let mutable newBytes = 0L
                                            let mutable newLeases = 0
                                            let mutable newLeaseBytes = 0L
                                            let mutable leased = false
                                            let mutable inOrder = true
                                            let mutable packed = 0L
                                            for di = 0 to descs.Length - 1 do
                                                let r = descs.[di]
                                                let key = renderCacheKey r
                                                if key > 0 then
                                                    let lease = r.Target = RENDER_TARGET_BUFFER
                                                    if lease then leased <- true
                                                    if renderCacheDevice scopeSeam 0 key = 0 then
                                                        if lease then
                                                            newLeases <- newLeases + 1
                                                            newLeaseBytes <- newLeaseBytes + int64 (renderLeaseCharge r.ByteSize)
                                                        else
                                                            newSlots <- newSlots + 1
                                                            newBytes <- newBytes + int64 r.ByteSize
                                                // A lease's offset field holds its key; its bytes start at packed.
                                                elif r.UploadBytes > 0 && int64 r.UploadOffset <> packed then inOrder <- false
                                                packed <- packed + int64 r.UploadBytes
                                            if leased && (not inOrder || packed <> uploadLen) then RENDER_ERR_BAD_BOUNDS
                                            elif newSlots = 0 && newLeases = 0 then RENDER_OK
                                            else
                                                for si = 0 to gpuSessionMax do
                                                    match gpuScopes.[si] with
                                                    | Some held ->
                                                        if newSlots > 0 then
                                                            newSlots <- newSlots + renderCacheLive held 0
                                                            newBytes <- newBytes + renderCacheBytes held 0
                                                        if newLeases > 0 then
                                                            newLeases <- newLeases + renderLeaseLive held 0
                                                            newLeaseBytes <- newLeaseBytes + renderLeaseBytes held 0
                                                    | None -> ()
                                                if newSlots > RENDER_CACHE_SLOTS || newBytes > int64 RENDER_CACHE_MAX_BYTES ||
                                                   newLeases > RENDER_LEASE_SLOTS || newLeaseBytes > int64 RENDER_LEASE_MAX_BYTES then
                                                    RENDER_ERR_TABLE_FULL
                                                else RENDER_OK
                                        // Success supersedes any scope's pending ticket; failure leaves it redeemable.
                                        let gpuExportImage (scopeSlot: int) (scopeSeam: RenderTable) (descs: RenderUser3dResource[]) (cmds: int[]) (upload: int) (index: int) : int =
                                            scopeSeam.LastImageTicket <- gpuLastTicket
                                            let ticket = vgpuSubmitImageFor scopeSeam descs cmds upload index
                                            if ticket > 0 then
                                                // The driver replaces only this scope's own pending image.
                                                if gpuPendingSlot >= 0 && gpuPendingSlot <> scopeSlot then
                                                    match gpuScopes.[gpuPendingSlot] with
                                                    | Some previous -> vgpuCancelImageFor previous gpuLastTicket
                                                    | None -> ()
                                                gpuLastTicket <- ticket
                                                gpuPendingSlot <- scopeSlot
                                            ticket
                                        // 0 = no such image. The ticket is kept then, as the driver allows a
                                        // retry after a failed allocation.
                                        let gpuTakeImage (ticket: int) : int =
                                            let mutable buf = 0
                                            if ticket > 0 && ticket = gpuLastTicket && gpuPendingSlot >= 0 then
                                                match gpuScopes.[gpuPendingSlot] with
                                                | Some held -> buf <- vgpuTakeImage held ticket
                                                | None -> ()
                                                if buf <> 0 then gpuPendingSlot <- -1
                                            buf
                                        let hwBackendKind =
                                            if gpuBackend = 2 then GPU_HW_INTEL_GEN12
                                            elif gpuBackend = 3 then GPU_HW_AMD_GCN3
                                            elif gpuBackend = 1 || vgpuIsVirglReady () then GPU_HW_VIRTIO
                                            else GPU_HW_NONE
                                        let hwCapFlags = hwDefaultCapsForBackend hwBackendKind ||| GPU_HW_CAP_BO_ALLOC
                                        let hwCapTable = hwCapTableCreate 1 hwBackendKind hwCapFlags
                                        let readI32LE (b: byte[]) (off: int) : int =
                                            int (uint32 b.[off]
                                                 ||| (uint32 b.[off + 1] <<< 8)
                                                 ||| (uint32 b.[off + 2] <<< 16)
                                                 ||| (uint32 b.[off + 3] <<< 24))
                                        let frozenToBytes (fb: FrozenBuf) : byte[] option =
                                            let n = bufFrozenLength fb
                                            if n = 0 then Some [||]
                                            else bufFrozenBytes fb n
                                        // Channel and ring workers hold no display grant: they get caps and
                                        // submit3d only (ring workers also release_texture), never present,
                                        // input, raw BOs or scanout. SurfaceRing keeps display grants.
                                        let gpuRenderOnly = (useRingLink && not isSurfaceRing) || (chanRingBytes > 0 && surfaceCfg.IsNone)
                                        // Both sides are paged: a sidecar by frame, a buf over 16 MiB by
                                        // 2 MiB chunk. Copy only non-aliased pieces that are contiguous in both.
                                        let gpuShmToBuf (sc: Shm.ShmCap) (off: int64) (buf: int) (len: int) : bool =
                                            let mutable ok = off >= 0L && int64 len <= Shm.sizeBytes sc - off
                                            let mutable pos = 0
                                            while ok && pos < len do
                                                let at = off + int64 pos
                                                let inPage = int (at &&& 4095L)
                                                match Shm.framePtr sc (int (at >>> 12)) with
                                                | Shm.Ok page ->
                                                    let n = min (len - pos) (min (4096 - inPage) (bufSpan buf pos))
                                                    let dst = if n > 0 then bufAtPtr buf pos n else kptrNull
                                                    if kIsNull dst then ok <- false
                                                    else
                                                        let srcPtr = kAdd page (inPage * 1<bytes>)
                                                        if paddrOfKva dst <> paddrOfKva srcPtr then
                                                            kCopy dst srcPtr (n * 1<bytes>)
                                                        pos <- pos + n
                                                | Shm.Err _ -> ok <- false
                                            ok
                                        // Direct KPtr -> Shm transfer via Shm.writeFromKPtr (checks write right
                                        // & seal; zero 64 KiB tmp byte[] allocation and zero byte-by-byte loop).
                                        let gpuBufToShm (buf: int) (sc: Shm.ShmCap) (off: int64) (len: int) : bool =
                                            let mutable ok = true
                                            let mutable pos = 0
                                            while ok && pos < len do
                                                let n = min (len - pos) (bufSpan buf pos)
                                                let src = if n > 0 then bufAtPtr buf pos n else kptrNull
                                                if kIsNull src then ok <- false
                                                else
                                                    match Shm.writeFromKPtr sc (off + int64 pos) src n with
                                                    | Shm.Ok () -> pos <- pos + n
                                                    | Shm.Err _ -> ok <- false
                                            ok
                                        let gpuCapsMethodFor (maxResources: int) =
                                                CapRpc.methodOf 2 "caps" CapRpc.emptyKind CapRpc.recordKind (fun _ ->
                                                    let ready = vgpuIsVirglReady ()
                                                    if gpuSdkStrict && not ready then CapRpc.Error CapRpc.denied
                                                    else
                                                        CapRpc.Record [|
                                                            ("ready", CapRpc.Word (if ready then 1L else 0L))
                                                            ("max_resources", CapRpc.Word (int64 maxResources))
                                                            ("max_submit_bytes", CapRpc.Word (int64 RENDER_MAX_SUBMIT_BYTES))
                                                            ("width", CapRpc.Word (int64 gpuFbWidth))
                                                            ("height", CapRpc.Word (int64 gpuFbHeight))
                                                            ("hw_backend", CapRpc.Word (int64 hwBackendKind))
                                                            // These flags advertise raw BO, batch and present methods.
                                                            ("hw_caps", CapRpc.Word (if gpuRenderOnly then 0L else int64 hwCapFlags))
                                                        |])
                                        // Every object but those of open_session.
                                        let gpuCapsMethod = gpuCapsMethodFor RENDER_MAX_USER3D_RESOURCES
                                        // The object called selects the scope; no argument names one. A dropped
                                        // session clears scopeLive.[0], which its methods check first. The scope
                                        // must have its grants already: they set its descriptor limit.
                                        let gpuSubmitMethodFor (scopeSlot: int) (scopeSeam: RenderTable) (scopeLive: bool[]) =
                                                let scopeMax = renderUser3dLimit scopeSeam 0
                                                CapRpc.methodOf 3 "submit3d" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Tuple items when items.Length = 7 ->
                                                        match items.[0], items.[1], items.[2], items.[3], items.[4], items.[5], items.[6] with
                                                        | CapRpc.Bytes resFb, CapRpc.Bytes streamFb, CapRpc.Word upOffW, CapRpc.Word upLenW, CapRpc.Word rbIdxW, CapRpc.Word rbOffW, CapRpc.Word rbLenW ->
                                                            if not scopeLive.[0] || not (vgpuIsVirglReady ()) then
                                                                CapRpc.Word (int64 RENDER_ERR_RETIRED)
                                                            // Bound both before copying either into this heap.
                                                            elif bufFrozenLength resFb > scopeMax * 36 then
                                                                CapRpc.Word (int64 RENDER_ERR_BAD_ARG)
                                                            elif bufFrozenLength streamFb > RENDER_MAX_SUBMIT_BYTES then
                                                                CapRpc.Word (int64 RENDER_ERR_BAD_BOUNDS)
                                                            else
                                                                match frozenToBytes resFb, frozenToBytes streamFb with
                                                                | Some resBytes, Some streamBytes ->
                                                                    if resBytes.Length < 36 || (resBytes.Length % 36) <> 0 || resBytes.Length / 36 > scopeMax then
                                                                        CapRpc.Word (int64 RENDER_ERR_BAD_ARG)
                                                                    elif streamBytes.Length < 4 || (streamBytes.Length &&& 3) <> 0 || streamBytes.Length > RENDER_MAX_SUBMIT_BYTES then
                                                                        CapRpc.Word (int64 RENDER_ERR_BAD_BOUNDS)
                                                                    else
                                                                        let nRes = resBytes.Length / 36
                                                                        let resources =
                                                                            Array.init nRes (fun i ->
                                                                                let o = i * 36
                                                                                { ClientResId = readI32LE resBytes o
                                                                                  Target = readI32LE resBytes (o + 4)
                                                                                  Format = readI32LE resBytes (o + 8)
                                                                                  Bind = readI32LE resBytes (o + 12)
                                                                                  Width = readI32LE resBytes (o + 16)
                                                                                  Height = readI32LE resBytes (o + 20)
                                                                                  ByteSize = readI32LE resBytes (o + 24)
                                                                                  UploadOffset = readI32LE resBytes (o + 28)
                                                                                  UploadBytes = readI32LE resBytes (o + 32) })
                                                                        let nWords = streamBytes.Length / 4
                                                                        let words = Array.init nWords (fun i -> readI32LE streamBytes (i * 4))
                                                                        let upOff = upOffW
                                                                        let upLen = int upLenW
                                                                        let rbIdx = int rbIdxW
                                                                        let rbOff = rbOffW
                                                                        let rbLen = int rbLenW
                                                                        // A selected resource with no readback length exports a
                                                                        // driver-owned image; it needs no CPU destination.
                                                                        let imageExport = rbIdxW >= 0L && rbLenW = 0L
                                                                        let fitsShm (off: int64) (len: int) =
                                                                            match incomingSidecarShm with
                                                                            | Some sc -> off <= Shm.sizeBytes sc && int64 len <= Shm.sizeBytes sc - off
                                                                            | None -> false
                                                                        // Range-check the wire words, not their truncated ints.
                                                                        if upLenW < 0L || upLenW > 0x7FFFFFFFL || rbLenW < 0L || rbLenW > 0x7FFFFFFFL ||
                                                                           upOff < 0L || rbOff < 0L ||
                                                                           rbIdxW < -1L || rbIdxW >= int64 nRes ||
                                                                           ((upLen > 0 || (rbIdx >= 0 && not imageExport)) && incomingSidecarShm.IsNone) then
                                                                            CapRpc.Word (int64 RENDER_ERR_BAD_ARG)
                                                                        elif upLen > 0 && not (fitsShm upOff upLen) then
                                                                            CapRpc.Word (int64 RENDER_ERR_BAD_BOUNDS)
                                                                        elif upLenW > int64 RENDER_GPU1_MAX_BACKED_BYTES then
                                                                            CapRpc.Word (int64 RENDER_ERR_BAD_BOUNDS)
                                                                        else
                                                                            // Refuse before allocating what the driver could never accept.
                                                                            // It runs the same plan again on the same descriptors.
                                                                            let struct (scopePlanRc, _) =
                                                                                renderPlanUser3d scopeSeam 0 resources upLenW
                                                                                                 (if imageExport then -1 else rbIdx)
                                                                                                 (if imageExport then rbIdx else -1)
                                                                                                 (Array.create nRes -1)
                                                                            let planRc =
                                                                                if scopePlanRc <> RENDER_OK then scopePlanRc
                                                                                else gpuAdmitCache scopeSeam resources upLenW
                                                                            let mutable prepOk = planRc = RENDER_OK
                                                                            let mutable uploadBuf = 0
                                                                            let mutable rbBuf = 0
                                                                            if prepOk && rbIdx >= 0 && not imageExport then
                                                                                let needRb = resources.[rbIdx].ByteSize
                                                                                if rbLen < needRb || not (fitsShm rbOff needRb) then prepOk <- false
                                                                            if prepOk && upLen > 0 then
                                                                                // The driver reads bufLen, so no descriptor reaches the page's tail.
                                                                                uploadBuf <- bufAllocTry upLen
                                                                                if uploadBuf = 0 then prepOk <- false
                                                                                else
                                                                                    match incomingSidecarShm with
                                                                                    | Some sc -> prepOk <- gpuShmToBuf sc upOff uploadBuf upLen
                                                                                    | None -> prepOk <- false
                                                                            if prepOk && rbIdx >= 0 && not imageExport then
                                                                                // Copied out only on success, when the driver has written all of it.
                                                                                rbBuf <- bufAllocTry resources.[rbIdx].ByteSize
                                                                                if rbBuf = 0 then prepOk <- false
                                                                            let rc =
                                                                                if planRc <> RENDER_OK then planRc
                                                                                elif not prepOk then RENDER_ERR_BAD_BOUNDS
                                                                                elif imageExport then gpuExportImage scopeSlot scopeSeam resources words uploadBuf rbIdx
                                                                                else vgpuSubmitUser3dFor scopeSeam 0 resources words uploadBuf rbBuf rbIdx
                                                                            let mutable finalRc = rc
                                                                            if rc = RENDER_OK && rbIdx >= 0 && not imageExport then
                                                                                match incomingSidecarShm with
                                                                                | Some sc ->
                                                                                    if not (gpuBufToShm rbBuf sc rbOff resources.[rbIdx].ByteSize) then
                                                                                        finalRc <- RENDER_ERR_BAD_BOUNDS
                                                                                | None -> finalRc <- RENDER_ERR_BAD_ARG
                                                                            if uploadBuf <> 0 then bufRelease uploadBuf
                                                                            if rbBuf <> 0 then bufRelease rbBuf
                                                                            if gpuSdkSubmitPending && finalRc = RENDER_OK && scopeSlot > 0 && not imageExport then
                                                                                gpuSdkSubmitPending <- false
                                                                                putS "[SDK-RENDER] worker submit3d ok scope="
                                                                                putd scopeSlot
                                                                                nl ()
                                                                            CapRpc.Word (int64 finalRc)
                                                                | _ -> CapRpc.Word (int64 RENDER_ERR_BAD_ARG)
                                                        | _ -> CapRpc.Error CapRpc.badType
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                        // Ring workers only, like the grant above.
                                        let gpuReleaseTextureMethodFor (scopeSeam: RenderTable) (scopeLive: bool[]) =
                                                CapRpc.methodOf 11 "release_texture" CapRpc.wordKind CapRpc.wordKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Word keyW ->
                                                        if not scopeLive.[0] then CapRpc.Word (int64 RENDER_ERR_RETIRED)
                                                        elif keyW < 1L || keyW > 0x7FFFFFFFL then CapRpc.Word (int64 RENDER_ERR_BAD_ARG)
                                                        else CapRpc.Word (int64 (vgpuReleaseTexture scopeSeam (int keyW)))
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                        // The fixed Gpu/1 object is live for the whole launch.
                                        let gpuFixedLive : bool[] = Array.create 1 true
                                        let gpuSubmitMethod = gpuSubmitMethodFor 0 gpuSeam gpuFixedLive
                                        let gpuReleaseTextureMethod = gpuReleaseTextureMethodFor gpuSeam gpuFixedLive
                                        // Ring workers only. Each call returns a new object with its own table and
                                        // retained context. The object cannot open further sessions.
                                        let gpuOpenSessionMethod =
                                                CapRpc.methodOf 12 "open_session" CapRpc.emptyKind CapRpc.objectKind (fun _ ->
                                                    let mutable freeSlot = -1
                                                    for si = gpuSessionMax downto 1 do
                                                        if gpuScopes.[si].IsNone then freeSlot <- si
                                                    if freeSlot < 0 then CapRpc.Error CapRpc.exhausted
                                                    else
                                                        let sessionSlot = freeSlot
                                                        let sessionSeam = renderTableCreate 1
                                                        if renderGrantCache sessionSeam 0 <> RENDER_OK then CapRpc.Error CapRpc.denied
                                                        elif renderGrantContext sessionSeam 0 <> RENDER_OK then CapRpc.Error CapRpc.denied
                                                        else
                                                            let sessionLive : bool[] = Array.create 1 true
                                                            gpuScopes.[sessionSlot] <- Some sessionSeam
                                                            let dropSession () : unit =
                                                                if sessionLive.[0] then
                                                                    sessionLive.[0] <- false
                                                                    if gpuPendingSlot = sessionSlot then gpuPendingSlot <- -1
                                                                    vgpuDropImages sessionSeam
                                                                    // Reusable only once the driver has let go of the scope.
                                                                    gpuScopes.[sessionSlot] <- None
                                                            CapRpc.serviceWithDrop "Gpu/1" dropSession [|
                                                                gpuCapsMethodFor (renderUser3dLimit sessionSeam 0)
                                                                gpuSubmitMethodFor sessionSlot sessionSeam sessionLive
                                                                gpuReleaseTextureMethodFor sessionSeam sessionLive
                                                            |])
                                        let gpuDisplaySvc =
                                            CapRpc.service "Gpu/1" [|
                                                gpuCapsMethod
                                                gpuSubmitMethod
                                                CapRpc.methodOf 4 "present" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
                                                    match arg, incomingSidecarShm with
                                                    | CapRpc.Tuple items, Some sc when items.Length = 3 ->
                                                        match items.[0], items.[1], items.[2] with
                                                        | CapRpc.Word offW, CapRpc.Word wW, CapRpc.Word hW ->
                                                            let w = int wW
                                                            let h = int hW
                                                            if offW < 0L || w < 1 || w > RENDER_MAX_WIDTH || h < 1 || h > RENDER_MAX_HEIGHT then
                                                                CapRpc.Error CapRpc.badType
                                                            else
                                                                let total = w * h * 4
                                                                let px = Array.zeroCreate<byte> total
                                                                match Shm.readBytes sc offW px 0 total with
                                                                | Shm.Err e -> CapRpc.Error (Shm.mapErrToCapRpc e)
                                                                | Shm.Ok () ->
                                                                    let presented =
                                                                        match presentCallbackOpt with
                                                                        | Some fn -> fn px w h
                                                                        | None -> vgpuPresentBgra32 px w h
                                                                    if presented then CapRpc.Word 0L
                                                                    else CapRpc.Word -1L
                                                        | _ -> CapRpc.Error CapRpc.badType
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                                CapRpc.methodOf 5 "poll_event" CapRpc.emptyKind CapRpc.recordKind (fun _ ->
                                                    let struct (evKind, evCode, evValue, evMods) =
                                                        match pollEventCallbackOpt with
                                                        | Some fn -> fn ()
                                                        | None -> struct (0L, 0L, 0L, 0L)
                                                    CapRpc.Record [|
                                                        ("kind", CapRpc.Word evKind)
                                                        ("code", CapRpc.Word evCode)
                                                        ("value", CapRpc.Word evValue)
                                                        ("mods", CapRpc.Word evMods)
                                                    |])
                                                // Track 2: per-client PPGTT/VMID BO allocation & raw batch/PM4 seam (ZERO shader compiler).
                                                CapRpc.methodOf 6 "alloc_bo" CapRpc.tupleKind CapRpc.recordKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Tuple items when items.Length = 3 ->
                                                        match items.[0], items.[1], items.[2] with
                                                        | CapRpc.Word sizeW, CapRpc.Word alignW, CapRpc.Word flagsW ->
                                                            let req : HwBoAllocReq = { SizeBytes = sizeW; Alignment = alignW; Flags = int flagsW }
                                                            let struct (rc, info) = hwAllocBo hwCapTable 0 req
                                                            CapRpc.Record [|
                                                                ("status", CapRpc.Word (int64 rc))
                                                                ("handle", CapRpc.Word (int64 info.Handle))
                                                                ("vm_id", CapRpc.Word (int64 info.VmId))
                                                                ("gpu_va", CapRpc.Word info.GpuVaBase)
                                                                ("size_bytes", CapRpc.Word info.SizeBytes)
                                                            |]
                                                        | _ -> CapRpc.Error CapRpc.badType
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                                CapRpc.methodOf 7 "free_bo" CapRpc.wordKind CapRpc.wordKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Word handleW ->
                                                        CapRpc.Word (int64 (hwFreeBo hwCapTable 0 (int handleW)))
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                                CapRpc.methodOf 8 "submit_batch" CapRpc.tupleKind CapRpc.recordKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Tuple items when items.Length = 5 ->
                                                        match items.[0], items.[1], items.[2], items.[3], items.[4] with
                                                        | CapRpc.Word batchBoW, CapRpc.Word batchOffW, CapRpc.Word streamKindW, CapRpc.Bytes streamFb, CapRpc.Bytes boundFb ->
                                                            match frozenToBytes streamFb, frozenToBytes boundFb with
                                                            | Some streamBytes, Some boundBytes ->
                                                                if streamBytes.Length < 4 || (streamBytes.Length &&& 3) <> 0 || streamBytes.Length > HW_MAX_BATCH_BYTES then
                                                                    CapRpc.Record [| ("status", CapRpc.Word (int64 HW_ERR_BAD_BOUNDS)); ("fence", CapRpc.Word 0L) |]
                                                                elif (boundBytes.Length &&& 3) <> 0 || boundBytes.Length / 4 > HW_MAX_BATCH_BOS then
                                                                    CapRpc.Record [| ("status", CapRpc.Word (int64 HW_ERR_BAD_ARG)); ("fence", CapRpc.Word 0L) |]
                                                                else
                                                                    let words = Array.init (streamBytes.Length / 4) (fun i -> readI32LE streamBytes (i * 4))
                                                                    let boundCount = boundBytes.Length / 4
                                                                    let boundBos = Array.init boundCount (fun i -> readI32LE boundBytes (i * 4))
                                                                    let req : HwBatchSubmitReq =
                                                                        { BatchBo = int batchBoW
                                                                          BatchOffset = batchOffW
                                                                          BatchBytes = streamBytes.Length
                                                                          StreamKind = int streamKindW
                                                                          BoundBos = boundBos
                                                                          BoundCount = boundCount }
                                                                    let res = hwSubmitBatch hwCapTable 0 req words
                                                                    CapRpc.Record [| ("status", CapRpc.Word (int64 res.Status)); ("fence", CapRpc.Word res.FenceCookie) |]
                                                            | _ -> CapRpc.Record [| ("status", CapRpc.Word (int64 HW_ERR_BAD_ARG)); ("fence", CapRpc.Word 0L) |]
                                                        | _ -> CapRpc.Error CapRpc.badType
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                                CapRpc.methodOf 9 "wait_fence" CapRpc.tupleKind CapRpc.wordKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Tuple items when items.Length = 2 ->
                                                        match items.[0], items.[1] with
                                                        | CapRpc.Word boW, CapRpc.Word fenceW ->
                                                            CapRpc.Word (int64 (hwReleaseFence hwCapTable 0 (int boW) fenceW))
                                                        | _ -> CapRpc.Error CapRpc.badType
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                                CapRpc.methodOf 10 "present_bo" CapRpc.tupleKind CapRpc.recordKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Tuple items when items.Length = 7 ->
                                                        match items.[0], items.[1], items.[2], items.[3], items.[4], items.[5], items.[6] with
                                                        | CapRpc.Word boW, CapRpc.Word resIdW, CapRpc.Word wW, CapRpc.Word hW, CapRpc.Word strideW, CapRpc.Word fmtW, CapRpc.Word shmOffW ->
                                                            let zcKind =
                                                                if vgpuIsVirglReady () then HW_ZC_VIRTIO_VIRGL
                                                                elif gpuBackend = 2 then HW_ZC_INTEL_SCANOUT
                                                                elif gpuBackend = 3 then HW_ZC_AMD_DCN
                                                                else HW_ZC_NONE
                                                            let hasShm = incomingSidecarShm.IsSome && shmOffW >= 0L
                                                            let req : HwZeroCopyPresentReq =
                                                                { BoHandle = int boW
                                                                  ResourceId = int resIdW
                                                                  Width = int wW
                                                                  Height = int hW
                                                                  Stride = int strideW
                                                                  Format = int fmtW
                                                                  BackendKind = zcKind
                                                                  HasShmFallback = hasShm }
                                                            let plan = hwPlanZeroCopyPresent hwCapTable 0 req
                                                            if plan.Status <> HW_OK then
                                                                CapRpc.Record [|
                                                                    ("status", CapRpc.Word (int64 plan.Status))
                                                                    ("zero_copy", CapRpc.Word 0L)
                                                                    ("fallback", CapRpc.Word 0L)
                                                                |]
                                                            elif plan.UseZeroCopy && zcKind = HW_ZC_VIRTIO_VIRGL &&
                                                                 vgpuTrySetScanoutResource plan.ResourceId plan.Width plan.Height then
                                                                CapRpc.Record [|
                                                                    ("status", CapRpc.Word 0L)
                                                                    ("zero_copy", CapRpc.Word 1L)
                                                                    ("fallback", CapRpc.Word 0L)
                                                                |]
                                                            elif hasShm then
                                                                match incomingSidecarShm with
                                                                | Some sc ->
                                                                    let total = plan.Width * plan.Height * 4
                                                                    let px = Array.zeroCreate<byte> total
                                                                    match Shm.readBytes sc shmOffW px 0 total with
                                                                    | Shm.Ok () ->
                                                                        let ok =
                                                                            match presentCallbackOpt with
                                                                            | Some fn -> fn px plan.Width plan.Height
                                                                            | None -> vgpuPresentBgra32 px plan.Width plan.Height
                                                                        CapRpc.Record [|
                                                                            ("status", CapRpc.Word (if ok then 0L else -1L))
                                                                            ("zero_copy", CapRpc.Word 0L)
                                                                            ("fallback", CapRpc.Word 1L)
                                                                        |]
                                                                    | Shm.Err _ ->
                                                                        CapRpc.Record [|
                                                                            ("status", CapRpc.Word (int64 HW_ERR_BAD_BOUNDS))
                                                                            ("zero_copy", CapRpc.Word 0L)
                                                                            ("fallback", CapRpc.Word 0L)
                                                                        |]
                                                                | None ->
                                                                    CapRpc.Record [|
                                                                        ("status", CapRpc.Word (int64 HW_ERR_UNSUPPORTED))
                                                                        ("zero_copy", CapRpc.Word 0L)
                                                                        ("fallback", CapRpc.Word 0L)
                                                                    |]
                                                            else
                                                                CapRpc.Record [|
                                                                    ("status", CapRpc.Word (int64 HW_ERR_UNSUPPORTED))
                                                                    ("zero_copy", CapRpc.Word 0L)
                                                                    ("fallback", CapRpc.Word 0L)
                                                                |]
                                                        | _ -> CapRpc.Error CapRpc.badType
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                            |]
                                        // The only Gpu/1 value registered below, by name or by fixed handle.
                                        // None withholds both, so no ticket for it can ever be exported.
                                        let gpuSvcOpt : CapRpc.Value option =
                                            if not gpuGranted then None
                                            elif useRingLink then
                                                Some (CapRpc.service "Gpu/1" [| gpuCapsMethod; gpuSubmitMethod; gpuReleaseTextureMethod; gpuOpenSessionMethod |])
                                            elif gpuRenderOnly then Some (CapRpc.service "Gpu/1" [| gpuCapsMethod; gpuSubmitMethod |])
                                            else Some gpuDisplaySvc

                                        // Before any guest step, and only for the worker of an SDK pair.
                                        if isSdkPeer && gpuGranted then
                                            gpuSdkStrict <- (mode = SdkRenderVirglGuest)
                                            gpuSdkSubmitPending <- true

                                        let palEnvSvc =
                                            CapRpc.service "PalEnv/1" [|
                                                CapRpc.methodOf 2 "open" CapRpc.textKind CapRpc.objectKind (fun arg ->
                                                    match arg with
                                                    | CapRpc.Text name ->
                                                        if name = "pkg" && storesGranted then pkgSvc
                                                        elif name = "log" then logSvc
                                                        elif name = "vfs" && storesGranted then vfsSvc
                                                        elif name = "vfs_child" && storesGranted then vfsChildSvc
                                                        elif name = "vfs_gc" && storesGranted then vfsGcSvc
                                                        elif name = "surface" then
                                                            match surfSvcOpt with Some s -> s | None -> CapRpc.Error CapRpc.unknown
                                                        elif name = "blk" then
                                                            match blkSvcOpt with Some s -> s | None -> CapRpc.Error CapRpc.unknown
                                                        elif name = "net" then
                                                            match netSvcOpt with Some s -> s | None -> CapRpc.Error CapRpc.unknown
                                                        elif name = "gpu" then
                                                            match gpuSvcOpt with Some s -> s | None -> CapRpc.Error CapRpc.unknown
                                                        else CapRpc.Error CapRpc.unknown
                                                    | _ -> CapRpc.Error CapRpc.badType)
                                            |]

                                        registerPalFixed 0L palEnvSvc
                                        if storesGranted then registerPalFixed pkgCapHandle pkgSvc
                                        registerPalFixed logCapHandle logSvc
                                        if storesGranted then
                                            registerPalFixed vfsCapHandle vfsSvc
                                            registerPalFixed vfsChildCapHandle vfsChildSvc
                                            registerPalFixed vfsGrandchildCapHandle vfsGcSvc
                                        match surfSvcOpt with Some s -> registerPalFixed surfaceCapDefault s | None -> ()
                                        match blkSvcOpt with Some s -> registerPalFixed blkCapDefault s | None -> ()
                                        match netSvcOpt with Some s -> registerPalFixed netCapDefault s | None -> ()
                                        match gpuSvcOpt with Some s -> registerPalFixed gpuCapDefault s | None -> ()

                                        let dispatchPalChan () : unit =
                                            let mutable go = true
                                            while go do
                                                match OsChan.tryRecvFramedWithCap palHostChan with
                                                | Error _ -> go <- false
                                                | Ok None -> go <- false
                                                | Ok (Some (tag, frame, inCap)) ->
                                                    let inShmOpt =
                                                        match inCap with
                                                        | OsChan.ShmCap sc -> Some sc
                                                        | OsChan.FrozenBufCap fb when fb <> noFrozenBuf ->
                                                            bufFrozenRelease fb
                                                            None
                                                        | _ -> None
                                                    if int tag = CapRpc.chanMsgCall && frame.Length >= 20 then
                                                        let reqId = getU32LE frame 0
                                                        let target = getI64LE frame 4
                                                        let methodId = int (getU32LE frame 12)
                                                        incomingSidecarShm <- inShmOpt
                                                        pendingSidecarShm <- None
                                                        let slot = findPalSlot target
                                                        let result =
                                                            if slot < 0 then
                                                                CapRpc.Error (if target < 100L then CapRpc.denied else CapRpc.unknown)
                                                            elif methodId = 1 && target >= 100L then
                                                                CapRpc.dropLocal palExports.[slot]
                                                                palTickets.[slot] <- -1L
                                                                palExports.[slot] <- CapRpc.Empty
                                                                CapRpc.Empty
                                                            else
                                                                // Zero-copy in-place RVal1 decode directly from frame.[20..] (no Array.blit).
                                                                match CapRpc.decodeRVal1Slice frame 20 (frame.Length - 20) with
                                                                | Result.Error _ -> CapRpc.Error CapRpc.badType
                                                                | Result.Ok rv ->
                                                                    let argVal = CapRpc.rvalToValue rv (fun h ->
                                                                        let s = findPalSlot h
                                                                        if s >= 0 then palExports.[s] else CapRpc.Error CapRpc.unknown)
                                                                    let res = CapRpc.invoke palExports.[slot] methodId argVal
                                                                    releasePalRpcBuffers argVal
                                                                    res
                                                        incomingSidecarShm <- None
                                                        let outSidecar = pendingSidecarShm
                                                        pendingSidecarShm <- None
                                                        let outFlags =
                                                            match outSidecar with
                                                            | Some _ -> uint32 CapRpc.chanFlagHasCap
                                                            | None -> 0u
                                                        let rv = CapRpc.valueToRVal result exportPalCap
                                                        // Zero-copy in-place RVal1 encode with 8-byte reply prefix (no Array.blit).
                                                        let replyFrame = encodePalChanReply reqId outFlags rv
                                                        let replyFits = ringSendRoom palHostChan replyFrame.Length outSidecar.IsSome = 0L
                                                        match outSidecar with
                                                        | _ when not replyFits ->
                                                            // guestSendRoom left this direction empty, so the reply is larger
                                                            // than the whole ring and the short error always fits.
                                                            match outSidecar with
                                                            | Some sc -> Shm.release sc
                                                            | None -> ()
                                                            let errFrame = encodePalChanReply reqId 0u (CapRpc.RError CapRpc.exhausted)
                                                            OsChan.sendFramed palHostChan (uint32 CapRpc.chanMsgReply) errFrame |> ignore
                                                        | Some sc ->
                                                            match OsChan.sendFramedWithCap palHostChan (uint32 CapRpc.chanMsgReply) replyFrame (OsChan.ShmCap sc) with
                                                            | Ok _ -> ()
                                                            | Error _ -> Shm.release sc
                                                        | None ->
                                                            OsChan.sendFramed palHostChan (uint32 CapRpc.chanMsgReply) replyFrame |> ignore
                                                        releasePalRpcBuffers result
                                                    match inShmOpt with
                                                    | Some sc -> Shm.release sc
                                                    | None -> ()

                                        let markSeen (nr: int64) =
                                            let idx = int (nr - sysAllocPages)
                                            if idx >= 0 && idx < 30 then
                                                seenMask <- seenMask ||| (1 <<< idx)

                                        let findDualSlotByRid (rid: int) : int =
                                            let mutable found = -1
                                            let mutable i = 0
                                            while i < maxDualRegions && found < 0 do
                                                if dualStates.[i] <> dualStateFree && dualIds.[i] = rid then
                                                    found <- i
                                                i <- i + 1
                                            found

                                        let findDualSlotByStartPage (startPg: int) : int =
                                            let mutable found = -1
                                            let mutable i = 0
                                            while i < maxDualRegions && found < 0 do
                                                if dualStates.[i] <> dualStateFree && dualStarts.[i] = startPg then
                                                    found <- i
                                                i <- i + 1
                                            found

                                        let isSoRxAreaVa (va: int64) (pageCount: int) : bool =
                                            if not runtimeMode || pageCount <= 0 || (va &&& 4095L) <> 0L then false
                                            elif va < soArenaBase || va >= soArenaBase + int64 soSlotCount * soSlotStride then false
                                            else
                                                let offInSlot = (va - soArenaBase) % soSlotStride
                                                offInSlot + int64 pageCount * pageBytes64 <= soSlotRxBytes

                                        let findSoRwSlot (va: int64) : struct (int * int) =
                                            if not runtimeMode then struct (-1, -1)
                                            else
                                                let mutable foundSlot = -1
                                                let mutable foundPg = -1
                                                let mutable s = 0
                                                while s < soSlotCount && foundSlot < 0 do
                                                    let rwBase = soArenaBase + int64 s * soSlotStride + soSlotRxBytes
                                                    let rwEnd = rwBase + int64 soSlotRwPages * pageBytes64
                                                    if va >= rwBase && va < rwEnd then
                                                        foundSlot <- s
                                                        foundPg <- int ((va - rwBase) / pageBytes64)
                                                    s <- s + 1
                                                struct (foundSlot, foundPg)

                                        let findSoDualSlotByVa (va: int64) : int =
                                            if not runtimeMode then -1
                                            else
                                                let mutable found = -1
                                                let mutable i = 0
                                                while i < maxDualRegions && found < 0 do
                                                    if dualStates.[i] <> dualStateFree && dualStarts.[i] = -2 then
                                                        let dVa = dualDirectVas.[i]
                                                        let dEnd = dVa + int64 dualPageCounts.[i] * pageBytes64
                                                        if va >= dVa && va < dEnd then
                                                            found <- i
                                                    i <- i + 1
                                                found

                                        // Leave slot 1 (the static process window) and the shared
                                        // arena alone. UserProcess checks kernel slots and overlap.
                                        let inHintRange va pages =
                                            runtimeMode && va >= (2L <<< 39) && va <= shmArenaBase - int64 pages * pageBytes64

                                        let lookupPage (va: int64) : PageLookup =
                                            let poolEnd = heapPoolVa + int64 heapArenaPages * pageBytes64
                                            let dualEnd = dualVaBase + int64 dualPages * pageBytes64
                                            if (va >= heapPoolVa && va < poolEnd) || inHintRange va 1 then
                                                if runtimeMode then
                                                    match queryPagePerm sb va with
                                                    | None -> notFoundPage
                                                    | Some p -> { Kind = 6; Perm = permToProt p; EverExec = (p = ExecRead); Slot = 0; PageOff = 0 }
                                                else
                                                    let pg = int ((va - heapPoolVa) / pageBytes64)
                                                    { Kind = 1; Perm = poolPerms.[pg]; EverExec = poolEverExec.[pg]; Slot = pg; PageOff = pg }
                                            elif va >= dualVaBase && va < dualEnd then
                                                let pg = int ((va - dualVaBase) / pageBytes64)
                                                if dualPoolStates.[pg] = dualStateFree then
                                                    notFoundPage
                                                else
                                                    let isSealed = dualPoolStates.[pg] = dualStateSealed
                                                    { Kind = 2; Perm = dualPoolPerms.[pg]; EverExec = isSealed; Slot = pg; PageOff = pg }
                                            else
                                                let struct (rwSlot, rwPg) = findSoRwSlot va
                                                if rwSlot >= 0 then
                                                    let flat = rwSlot * soSlotRwPages + rwPg
                                                    { Kind = 4; Perm = soRwPerms.[flat]; EverExec = soRwEverExec.[flat]; Slot = flat; PageOff = rwPg }
                                                else
                                                    let sd = findSoDualSlotByVa va
                                                    if sd >= 0 then
                                                        let isSealed = dualStates.[sd] = dualStateSealed
                                                        { Kind = 5; Perm = protExecRead; EverExec = isSealed; Slot = sd; PageOff = int ((va - dualDirectVas.[sd]) / pageBytes64) }
                                                    else
                                                        let mutable found = notFoundPage
                                                        let mutable i = 0
                                                        while i < staticCount && found.Kind = 0 do
                                                            let sVa = staticVas.[i]
                                                            let sEnd = sVa + int64 staticPages.[i] * pageBytes64
                                                            if va >= sVa && va < sEnd then
                                                                let pg = int ((va - sVa) / pageBytes64)
                                                                let p =
                                                                    if trackStaticPerPage then staticPagePerms.[staticPermBase.[i] + pg]
                                                                    else staticDefaultPerms.[i]
                                                                let e =
                                                                    if trackStaticPerPage then staticPageExec.[staticPermBase.[i] + pg]
                                                                    else staticEverExec.[i]
                                                                found <- { Kind = 3; Perm = p; EverExec = e; Slot = i; PageOff = pg }
                                                            i <- i + 1
                                                        found

                                        let isWritableUserSpan (va: int64) (byteLen: int64) : bool =
                                            if va <= 0L || byteLen <= 0L || va > maxCanonicalUserEnd - byteLen then
                                                false
                                            else
                                                let firstPage = va &&& (~~~4095L)
                                                let lastPage = (va + byteLen - 1L) &&& (~~~4095L)
                                                let mutable ok = true
                                                let mutable cur = firstPage
                                                while ok && cur <= lastPage do
                                                    let info = lookupPage cur
                                                    if info.Kind = 0 || info.Perm <> protReadWrite then
                                                        ok <- false
                                                    elif info.Kind = 2 && dualPoolStates.[info.Slot] <> dualStateWritable then
                                                        ok <- false
                                                    elif info.Kind = 5 then
                                                        ok <- false
                                                    cur <- cur + pageBytes64
                                                ok

                                        let findRecycledRunLen (startPg: int) : int =
                                            let mutable len = 0
                                            let mutable cur = startPg
                                            while cur < dualPages && dualPoolStates.[cur] = dualStateRecycled do
                                                len <- len + 1
                                                cur <- cur + 1
                                            len

                                        let isInSoArenaRx (va: int64) (pageCount: int) : bool =
                                            if not runtimeMode || pageCount <= 0 || pageCount > soSlotRxPages || (va &&& 4095L) <> 0L then
                                                false
                                            else
                                                let span = int64 pageCount * pageBytes64
                                                let mutable ok = false
                                                let mutable s = 0
                                                while s < soSlotCount && not ok do
                                                    let rxBase = soArenaBase + int64 s * soSlotStride
                                                    let rxEnd = rxBase + soSlotRxBytes
                                                    if va >= rxBase && va <= rxEnd - span then
                                                        ok <- true
                                                    s <- s + 1
                                                ok

                                        let isInMmapArenaLazy (va: int64) (pageCount: int) : bool =
                                            if not runtimeMode || mmapArenaBase <= 0L || pageCount <= 0 || pageCount > maxR2rAllocPages || (va &&& 4095L) <> 0L then
                                                false
                                            else
                                                let span = int64 pageCount * pageBytes64
                                                let arenaEnd = mmapArenaBase + int64 runtimeMmapArenaPages * pageBytes64
                                                let inArena = va >= mmapArenaBase && va <= arenaEnd - span
                                                let hitsShm = shmArenaBase > 0L && va < shmArenaEnd && va + span > shmArenaBase
                                                inArena && not hitsShm

                                        let allocDualChecked (hintVa: int64) (pageCount: int) : Result<struct (int * int64), int64> =
                                            let maxAllowed = if runtimeMode then max (max dualPages soSlotRxPages) maxR2rAllocPages else dualPages
                                            if pageCount <= 0 || pageCount > maxAllowed then
                                                Error errInval
                                            elif hintVa <> 0L && (isInSoArenaRx hintVa pageCount || isInMmapArenaLazy hintVa pageCount) then
                                                let mutable freeSlot = -1
                                                let mutable s = 0
                                                while s < maxDualRegions && freeSlot < 0 do
                                                    if dualStates.[s] = dualStateFree then
                                                        freeSlot <- s
                                                    s <- s + 1
                                                if freeSlot < 0 then
                                                    Error errNoMem
                                                else
                                                    let carveRes =
                                                        if isInMmapArenaLazy hintVa pageCount then
                                                            match freeVirtualRegion sb hintVa pageCount with
                                                            | Ok () -> Ok ()
                                                            | Error InvalidAddress -> Ok ()
                                                            | Error e -> Error (mapUserProcessErr e)
                                                        else Ok ()
                                                    match carveRes with
                                                    | Error err -> Error err
                                                    | Ok () ->
                                                        match allocDualRegion sb hintVa pageCount with
                                                        | Error e -> Error (mapUserProcessErr e)
                                                        | Ok backRid ->
                                                            let logicalRid = nextDualLogicalId
                                                            if nextDualLogicalId < 0x7FFFFFFE then
                                                                nextDualLogicalId <- nextDualLogicalId + 1
                                                            dualIds.[freeSlot] <- logicalRid
                                                            dualStarts.[freeSlot] <- -2
                                                            dualPageCounts.[freeSlot] <- pageCount
                                                            dualStates.[freeSlot] <- dualStateWritable
                                                            dualDirectRids.[freeSlot] <- backRid
                                                            dualDirectVas.[freeSlot] <- hintVa
                                                            dualPagesCommitted <- dualPagesCommitted + pageCount
                                                            dualPagesActive <- dualPagesActive + pageCount
                                                            Ok (struct (logicalRid, hintVa))
                                            elif pageCount > dualPages then
                                                Error errInval
                                            else
                                                let mutable freeSlot = -1
                                                let mutable s = 0
                                                while s < maxDualRegions && freeSlot < 0 do
                                                    if dualStates.[s] = dualStateFree then
                                                        freeSlot <- s
                                                    s <- s + 1
                                                if freeSlot < 0 then
                                                    Error errNoMem
                                                else
                                                    // Choose a contiguous page run inside [0..dualPages-1].
                                                    // Sealed CodeRx and active Writable pages are never touched.
                                                    let mutable chosenStart = -1
                                                    let mutable chosenIsPureRecycled = false
                                                    let mutable chosenRunLen = 0
                                                    if hintVa <> 0L then
                                                        let dualEnd = dualVaBase + int64 dualPages * pageBytes64
                                                        if (hintVa &&& 4095L) <> 0L || hintVa < dualVaBase || hintVa >= dualEnd then
                                                            chosenStart <- -2 // invalid hint
                                                        else
                                                            let hStart = int ((hintVa - dualVaBase) / pageBytes64)
                                                            if hStart + pageCount > dualPages then
                                                                chosenStart <- -2
                                                            else
                                                                let mutable ok = true
                                                                let mutable allRec = true
                                                                let mutable k = 0
                                                                while k < pageCount && ok do
                                                                    let st = dualPoolStates.[hStart + k]
                                                                    if st <> dualStateFree && st <> dualStateRecycled then
                                                                        ok <- false
                                                                    elif st <> dualStateRecycled then
                                                                        allRec <- false
                                                                    k <- k + 1
                                                                if ok then
                                                                    chosenStart <- hStart
                                                                    chosenIsPureRecycled <- allRec
                                                                    if allRec then
                                                                        chosenRunLen <- findRecycledRunLen hStart
                                                                else
                                                                    chosenStart <- -2
                                                    else
                                                        // Pass 1: best-fit over contiguous recycled unsealed runs (supports split & coalesce).
                                                        let mutable bestLen = dualPages + 1
                                                        let mutable p = 0
                                                        while p < dualPages do
                                                            if dualPoolStates.[p] = dualStateRecycled then
                                                                let runLen = findRecycledRunLen p
                                                                if runLen >= pageCount && runLen < bestLen then
                                                                    bestLen <- runLen
                                                                    chosenStart <- p
                                                                    chosenRunLen <- runLen
                                                                    chosenIsPureRecycled <- true
                                                                p <- p + runLen
                                                            else
                                                                p <- p + 1
                                                        // Pass 2: first-fit over contiguous Recycled|Free pages (coalesces recycled tail with fresh headroom).
                                                        if chosenStart < 0 then
                                                            let mutable start = 0
                                                            while start <= dualPages - pageCount && chosenStart < 0 do
                                                                let mutable ok = true
                                                                let mutable k = 0
                                                                while k < pageCount && ok do
                                                                    let st = dualPoolStates.[start + k]
                                                                    if st <> dualStateFree && st <> dualStateRecycled then
                                                                        ok <- false
                                                                    k <- k + 1
                                                                if ok then
                                                                    chosenStart <- start
                                                                    chosenIsPureRecycled <- false
                                                                start <- start + 1
                                                    if chosenStart = -2 then
                                                        Error errInval
                                                    elif chosenStart < 0 then
                                                        Error errNoMem
                                                    else
                                                        // Count pages needing fresh UserProcess backing vs already recycled.
                                                        let mutable freshNeeded = 0
                                                        let mutable recycledUsed = 0
                                                        let mutable firstEpoch = 0
                                                        let mutable sawDistinctEpochs = false
                                                        let mutable c = 0
                                                        while c < pageCount do
                                                            let idx = chosenStart + c
                                                            if dualPoolStates.[idx] = dualStateFree then
                                                                freshNeeded <- freshNeeded + 1
                                                            else
                                                                recycledUsed <- recycledUsed + 1
                                                                let ep = dualPoolFreeEpoch.[idx]
                                                                if ep <> 0 then
                                                                    if firstEpoch = 0 then firstEpoch <- ep
                                                                    elif firstEpoch <> ep then sawDistinctEpochs <- true
                                                            c <- c + 1
                                                        if dualPagesCommitted + freshNeeded > dualPages then
                                                            Error errNoMem
                                                        else
                                                            // Ensure every page has a 1-page DualCodeWx backing region and ExecRead PTE.
                                                            let mutable opErr = 0L
                                                            let mutable k = 0
                                                            while k < pageCount && opErr = 0L do
                                                                let idx = chosenStart + k
                                                                let pVa = dualVaBase + int64 idx * pageBytes64
                                                                if dualPoolStates.[idx] = dualStateFree then
                                                                    match allocDualRegion sb pVa 1 with
                                                                    | Error e -> opErr <- mapUserProcessErr e
                                                                    | Ok backRid ->
                                                                        dualPoolBackingRids.[idx] <- backRid
                                                                        dualPoolStates.[idx] <- dualStateRecycled
                                                                        dualPoolPerms.[idx] <- protExecRead
                                                                        dualPagesCommitted <- dualPagesCommitted + 1
                                                                        dualPagesRecycled <- dualPagesRecycled + 1
                                                                else
                                                                    match protectPages sb pVa 1 ExecRead with
                                                                    | Error e -> opErr <- mapUserProcessErr e
                                                                    | Ok () ->
                                                                        dualPoolPerms.[idx] <- protExecRead
                                                                k <- k + 1
                                                            if opErr <> 0L then
                                                                // Roll back any page transitions performed during this failed call.
                                                                let mutable r = 0
                                                                while r < k do
                                                                    let idx = chosenStart + r
                                                                    let pVa = dualVaBase + int64 idx * pageBytes64
                                                                    if dualPoolStates.[idx] = dualStateRecycled then
                                                                        match protectPages sb pVa 1 NoAccess with
                                                                        | Ok () -> dualPoolPerms.[idx] <- protNoAccess
                                                                        | Error _ -> ()
                                                                    r <- r + 1
                                                                Error opErr
                                                            else
                                                                let logicalRid = nextDualLogicalId
                                                                if nextDualLogicalId < 0x7FFFFFFE then
                                                                    nextDualLogicalId <- nextDualLogicalId + 1
                                                                let mutable m = 0
                                                                while m < pageCount do
                                                                    let idx = chosenStart + m
                                                                    dualPoolStates.[idx] <- dualStateWritable
                                                                    dualPoolPerms.[idx] <- protExecRead
                                                                    dualPoolFreeEpoch.[idx] <- 0
                                                                    m <- m + 1
                                                                dualIds.[freeSlot] <- logicalRid
                                                                dualStarts.[freeSlot] <- chosenStart
                                                                dualPageCounts.[freeSlot] <- pageCount
                                                                dualStates.[freeSlot] <- dualStateWritable
                                                                dualPagesRecycled <- dualPagesRecycled - pageCount
                                                                dualPagesActive <- dualPagesActive + pageCount
                                                                if recycledUsed > 0 then
                                                                    sawDualReused <- true
                                                                if chosenIsPureRecycled && chosenRunLen > pageCount then
                                                                    sawDualSplit <- true
                                                                if sawDistinctEpochs then
                                                                    sawDualCoalesced <- true
                                                                Ok (struct (logicalRid, dualVaBase + int64 chosenStart * pageBytes64))

                                        let allocSoRwAt (hintVa: int64) (pageCount: int) (perm: PagePerm) : int64 =
                                            if not runtimeMode || perm = ExecRead || pageCount <= 0 || pageCount > soSlotRwPages || (hintVa &&& 4095L) <> 0L then
                                                errInval
                                            else
                                                let struct (rwSlot, rwPg) = findSoRwSlot hintVa
                                                if rwSlot < 0 || rwPg + pageCount > soSlotRwPages then
                                                    errInval
                                                else
                                                    let baseFlat = rwSlot * soSlotRwPages + rwPg
                                                    let mutable ok = true
                                                    let mutable k = 0
                                                    while k < pageCount && ok do
                                                        if soRwUsed.[baseFlat + k] || (perm = ReadWrite && soRwEverExec.[baseFlat + k]) then
                                                            ok <- false
                                                        k <- k + 1
                                                    if not ok then
                                                        errNoMem
                                                    else
                                                        match protectPages sb hintVa pageCount perm with
                                                        | Error e -> mapUserProcessErr e
                                                        | Ok () ->
                                                            let pVal = permToProt perm
                                                            let mutable j = 0
                                                            while j < pageCount do
                                                                soRwUsed.[baseFlat + j] <- true
                                                                soRwPerms.[baseFlat + j] <- pVal
                                                                j <- j + 1
                                                            poolPagesUsed <- poolPagesUsed + pageCount
                                                            hintVa

                                        let findVmaHole (pageCount: int) : int64 =
                                            if mmapArenaBase <= 0L then -1L
                                            else
                                                let needBytes = int64 pageCount * pageBytes64
                                                let arenaEnd = mmapArenaBase + int64 runtimeMmapArenaPages * pageBytes64
                                                let mutable cursor = mmapArenaBase
                                                let mutable found = -1L
                                                let mutable i = 0
                                                while i < vmaAllocs.Count && found < 0L do
                                                    let struct (vVa, vPages) = vmaAllocs.[i]
                                                    if cursor + needBytes <= vVa then
                                                        found <- cursor
                                                    else
                                                        let vEnd = vVa + int64 vPages * pageBytes64
                                                        if vEnd > cursor then cursor <- vEnd
                                                    i <- i + 1
                                                if found < 0L && cursor + needBytes <= arenaEnd then
                                                    found <- cursor
                                                found

                                        let insertVmaSorted (va: int64) (pageCount: int) : unit =
                                            let mutable idx = 0
                                            while idx < vmaAllocs.Count && (let struct (v, _) = vmaAllocs.[idx] in v < va) do
                                                idx <- idx + 1
                                            vmaAllocs.Insert (idx, struct (va, pageCount))

                                        let removeVmaRange (va: int64) (pageCount: int) : unit =
                                            let rEnd = va + int64 pageCount * pageBytes64
                                            let mutable i = vmaAllocs.Count - 1
                                            while i >= 0 do
                                                let struct (vVa, vPages) = vmaAllocs.[i]
                                                let vEnd = vVa + int64 vPages * pageBytes64
                                                let ovS = max va vVa
                                                let ovE = min rEnd vEnd
                                                if ovS < ovE then
                                                    let hasL = ovS > vVa
                                                    let hasR = ovE < vEnd
                                                    if not hasL && not hasR then
                                                        vmaAllocs.RemoveAt i
                                                    elif hasL && hasR then
                                                        let lPages = int ((ovS - vVa) / pageBytes64)
                                                        let rPages = int ((vEnd - ovE) / pageBytes64)
                                                        vmaAllocs.[i] <- struct (vVa, lPages)
                                                        vmaAllocs.Insert (i + 1, struct (ovE, rPages))
                                                    elif hasL then
                                                        let lPages = int ((ovS - vVa) / pageBytes64)
                                                        vmaAllocs.[i] <- struct (vVa, lPages)
                                                    else
                                                        let rPages = int ((vEnd - ovE) / pageBytes64)
                                                        vmaAllocs.[i] <- struct (ovE, rPages)
                                                i <- i - 1

                                        let allocLazy va pageCount perm =
                                            match allocVirtualRegion sb va pageCount perm with
                                            | Error e -> mapUserProcessErr e
                                            | Ok _ ->
                                                insertVmaSorted va pageCount
                                                poolPagesUsed <- poolPagesUsed + pageCount
                                                va

                                        let allocHeap (pageCount: int) (perm: PagePerm) : int64 =
                                            if pageCount <= 0 || pageCount > heapArenaPages then
                                                errInval
                                            elif perm = ExecRead then
                                                match allocDualChecked 0L pageCount with
                                                | Ok (struct (_, va)) -> va
                                                | Error err -> err
                                            elif runtimeMode then
                                                let va = findVmaHole pageCount
                                                if va < 0L then errNoMem else allocLazy va pageCount perm
                                            else
                                                let mutable found = -1
                                                let mutable start = 0
                                                while start <= heapPages - pageCount && found < 0 do
                                                    let mutable freeRun = true
                                                    let mutable off = 0
                                                    while off < pageCount && freeRun do
                                                        let idx = start + off
                                                        if poolUsed.[idx] || (perm = ReadWrite && poolEverExec.[idx]) then
                                                            freeRun <- false
                                                        off <- off + 1
                                                    if freeRun then found <- start
                                                    start <- start + 1
                                                if found < 0 then
                                                    errNoMem
                                                else
                                                    let va = heapPoolVa + int64 found * pageBytes64
                                                    match protectPages sb va pageCount perm with
                                                    | Error e -> mapUserProcessErr e
                                                    | Ok () ->
                                                        let pVal = permToProt perm
                                                        let mutable k = 0
                                                        while k < pageCount do
                                                            poolUsed.[found + k] <- true
                                                            poolPerms.[found + k] <- pVal
                                                            k <- k + 1
                                                        poolPagesUsed <- poolPagesUsed + pageCount
                                                        va

                                        let freeHeap (userVa: int64) (pageCount: int) : int64 =
                                            if pageCount <= 0 || (userVa &&& 4095L) <> 0L then
                                                errInval
                                            else
                                                let poolEnd = heapPoolVa + int64 heapArenaPages * pageBytes64
                                                if (userVa >= shmArenaBase && userVa < shmArenaEnd) || overlapsShm userVa (userVa + pageBytes64) then
                                                    match unmapSharedRegion sb userVa with
                                                    | Ok () ->
                                                        removeShmMapping userVa
                                                        0L
                                                    | Error e -> mapUserProcessErr e
                                                elif (userVa >= heapPoolVa && userVa < poolEnd) || inHintRange userVa pageCount then
                                                    if runtimeMode then
                                                        if int64 pageCount > (poolEnd - userVa) / pageBytes64 then
                                                            errInval
                                                        else
                                                            match freeVirtualRegion sb userVa pageCount with
                                                            | Error e -> mapUserProcessErr e
                                                            | Ok () ->
                                                                removeVmaRange userVa pageCount
                                                                poolPagesUsed <- poolPagesUsed - pageCount
                                                                0L
                                                    else
                                                        let start = int ((userVa - heapPoolVa) / pageBytes64)
                                                        if start < 0 || start + pageCount > heapPages then
                                                            errInval
                                                        else
                                                            let mutable errCode = 0L
                                                            let mutable k = 0
                                                            while k < pageCount && errCode = 0L do
                                                                if not poolUsed.[start + k] then
                                                                    errCode <- errInval
                                                                elif poolEverExec.[start + k] then
                                                                    errCode <- errAcces
                                                                k <- k + 1
                                                            if errCode <> 0L then
                                                                errCode
                                                            else
                                                                // Scrub contents before releasing anonymous heap pages back to NoAccess.
                                                                let mutable scrubErr = 0L
                                                                let mutable s = 0
                                                                while s < pageCount && scrubErr = 0L do
                                                                    let pVa = userVa + int64 s * pageBytes64
                                                                    let needTmpRw = poolPerms.[start + s] <> protReadWrite
                                                                    let prepOk =
                                                                        if needTmpRw then
                                                                            match protectPages sb pVa 1 ReadWrite with
                                                                            | Ok () -> true
                                                                            | Error e ->
                                                                                scrubErr <- mapUserProcessErr e
                                                                                false
                                                                        else true
                                                                    if prepOk then
                                                                        match writeGuest sb pVa zeroPageBuf 0 4096 with
                                                                        | Ok () -> ()
                                                                        | Error e -> scrubErr <- mapUserProcessErr e
                                                                    s <- s + 1
                                                                if scrubErr <> 0L then
                                                                    scrubErr
                                                                else
                                                                    match protectPages sb userVa pageCount NoAccess with
                                                                    | Error e -> mapUserProcessErr e
                                                                    | Ok () ->
                                                                        let mutable j = 0
                                                                        while j < pageCount do
                                                                            poolUsed.[start + j] <- false
                                                                            poolPerms.[start + j] <- protNoAccess
                                                                            j <- j + 1
                                                                        poolPagesUsed <- poolPagesUsed - pageCount
                                                                        0L
                                                else
                                                    let struct (rwSlot, rwPg) = findSoRwSlot userVa
                                                    if rwSlot >= 0 then
                                                        if rwPg + pageCount > soSlotRwPages then
                                                            errInval
                                                        else
                                                            let baseFlat = rwSlot * soSlotRwPages + rwPg
                                                            let mutable errCode = 0L
                                                            let mutable k = 0
                                                            while k < pageCount && errCode = 0L do
                                                                if not soRwUsed.[baseFlat + k] then
                                                                    errCode <- errInval
                                                                elif soRwEverExec.[baseFlat + k] then
                                                                    errCode <- errAcces
                                                                k <- k + 1
                                                            if errCode <> 0L then
                                                                errCode
                                                            else
                                                                let mutable scrubErr = 0L
                                                                let mutable s = 0
                                                                while s < pageCount && scrubErr = 0L do
                                                                    let pVa = userVa + int64 s * pageBytes64
                                                                    let needTmpRw = soRwPerms.[baseFlat + s] <> protReadWrite
                                                                    let prepOk =
                                                                        if needTmpRw then
                                                                            match protectPages sb pVa 1 ReadWrite with
                                                                            | Ok () -> true
                                                                            | Error e ->
                                                                                scrubErr <- mapUserProcessErr e
                                                                                false
                                                                        else true
                                                                    if prepOk then
                                                                        match writeGuest sb pVa zeroPageBuf 0 4096 with
                                                                        | Ok () -> ()
                                                                        | Error e -> scrubErr <- mapUserProcessErr e
                                                                    s <- s + 1
                                                                if scrubErr <> 0L then
                                                                    scrubErr
                                                                else
                                                                    match protectPages sb userVa pageCount NoAccess with
                                                                    | Error e -> mapUserProcessErr e
                                                                    | Ok () ->
                                                                        let mutable j = 0
                                                                        while j < pageCount do
                                                                            soRwUsed.[baseFlat + j] <- false
                                                                            soRwPerms.[baseFlat + j] <- protNoAccess
                                                                            j <- j + 1
                                                                        poolPagesUsed <- poolPagesUsed - pageCount
                                                                        0L
                                                    else
                                                        let dualEnd = dualVaBase + int64 dualPages * pageBytes64
                                                        if isSoRxAreaVa userVa pageCount && (lookupPage userVa).Kind = 0 then
                                                            match freeVirtualRegion sb userVa pageCount with
                                                            | Error e -> mapUserProcessErr e
                                                            | Ok () -> 0L
                                                        elif userVa < dualVaBase || userVa >= dualEnd then
                                                            errInval
                                                        else
                                                            let startPg = int ((userVa - dualVaBase) / pageBytes64)
                                                            if startPg < 0 || startPg + pageCount > dualPages then
                                                                errInval
                                                            elif dualPoolStates.[startPg] = dualStateSealed then
                                                                errAcces
                                                            else
                                                                let dSlot = findDualSlotByStartPage startPg
                                                                if dSlot < 0 then
                                                                    errInval
                                                                elif dualStates.[dSlot] = dualStateSealed then
                                                                    errAcces
                                                                elif dualStates.[dSlot] <> dualStateWritable then
                                                                    errInval
                                                                elif dualPageCounts.[dSlot] <> pageCount then
                                                                    errInval
                                                                else
                                                                    // Scrub every 1-page kernel RW alias before recycling unsealed DualCodeWx pages.
                                                                    let mutable scrubErr = 0L
                                                                    let mutable p = 0
                                                                    while p < pageCount && scrubErr = 0L do
                                                                        let backRid = dualPoolBackingRids.[startPg + p]
                                                                        match writeDualCode sb backRid 0 zeroPageBuf with
                                                                        | Ok () -> ()
                                                                        | Error e -> scrubErr <- mapUserProcessErr e
                                                                        p <- p + 1
                                                                    if scrubErr <> 0L then
                                                                        scrubErr
                                                                    else
                                                                        match protectPages sb userVa pageCount NoAccess with
                                                                        | Error e -> mapUserProcessErr e
                                                                        | Ok () ->
                                                                            dualFreeEpoch <- dualFreeEpoch + 1
                                                                            let ep = dualFreeEpoch
                                                                            let mutable pg = 0
                                                                            while pg < pageCount do
                                                                                let idx = startPg + pg
                                                                                dualPoolStates.[idx] <- dualStateRecycled
                                                                                dualPoolPerms.[idx] <- protNoAccess
                                                                                dualPoolFreeEpoch.[idx] <- ep
                                                                                pg <- pg + 1
                                                                            // Release logical slot so adjacent freed pages coalesce naturally.
                                                                            dualIds.[dSlot] <- -1
                                                                            dualStarts.[dSlot] <- -1
                                                                            dualPageCounts.[dSlot] <- 0
                                                                            dualStates.[dSlot] <- dualStateFree
                                                                            dualPagesActive <- dualPagesActive - pageCount
                                                                            dualPagesRecycled <- dualPagesRecycled + pageCount
                                                                            0L

                                        let makeHandler (th: UserThread) : SyscallHandler =
                                            fun rax rdi rsi rdx r10 r8 r9 ->
                                                lastSyscall <- rax
                                                markSeen rax
                                                if rax = sysAllocPages then
                                                    match protToPerm rdx with
                                                    | None -> errInval
                                                    | Some perm ->
                                                        if rsi <= 0L || rsi > int64 heapArenaPages then errInval
                                                        elif runtimeMode && rdi <> 0L then
                                                            let struct (rwSlot, _) = findSoRwSlot rdi
                                                            if rwSlot >= 0 then allocSoRwAt rdi (int rsi) perm
                                                            elif inHintRange rdi (int rsi) then allocLazy rdi (int rsi) perm
                                                            elif isSoRxAreaVa rdi (int rsi) && perm <> ExecRead then
                                                                match allocVirtualRegion sb rdi (int rsi) perm with
                                                                | Error e -> mapUserProcessErr e
                                                                | Ok _ -> rdi
                                                            else allocHeap (int rsi) perm
                                                        else allocHeap (int rsi) perm
                                                elif rax = sysFreePages then
                                                    if rsi <= 0L || rsi > int64 (max heapArenaPages dualPages) then errInval
                                                    else freeHeap rdi (int rsi)
                                                elif rax = sysProtectPages then
                                                    match protToPerm rdx with
                                                    | None -> errInval
                                                    | Some perm ->
                                                        let maxProtPages = int64 (heapArenaPages + dualPages)
                                                        if rsi <= 0L || rsi > maxProtPages || (rdi &&& 4095L) <> 0L then
                                                            errInval
                                                        elif r10 <> 0L && (((r10 &&& 3L) <> 0L) || not (isWritableUserSpan r10 4L)) then
                                                            if r10 <> 0L && (r10 &&& 3L) <> 0L then errInval else errAcces
                                                        else
                                                            let pageCount = int rsi
                                                            let rangeEnd = rdi + int64 pageCount * pageBytes64
                                                            let isSoRoLazy =
                                                                isSoRxAreaVa rdi pageCount && (lookupPage rdi).Kind = 0
                                                            let isShmArenaRange =
                                                                (shmArenaBase > 0L && rdi < shmArenaEnd && rangeEnd > shmArenaBase) || overlapsShm rdi rangeEnd
                                                            let isLazyArenaRange =
                                                                runtimeMode && mmapArenaBase > 0L && (rdi >= mmapArenaBase || inHintRange rdi pageCount) && rangeEnd <= mmapArenaBase + int64 runtimeMmapArenaPages * pageBytes64 && not isShmArenaRange
                                                            let mutable valErr = 0L
                                                            let mutable oldProt = protNoAccess
                                                            let isSealedDirectDual =
                                                                let sd = findSoDualSlotByVa rdi
                                                                sd >= 0 && dualStates.[sd] = dualStateSealed && rangeEnd <= dualDirectVas.[sd] + int64 dualPageCounts.[sd] * pageBytes64
                                                            if isShmArenaRange then
                                                                // Enforce Shm/1 rights and seal immutability (while allowing
                                                                // AllowDualExec regions such as CoreCLR memfd to switch
                                                                // between NoAccess / ReadOnly / ReadWrite / ExecRead).
                                                                if not (checkShmProtect rdi rangeEnd perm) then
                                                                    valErr <- errAcces
                                                                else
                                                                    match queryPagePerm sb rdi with
                                                                    | None -> valErr <- errInval
                                                                    | Some p0 -> oldProt <- permToProt p0
                                                            elif isLazyArenaRange || isSoRoLazy then
                                                                match queryPagePerm sb rdi with
                                                                | None -> valErr <- errInval
                                                                | Some p0 -> oldProt <- permToProt p0
                                                                if valErr = 0L && (isLazyArenaRange || isSoRoLazy) && perm = ExecRead && not isSealedDirectDual then
                                                                    valErr <- errAcces
                                                                elif valErr = 0L && isSealedDirectDual && perm = ReadWrite then
                                                                    valErr <- errAcces
                                                            else
                                                                let mutable p = 0
                                                                while p < pageCount && valErr = 0L do
                                                                    let pVa = rdi + int64 p * pageBytes64
                                                                    let info = lookupPage pVa
                                                                    if info.Kind = 0 then
                                                                        valErr <- errInval
                                                                    elif info.Kind = 2 && dualPoolStates.[info.Slot] = dualStateRecycled then
                                                                        valErr <- errAcces
                                                                    elif perm = ReadWrite && (info.Kind = 2 || info.Kind = 5 || info.EverExec) then
                                                                        valErr <- errAcces
                                                                    else
                                                                        if p = 0 then oldProt <- info.Perm
                                                                    p <- p + 1
                                                            if valErr <> 0L then
                                                                valErr
                                                            else
                                                                let outOverlaps =
                                                                    r10 <> 0L && r10 < rangeEnd && (r10 + 4L) > rdi
                                                                let oldBuf = Array.zeroCreate<byte> 4
                                                                putU32LE oldBuf 0 oldProt
                                                                let preWriteErr =
                                                                    if outOverlaps && perm <> ReadWrite then
                                                                        match writeGuest sb r10 oldBuf 0 4 with
                                                                        | Ok () -> 0L
                                                                        | Error e -> mapUserProcessErr e
                                                                    else 0L
                                                                if preWriteErr <> 0L then
                                                                    preWriteErr
                                                                else
                                                                    match protectPages sb rdi pageCount perm with
                                                                    | Error e -> mapUserProcessErr e
                                                                    | Ok () ->
                                                                        let postWriteErr =
                                                                            if r10 <> 0L && not (outOverlaps && perm <> ReadWrite) then
                                                                                match writeGuest sb r10 oldBuf 0 4 with
                                                                                | Ok () -> 0L
                                                                                | Error e -> mapUserProcessErr e
                                                                            else 0L
                                                                        if postWriteErr <> 0L then
                                                                            postWriteErr
                                                                        else
                                                                            if not isLazyArenaRange && not isShmArenaRange && not isSoRoLazy then
                                                                                let newProt = permToProt perm
                                                                                let mutable u = 0
                                                                                while u < pageCount do
                                                                                    let uVa = rdi + int64 u * pageBytes64
                                                                                    let uInfo = lookupPage uVa
                                                                                    if uInfo.Kind = 1 then
                                                                                        poolPerms.[uInfo.Slot] <- newProt
                                                                                        if perm = ExecRead then
                                                                                            poolEverExec.[uInfo.Slot] <- true
                                                                                    elif uInfo.Kind = 2 then
                                                                                        dualPoolPerms.[uInfo.Slot] <- newProt
                                                                                    elif uInfo.Kind = 4 then
                                                                                        soRwPerms.[uInfo.Slot] <- newProt
                                                                                        if perm = ExecRead then
                                                                                            soRwEverExec.[uInfo.Slot] <- true
                                                                                    elif uInfo.Kind = 3 && trackStaticPerPage then
                                                                                        let idx = staticPermBase.[uInfo.Slot] + uInfo.PageOff
                                                                                        staticPagePerms.[idx] <- newProt
                                                                                        if perm = ExecRead then
                                                                                            staticPageExec.[idx] <- true
                                                                                    u <- u + 1
                                                                            if r10 <> 0L then
                                                                                sawOldProtReturned <- true
                                                                            if sb.InFaultUpcall then
                                                                                sawFaultUpcall <- true
                                                                                if oldProt = protReadOnly && perm = ReadWrite then
                                                                                    sawWriteWatchUpcall <- true
                                                                                    putS "[PAL-PROBE] #PF write-watch upcall restored RW page\n"
                                                                                else
                                                                                    putS "[PAL-PROBE] #PF fault upcall restored guard page\n"
                                                                            0L
                                                elif rax = sysSpawnThread then
                                                    match spawnThread sb rdi rsi rdx with
                                                    | Error e -> mapUserProcessErr e
                                                    | Ok childTh ->
                                                        threads.Add childTh
                                                        ioGenerations.Add -1L
                                                        threadFutexDeadlines.Add 0L
                                                        chanWaitHandles.Add 0L
                                                        chanWaitMasks.Add 0
                                                        int64 childTh.Id
                                                elif rax = sysExitThread then
                                                    if sb.InFaultUpcall then
                                                        sawFaultUpcall <- true
                                                        completeFaultUpcall sb
                                                    exitThread th rdi
                                                    0L
                                                elif rax = sysFutexWaitIo && rdi = 0L then netGeneration ()
                                                elif rax = sysFutexWaitIo && (r10 < 0L || netEpOpt.IsNone) then errAcces
                                                elif rax = sysFutexWait || rax = sysFutexWaitIo then
                                                    if not th.InSignalFrame && (th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask) <> 0L then
                                                        errIntr
                                                    else
                                                        let expected = int32 (rsi &&& 0xFFFFFFFFL)
                                                        match futexWait sb th rdi expected with
                                                        | Ok true ->
                                                            let idx = findThreadIndex th
                                                            if idx >= 0 then
                                                                ioGenerations.[idx] <- if rax = sysFutexWaitIo then r10 else -1L
                                                                chanWaitHandles.[idx] <- 0L
                                                                if rdx <> 0L then
                                                                    let tmoUs = int64 ((uint64 rdx - 1UL) / 1000UL + 1UL)
                                                                    threadFutexDeadlines.[idx] <- int64 (nowUs ()) + tmoUs
                                                                else
                                                                    threadFutexDeadlines.[idx] <- 0L
                                                            0L
                                                        | Ok false -> errAgain
                                                        | Error e -> mapUserProcessErr e
                                                elif rax = sysChanCreate then
                                                    if rsi = 0L || rdx = 0L then errInval
                                                    elif rdi < 0L || rdi > int64 OsChan.MaxRingBytes then errInval
                                                    else
                                                        let ringBytes = if rdi = 0L then OsChan.DefaultRingBytes else int rdi
                                                        let struct (ha, hb) = OsChan.createHandlePair chanOwnerId OsChan.EndRing3 OsChan.EndRing3 ringBytes
                                                        let ba = Array.zeroCreate<byte> 8
                                                        putI64LE ba 0 (ha + dynChanHandleBase)
                                                        match writeGuest sb rsi ba 0 8 with
                                                        | Error e ->
                                                            OsChan.closeHandle chanOwnerId ha |> ignore
                                                            OsChan.closeHandle chanOwnerId hb |> ignore
                                                            mapUserProcessErr e
                                                        | Ok () ->
                                                            let bb = Array.zeroCreate<byte> 8
                                                            putI64LE bb 0 (hb + dynChanHandleBase)
                                                            match writeGuest sb rdx bb 0 8 with
                                                            | Error e ->
                                                                OsChan.closeHandle chanOwnerId ha |> ignore
                                                                OsChan.closeHandle chanOwnerId hb |> ignore
                                                                mapUserProcessErr e
                                                            | Ok () -> 0L
                                                elif rax = sysChanSend then
                                                    match lookupGuestChan rdi with
                                                    | None -> errNoEnt
                                                    | Some ch ->
                                                        if r10 < 0L || r10 > int64 OsChan.DefaultMaxMessageBytes then errInval
                                                        elif r10 > 0L && rdx = 0L then errInval
                                                        else
                                                            let len = int r10
                                                            let buf = if len > 0 then Array.zeroCreate<byte> len else [||]
                                                            let readRes =
                                                                if len > 0 then readGuest sb rdx buf 0 len
                                                                else Ok ()
                                                            match readRes with
                                                            | Error e -> mapUserProcessErr e
                                                            | Ok () ->
                                                              let room = guestSendRoom rdi ch len false
                                                              if room <> 0L then room
                                                              else
                                                                match OsChan.sendFramed ch (uint32 (rsi &&& 0xFFFFFFFFL)) buf with
                                                                | Ok n ->
                                                                    if rdi = palChanCapDefault then dispatchPalChan ()
                                                                    int64 n
                                                                | Error _ -> errPerm
                                                elif rax = sysChanRecv then
                                                    match lookupGuestChan rdi with
                                                    | None -> errNoEnt
                                                    | Some ch ->
                                                        if r10 < 0L then errInval
                                                        elif r10 > 0L && rdx = 0L then errInval
                                                        else
                                                            match OsChan.tryPeekFramedLen ch with
                                                            | Error _ -> errPerm
                                                            | Ok None -> errAgain
                                                            | Ok (Some (_, msgLen)) ->
                                                                if int64 msgLen > r10 then errNoMem
                                                                else
                                                                    match OsChan.tryRecvFramed ch with
                                                                    | Error _ -> errPerm
                                                                    | Ok None -> errAgain
                                                                    | Ok (Some (tag, payload)) ->
                                                                        let mutable rc = 0L
                                                                        if rsi <> 0L then
                                                                            let tb = Array.zeroCreate<byte> 4
                                                                            putU32LE tb 0 (int64 tag)
                                                                            match writeGuest sb rsi tb 0 4 with
                                                                            | Error e -> rc <- mapUserProcessErr e
                                                                            | Ok () -> ()
                                                                        if rc = 0L && payload.Length > 0 then
                                                                            match writeGuest sb rdx payload 0 payload.Length with
                                                                            | Error e -> rc <- mapUserProcessErr e
                                                                            | Ok () -> ()
                                                                        if rc = 0L then int64 payload.Length else rc
                                                elif rax = sysChanPoll then
                                                    match lookupGuestChan rdi with
                                                    | None -> errNoEnt
                                                    | Some ch ->
                                                        let evMask = if rsi = 0L then 0xF else int (rsi &&& 0xFL)
                                                        let ready = OsChan.poll ch &&& evMask
                                                        if ready <> 0 || rdx = 0L then
                                                            int64 ready
                                                        elif not th.InSignalFrame && (th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask) <> 0L then
                                                            errIntr
                                                        else
                                                            // Bit 4 opts into a simultaneous futex wait. Do not
                                                            // inspect r10 for legacy three-argument CHAN_POLL.
                                                            let park =
                                                                if (rsi &&& 0x10L) <> 0L then futexWait sb th r10 0
                                                                else
                                                                    th.State <- ThreadState.BlockedOnFutex chanWaitSentinelVa
                                                                    Ok true
                                                            match park with
                                                            | Error e -> mapUserProcessErr e
                                                            | Ok false -> 0L // pending wake already posted
                                                            | Ok true ->
                                                                let idx = findThreadIndex th
                                                                let tmoUs = int64 ((uint64 rdx - 1UL) / 1000UL + 1UL)
                                                                ioGenerations.[idx] <- -1L
                                                                chanWaitHandles.[idx] <- rdi
                                                                chanWaitMasks.[idx] <- evMask
                                                                threadFutexDeadlines.[idx] <- if rdx = -1L then 0L else int64 (nowUs ()) + tmoUs
                                                                0L
                                                elif rax = sysShmCreate then
                                                    // RBT_SYS_SHM_CREATE (0x1035): rdi=pages, rsi=rightsMask (0 -> Read|Write|Seal; optional bit 16 = RightDualExec) -> shmHandle
                                                    let allowedMask = int64 (Shm.RightMaskAll ||| Shm.RightDualExec)
                                                    if rdi <= 0L || rdi > int64 maxShmPages then errInval
                                                    elif (rsi &&& ~~~allowedMask) <> 0L then errInval
                                                    else
                                                        let allowDualExec = (rsi &&& int64 Shm.RightDualExec) <> 0L
                                                        let baseMask = int (rsi &&& int64 Shm.RightMaskAll)
                                                        let rightsRes =
                                                            if baseMask = 0 then Shm.Ok Shm.fullRights
                                                            else Shm.rightsOfMask baseMask
                                                        match rightsRes with
                                                        | Shm.Err e -> mapShmErr e
                                                        | Shm.Ok rights ->
                                                            match Shm.createWithDualExec root (int rdi) rights allowDualExec with
                                                            | Shm.Err e -> mapShmErr e
                                                            | Shm.Ok cap -> Shm.registerHandle chanOwnerId cap
                                                elif rax = sysShmMap then
                                                    // RBT_SYS_SHM_MAP (0x1036): rdi=shmHandle, rsi=offsetPages, rdx=mapPages, r10=perm [, r8=hintVa] -> userVa
                                                    if rsi < 0L || rdx <= 0L || rdx > int64 maxShmPages then errInval
                                                    else
                                                        match Shm.lookupHandle chanOwnerId rdi, protToPerm r10 with
                                                        | None, _ -> errNoEnt
                                                        | _, None -> errAcces
                                                        // Check the full register before int truncates it, and before
                                                        // the arena cursor moves.
                                                        | Some cap, _ when rsi > int64 (Shm.pageCount cap) - rdx -> errInval
                                                        | Some cap, Some perm ->
                                                            let targetVa =
                                                                if r8 <> 0L then r8
                                                                else
                                                                    let needed = rdx * pageBytes64
                                                                    if shmNextVa + needed <= shmArenaEnd then
                                                                        let v = shmNextVa
                                                                        shmNextVa <- shmNextVa + needed
                                                                        v
                                                                    else 0L
                                                            if targetVa = 0L || (targetVa &&& 4095L) <> 0L then errNoMem
                                                            elif overlapsRing targetVa rdx then errInval
                                                            else
                                                                match Shm.mapInto cap sb targetVa (int rsi) (int rdx) perm with
                                                                | Shm.Ok _ ->
                                                                    shmMappings.Add (struct (targetVa, int rdx, cap.Core, cap.Rights))
                                                                    targetVa
                                                                | Shm.Err e -> mapShmErr e
                                                elif rax = sysShmUnmap then
                                                    // RBT_SYS_SHM_UNMAP (0x1037): rdi=userVa -> 0L or error
                                                    if rdi = 0L || (rdi &&& 4095L) <> 0L then errInval
                                                    else
                                                        match unmapSharedRegion sb rdi with
                                                        | Ok () ->
                                                            removeShmMapping rdi
                                                            0L
                                                        | Error e -> mapUserProcessErr e
                                                elif rax = sysShmClose then
                                                    // RBT_SYS_SHM_CLOSE (0x1038): rdi=shmHandle -> 0L or errNoEnt
                                                    if Shm.closeHandle chanOwnerId rdi then 0L
                                                    else errNoEnt
                                                elif rax = sysChanSendCap then
                                                    // RBT_SYS_CHAN_SEND_CAP (0x1039): rdi=chan, rsi=tag, rdx=ptr, r10=len, r8=shmHandle(0=none), r9=flags(1=move) -> bytesSent
                                                    match lookupGuestChan rdi with
                                                    | None -> errNoEnt
                                                    | Some ch ->
                                                        if r10 < 0L || r10 > int64 OsChan.DefaultMaxMessageBytes then errInval
                                                        elif r10 > 0L && rdx = 0L then errInval
                                                        elif (r9 &&& ~~~shmSendFlagMove) <> 0L then errInval
                                                        else
                                                            let len = int r10
                                                            let buf = if len > 0 then Array.zeroCreate<byte> len else [||]
                                                            let readRes =
                                                                if len > 0 then readGuest sb rdx buf 0 len
                                                                else Ok ()
                                                            match readRes with
                                                            | Error e -> mapUserProcessErr e
                                                            | Ok () ->
                                                                let tag = uint32 (rsi &&& 0xFFFFFFFFL)
                                                                // Checked before the seal and the move, so a refused send
                                                                // leaves the caller's handle as it was.
                                                                let room = guestSendRoom rdi ch len (r8 <> 0L)
                                                                if room <> 0L then room
                                                                elif r8 = 0L then
                                                                    match OsChan.sendFramed ch tag buf with
                                                                    | Ok n ->
                                                                        if rdi = palChanCapDefault then dispatchPalChan ()
                                                                        int64 n
                                                                    | Error _ -> errPerm
                                                                else
                                                                    match Shm.lookupHandle chanOwnerId r8 with
                                                                    | None -> errNoEnt
                                                                    | Some cap ->
                                                                        // A ring worker's grant is final: moved, sealed and read-only, so
                                                                        // its sender cannot change a frame it has already announced. Seal
                                                                        // refuses while any writable mapping remains.
                                                                        let grant =
                                                                            if not useRingLink || rdi <> chanCapDefault then Shm.clone cap
                                                                            elif (r9 &&& shmSendFlagMove) = 0L then Shm.Err Shm.InvalidArg
                                                                            else
                                                                                match Shm.seal cap with
                                                                                | Shm.Err e -> Shm.Err e
                                                                                | Shm.Ok () -> Shm.attenuateReadOnly cap
                                                                        match grant with
                                                                        | Shm.Err e -> mapShmErr e
                                                                        | Shm.Ok dup ->
                                                                            match OsChan.sendFramedWithCap ch tag buf (OsChan.ShmCap dup) with
                                                                            | Ok n ->
                                                                                if (r9 &&& shmSendFlagMove) <> 0L then
                                                                                    Shm.closeHandle chanOwnerId r8 |> ignore
                                                                                if rdi = palChanCapDefault then dispatchPalChan ()
                                                                                int64 n
                                                                            | Error _ ->
                                                                                Shm.release dup
                                                                                errPerm
                                                elif rax = sysChanRecvCap then
                                                    // RBT_SYS_CHAN_RECV_CAP (0x103A): rdi=chan, rsi=outTagPtr, rdx=bufPtr, r10=bufCap, r8=outShmHandlePtr -> bytesRead
                                                    match lookupGuestChan rdi with
                                                    | None -> errNoEnt
                                                    | Some ch ->
                                                        if r10 < 0L then errInval
                                                        elif r10 > 0L && rdx = 0L then errInval
                                                        else
                                                            match OsChan.tryPeekFramedLen ch with
                                                            | Error _ -> errPerm
                                                            | Ok None -> errAgain
                                                            | Ok (Some (_, msgLen)) ->
                                                                if int64 msgLen > r10 then errNoMem
                                                                else
                                                                    match OsChan.tryRecvFramedWithCap ch with
                                                                    | Error _ -> errPerm
                                                                    | Ok None -> errAgain
                                                                    | Ok (Some (tag, payload, cap)) ->
                                                                        let mutable rc = 0L
                                                                        if rsi <> 0L then
                                                                            let tb = Array.zeroCreate<byte> 4
                                                                            putU32LE tb 0 (int64 tag)
                                                                            match writeGuest sb rsi tb 0 4 with
                                                                            | Error e -> rc <- mapUserProcessErr e
                                                                            | Ok () -> ()
                                                                        if rc = 0L && payload.Length > 0 then
                                                                            match writeGuest sb rdx payload 0 payload.Length with
                                                                            | Error e -> rc <- mapUserProcessErr e
                                                                            | Ok () -> ()
                                                                        if rc = 0L then
                                                                            match cap with
                                                                            | OsChan.ShmCap sc ->
                                                                                if r8 <> 0L then
                                                                                    let nh = Shm.registerHandle chanOwnerId sc
                                                                                    let hb = Array.zeroCreate<byte> 8
                                                                                    putI64LE hb 0 nh
                                                                                    match writeGuest sb r8 hb 0 8 with
                                                                                    | Error e ->
                                                                                        Shm.closeHandle chanOwnerId nh |> ignore
                                                                                        rc <- mapUserProcessErr e
                                                                                    | Ok () -> ()
                                                                                else
                                                                                    Shm.release sc
                                                                            | otherCap ->
                                                                                match otherCap with
                                                                                | OsChan.FrozenBufCap fb when fb <> noFrozenBuf -> bufFrozenRelease fb
                                                                                | _ -> ()
                                                                                if r8 <> 0L then
                                                                                    let hb = Array.zeroCreate<byte> 8
                                                                                    putI64LE hb 0 0L
                                                                                    match writeGuest sb r8 hb 0 8 with
                                                                                    | Error e -> rc <- mapUserProcessErr e
                                                                                    | Ok () -> ()
                                                                        else
                                                                            match cap with
                                                                            | OsChan.ShmCap sc -> Shm.release sc
                                                                            | OsChan.FrozenBufCap fb when fb <> noFrozenBuf -> bufFrozenRelease fb
                                                                            | _ -> ()
                                                                        if rc = 0L then int64 payload.Length else rc
                                                elif rax = sysFutexWake then
                                                    let maxWake =
                                                        if rsi <= 0L then 0
                                                        elif rsi > 0x7FFFFFFFL then 0x7FFFFFFF
                                                        else int rsi
                                                    match futexWake sb rdi maxWake with
                                                    | Ok n ->
                                                        if n > 0 then clearReadyDeadlines ()
                                                        int64 n
                                                    | Error e -> mapUserProcessErr e
                                                elif rax = sysSetFsBase then
                                                    match setThreadFsBase th rdi with
                                                    | Ok () -> 0L
                                                    | Error e -> mapUserProcessErr e
                                                elif rax = sysRegisterFaultUpcall then
                                                    match registerFaultUpcall sb rdi with
                                                    | Ok () -> 0L
                                                    | Error e -> mapUserProcessErr e
                                                elif rax = sysClockNowNs then
                                                    let ns = int64 (nowUs ()) * 1000L
                                                    let outBuf = Array.zeroCreate<byte> 8
                                                    putI64LE outBuf 0 ns
                                                    match writeGuest sb rdi outBuf 0 8 with
                                                    | Ok () -> 0L
                                                    | Error e -> mapUserProcessErr e
                                                elif rax = sysGetRandom then
                                                    if rsi < 0L || rsi > 4096L then errInval
                                                    elif rsi = 0L then 0L
                                                    else
                                                        let n = int rsi
                                                        let rnd = Array.zeroCreate<byte> n
                                                        if not (fillRandomBytes rnd n rngFallback) then
                                                            errNoSys
                                                        else
                                                            match writeGuest sb rdi rnd 0 n with
                                                            | Ok () -> 0L
                                                            | Error e -> mapUserProcessErr e
                                                elif rax = sysAllocDualCode then
                                                    let maxAllocPages = if runtimeMode then max (max dualPages soSlotRxPages) maxR2rAllocPages else dualPages
                                                    if rsi <= 0L || rsi > int64 maxAllocPages || rdx = 0L then
                                                        errInval
                                                    else
                                                        let zeroBuf = Array.zeroCreate<byte> 8
                                                        match writeGuest sb rdx zeroBuf 0 8 with
                                                        | Error e -> mapUserProcessErr e
                                                        | Ok () ->
                                                            match allocDualChecked rdi (int rsi) with
                                                            | Error err -> err
                                                            | Ok (struct (regionId, va)) ->
                                                                let vaBuf = Array.zeroCreate<byte> 8
                                                                putI64LE vaBuf 0 va
                                                                match writeGuest sb rdx vaBuf 0 8 with
                                                                | Error e -> mapUserProcessErr e
                                                                | Ok () -> int64 regionId
                                                elif rax = sysWriteDualCode then
                                                    let maxWritePages = if runtimeMode then max (max dualPages soSlotRxPages) maxR2rAllocPages else dualPages
                                                    let maxDualBytes = int64 maxWritePages * pageBytes64
                                                    if rdi < 0L || rdi > 0x7FFFFFFFL || rsi < 0L || r10 < 0L then
                                                        errInval
                                                    elif r10 > maxDualBytes || rsi > maxDualBytes - r10 then
                                                        errInval
                                                    elif r10 > 0L && rdx = 0L then
                                                        errInval
                                                    else
                                                        let rid = int rdi
                                                        let dSlot = findDualSlotByRid rid
                                                        if dSlot < 0 || dualStates.[dSlot] <> dualStateWritable then
                                                            errAcces
                                                        else
                                                            let startPg = dualStarts.[dSlot]
                                                            let pCnt = dualPageCounts.[dSlot]
                                                            let regBytes = int64 pCnt * pageBytes64
                                                            if rsi > regBytes || r10 > regBytes - rsi then
                                                                errInval
                                                            elif startPg = -2 then
                                                                let backRid = dualDirectRids.[dSlot]
                                                                if r10 = 0L then
                                                                    match writeDualCode sb backRid 0 [||] with
                                                                    | Ok () -> 0L
                                                                    | Error e -> mapUserProcessErr e
                                                                else
                                                                    let codeLen = int r10
                                                                    let codeBuf = Array.zeroCreate<byte> codeLen
                                                                    match readGuest sb rdx codeBuf 0 codeLen with
                                                                    | Error e -> mapUserProcessErr e
                                                                    | Ok () ->
                                                                        match writeDualCode sb backRid (int rsi) codeBuf with
                                                                        | Ok () -> 0L
                                                                        | Error e -> mapUserProcessErr e
                                                            elif r10 = 0L then
                                                                let backRid = dualPoolBackingRids.[startPg]
                                                                match writeDualCode sb backRid 0 [||] with
                                                                | Ok () -> 0L
                                                                | Error e -> mapUserProcessErr e
                                                            else
                                                                let codeLen = int r10
                                                                let codeBuf = Array.zeroCreate<byte> codeLen
                                                                match readGuest sb rdx codeBuf 0 codeLen with
                                                                | Error e -> mapUserProcessErr e
                                                                | Ok () ->
                                                                    // Chunk write across 1-page UserProcess DualCodeWx backing regions.
                                                                    let mutable writeErr = 0L
                                                                    let mutable written = 0
                                                                    while written < codeLen && writeErr = 0L do
                                                                        let relOff = int rsi + written
                                                                        let pgOff = relOff / 4096
                                                                        let within = relOff % 4096
                                                                        let chunkLen = min (codeLen - written) (4096 - within)
                                                                        let chunkBuf = Array.zeroCreate<byte> chunkLen
                                                                        let mutable ci = 0
                                                                        while ci < chunkLen do
                                                                            chunkBuf.[ci] <- codeBuf.[written + ci]
                                                                            ci <- ci + 1
                                                                        let backRid = dualPoolBackingRids.[startPg + pgOff]
                                                                        match writeDualCode sb backRid within chunkBuf with
                                                                        | Ok () -> written <- written + chunkLen
                                                                        | Error e -> writeErr <- mapUserProcessErr e
                                                                    writeErr
                                                elif rax = sysSealCodeRx then
                                                    if rdi < 0L || rdi > 0x7FFFFFFFL then
                                                        errInval
                                                    else
                                                        let rid = int rdi
                                                        let dSlot = findDualSlotByRid rid
                                                        if dSlot < 0 || dualStates.[dSlot] = dualStateRecycled then
                                                            errAcces
                                                        elif dualStates.[dSlot] = dualStateSealed then
                                                            0L
                                                        elif dualStarts.[dSlot] = -2 then
                                                            let pCnt = dualPageCounts.[dSlot]
                                                            let backRid = dualDirectRids.[dSlot]
                                                            match sealRegionRx sb backRid with
                                                            | Error e -> mapUserProcessErr e
                                                            | Ok () ->
                                                                dualStates.[dSlot] <- dualStateSealed
                                                                dualPagesActive <- dualPagesActive - pCnt
                                                                dualPagesSealed <- dualPagesSealed + pCnt
                                                                sawDualJitSealed <- true
                                                                putS "[PAL-PROBE] DualCodeWx region sealed to immutable CodeRx\n"
                                                                0L
                                                        else
                                                            let startPg = dualStarts.[dSlot]
                                                            let pCnt = dualPageCounts.[dSlot]
                                                            let mutable sealErr = 0L
                                                            let mutable pg = 0
                                                            while pg < pCnt && sealErr = 0L do
                                                                let idx = startPg + pg
                                                                let backRid = dualPoolBackingRids.[idx]
                                                                match sealRegionRx sb backRid with
                                                                | Ok () ->
                                                                    dualPoolStates.[idx] <- dualStateSealed
                                                                    if dualPoolPerms.[idx] <> protNoAccess then
                                                                        dualPoolPerms.[idx] <- protExecRead
                                                                | Error e -> sealErr <- mapUserProcessErr e
                                                                pg <- pg + 1
                                                            if sealErr <> 0L then
                                                                sealErr
                                                            else
                                                                dualStates.[dSlot] <- dualStateSealed
                                                                dualPagesActive <- dualPagesActive - pCnt
                                                                dualPagesSealed <- dualPagesSealed + pCnt
                                                                sawDualJitSealed <- true
                                                                putS "[PAL-PROBE] DualCodeWx region sealed to immutable CodeRx\n"
                                                                0L
                                                elif rax = sysRegisterSigHandler then
                                                    if rdi < 1L || rdi > int64 sigMax then
                                                        errInval
                                                    else
                                                        match registerSigHandler sb (int rdi) rsi rdx r10 r8 with
                                                        | Ok () -> 0L
                                                        | Error e -> mapUserProcessErr e
                                                elif rax = sysSigreturn then
                                                    match sigreturnThread sb th rdi with
                                                    | Ok restoredRax -> restoredRax
                                                    | Error Revoked -> errRevoked
                                                    | Error _ -> errInval
                                                elif rax = sysThreadSignal then
                                                    if rdi <= 0L || rdi > 0x7FFFFFFFL then
                                                        errInval
                                                    else
                                                        let targetTid = int rdi
                                                        let mutable found : UserThread option = None
                                                        let mutable ti = 0
                                                        while ti < sb.Threads.Count && found.IsNone do
                                                            let cand = sb.Threads.[ti]
                                                            if cand.Id = targetTid then
                                                                found <- Some cand
                                                            ti <- ti + 1
                                                        match found with
                                                        | None -> errPerm
                                                        | Some targetTh ->
                                                            if rsi < 0L || rsi > int64 sigMax then
                                                                errInval
                                                            else
                                                                match threadSignal th targetTh (int rsi) with
                                                                | Ok () ->
                                                                    clearReadyDeadlines ()
                                                                    0L
                                                                | Error Denied -> errPerm
                                                                | Error InvalidAddress -> errInval
                                                                | Error Revoked -> errRevoked
                                                                | Error NotFound -> errNoEnt
                                                                | Error e -> mapUserProcessErr e
                                                elif rax = sysExit then
                                                    guestExited <- true
                                                    exitCode <- rdi
                                                    rdi
                                                elif rax = sysRingLink then
                                                    match ringGuestOpt with
                                                    | None -> errNoSys
                                                    | Some g ->
                                                        let parkResult =
                                                            if rdi <> ringOpPark || rsi < 1L || rsi > 3L then 0L
                                                            else tryRingPark g rsi
                                                        if rdi <> ringOpPark then
                                                            if isSdkPeer && rdi = ringOpDisconnect then
                                                                match ringMode with
                                                                | PeerRing (ring, _) when int64 (RingLink.ready g 3) <> errRingClosed -> ring.RingLeft <- true
                                                                | _ -> ()
                                                            let ringResult = RingLink.call g rdi rsi rdx
                                                            if sdkReceivePending && rdi = ringOpReceive && ringResult > 0L then
                                                                sdkReceivePending <- false
                                                                putS "[SDK-RENDER] client sidecar received bytes="
                                                                putd (int ringResult)
                                                                nl ()
                                                            ringResult
                                                        elif rsi < 1L || rsi > 3L then errInval
                                                        elif parkResult <> 0L then parkResult
                                                        elif not th.InSignalFrame && (th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask) <> 0L then
                                                            errIntr
                                                        else
                                                            // Park only this guest thread; stepLoop supplies the result.
                                                            let idx = findThreadIndex th
                                                            th.State <- ThreadState.BlockedOnFutex chanWaitSentinelVa
                                                            ioGenerations.[idx] <- -1L
                                                            chanWaitHandles.[idx] <- ringWaitHandle
                                                            chanWaitMasks.[idx] <- int rsi
                                                            threadFutexDeadlines.[idx] <- 0L
                                                            0L
                                                elif rax = 0x63L then
                                                    // DirectInProcess NtPal SysEnvMemory (0x63): op=1 alloc, op=2 free, op=3 protect
                                                    if rdi = 1L || rdi = 4L then
                                                        let pages = int ((rdx + 4095L) / 4096L)
                                                        if pages <= 0 || pages > heapArenaPages then 0L
                                                        else
                                                            let va = allocHeap pages ReadWrite
                                                            if va < 0L then 0L else va
                                                    elif rdi = 2L then
                                                        let pages = int ((rdx + 4095L) / 4096L)
                                                        if rsi = 0L || pages <= 0 then 0L
                                                        else freeHeap rsi pages
                                                    elif rdi = 3L then
                                                        0L
                                                    else errInval
                                                elif rax = 0x64L || rax = 0x65L || rax = 0x66L then
                                                    // Native SMP Ring-3 syscalls (0x64 Futex, 0x65 ThreadCtl incl. SetGsBase, 0x66 ExceptionCtl)
                                                    match UserProcess.dispatchSmpSyscall sb (Some th) rax rdi rsi rdx r10 r8 r9 with
                                                    | Some ret -> ret
                                                    | None -> errNoSys
                                                elif rax >= 0L && rax <= 0x01FFL then
                                                    // Ring-0 Raw x64 Windows NT `syscall` broker (ZERO ntoskrnl.exe, ZERO win32k.sys, ZERO 0x70!)
                                                    if rax = 0x0046L || rax = 0x0034L then 0L // NtYieldExecution / NtDelayExecution
                                                    elif rax = 0x002CL || rax = 0x0053L then  // NtTerminateProcess / NtTerminateThread
                                                        guestExited <- true
                                                        exitCode <- rdx
                                                        0L
                                                    elif rax = 0x005AL && r10 <> 0L then      // NtQuerySystemTime(outPtr in r10)
                                                        let ft = 133500000000000000L + int64 (nowUs ()) * 10L
                                                        let b = Array.zeroCreate<byte> 8
                                                        putI64LE b 0 ft
                                                        match writeGuest sb r10 b 0 8 with
                                                        | Ok () -> 0L
                                                        | Error _ -> -1073741819L
                                                    elif rax = 0x0031L && r10 <> 0L then      // NtQueryPerformanceCounter(outPtr in r10, freq in rdx)
                                                        let qpc = int64 (nowUs ()) * 10L
                                                        let b = Array.zeroCreate<byte> 8
                                                        putI64LE b 0 qpc
                                                        match writeGuest sb r10 b 0 8 with
                                                        | Ok () ->
                                                            if rdx <> 0L then
                                                                putI64LE b 0 10000000L
                                                                writeGuest sb rdx b 0 8 |> ignore
                                                            0L
                                                        | Error _ -> -1073741819L
                                                    elif rax = 0x000FL then 0L // NtClose
                                                    else -1073741790L // STATUS_ACCESS_DENIED (fail-closed)
                                                else
                                                    errNoSys

                                        let mutable nextIdx = 0
                                        let mutable steps = 0
                                        let mutable surfaceDue = deadlineNever
                                        // Set when a pump returned because no thread could run until surfaceDue.
                                        let mutable guestIdle = false
                                        // A step budget alone does not bound a blocking futex wait or
                                        // a native loop preempted only by the ring-3 hardware timer.
                                        let mutable callDue = deadlineNever
                                        let stepLoop (stopOnResp: bool) (stepLimit: int) : unit =
                                            let mutable batchSteps = 0
                                            let mutable parked = false
                                            while (not stopOnResp || (not workerRespReady && not (workerHostReadable ()))) && not guestExited && faultInfo.IsNone && not killedInfo && not deadlocked && not parked && batchSteps < stepLimit && steps < maxSteps && not (deadlinePassed callDue) do
                                                let nowT = int64 (nowUs ())
                                                let mutable idleEvent = Never
                                                let mutable ti = 0
                                                while ti < threads.Count do
                                                    match threads.[ti].State with
                                                    | ThreadState.BlockedOnFutex _ ->
                                                        let wth = threads.[ti]
                                                        if not wth.InSignalFrame && (wth.PendingSignals &&& ~~~wth.SignalMask &&& supportedSignalMask) <> 0L then
                                                            wth.State <- ThreadState.Ready
                                                            threadFutexDeadlines.[ti] <- 0L
                                                            if wth.HwState <> kptrNull then
                                                                kWr64 wth.HwState 0<bytes> errIntr
                                                        elif ioGenerations.[ti] >= 0L && (ioGenerations.[ti] <> netGeneration () || evtReady netWake) then
                                                            wth.State <- ThreadState.Ready
                                                            threadFutexDeadlines.[ti] <- 0L
                                                            if wth.HwState <> kptrNull then kWr64 wth.HwState 0<bytes> 0L
                                                        elif chanWaitHandles.[ti] = ringWaitHandle then
                                                            match ringGuestOpt with
                                                            | None -> ()
                                                            | Some g ->
                                                                let result = tryRingPark g (int64 chanWaitMasks.[ti])
                                                                if result <> 0L then
                                                                    wth.State <- ThreadState.Ready
                                                                    if wth.HwState <> kptrNull then
                                                                        kWr64 wth.HwState 0<bytes> result
                                                        elif chanWaitHandles.[ti] <> 0L then
                                                            match lookupGuestChan chanWaitHandles.[ti] with
                                                            | None ->
                                                                wth.State <- ThreadState.Ready
                                                                threadFutexDeadlines.[ti] <- 0L
                                                                if wth.HwState <> kptrNull then
                                                                    kWr64 wth.HwState 0<bytes> errNoEnt
                                                            | Some ch ->
                                                                let ready = OsChan.poll ch &&& chanWaitMasks.[ti]
                                                                if ready <> 0 then
                                                                    wth.State <- ThreadState.Ready
                                                                    threadFutexDeadlines.[ti] <- 0L
                                                                    if wth.HwState <> kptrNull then
                                                                        kWr64 wth.HwState 0<bytes> (int64 ready)
                                                                elif threadFutexDeadlines.[ti] > 0L && threadFutexDeadlines.[ti] <= nowT then
                                                                    wth.State <- ThreadState.Ready
                                                                    threadFutexDeadlines.[ti] <- 0L
                                                                    if wth.HwState <> kptrNull then
                                                                        kWr64 wth.HwState 0<bytes> 0L
                                                        elif threadFutexDeadlines.[ti] > 0L && threadFutexDeadlines.[ti] <= nowT then
                                                            wth.State <- ThreadState.Ready
                                                            threadFutexDeadlines.[ti] <- 0L
                                                            if wth.HwState <> kptrNull then
                                                                kWr64 wth.HwState 0<bytes> errTimedOut
                                                        elif ioGenerations.[ti] >= 0L then idleEvent <- netWake
                                                    | _ -> ()
                                                    ti <- ti + 1
                                                let count = threads.Count
                                                let mutable picked = -1
                                                let mutable probe = 0
                                                while probe < count && picked < 0 do
                                                    let idx = (nextIdx + probe) % count
                                                    match threads.[idx].State with
                                                    | ThreadState.Ready -> picked <- idx
                                                    | _ -> ()
                                                    probe <- probe + 1
                                                if picked < 0 then
                                                    let mutable due = deadlineNever
                                                    for di = 0 to count - 1 do
                                                        match threads.[di].State with
                                                        | ThreadState.BlockedOnFutex _ when threadFutexDeadlines.[di] > 0L ->
                                                            due <- deadlineEarliest due (deadlineAtUs (threadFutexDeadlines.[di] * 1L<us>))
                                                        | _ -> ()
                                                    // Only the host can deliver new surface input. Return
                                                    // to its wait set rather than sleeping inside the VM. A ring
                                                    // peer returns so that the other guest can run.
                                                    if (surfPages > 0 || isRingPeer) && stopOnResp then
                                                        surfaceDue <- due
                                                        guestIdle <- true
                                                        parked <- true
                                                    elif deadlineIsNever due && (match idleEvent with Never -> true | _ -> false) then deadlocked <- true
                                                    elif not stopOnResp && (workerHostChanOpt.IsSome || vfsChannel.IsSome) then
                                                        parked <- true // shutdown drain: don't wait for new work
                                                    else syncUntil idleEvent (deadlineEarliest due callDue) |> ignore
                                                else
                                                    let th = threads.[picked]
                                                    nextIdx <- (picked + 1) % count
                                                    steps <- steps + 1
                                                    batchSteps <- batchSteps + 1
                                                    // Guest syscalls and timer exits return here, not
                                                    // to the desktop scheduler. Service its ready queue
                                                    // between slices of a CPU-bound compiler or app.
                                                    if batchSteps &&& 63 = 0 then procCheckpoint () |> ignore
                                                    let stop = resumeThreadWithGate gate th (makeHandler th)
                                                    match stop with
                                                    | SyscallReturn _ | Preempted -> ()
                                                    | Exited code ->
                                                        if th.Id = mainThread.Id then
                                                            guestExited <- true
                                                            exitCode <- code
                                                    | Faulted (vec, err, cr2) ->
                                                        faultRip <- if th.HwState <> kptrNull then kRd64 th.HwState 128<bytes> else 0L
                                                        faultInfo <- Some (vec, err, cr2)
                                                    | Killed ->
                                                        killedInfo <- true

                                        let cleanupAll () =
                                            // The guest has run its last step; no new ticket can follow this.
                                            // GPU sessions still open are dropped with their exports below.
                                            if gpuGranted then vgpuDropImages gpuSeam
                                            for ei = 0 to palExports.Count - 1 do
                                                if palTickets.[ei] >= 0L then
                                                    CapRpc.dropLocal palExports.[ei]
                                                    palTickets.[ei] <- -1L
                                                    palExports.[ei] <- CapRpc.Empty
                                            match netRevokeOpt with
                                            | Some rev ->
                                                netRevokeOpt <- None
                                                rev ()
                                            | None -> ()
                                            match pendingSidecarShm with
                                            | Some sc ->
                                                pendingSidecarShm <- None
                                                Shm.release sc
                                            | None -> ()
                                            // No guest thread runs again and this host is not waiting, so
                                            // every pair is quiescent. Queued grants are released here.
                                            OsChan.disposePair palHostChan palGuestChan
                                            match workerHostChanOpt, workerGuestChanOpt with
                                            | Some h, Some g -> OsChan.disposePair h g
                                            | _ -> ()
                                            OsChan.closeAllForOwner chanOwnerId
                                            match surfShmCapOpt with
                                            | Some sc -> Shm.release sc
                                            | None -> ()
                                            Shm.closeAllForOwner chanOwnerId
                                            VfsScope.revoke vfsGrandchildGrant
                                            VfsScope.revoke vfsChildGrant
                                            VfsScope.revoke vfsGrant
                                            VfsScope.retire vfsProvider
                                            // Closing the guest end unmaps its pages, so the root must still exist.
                                            closeRingHost ()
                                            closeRingGuest ()
                                            revokeDomain root

                                        let ensureParentDirs (p: string) : unit =
                                            let mutable i = 0
                                            while i < p.Length do
                                                if p.[i] = '/' && i > 0 then
                                                    match VfsScope.mkdir vfsGrant (p.Substring(0, i)) with
                                                    | VfsScope.Ok () | VfsScope.Err VfsScope.AlreadyExists -> ()
                                                    | VfsScope.Err _ -> ()
                                                i <- i + 1

                                        match workerHostChanOpt, vfsChannel with
                                        | _ when useRingLink && not ringBound ->
                                            cleanupAll ()
                                            Error "ring link unavailable"
                                        | Some hostCh, _ when isRingPeer ->
                                            let mutable closed = false
                                            // The host has no use for the frames. Drop each message with its grant,
                                            // so the queue never fills and nothing reaches the other guest.
                                            let discardMessages () : unit =
                                                let mutable more = true
                                                while more do
                                                    match OsChan.tryRecvFramed hostCh with
                                                    | Ok (Some _) -> ()
                                                    | Ok None | Error _ -> more <- false
                                            let stepPeer (stepLimit: int) : Result<PeerState, string> =
                                                if closed then Error "ring peer closed"
                                                else
                                                    // The lifetime step cap must not end a long-lived pair.
                                                    steps <- 0
                                                    guestIdle <- false
                                                    // Also stops early when a message arrives on the channel.
                                                    stepLoop true stepLimit
                                                    discardMessages ()
                                                    match faultInfo with
                                                    | Some (vec, err, cr2) ->
                                                        Error ("fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                    | None when guestExited -> Ok (PeerExited exitCode)
                                                    | None when killedInfo -> Error ("killed, lastSys=" + string lastSyscall)
                                                    // A guest that ran and then parked may have woken its peer.
                                                    | None when guestIdle && steps = 0 -> Ok (PeerIdle surfaceDue)
                                                    | None -> Ok PeerRan
                                            let closePeer () : unit =
                                                if not closed then
                                                    closed <- true
                                                    cleanupAll ()
                                            Ok (Some (RingPeerWorker { StepPeer = stepPeer; ClosePeer = closePeer }))
                                        | Some hostCh, _ ->
                                            let mutable closed = false
                                            let pumpUntilPending (stepLimit: int) : Result<unit, string> =
                                                if closed then Error "chan worker closed"
                                                // callDue stays set only after a timeout, which is fatal:
                                                // the translator must never run again.
                                                elif isVirglWorker && deadlinePassed callDue then Error "worker timed out"
                                                else
                                                    // One deadline for the whole pump, not one per slice.
                                                    if isVirglWorker then callDue <- deadlineInMs 10000L<ms>
                                                    let mutable totalPumped = 0
                                                    let mutable donePump = false
                                                    while not donePump && not (isVirglWorker && deadlinePassed callDue) && not (workerHostReadable ()) && not guestExited && faultInfo.IsNone && not killedInfo && totalPumped < stepLimit do
                                                        deadlocked <- false
                                                        // A ring session is long lived: stepLimit bounds each pump, and the
                                                        // lifetime step cap must not end it.
                                                        if useRingLink then steps <- 0
                                                        let slice = if stepLimit - totalPumped < 65536 then stepLimit - totalPumped else 65536
                                                        stepLoop true slice
                                                        totalPumped <- totalPumped + slice
                                                        if deadlocked then donePump <- true
                                                    // Sample once, before looking for a reply: one that raced the
                                                    // deadline is rejected.
                                                    let timedOut = isVirglWorker && deadlinePassed callDue
                                                    // Idle time between pumps must not count against the guest.
                                                    if isVirglWorker && not timedOut then callDue <- deadlineNever
                                                    if timedOut then Error "worker timed out"
                                                    elif workerHostReadable () then Ok ()
                                                    else
                                                        match faultInfo with
                                                        | Some (vec, err, cr2) ->
                                                            Error ("worker fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                        | None when guestExited ->
                                                            Error ("worker exited code=" + string exitCode)
                                                        | None when killedInfo ->
                                                            Error "worker killed"
                                                        | None when deadlocked && useRingLink ->
                                                            // Not fatal: the next pump resumes it once the host has written.
                                                            Error ("ring worker idle without a reply, lastSys=" + string lastSyscall)
                                                        | None when deadlocked ->
                                                            Error ("worker deadlocked threads=" + string threads.Count + " steps=" + string steps + " lastSys=" + string lastSyscall)
                                                        | None ->
                                                            Error "worker step limit reached"
                                            let closeFn () =
                                                if not closed then
                                                    closed <- true
                                                    OsChan.closeEnd hostCh
                                                    match workerGuestChanOpt with
                                                    | Some g -> OsChan.closeEnd g
                                                    | None -> ()
                                                    // The guest sees the disconnect during the drain below. Its own
                                                    // pages stay mapped until cleanupAll.
                                                    closeRingHost ()
                                                    // The translator gets no drain: the host owns all its exports, and
                                                    // there is no guest handshake to finish.
                                                    if not isVirglWorker && not guestExited && faultInfo.IsNone then
                                                        deadlocked <- false
                                                        if useRingLink then steps <- 0
                                                        stepLoop false 4096
                                                    cleanupAll ()
                                            if surfPages > 0 then
                                                let surfPagesOpt =
                                                    match surfShmCapOpt with
                                                    | None -> None
                                                    | Some sc ->
                                                        let arr = Array.create surfPages kptrNull
                                                        let mutable ok = true
                                                        let mutable pi = 0
                                                        while pi < surfPages && ok do
                                                            match Shm.framePtr sc pi with
                                                            | Shm.Ok p -> arr.[pi] <- p
                                                            | Shm.Err _ -> ok <- false
                                                            pi <- pi + 1
                                                        if ok then Some arr else None
                                                match surfPagesOpt with
                                                | None ->
                                                    cleanupAll ()
                                                    Error "surface backing pages unavailable"
                                                | Some surfBackingPages ->
                                                    let copySurfaceRect = copySurfaceRect surfBackingPages surfW surfH
                                                    let pumpSlice (maxSteps: int) : Result<Deadline option, string> =
                                                        if closed || guestExited then Ok None
                                                        elif killedInfo then Error "surface worker killed"
                                                        else
                                                            match faultInfo with
                                                            | Some (vec, err, cr2) ->
                                                                Error ("surface worker fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                            | None ->
                                                                deadlocked <- false
                                                                steps <- 0
                                                                let slice = if maxSteps <= 0 then 16384 else maxSteps
                                                                surfaceDue <- deadlineInUs 0L<us>
                                                                stepLoop true slice
                                                                if guestExited then Ok None
                                                                elif killedInfo then Error "surface worker killed"
                                                                else
                                                                    match faultInfo with
                                                                    | Some (vec, err, cr2) ->
                                                                        Error ("surface worker fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                                    | None -> Ok (Some surfaceDue)
                                                    Ok (Some (SurfaceWorker { Channel = hostCh; Ring = ringHostOpt; SurfacePages = surfBackingPages; Width = surfW; Height = surfH; Stride = surfStride; PumpSlice = pumpSlice; CopySurfaceRect = copySurfaceRect; Close = closeFn }))
                                            else
                                                let takeImage ticket =
                                                    if closed || not gpuGranted || ticket <= 0 then 0 else gpuTakeImage ticket
                                                Ok (Some (ChanWorker { Channel = hostCh; Ring = ringHostOpt; PumpUntilPending = pumpUntilPending; TakeImage = takeImage; Close = closeFn }))
                                        | None, Some (reqPath, respPath) ->
                                            ensureParentDirs reqPath
                                            if respPath <> reqPath then ensureParentDirs respPath
                                            match VfsScope.write vfsGrant reqPath [||] with
                                            | VfsScope.Err _ ->
                                                cleanupAll ()
                                                Error ("worker: failed to seed " + reqPath)
                                            | VfsScope.Ok () ->
                                                let mutable closed = false
                                                let callFn (reqBytes: byte[]) : Result<byte[], string> =
                                                    if closed then Error "worker closed"
                                                    else
                                                        match VfsScope.write vfsGrant reqPath reqBytes with
                                                        | VfsScope.Err _ -> Error ("worker: failed to write " + reqPath)
                                                        | VfsScope.Ok () ->
                                                            workerRespReady <- false
                                                            // A cold CoreCLR + FCS compile can exceed 30s even on KVM.
                                                            if rpkBytesOpt.IsSome then callDue <- deadlineInMs 120000L<ms>
                                                            stepLoop true maxSteps
                                                            if workerRespReady then
                                                                match VfsScope.read vfsGrant respPath with
                                                                | VfsScope.Ok respBytes -> Ok respBytes
                                                                | VfsScope.Err _ -> Error ("worker: failed to read " + respPath)
                                                            else
                                                                match faultInfo with
                                                                | Some (vec, err, cr2) ->
                                                                    Error ("worker fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                                | None when guestExited ->
                                                                    Error ("worker exited code=" + string exitCode)
                                                                | None when killedInfo ->
                                                                    Error "worker killed"
                                                                | None when deadlocked ->
                                                                    Error "worker deadlocked"
                                                                | None when deadlinePassed callDue ->
                                                                    Error "worker timed out"
                                                                | None ->
                                                                    Error "worker step limit reached"
                                                let closeFn () =
                                                    if not closed then
                                                        closed <- true
                                                        if rpkBytesOpt.IsNone && not guestExited && faultInfo.IsNone then
                                                            match VfsScope.write vfsGrant reqPath [||] with
                                                            | VfsScope.Ok () -> stepLoop false 2048
                                                            | VfsScope.Err _ -> ()
                                                        cleanupAll ()
                                                Ok (Some (VfsWorker { Call = callFn; Close = closeFn }))
                                        | None, None ->
                                          stepLoop false maxSteps
                                          cleanupAll ()
                                          match faultInfo with
                                          | Some (vec, err, cr2) ->
                                              putS "[PAL-PROBE] FAIL: guest faulted vec="
                                              putd vec
                                              putS " err=0x"
                                              putxL err
                                              putS " cr2=0x"
                                              putxL cr2
                                              putS " rip=0x"
                                              putxL faultRip
                                              putS " lastSys=0x"
                                              putxL lastSyscall
                                              nl ()
                                          | None when killedInfo ->
                                              failCode "guest killed lastSys" lastSyscall
                                          | None when deadlocked ->
                                              failCode "scheduler deadlock (no Ready thread) lastSys" lastSyscall
                                          | None when not guestExited ->
                                              failCode "step limit reached lastSys" lastSyscall
                                          | None when mode = ProjectGuest ->
                                              putS "[PAL-PROJECT] exited code="
                                              putS (string exitCode)
                                              nl ()
                                          | None when exitCode <> 0L ->
                                              failCode "guest exited non-zero" exitCode
                                          | None when runtimeMode ->
                                              putS "[PAL-PROBE] RUNTIME PASS (steps="
                                              putd steps
                                              putS " seenMask=0x"
                                              putxL (int64 seenMask)
                                              putS " heapUsed="
                                              putd poolPagesUsed
                                              putS ")\n"
                                          | None when not sawFaultUpcall ->
                                              fail "#PF upcall was not triggered"
                                          | None when not sawWriteWatchUpcall ->
                                              fail "#PF write-watch RO->RW upcall was not triggered"
                                          | None when not sawOldProtReturned ->
                                              fail "RBT_SYS_PROTECT_PAGES old_prot out-param was not exercised"
                                          | None when not sawDualJitSealed ->
                                              fail "DualCodeWx seal to CodeRx did not run"
                                          | None when not sawDualReused ->
                                              fail "DualCodeWx free/reuse accounting did not run"
                                          | None when not sawDualSplit ->
                                              fail "DualCodeWx recycled multi-page split did not run"
                                          | None when not sawDualCoalesced ->
                                              fail "DualCodeWx recycled multi-page coalesce did not run"
                                          | None when not sawLogWrite ->
                                              fail "capability log write did not run"
                                          | None ->
                                              putS "[PAL-PROBE] ALL core syscalls + CapRpc services exercised in "
                                              putd steps
                                              putS " steps (dual committed="
                                              putd dualPagesCommitted
                                              putS " active="
                                              putd dualPagesActive
                                              putS " sealed="
                                              putd dualPagesSealed
                                              putS " recycled="
                                              putd dualPagesRecycled
                                              putS " heapUsed="
                                              putd poolPagesUsed
                                              putS ")\n"
                                              putS "[PAL-PROBE] ALL PASS\n"
                                          if guestExited && faultInfo.IsNone && not killedInfo && not deadlocked then Ok (Some (ProgramExit exitCode))
                                          else Error "Guest faulted or did not exit"

/// Run an untrusted build result with no network, disk, UI or package grants.
let runProject gate elf =
    match runWithPkgCore gate elf None ProjectGuest None 0 None None None None None None NoRing with
    | Ok (Some (ProgramExit code)) -> Ok code
    | Ok _ -> Error "Missing process exit status"
    | Error reason -> Error reason

let openSurfaceWorker (gate: Ring3Gate) (elfBytes: byte[]) (rpkBytesOpt: byte[] option) (width: int) (height: int) (ringBytes: int) : Result<SurfaceWorkerSession, string> =
    if ringBytes < OsChan.MinRingBytes || ringBytes > OsChan.MaxRingBytes then
        Error "invalid channel ring size"
    elif width <= 0 || width > 4096 || height <= 0 || height > 4096 then
        Error "invalid surface dimensions"
    else
        match runWithPkgCore gate elfBytes rpkBytesOpt RuntimeGuest None ringBytes (Some (width, height)) None None None None None NoRing with
        | Ok (Some (SurfaceWorker sess)) -> Ok sess
        | Ok _ -> Error "surface worker did not return session"
        | Error msg -> Error msg

/// Like openSurfaceWorker, with a direct RingLink attached to Channel for zero-syscall
/// Avalonia/GUI present, input, and CapRpc IPC (0x10B0 doorbell only when parked).
let openRingSurfaceWorker (gate: Ring3Gate) (elfBytes: byte[]) (rpkBytesOpt: byte[] option) (width: int) (height: int) (ringBytes: int) : Result<SurfaceWorkerSession, string> =
    if ringBytes < OsChan.MinRingBytes || ringBytes > OsChan.MaxRingBytes then
        Error "invalid channel ring size"
    elif width <= 0 || width > 4096 || height <= 0 || height > 4096 then
        Error "invalid surface dimensions"
    else
        match runWithPkgCore gate elfBytes rpkBytesOpt RuntimeGuest None ringBytes (Some (width, height)) None None None None None SurfaceRing with
        | Ok (Some (SurfaceWorker sess)) -> Ok sess
        | Ok _ -> Error "surface worker did not return session"
        | Error msg -> Error msg

let private openChanWorkerWith gate elfBytes ringBytes ringMode : Result<ChanWorkerSession, string> =
    if ringBytes < OsChan.MinRingBytes || ringBytes > OsChan.MaxRingBytes then
        Error "invalid channel ring size"
    else
        match runWithPkgCore gate elfBytes None RuntimeGuest None ringBytes None None None None None None ringMode with
        | Ok (Some (ChanWorker sess)) -> Ok sess
        | Ok _ -> Error "chan worker did not return session"
        | Error msg -> Error msg

let openChanWorker (gate: Ring3Gate) (elfBytes: byte[]) (ringBytes: int) : Result<ChanWorkerSession, string> =
    openChanWorkerWith gate elfBytes ringBytes NoRing

/// Like openChanWorker, plus a direct RingLink in Ring. ringBytes still sizes Channel.
let openRingWorker (gate: Ring3Gate) (elfBytes: byte[]) (ringBytes: int) : Result<ChanWorkerSession, string> =
    openChanWorkerWith gate elfBytes ringBytes (HostRing true)

/// Like openRingWorker, for a guest that only translates: it gets Ring, Channel, its own
/// memory, threads and channels, the clock, random bytes, PalEnv/1 and Log/1. It has no
/// Gpu/1, Packages/1, Vfs/1, Surface/1, Block/1 or Net/1, by name or by fixed handle, and
/// TakeImage always returns 0. The caller must validate its output before any GPU use.
let openVirglWorker (gate: Ring3Gate) (elfBytes: byte[]) (ringBytes: int) : Result<ChanWorkerSession, string> =
    openChanWorkerWith gate elfBytes ringBytes (HostRing false)

let private openRingPeer (mode: GuestMode) gate elfBytes (ring: OwnedRing) (grantGpu: bool) : Result<RingPeer, string> =
    match runWithPkgCore gate elfBytes None mode None OsChan.DefaultRingBytes None None None None None None (PeerRing (ring, grantGpu)) with
    | Ok (Some (RingPeerWorker peer)) -> Ok peer
    | Ok _ -> Error "ring peer did not return session"
    | Error msg -> Error msg

// Each preempted step can last 5 ms, so this bounds how long a busy guest delays
// its peer. A guest that parks gives up its turn at once.
[<Literal>]
let private ringPairSlice = 16

// Limit on a whole pair run. Time rather than steps, because a step can be one
// syscall or a full timer slice. Leaves room for software rendering without KVM.
let private ringPairLimitMs = 300000L<ms>

// Alternate the two guests until the client exits or the limit passes. A worker
// that exits first is closed, which disconnects the ring; the client then finishes
// on its own.
let private pumpRingPair (worker: RingPeer) (client: RingPeer) : Result<int64, string> =
    let pairDue = deadlineInMs ringPairLimitMs
    let mutable result : Result<int64, string> option = None
    let mutable workerLive = true
    while result.IsNone do
        match client.StepPeer ringPairSlice with
        | Error msg -> result <- Some (Error ("client: " + msg))
        | Ok (PeerExited code) -> result <- Some (Ok code)
        | Ok clientState ->
            let workerStep =
                if workerLive then worker.StepPeer ringPairSlice else Ok (PeerIdle deadlineNever)
            match workerStep with
            | Error msg -> result <- Some (Error ("worker: " + msg))
            | Ok (PeerExited _) ->
                workerLive <- false
                worker.ClosePeer ()
            | Ok workerState ->
                match clientState, workerState with
                | PeerIdle clientDue, PeerIdle workerDue ->
                    // Neither guest ran in this round, so only a timeout can wake one.
                    let due = deadlineEarliest clientDue workerDue
                    if deadlineIsNever due then result <- Some (Error "ring pair deadlocked")
                    else syncUntil Never (deadlineEarliest due pairDue) |> ignore
                | _ -> procCheckpoint () |> ignore
        if result.IsNone && deadlinePassed pairDue then result <- Some (Error "ring pair timed out")
    match result with
    | Some r -> r
    | None -> Error "ring pair stopped"

// An SDK peer for pumpRingPair. A strict one fails if VirGL is not ready on either
// side of a slice, and any fails on an exit that exitExpected refuses.
let private guardSdkPeer (strict: bool) (exitExpected: int64 -> bool) (peer: RingPeer) : RingPeer =
    let stepGuarded (stepLimit: int) : Result<PeerState, string> =
        if strict && not (vgpuIsVirglReady ()) then Error "VirGL lost"
        else
            match peer.StepPeer stepLimit with
            | Error msg -> Error msg
            | Ok _ when strict && not (vgpuIsVirglReady ()) -> Error "VirGL lost"
            | Ok (PeerExited code) when not (exitExpected code) ->
                Error ("exited before the client, code=" + string code)
            | Ok state -> Ok state
    { StepPeer = stepGuarded; ClosePeer = peer.ClosePeer }

// runRingPair for a RuntimeGuest pair or either SDK mode.
let private runRingPairAs (mode: GuestMode) (gate: Ring3Gate) (workerElf: byte[]) (clientElf: byte[]) : Result<int64, string> =
    let strict = mode = SdkRenderVirglGuest
    let sdk = strict || mode = SdkRenderGuest
    if strict && not (vgpuAwaitVirglBound (deadlineInMs 5000L<ms>)) then Error "VirGL not ready"
    else
        match RingLink.create () with
        | None -> Error "ring link unavailable"
        | Some (workerEnd, clientEnd) ->
            let workerRing = { RingEnd = workerEnd; RingOpen = true; RingLeft = false }
            let clientRing = { RingEnd = clientEnd; RingOpen = true; RingLeft = false }
            let result =
                // Accepted only while neither end is bound.
                if not (RingLink.setLane workerEnd 1) then Error "ring lane rejected"
                else
                    match openRingPeer mode gate workerElf workerRing true with
                    | Error msg -> Error ("worker: " + msg)
                    | Ok worker ->
                        let outcome =
                            // No Gpu/1: the client reaches the GPU only through its ring.
                            match openRingPeer mode gate clientElf clientRing false with
                            | Error msg -> Error ("client: " + msg)
                            | Ok client ->
                                let finished =
                                    if sdk then
                                        putS "[SDK-RENDER] bound lane=1 profile="
                                        putS (if strict then "virgl" else "generic")
                                        nl ()
                                        // A worker may finish early only after the client hung up.
                                        let workerDone (code: int64) = code = 0L && clientRing.RingLeft
                                        pumpRingPair (guardSdkPeer strict workerDone worker)
                                                     (guardSdkPeer strict (fun _ -> true) client)
                                    else pumpRingPair worker client
                                client.ClosePeer ()
                                finished
                        worker.ClosePeer ()
                        outcome
            // Still open only if a session failed before it bound its end.
            closeOwnedRing workerRing
            closeOwnedRing clientRing
            result

/// Run a worker and a client in separate roots, joined by one direct ring that
/// the worker sees as dedicated to lane 1. Returns the client's exit code, which
/// may be nonzero; a fault in either guest, a deadlock or running past
/// ringPairLimitMs is an Error. Blocks until then. Both guests are gone on return.
let runRingPair (gate: Ring3Gate) (workerElf: byte[]) (clientElf: byte[]) : Result<int64, string> =
    runRingPairAs RuntimeGuest gate workerElf clientElf

let openPackagedVfsWorker (gate: Ring3Gate) (elfBytes: byte[]) (pkg: byte[] option) (reqPath: string) (respPath: string) : Result<VfsWorkerSession, string> =
    match runWithPkgCore gate elfBytes pkg RuntimeGuest (Some (reqPath, respPath)) 0 None None None None None None NoRing with
    | Ok (Some (VfsWorker sess)) -> Ok sess
    | Ok _ -> Error "vfs worker did not return session"
    | Error msg -> Error msg

let openVfsWorker (gate: Ring3Gate) (elfBytes: byte[]) (reqPath: string) (respPath: string) : Result<VfsWorkerSession, string> =
    openPackagedVfsWorker gate elfBytes None reqPath respPath

// Decode a RawSurface.RawInput scalar into the Gpu/1 poll_event ABI tuple:
//   (kind, code, value, mods)
//   kind: 0=none, 1=key, 2=pointer_move, 3=pointer_btn, 4=close_requested, 5=focus, 6=wheel
let decodeRawInputForGpu (ri: RawSurface.RawInput) : struct (int64 * int64 * int64 * int64) =
    let s = ri.Scalar
    if s = 0 then struct (0L, 0L, 0L, 0L)
    elif s < 0 then struct (4L, 0L, 0L, 0L)
    else
        let tag = (s >>> 24) &&& 0xFF
        if tag = 1 then
            // key: value in bits 16..17, evdev code in bits 0..15
            struct (1L, int64 (s &&& 0xFFFF), int64 ((s >>> 16) &&& 0x3), int64 ri.Mods)
        elif tag = 2 then
            // pointer_move: x in bits 0..11, y in bits 12..23
            struct (2L, int64 (s &&& 0xFFF), int64 ((s >>> 12) &&& 0xFFF), 0L)
        elif tag = 3 then
            // pointer_btn: value in bits 16..17, evdev code in bits 0..15
            struct (3L, int64 (s &&& 0xFFFF), int64 ((s >>> 16) &&& 0x3), 0L)
        elif tag = 4 then
            // wheel: signed 12-bit vertical (bits 0..11), horizontal (bits 12..23)
            let rv = s &&& 0xFFF
            let rh = (s >>> 12) &&& 0xFFF
            let sv = if rv >= 0x800 then rv - 0x1000 else rv
            let sh = if rh >= 0x800 then rh - 0x1000 else rh
            struct (6L, int64 sv, int64 sh, 0L)
        elif tag = 5 then
            // focus: bit 0 is in/out
            struct (5L, 0L, int64 (s &&& 1), 0L)
        elif tag = 6 then
            // close_requested
            struct (4L, 0L, 0L, 0L)
        else
            struct (0L, 0L, 0L, 0L)

let runWithGpuWindowEvents
    (gate: Ring3Gate)
    (elfGrant: FrozenBuf)
    (elfSize: int<bytes>)
    (presentFn: byte[] -> int -> int -> bool)
    (pollEventFnOpt: (unit -> struct (int64 * int64 * int64 * int64)) option)
    (stepLimit: int)
    : unit =
    let grantLen = bufFrozenLength elfGrant
    if elfGrant = noFrozenBuf || int elfSize < 64 || grantLen < int elfSize then
        if elfGrant <> noFrozenBuf then bufFrozenRelease elfGrant
        fail "missing or truncated GPU window ELF"
    else
        let elfBytesOpt = bufFrozenBytes elfGrant (int elfSize)
        bufFrozenRelease elfGrant
        match elfBytesOpt with
        | None -> fail "failed to copy GPU window ELF from FrozenBuf"
        | Some elfBytes ->
            match runWithPkgCore gate elfBytes None RuntimeGuest None 0 None None None (Some presentFn) pollEventFnOpt (Some stepLimit) NoRing with
            | Ok _ -> ()
            | Error _ -> ()

let runWithGpuWindow (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) (presentFn: byte[] -> int -> int -> bool) (stepLimit: int) : unit =
    runWithGpuWindowEvents gate elfGrant elfSize presentFn None stepLimit

let runWithNetAndBlk (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) (pkgGrantBuf: FrozenBuf) (pkgBufSize: int<bytes>) (netEpOpt: NetEndpoint option) (blkCapOpt: BlockCap.BlockCap option) : unit =
    let guestMode = readFwStringTrimmed "opt/fsc/pal-guest-mode" 63
    let runtimeMode = guestMode = "runtime"
    // ring-pair: pal-guest is the client ELF, pal-pkg the worker ELF.
    // The sdk-render modes are the same pair without stores; -virgl also requires VirGL.
    let pairMode =
        if guestMode = "sdk-render" then SdkRenderGuest
        elif guestMode = "sdk-render-virgl" then SdkRenderVirglGuest
        else RuntimeGuest
    let sdkRenderMode = pairMode <> RuntimeGuest
    let ringPairMode = sdkRenderMode || guestMode = "ring-pair"
    let maxRingElfBytes = 67108864 // 64 MiB, the kernel's pal-guest load cap
    let failGuest (msg: string) : unit =
        if ringPairMode then
            putS (if sdkRenderMode then "[SDK-RENDER] error=" else "[RING-PAIR] error=")
            putS msg
            nl ()
        else fail msg
    let grantLen = bufFrozenLength elfGrant
    let pkgSizeOk =
        if ringPairMode then int pkgBufSize >= 64 && int pkgBufSize <= maxRingElfBytes
        else runtimeMode && int pkgBufSize >= 8
    let rpkBytesOpt =
        if pkgSizeOk && pkgGrantBuf <> noFrozenBuf && bufFrozenLength pkgGrantBuf >= int pkgBufSize then
            let b = bufFrozenBytes pkgGrantBuf (int pkgBufSize)
            bufFrozenRelease pkgGrantBuf
            b
        else
            if pkgGrantBuf <> noFrozenBuf then bufFrozenRelease pkgGrantBuf
            None
    if elfGrant = noFrozenBuf || int elfSize < 64 || grantLen < int elfSize || (ringPairMode && int elfSize > maxRingElfBytes) then
        if elfGrant <> noFrozenBuf then bufFrozenRelease elfGrant
        match netEpOpt with
        | Some ep -> netCloseEndpoint ep
        | None -> ()
        failGuest (if ringPairMode then "missing, truncated or oversized opt/fsc/pal-guest client ELF" else "missing or truncated opt/fsc/pal-guest ELF")
    else
        let elfBytesOpt = bufFrozenBytes elfGrant (int elfSize)
        bufFrozenRelease elfGrant
        match elfBytesOpt with
        | None ->
            match netEpOpt with
            | Some ep -> netCloseEndpoint ep
            | None -> ()
            failGuest "failed to copy pal-guest ELF from FrozenBuf"
        | Some clientBytes when ringPairMode ->
            // The pair gets no network grant.
            match netEpOpt with
            | Some ep -> netCloseEndpoint ep
            | None -> ()
            match rpkBytesOpt with
            | None -> failGuest "missing, truncated or oversized opt/fsc/pal-pkg worker ELF"
            | Some workerBytes ->
                match runRingPairAs pairMode gate workerBytes clientBytes with
                | Ok code ->
                    putS (if sdkRenderMode then "[SDK-RENDER] exit=" else "[RING-PAIR] exit=")
                    putd (int code)
                    nl ()
                | Error msg -> failGuest msg
        | Some elfBytes ->
            let mode = if runtimeMode then RuntimeGuest else SyscallProbe
            match runWithPkgCore gate elfBytes rpkBytesOpt mode None 0 None netEpOpt blkCapOpt None None None NoRing with
            | Ok _ -> ()
            | Error _ -> ()

let runWithPkg (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) (pkgGrantBuf: FrozenBuf) (pkgBufSize: int<bytes>) : unit =
    runWithNetAndBlk gate elfGrant elfSize pkgGrantBuf pkgBufSize None None

let run (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) : unit =
    runWithPkg gate elfGrant elfSize noFrozenBuf 0<bytes>
