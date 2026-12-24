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
// servicing all 30 RBT_SYS_* capability syscalls (user/dotnet-pal/rbt_pal.h),
// including capability-scoped VfsScope file/dir/rename/truncate/revoke handles (os/vfs_scope.fs).
// ============================================================================

// Syscall numbers matching user/dotnet-pal/rbt_pal.h byte-for-byte.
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
let private sysPkgOpenAsset = 0x100CL
[<Literal>]
let private sysExit = 0x100DL
[<Literal>]
let private sysAllocDualCode = 0x100EL
[<Literal>]
let private sysWriteDualCode = 0x100FL
[<Literal>]
let private sysSealCodeRx = 0x1010L
[<Literal>]
let private sysPkgReadAsset = 0x1011L
[<Literal>]
let private sysPkgCloseAsset = 0x1012L
[<Literal>]
let private sysWriteLog = 0x1013L
[<Literal>]
let private sysVfsOpen = 0x1014L
[<Literal>]
let private sysVfsRead = 0x1015L
[<Literal>]
let private sysVfsWrite = 0x1016L
[<Literal>]
let private sysVfsStat = 0x1017L
[<Literal>]
let private sysVfsClose = 0x1018L
[<Literal>]
let private sysVfsUnlink = 0x1019L
[<Literal>]
let private sysVfsMkdir = 0x101AL
[<Literal>]
let private sysVfsList = 0x101BL
[<Literal>]
let private sysVfsRevoke = 0x101CL
[<Literal>]
let private sysVfsRename = 0x101DL
[<Literal>]
let private sysVfsTruncate = 0x101EL
[<Literal>]
let private sysRegisterSigHandler = 0x101FL
[<Literal>]
let private sysSigreturn = 0x1020L
[<Literal>]
let private sysThreadSignal = 0x1021L
[<Literal>]
let private sysSurfaceMap = 0x1023L
[<Literal>]
let private sysMemfdCreate = 0x1024L
[<Literal>]
let private sysMemfdMap = 0x1025L
[<Literal>]
let private sysBlkInfo = 0x1026L
[<Literal>]
let private sysBlkRead = 0x1027L
[<Literal>]
let private sysBlkWrite = 0x1028L
[<Literal>]
let private sysBlkFlush = 0x1029L
[<Literal>]
let private sysNetTcpListen = 0x102AL
[<Literal>]
let private sysNetTcpAccept = 0x102BL
[<Literal>]
let private sysNetTcpRecv = 0x102CL
[<Literal>]
let private sysNetTcpSend = 0x102DL
[<Literal>]
let private sysNetTcpClose = 0x102EL
[<Literal>]
let private sysNetTcpPoll = 0x102FL
[<Literal>]
let private sysNetStatus = 0x1030L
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
let private shmSendFlagMove = 1L
let mutable private nextChanOwnerId = 1L
[<Literal>]
let private chanCapDefault = 6L
[<Literal>]
let private chanWaitSentinelVa = -1L
[<Literal>]
let private surfaceCapDefault = 7L
[<Literal>]
let private blkCapDefault = 8L
[<Literal>]
let private netCapDefault = 9L
[<Literal>]
let private surfaceFmtBgra8888 = 1u
[<Literal>]
let private maxMemfdHandles = 128
[<Literal>]
let private maxMemfdPages = 16384 // 64 MiB cap per memfd SharedRegion

// Negated error codes matching user/dotnet-pal/rbt_pal.h.
[<Literal>]
let private errPerm = -1L
[<Literal>]
let private errNoEnt = -2L
[<Literal>]
let private errIntr = -4L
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
    PumpUntilPending: int -> Result<unit, string>
    Close: unit -> unit
}

/// Reusable ring-3 GUI worker session backed by a Bgra8888 Surface/1 framebuffer and unified OsChan (CHN1).
type SurfaceWorkerSession = {
    Channel: OsChan.ChanEnd
    Width: int
    Height: int
    Stride: int
    PumpSlice: int -> Result<bool, string>
    CopySurfaceRect: KPtr -> int -> int -> int -> int -> bool
    Close: unit -> unit
}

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

type private WorkerResult =
    | VfsWorker of VfsWorkerSession
    | ChanWorker of ChanWorkerSession
    | SurfaceWorker of SurfaceWorkerSession

type private PalNetSock = {
    mutable SockId: int64
    mutable IsListen: bool
    mutable Eof: bool
    mutable Closed: bool
    mutable RxOff: int
    RxChunks: ResizeArray<byte[]>
}

type private PalNetState = {
    Ep: NetEndpoint
    Socks: PalNetSock[]
    AcceptQueue: ResizeArray<struct (int64 * uint32 * uint16)>
    mutable Opened: bool
    mutable OpenAck: bool
    mutable LocalIp: uint32
    mutable GwIp: uint32
    mutable HasLease: bool
    mutable ListenReplyReady: bool
    mutable ListenReplySock: int64
    mutable ListenReplyStatus: int64
}

let private palNetCreate (ep: NetEndpoint) : PalNetState =
    let socks = Array.init 16 (fun _ -> { SockId = -1L; IsListen = false; Eof = false; Closed = false; RxOff = 0; RxChunks = ResizeArray<byte[]>() })
    { Ep = ep
      Socks = socks
      AcceptQueue = ResizeArray<struct (int64 * uint32 * uint16)>()
      Opened = false
      OpenAck = false
      LocalIp = 0u
      GwIp = 0u
      HasLease = false
      ListenReplyReady = false
      ListenReplySock = -1L
      ListenReplyStatus = -1L }

let private palNetFindSock (st: PalNetState) (sockId: int64) : PalNetSock option =
    let mutable found : PalNetSock option = None
    let mutable i = 0
    while i < st.Socks.Length && found.IsNone do
        if st.Socks.[i].SockId = sockId then found <- Some st.Socks.[i]
        i <- i + 1
    found

let private palNetAllocSock (st: PalNetState) (sockId: int64) (isListen: bool) : PalNetSock option =
    match palNetFindSock st sockId with
    | Some s ->
        s.IsListen <- isListen
        s.Eof <- false
        s.Closed <- false
        s.RxOff <- 0
        s.RxChunks.Clear()
        Some s
    | None ->
        let mutable found : PalNetSock option = None
        let mutable i = 0
        while i < st.Socks.Length && found.IsNone do
            if st.Socks.[i].SockId < 0L then
                let s = st.Socks.[i]
                s.SockId <- sockId
                s.IsListen <- isListen
                s.Eof <- false
                s.Closed <- false
                s.RxOff <- 0
                s.RxChunks.Clear()
                found <- Some s
            i <- i + 1
        found

let private palNetHandleMsg (st: PalNetState) (h: int) : unit =
    let m = netMsgOf h
    let op = int m.op
    if op = nmOpen then
        st.OpenAck <- true
    elif op = nmStatus then
        if m.status > 0L && m.ip <> 0L then
            st.LocalIp <- uint32 m.ip
            st.GwIp <- uint32 m.arg
            st.HasLease <- true
            putS "[PAL-NET] lease ip=0x"
            putxL (int64 st.LocalIp)
            putS " gw=0x"
            putxL (int64 st.GwIp)
            putS " cfg="
            putd (int m.status)
            nl ()
    elif op = nmTcpListen then
        st.ListenReplySock <- m.sock
        st.ListenReplyStatus <- m.status
        st.ListenReplyReady <- true
        putS "[PAL-NET] listen reply sock="
        putd (int m.sock)
        putS " status="
        putd (int m.status)
        nl ()
        if m.status = 0L && m.sock >= 0L then
            palNetAllocSock st m.sock true |> ignore
    elif op = nmTcpAccept then
        if m.status = 0L && m.arg >= 0L then
            palNetAllocSock st m.arg false |> ignore
            st.AcceptQueue.Add (struct (m.arg, uint32 m.ip, uint16 m.port))
            putS "[PAL-NET] accept sock="
            putd (int m.arg)
            putS " port="
            putd (int m.port)
            nl ()
    elif op = nmTcpData then
        let len = int m.len
        if len > 0 && len <= netMaxData then
            match palNetFindSock st m.sock with
            | Some s ->
                let chunk = Array.zeroCreate<byte> len
                let src = netData h
                let mutable k = 0
                while k < len do
                    chunk.[k] <- byte (kRd8 src (k * 1<bytes>))
                    k <- k + 1
                s.RxChunks.Add chunk
            | None -> ()
    elif op = nmTcpEof then
        match palNetFindSock st m.sock with
        | Some s -> s.Eof <- true
        | None -> ()
    elif op = nmTcpClosed then
        match palNetFindSock st m.sock with
        | Some s ->
            s.Closed <- true
            s.Eof <- true
        | None -> ()
    bufRelease h

let private palNetDrain (st: PalNetState) : unit =
    let mutable go = true
    while go do
        let h = netTryRecv st.Ep
        if h <= 0 then
            go <- false
        else
            palNetHandleMsg st h

let private palNetWaitAndDrain (st: PalNetState) (ms: int64<ms>) : unit =
    let h = syncUntil (netRecvEvent st.Ep) (deadlineInMs ms)
    if h > 0 && netTake st.Ep h = 1 then
        palNetHandleMsg st h
    palNetDrain st

let private palNetEnsureOpen (st: PalNetState) : bool =
    if st.OpenAck then true
    else
        if not st.Opened then
            if netOpen st.Ep = 1 then
                st.Opened <- true
        if not st.Opened then false
        else
            let lim = deadlineInMs 3000L<ms>
            while not st.OpenAck && not (deadlinePassed lim) do
                palNetDrain st
                if not st.OpenAck then
                    palNetWaitAndDrain st 20L<ms>
            st.OpenAck

let private palNetQueryStatus (st: PalNetState) : bool =
    if not (palNetEnsureOpen st) then false
    else
        palNetDrain st
        if st.HasLease then true
        else
            for nd = 0 to 3 do
                if not st.HasLease then
                    let h = netMsgAlloc nmStatus
                    if h > 0 then
                        let mutable m = netMsgOf h
                        m.nd <- int64 nd
                        if netSend st.Ep h = 1 then
                            let lim = deadlineInMs 50L<ms>
                            while not st.HasLease && not (deadlinePassed lim) do
                                palNetDrain st
                                if not st.HasLease then
                                    palNetWaitAndDrain st 5L<ms>
                        else
                            bufRelease h
            st.HasLease

let private palNetCloseAll (st: PalNetState) : unit =
    for i = 0 to st.Socks.Length - 1 do
        let s = st.Socks.[i]
        if s.SockId >= 0L then
            let h = netMsgAlloc nmTcpClose
            if h > 0 then
                let mutable m = netMsgOf h
                m.sock <- s.SockId
                if netSend st.Ep h <> 1 then bufRelease h
            s.SockId <- -1L
            s.RxChunks.Clear()
    netCloseEndpoint st.Ep

let private runWithPkgCore
    (gate: Ring3Gate)
    (elfBytes: byte[])
    (rpkBytesOpt: byte[] option)
    (runtimeMode: bool)
    (vfsChannel: (string * string) option)
    (chanRingBytes: int)
    (surfaceCfg: (int * int) option)
    (netEpOpt: NetEndpoint option)
    (wantBlk: bool)
    : Result<WorkerResult option, string> =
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
                let surfVa = userWindowBase + 0x1F000000L
                let memfdArenaBase = if runtimeMode then mmapArenaBase + 0x020000000000L else 0L
                let memfdArenaEnd = if runtimeMode then mmapArenaBase + 0x028000000000L else 0L
                let shmArenaBase = if runtimeMode then mmapArenaBase + 0x028000000000L else userWindowBase + 0x20000000L
                let shmArenaEnd = if runtimeMode then mmapArenaBase + 0x03F000000000L else userWindowBase + 0x30000000L

                let mutable overlap = false
                let mutable elfPages = 0
                let mutable si = 0
                while si < elfSegs.Length do
                    let s = elfSegs.[si]
                    elfPages <- elfPages + s.Pages
                    if rangesOverlap s.UserVa s.Pages mainStackVa stackPages ||
                       rangesOverlap s.UserVa s.Pages heapPoolVa heapArenaPages ||
                       rangesOverlap s.UserVa s.Pages dualVaBase dualPages ||
                       (surfPages > 0 && rangesOverlap s.UserVa s.Pages surfVa surfPages) then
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
                    let maxSteps = if runtimeMode then runtimeMaxSchedulerSteps else maxSchedulerSteps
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
                            let extraSurfSegs = if surfPages > 0 then 1 else 0
                            let allSegs = Array.zeroCreate<SegmentSpec> (elfSegs.Length + 1 + extraHeapSegs + extraSoSegs + extraSurfSegs)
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
                            if surfPages > 0 then
                                allSegs.[elfSegs.Length + 1 + extraHeapSegs + extraSoSegs] <- {
                                    UserVa = surfVa
                                    Pages = surfPages
                                    Kind = PrivateRwNx
                                    InitialBytes = None
                                }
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
                                    match spawnThread sb entryVa mainStackTop pkgCapHandle with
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

                                        let assetIds = Array.create maxOpenAssets 0L
                                        let assetBufs = Array.create maxOpenAssets noFrozenBuf
                                        let assetBytes = Array.create maxOpenAssets ([||] : byte[])
                                        let assetHasBytes = Array.zeroCreate<bool> maxOpenAssets
                                        let mutable nextAssetId = 1L
                                        let vfsFdIds = Array.create vfsFdsLimit 0L
                                        let vfsFdCaps = Array.create vfsFdsLimit 0L
                                        let vfsFdPaths = Array.create vfsFdsLimit ""
                                        let vfsFdRights = Array.create vfsFdsLimit 0L
                                        let mutable nextVfsFd = 1L
                                        let chanOwnerId =
                                            let oid = nextChanOwnerId
                                            nextChanOwnerId <- oid + 1L
                                            oid
                                        let workerHostChanOpt, workerGuestChanOpt =
                                            if chanRingBytes > 0 then
                                                let (hEnd, gEnd) = OsChan.createPair OsChan.EndRing0 OsChan.EndRing3 chanRingBytes OsChan.DefaultCapQueueSlots
                                                Some hEnd, Some gEnd
                                            else None, None
                                        let lookupGuestChan (h: int64) : OsChan.ChanEnd option =
                                            if h = chanCapDefault then workerGuestChanOpt
                                            else OsChan.lookupHandle chanOwnerId h
                                        let mutable workerRespReady = false
                                        let threads = ResizeArray<UserThread>()
                                        let threadFutexDeadlines = ResizeArray<int64>()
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
                                        let mutable faultInfo : (int * int64 * int64) option = None
                                        let mutable faultRip = 0L
                                        let mutable killedInfo = false
                                        let mutable deadlocked = false
                                        let rngFallback : RngFallback = { Seed = 0UL; Warned = false }
                                        let memfdHandles : SharedRegion option[] = Array.create maxMemfdHandles None
                                        let mutable memfdNextVa = memfdArenaBase
                                        let mutable shmNextVa = shmArenaBase
                                        let netStateOpt : PalNetState option =
                                            match netEpOpt with
                                            | Some ep -> Some (palNetCreate ep)
                                            | None -> None
                                        let mutable blkHandle = 0
                                        let mutable blkDma = 0
                                        let mutable blkBs = 0
                                        let mutable blkTotal4k = 0L
                                        let mutable blkWritable = 0
                                        let blkChunkMax = 16
                                        if wantBlk then
                                            let scanLim = deadlineInMs 10000L<ms>
                                            while partScanDone = 0 && not (deadlinePassed scanLim) do
                                                syncUntil Never (deadlineInMs 10L<ms>) |> ignore
                                            let pi = partFindName "FSCVM-pgdata"
                                            if pi >= 0 then
                                                let h = bdevOpen pi
                                                if h <> 0 then
                                                    let bs = hBs h
                                                    let dma = bdevBufAlloc (blkChunkMax * 4096)
                                                    if (bs = 512 || bs = 4096) && dma <> 0 then
                                                        blkHandle <- h
                                                        blkDma <- dma
                                                        blkBs <- bs
                                                        blkTotal4k <- (hBlocks64 h * int64 bs) / 4096L
                                                        blkWritable <- if partWritable pi = 1 then 1 else 0
                                                        putS "[PAL-PROBE] Block/1 attached FSCVM-pgdata pi="
                                                        putd pi
                                                        putS " bs="
                                                        putd bs
                                                        putS " blocks4k="
                                                        putd (int blkTotal4k)
                                                        putS " wr="
                                                        putd blkWritable
                                                        nl ()
                                                    else
                                                        if dma <> 0 then bdevBufFree dma
                                                        bdevClose h
                                            else
                                                putS "[PAL-PROBE] Block/1: FSCVM-pgdata partition not found (RAM fallback)\n"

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

                                        let lookupPage (va: int64) : PageLookup =
                                            let poolEnd = heapPoolVa + int64 heapArenaPages * pageBytes64
                                            let dualEnd = dualVaBase + int64 dualPages * pageBytes64
                                            if va >= heapPoolVa && va < poolEnd then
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

                                        let findAssetSlot (handle: int64) : int =
                                            if handle <= 0L then -1
                                            else
                                                let mutable found = -1
                                                let mutable i = 0
                                                while i < maxOpenAssets && found < 0 do
                                                    if assetIds.[i] = handle && (assetBufs.[i] <> noFrozenBuf || assetHasBytes.[i]) then
                                                        found <- i
                                                    i <- i + 1
                                                found

                                        let findFreeAssetSlot () : int =
                                            let mutable found = -1
                                            let mutable i = 0
                                            while i < maxOpenAssets && found < 0 do
                                                if assetIds.[i] = 0L && assetBufs.[i] = noFrozenBuf && not assetHasBytes.[i] then
                                                    found <- i
                                                i <- i + 1
                                            found

                                        let releaseAllAssets () : unit =
                                            let mutable i = 0
                                            while i < maxOpenAssets do
                                                if assetBufs.[i] <> noFrozenBuf then
                                                    bufFrozenRelease assetBufs.[i]
                                                    assetBufs.[i] <- noFrozenBuf
                                                assetBytes.[i] <- [||]
                                                assetHasBytes.[i] <- false
                                                assetIds.[i] <- 0L
                                                i <- i + 1

                                        let findVfsFdSlot (capHandle: int64) (fd: int64) : int =
                                            if fd <= 0L then -1
                                            else
                                                let mutable found = -1
                                                let mutable i = 0
                                                while i < vfsFdsLimit && found < 0 do
                                                    if vfsFdIds.[i] = fd && vfsFdCaps.[i] = capHandle then
                                                        found <- i
                                                    i <- i + 1
                                                found

                                        let findFreeVfsFdSlot () : int =
                                            let mutable found = -1
                                            let mutable i = 0
                                            while i < vfsFdsLimit && found < 0 do
                                                if vfsFdIds.[i] = 0L then
                                                    found <- i
                                                i <- i + 1
                                            found

                                        let closeAllVfsFds () : unit =
                                            let mutable i = 0
                                            while i < vfsFdsLimit do
                                                vfsFdIds.[i] <- 0L
                                                vfsFdCaps.[i] <- 0L
                                                vfsFdPaths.[i] <- ""
                                                vfsFdRights.[i] <- 0L
                                                i <- i + 1

                                        let resolveVfsGrant (capHandle: int64) : VfsScope.Grant option =
                                            if capHandle = vfsCapHandle then Some vfsGrant
                                            elif capHandle = vfsChildCapHandle then Some vfsChildGrant
                                            elif capHandle = vfsGrandchildCapHandle then Some vfsGrandchildGrant
                                            else None

                                        let recordVfsRevoked (capHandle: int64) (bit: int) : unit =
                                            if capHandle = vfsChildCapHandle then
                                                vfsRevokedOpsMask <- vfsRevokedOpsMask ||| bit
                                            elif capHandle = vfsGrandchildCapHandle then
                                                vfsGcRevokedOpsMask <- vfsGcRevokedOpsMask ||| bit

                                        let readAndValidateVfsPath (pathPtr: int64) (pathLen64: int64) (allowEmpty: bool) : Result<string, int64> =
                                            if pathLen64 < 0L || pathLen64 > maxVfsPathBytes then
                                                Error errInval
                                            elif pathLen64 = 0L then
                                                if allowEmpty then Ok "" else Error errInval
                                            elif pathPtr = 0L then
                                                Error errInval
                                            else
                                                let pLen = int pathLen64
                                                let pBuf = Array.zeroCreate<byte> pLen
                                                match readGuest sb pathPtr pBuf 0 pLen with
                                                | Error e -> Error (mapUserProcessErr e)
                                                | Ok () ->
                                                    let vErr = validateVfsPathBytes pBuf pLen allowEmpty
                                                    if vErr <> 0L then
                                                        if vErr = errPerm then
                                                            sawVfsPathEscapeRejected <- true
                                                        Error vErr
                                                    else
                                                        match bytesToAsciiString pBuf pLen with
                                                        | None -> Error errNoMem
                                                        | Some s -> Ok s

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
                                                let hitsMemfd = memfdArenaBase > 0L && va < memfdArenaEnd && va + span > memfdArenaBase
                                                let hitsShm = shmArenaBase > 0L && va < shmArenaEnd && va + span > shmArenaBase
                                                inArena && not hitsMemfd && not hitsShm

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

                                        let allocHeap (pageCount: int) (perm: PagePerm) : int64 =
                                            if pageCount <= 0 || pageCount > heapArenaPages then
                                                errInval
                                            elif perm = ExecRead then
                                                match allocDualChecked 0L pageCount with
                                                | Ok (struct (_, va)) -> va
                                                | Error err -> err
                                            elif runtimeMode then
                                                let va = findVmaHole pageCount
                                                if va < 0L then errNoMem
                                                else
                                                    match allocVirtualRegion sb va pageCount perm with
                                                    | Error e -> mapUserProcessErr e
                                                    | Ok _ ->
                                                        insertVmaSorted va pageCount
                                                        poolPagesUsed <- poolPagesUsed + pageCount
                                                        va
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
                                                if runtimeMode && userVa >= memfdArenaBase && userVa < memfdArenaEnd then
                                                    match unmapSharedRegion sb userVa with
                                                    | Ok () -> 0L
                                                    | Error e -> mapUserProcessErr e
                                                elif userVa >= heapPoolVa && userVa < poolEnd then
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
                                                            let isMemfdArenaRange =
                                                                runtimeMode && memfdArenaBase > 0L && rdi >= memfdArenaBase && rangeEnd <= memfdArenaEnd
                                                            let isShmArenaRange =
                                                                shmArenaBase > 0L && rdi < shmArenaEnd && rangeEnd > shmArenaBase
                                                            let isLazyArenaRange =
                                                                runtimeMode && mmapArenaBase > 0L && rdi >= mmapArenaBase && rangeEnd <= mmapArenaBase + int64 runtimeMmapArenaPages * pageBytes64 && not isMemfdArenaRange && not isShmArenaRange
                                                            let mutable valErr = 0L
                                                            let mutable oldProt = protNoAccess
                                                            let isSealedDirectDual =
                                                                let sd = findSoDualSlotByVa rdi
                                                                sd >= 0 && dualStates.[sd] = dualStateSealed && rangeEnd <= dualDirectVas.[sd] + int64 dualPageCounts.[sd] * pageBytes64
                                                            if isShmArenaRange then
                                                                valErr <- errAcces
                                                            elif isLazyArenaRange || isMemfdArenaRange || isSoRoLazy then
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
                                                                            if not isLazyArenaRange && not isMemfdArenaRange && not isSoRoLazy then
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
                                                elif rax = sysFutexWait then
                                                    if not th.InSignalFrame && (th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask) <> 0L then
                                                        errIntr
                                                    else
                                                        let expected = int32 (rsi &&& 0xFFFFFFFFL)
                                                        match futexWait sb th rdi expected with
                                                        | Ok true ->
                                                            let idx = findThreadIndex th
                                                            if idx >= 0 then
                                                                if rdx <> 0L then
                                                                    let u = uint64 rdx / 1000UL
                                                                    let tmoUs = if u = 0UL then 1L elif u > 3600000000UL then 3600000000L else int64 u
                                                                    threadFutexDeadlines.[idx] <- int64 (nowUs ()) + tmoUs
                                                                else
                                                                    threadFutexDeadlines.[idx] <- 0L
                                                            0L
                                                        | Ok false -> errAgain
                                                        | Error e -> mapUserProcessErr e
                                                elif rax = sysSurfaceMap then
                                                    if surfPages <= 0 || rdi <> surfaceCapDefault then
                                                        errPerm
                                                    elif rsi = 0L then
                                                        errInval
                                                    else
                                                        let b = Array.zeroCreate<byte> 32
                                                        putI64LE b 0 surfVa
                                                        putU32LE b 8 (int64 surfW)
                                                        putU32LE b 12 (int64 surfH)
                                                        putU32LE b 16 (int64 surfStride)
                                                        putU32LE b 20 (int64 surfaceFmtBgra8888)
                                                        putU32LE b 24 (int64 surfBytes)
                                                        putU32LE b 28 0L
                                                        match writeGuest sb rsi b 0 32 with
                                                        | Error e -> mapUserProcessErr e
                                                        | Ok () -> 0L
                                                elif rax = sysMemfdCreate then
                                                    if not runtimeMode then errNoSys
                                                    elif rdi <= 0L || rdi > int64 maxMemfdPages then errInval
                                                    else
                                                        let mutable freeSlot = -1
                                                        let mutable mi = 0
                                                        while mi < maxMemfdHandles && freeSlot < 0 do
                                                            if memfdHandles.[mi].IsNone then freeSlot <- mi
                                                            mi <- mi + 1
                                                        if freeSlot < 0 then errNoMem
                                                        else
                                                            match createSharedRegion root (int rdi) with
                                                            | Error e -> mapUserProcessErr e
                                                            | Ok sr ->
                                                                memfdHandles.[freeSlot] <- Some sr
                                                                int64 freeSlot
                                                elif rax = sysMemfdMap then
                                                    if not runtimeMode then errNoSys
                                                    elif rdi < 0L || rdi >= int64 maxMemfdHandles then errInval
                                                    elif rdx < 0L || r10 <= 0L || r10 > int64 maxMemfdPages || r9 = 0L then errInval
                                                    else
                                                        match memfdHandles.[int rdi], protToPerm r8 with
                                                        | None, _ -> errNoEnt
                                                        | _, None -> errAcces
                                                        | Some sr, Some perm ->
                                                            let targetVa =
                                                                if rsi <> 0L then rsi
                                                                else
                                                                    let needed = r10 * pageBytes64
                                                                    if memfdNextVa + needed <= memfdArenaEnd then
                                                                        let v = memfdNextVa
                                                                        memfdNextVa <- memfdNextVa + needed
                                                                        v
                                                                    else 0L
                                                            if targetVa = 0L || (targetVa &&& 4095L) <> 0L then errNoMem
                                                            else
                                                                match mapSharedRegion sb sr targetVa (int rdx) (int r10) perm with
                                                                | Error e -> mapUserProcessErr e
                                                                | Ok _ ->
                                                                    let b = Array.zeroCreate<byte> 8
                                                                    putI64LE b 0 targetVa
                                                                    match writeGuest sb r9 b 0 8 with
                                                                    | Error e ->
                                                                        unmapSharedRegion sb targetVa |> ignore
                                                                        mapUserProcessErr e
                                                                    | Ok () -> 0L
                                                elif rax = sysBlkInfo then
                                                    if rdi <> blkCapDefault || blkHandle = 0 then errNoEnt
                                                    elif rsi = 0L then errInval
                                                    else
                                                        let b = Array.zeroCreate<byte> 16
                                                        putI64LE b 0 blkTotal4k
                                                        putU32LE b 8 4096L
                                                        putU32LE b 12 (int64 blkWritable)
                                                        match writeGuest sb rsi b 0 16 with
                                                        | Error e -> mapUserProcessErr e
                                                        | Ok () -> 0L
                                                elif rax = sysBlkRead then
                                                    if rdi <> blkCapDefault || blkHandle = 0 then errNoEnt
                                                    elif rsi < 0L || rdx <= 0L || rdx > 1024L || r10 = 0L then errInval
                                                    elif rsi > blkTotal4k || rdx > blkTotal4k - rsi then errInval
                                                    else
                                                        let dmaPtr = bufAddrK (bufH blkDma)
                                                        let totalCnt = int rdx
                                                        let spb4k = 4096 / blkBs
                                                        let mutable doneCnt = 0
                                                        let mutable ioErr = 0L
                                                        let tmp = Array.zeroCreate<byte> (blkChunkMax * 4096)
                                                        while doneCnt < totalCnt && ioErr = 0L do
                                                            let chunk = min (totalCnt - doneCnt) blkChunkMax
                                                            let bytes = chunk * 4096
                                                            let devLba = (rsi + int64 doneCnt) * int64 spb4k
                                                            let devCnt = chunk * spb4k
                                                            if bdevIo64 blkHandle BDEV_READ devLba devCnt blkDma 0 <> 0 then
                                                                ioErr <- errInval
                                                            else
                                                                let mutable bi = 0
                                                                while bi < bytes do
                                                                    tmp.[bi] <- byte (kRd8 dmaPtr (bi * 1<bytes>))
                                                                    bi <- bi + 1
                                                                match writeGuest sb (r10 + int64 doneCnt * 4096L) tmp 0 bytes with
                                                                | Error e -> ioErr <- mapUserProcessErr e
                                                                | Ok () -> doneCnt <- doneCnt + chunk
                                                        ioErr
                                                elif rax = sysBlkWrite then
                                                    if rdi <> blkCapDefault || blkHandle = 0 then errNoEnt
                                                    elif blkWritable = 0 then errPerm
                                                    elif rsi < 0L || rdx <= 0L || rdx > 1024L || r10 = 0L then errInval
                                                    elif rsi > blkTotal4k || rdx > blkTotal4k - rsi then errInval
                                                    else
                                                        let dmaPtr = bufAddrK (bufH blkDma)
                                                        let totalCnt = int rdx
                                                        let spb4k = 4096 / blkBs
                                                        let mutable doneCnt = 0
                                                        let mutable ioErr = 0L
                                                        let tmp = Array.zeroCreate<byte> (blkChunkMax * 4096)
                                                        while doneCnt < totalCnt && ioErr = 0L do
                                                            let chunk = min (totalCnt - doneCnt) blkChunkMax
                                                            let bytes = chunk * 4096
                                                            match readGuest sb (r10 + int64 doneCnt * 4096L) tmp 0 bytes with
                                                            | Error e -> ioErr <- mapUserProcessErr e
                                                            | Ok () ->
                                                                let mutable bi = 0
                                                                while bi < bytes do
                                                                    kWr8 dmaPtr (bi * 1<bytes>) (int tmp.[bi])
                                                                    bi <- bi + 1
                                                                let devLba = (rsi + int64 doneCnt) * int64 spb4k
                                                                let devCnt = chunk * spb4k
                                                                if bdevIo64 blkHandle BDEV_WRITE devLba devCnt blkDma 0 <> 0 then
                                                                    ioErr <- errInval
                                                                else
                                                                    doneCnt <- doneCnt + chunk
                                                        ioErr
                                                elif rax = sysBlkFlush then
                                                    if rdi <> blkCapDefault || blkHandle = 0 then errNoEnt
                                                    elif blkWritable = 0 then errPerm
                                                    elif bdevFlush blkHandle <> 0 then errInval
                                                    else 0L
                                                elif rax = sysNetStatus then
                                                    match netStateOpt with
                                                    | None -> errNoEnt
                                                    | Some st when rdi <> netCapDefault -> errPerm
                                                    | Some st ->
                                                        if not (palNetQueryStatus st) then errAgain
                                                        else
                                                            let mutable rc = 0L
                                                            if rsi <> 0L then
                                                                let b = Array.zeroCreate<byte> 4
                                                                putU32LE b 0 (int64 st.LocalIp)
                                                                match writeGuest sb rsi b 0 4 with
                                                                | Error e -> rc <- mapUserProcessErr e
                                                                | Ok () -> ()
                                                            if rc = 0L && rdx <> 0L then
                                                                let b = Array.zeroCreate<byte> 4
                                                                putU32LE b 0 (int64 st.GwIp)
                                                                match writeGuest sb rdx b 0 4 with
                                                                | Error e -> rc <- mapUserProcessErr e
                                                                | Ok () -> ()
                                                            rc
                                                elif rax = sysChanCreate then
                                                    if rsi = 0L || rdx = 0L then errInval
                                                    elif rdi < 0L || rdi > int64 OsChan.MaxRingBytes then errInval
                                                    else
                                                        let ringBytes = if rdi = 0L then OsChan.DefaultRingBytes else int rdi
                                                        let struct (ha, hb) = OsChan.createHandlePair chanOwnerId OsChan.EndRing3 OsChan.EndRing3 ringBytes
                                                        let ba = Array.zeroCreate<byte> 8
                                                        putI64LE ba 0 ha
                                                        match writeGuest sb rsi ba 0 8 with
                                                        | Error e ->
                                                            OsChan.closeHandle chanOwnerId ha |> ignore
                                                            OsChan.closeHandle chanOwnerId hb |> ignore
                                                            mapUserProcessErr e
                                                        | Ok () ->
                                                            let bb = Array.zeroCreate<byte> 8
                                                            putI64LE bb 0 hb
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
                                                                match OsChan.sendFramed ch (uint32 (rsi &&& 0xFFFFFFFFL)) buf with
                                                                | Ok n -> int64 n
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
                                                        if ready <> 0 || rdx <= 0L then
                                                            int64 ready
                                                        elif not th.InSignalFrame && (th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask) <> 0L then
                                                            errIntr
                                                        else
                                                            let idx = findThreadIndex th
                                                            if idx >= 0 then
                                                                let u = uint64 rdx / 1000UL
                                                                let tmoUs = if u = 0UL then 1L elif u > 3600000000UL then 3600000000L else int64 u
                                                                chanWaitHandles.[idx] <- rdi
                                                                chanWaitMasks.[idx] <- evMask
                                                                threadFutexDeadlines.[idx] <- int64 (nowUs ()) + tmoUs
                                                                th.State <- ThreadState.BlockedOnFutex chanWaitSentinelVa
                                                            0L
                                                elif rax = sysShmCreate then
                                                    // RBT_SYS_SHM_CREATE (0x1035): rdi=pages, rsi=rightsMask (0 -> Read|Write|Seal) -> shmHandle
                                                    if rdi <= 0L || rdi > int64 maxMemfdPages then errInval
                                                    elif (rsi &&& ~~~(int64 Shm.RightMaskAll)) <> 0L then errInval
                                                    else
                                                        let rightsRes =
                                                            if rsi = 0L then Shm.Ok Shm.fullRights
                                                            else Shm.rightsOfMask (int rsi)
                                                        match rightsRes with
                                                        | Shm.Err e -> mapShmErr e
                                                        | Shm.Ok rights ->
                                                            match Shm.create root (int rdi) rights with
                                                            | Shm.Err e -> mapShmErr e
                                                            | Shm.Ok cap -> Shm.registerHandle chanOwnerId cap
                                                elif rax = sysShmMap then
                                                    // RBT_SYS_SHM_MAP (0x1036): rdi=shmHandle, rsi=offsetPages, rdx=mapPages, r10=perm [, r8=hintVa] -> userVa
                                                    if rsi < 0L || rdx <= 0L || rdx > int64 maxMemfdPages then errInval
                                                    else
                                                        match Shm.lookupHandle chanOwnerId rdi, protToPerm r10 with
                                                        | None, _ -> errNoEnt
                                                        | _, None -> errAcces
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
                                                            else
                                                                match Shm.mapInto cap sb targetVa (int rsi) (int rdx) perm with
                                                                | Shm.Ok _ -> targetVa
                                                                | Shm.Err e -> mapShmErr e
                                                elif rax = sysShmUnmap then
                                                    // RBT_SYS_SHM_UNMAP (0x1037): rdi=userVa -> 0L or error
                                                    if rdi = 0L || (rdi &&& 4095L) <> 0L then errInval
                                                    else
                                                        match unmapSharedRegion sb rdi with
                                                        | Ok () -> 0L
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
                                                                if r8 = 0L then
                                                                    match OsChan.sendFramed ch tag buf with
                                                                    | Ok n -> int64 n
                                                                    | Error _ -> errPerm
                                                                else
                                                                    match Shm.lookupHandle chanOwnerId r8 with
                                                                    | None -> errNoEnt
                                                                    | Some cap ->
                                                                        match Shm.clone cap with
                                                                        | Shm.Err e -> mapShmErr e
                                                                        | Shm.Ok dup ->
                                                                            match OsChan.sendFramedWithCap ch tag buf (OsChan.ShmCap dup) with
                                                                            | Ok n ->
                                                                                if (r9 &&& shmSendFlagMove) <> 0L then
                                                                                    Shm.closeHandle chanOwnerId r8 |> ignore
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
                                                elif rax = sysNetTcpListen then
                                                    match netStateOpt with
                                                    | None -> errNoEnt
                                                    | Some st when rdi <> netCapDefault -> errPerm
                                                    | Some _ when rsi <= 0L || rsi > 65535L -> errInval
                                                    | Some st ->
                                                        if not (palNetEnsureOpen st) then errAgain
                                                        else
                                                            palNetDrain st
                                                            st.ListenReplyReady <- false
                                                            let h = netMsgAlloc nmTcpListen
                                                            if h <= 0 then errNoMem
                                                            else
                                                                let mutable m = netMsgOf h
                                                                m.port <- rsi
                                                                if netSend st.Ep h <> 1 then
                                                                    bufRelease h
                                                                    errAgain
                                                                else
                                                                    let lim = deadlineInMs 3000L<ms>
                                                                    while not st.ListenReplyReady && not (deadlinePassed lim) do
                                                                        palNetDrain st
                                                                        if not st.ListenReplyReady then
                                                                            palNetWaitAndDrain st 10L<ms>
                                                                    if not st.ListenReplyReady then errTimedOut
                                                                    elif st.ListenReplyStatus <> 0L then errInval
                                                                    else st.ListenReplySock
                                                elif rax = sysNetTcpAccept then
                                                    match netStateOpt with
                                                    | None -> errNoEnt
                                                    | Some st when rdi <> netCapDefault -> errPerm
                                                    | Some st ->
                                                        palNetDrain st
                                                        if st.AcceptQueue.Count = 0 then
                                                            palNetWaitAndDrain st 5L<ms>
                                                        if st.AcceptQueue.Count = 0 then errAgain
                                                        else
                                                            let struct (csock, cip, cport) = st.AcceptQueue.[0]
                                                            st.AcceptQueue.RemoveAt 0
                                                            let mutable rc = 0L
                                                            if rdx <> 0L then
                                                                let b = Array.zeroCreate<byte> 4
                                                                putU32LE b 0 (int64 cip)
                                                                match writeGuest sb rdx b 0 4 with
                                                                | Error e -> rc <- mapUserProcessErr e
                                                                | Ok () -> ()
                                                            if rc = 0L && r10 <> 0L then
                                                                let b = Array.zeroCreate<byte> 2
                                                                b.[0] <- byte (cport &&& 0xFFus)
                                                                b.[1] <- byte ((cport >>> 8) &&& 0xFFus)
                                                                match writeGuest sb r10 b 0 2 with
                                                                | Error e -> rc <- mapUserProcessErr e
                                                                | Ok () -> ()
                                                            if rc = 0L then csock else rc
                                                elif rax = sysNetTcpRecv then
                                                    match netStateOpt with
                                                    | None -> errNoEnt
                                                    | Some st when rdi <> netCapDefault -> errPerm
                                                    | Some _ when rsi < 0L || r10 < 0L || (r10 > 0L && rdx = 0L) -> errInval
                                                    | Some st ->
                                                        palNetDrain st
                                                        match palNetFindSock st rsi with
                                                        | None -> errNoEnt
                                                        | Some s ->
                                                            if s.RxChunks.Count = 0 && not s.Eof && not s.Closed then
                                                                palNetWaitAndDrain st 2L<ms>
                                                            if s.RxChunks.Count > 0 then
                                                                let want = int (min r10 65536L)
                                                                let out = Array.zeroCreate<byte> want
                                                                let mutable copied = 0
                                                                while copied < want && s.RxChunks.Count > 0 do
                                                                    let ch = s.RxChunks.[0]
                                                                    let avail = ch.Length - s.RxOff
                                                                    let take = min avail (want - copied)
                                                                    System.Array.Copy(ch, s.RxOff, out, copied, take)
                                                                    copied <- copied + take
                                                                    s.RxOff <- s.RxOff + take
                                                                    if s.RxOff >= ch.Length then
                                                                        s.RxChunks.RemoveAt 0
                                                                        s.RxOff <- 0
                                                                match writeGuest sb rdx out 0 copied with
                                                                | Error e -> mapUserProcessErr e
                                                                | Ok () -> int64 copied
                                                            elif s.Eof || s.Closed then 0L
                                                            else errAgain
                                                elif rax = sysNetTcpSend then
                                                    match netStateOpt with
                                                    | None -> errNoEnt
                                                    | Some st when rdi <> netCapDefault -> errPerm
                                                    | Some _ when rsi < 0L || r10 < 0L || (r10 > 0L && rdx = 0L) -> errInval
                                                    | Some st ->
                                                        palNetDrain st
                                                        match palNetFindSock st rsi with
                                                        | None -> errNoEnt
                                                        | Some s when s.Closed -> errPerm
                                                        | Some _ ->
                                                            if r10 = 0L then 0L
                                                            else
                                                                let chunk = int (min r10 (int64 netMaxData))
                                                                let tmp = Array.zeroCreate<byte> chunk
                                                                match readGuest sb rdx tmp 0 chunk with
                                                                | Error e -> mapUserProcessErr e
                                                                | Ok () ->
                                                                    let h = netMsgAlloc nmTcpSend
                                                                    if h <= 0 then errAgain
                                                                    else
                                                                        let mutable m = netMsgOf h
                                                                        m.sock <- rsi
                                                                        m.len <- int64 chunk
                                                                        let dst = netData h
                                                                        let mutable k = 0
                                                                        while k < chunk do
                                                                            kWr8 dst (k * 1<bytes>) (int tmp.[k])
                                                                            k <- k + 1
                                                                        if netSend st.Ep h = 1 then int64 chunk
                                                                        else
                                                                            bufRelease h
                                                                            errAgain
                                                elif rax = sysNetTcpClose then
                                                    match netStateOpt with
                                                    | None -> errNoEnt
                                                    | Some st when rdi <> netCapDefault -> errPerm
                                                    | Some st ->
                                                        match palNetFindSock st rsi with
                                                        | None -> 0L
                                                        | Some s ->
                                                            let h = netMsgAlloc nmTcpClose
                                                            if h > 0 then
                                                                let mutable m = netMsgOf h
                                                                m.sock <- rsi
                                                                if netSend st.Ep h <> 1 then bufRelease h
                                                            s.SockId <- -1L
                                                            s.IsListen <- false
                                                            s.Eof <- true
                                                            s.Closed <- true
                                                            s.RxOff <- 0
                                                            s.RxChunks.Clear()
                                                            0L
                                                elif rax = sysNetTcpPoll then
                                                    match netStateOpt with
                                                    | None -> errNoEnt
                                                    | Some st when rdi <> netCapDefault -> errPerm
                                                    | Some st ->
                                                        palNetDrain st
                                                        match palNetFindSock st rsi with
                                                        | None -> 0x20L // POLLNVAL
                                                        | Some s ->
                                                            let checkReady () =
                                                                let mutable rev = 0L
                                                                if s.IsListen then
                                                                    if st.AcceptQueue.Count > 0 then rev <- rev ||| 1L
                                                                else
                                                                    if s.RxChunks.Count > 0 || s.Eof || s.Closed then rev <- rev ||| 1L
                                                                    if not s.Closed && (rdx &&& 4L) <> 0L then rev <- rev ||| 4L
                                                                    if s.Closed then rev <- rev ||| 0x10L
                                                                rev
                                                            let mutable rev = checkReady ()
                                                            if rev = 0L then
                                                                palNetWaitAndDrain st 1L<ms>
                                                                rev <- checkReady ()
                                                            rev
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
                                                elif rax = sysPkgOpenAsset then
                                                    if rdi <> pkgCapHandle then
                                                        sawPkgBadCapRejected <- true
                                                        errPerm
                                                    elif r10 = 0L then
                                                        errInval
                                                    else
                                                        let slot = findFreeAssetSlot ()
                                                        if slot < 0 then
                                                            errNoMem
                                                        else
                                                            match runtimePkgInfo with
                                                            | Some rtInfo ->
                                                                match Packages.resolve pkgGrant rtInfo.PackageName with
                                                                | Packages.Err Packages.Revoked -> errRevoked
                                                                | Packages.Err _ -> errNoEnt
                                                                | Packages.Ok _view ->
                                                                    let mutable matchedPath = ""
                                                                    let mutable matchedIdx = -1
                                                                    let mutable matchedData : byte[] = [||]
                                                                    let mutable matchedFound = false
                                                                    if rsi = pkgIndexHashHi && rdx = pkgIndexHashLo then
                                                                        matchedPath <- "__index__"
                                                                        matchedData <- rtInfo.Catalog
                                                                        matchedFound <- true
                                                                    else
                                                                        let mutable ai = 0
                                                                        while ai < rtInfo.Paths.Length && not matchedFound do
                                                                            if rtInfo.HashHis.[ai] = rsi && rtInfo.HashLos.[ai] = rdx then
                                                                                matchedPath <- rtInfo.Paths.[ai]
                                                                                matchedIdx <- ai
                                                                                matchedData <- rtInfo.Assets.[ai]
                                                                                matchedFound <- true
                                                                            ai <- ai + 1
                                                                    if not matchedFound then
                                                                        sawPkgUnknownRejected <- true
                                                                        errNoEnt
                                                                    else
                                                                        let szBuf = Array.zeroCreate<byte> 8
                                                                        putI64LE szBuf 0 (int64 matchedData.Length)
                                                                        match writeGuest sb r10 szBuf 0 8 with
                                                                        | Error e ->
                                                                            mapUserProcessErr e
                                                                        | Ok () ->
                                                                            let handle = nextAssetId
                                                                            if nextAssetId < 0x7FFFFFFFFFFFFFFEL then
                                                                                nextAssetId <- nextAssetId + 1L
                                                                            assetIds.[slot] <- handle
                                                                            assetBufs.[slot] <- noFrozenBuf
                                                                            assetBytes.[slot] <- matchedData
                                                                            assetHasBytes.[slot] <- true
                                                                            if matchedIdx >= 0 && not rtInfo.Logged.[matchedIdx] then
                                                                                rtInfo.Logged.[matchedIdx] <- true
                                                                                putS "[PAL-PROBE] Packages/1 runtime asset opened: "
                                                                                putS matchedPath
                                                                                nl ()
                                                                            handle
                                                            | None ->
                                                                match Packages.resolve pkgGrant "pal-test" with
                                                                | Packages.Err Packages.Revoked -> errRevoked
                                                                | Packages.Err _ -> errNoEnt
                                                                | Packages.Ok view ->
                                                                    match Packages.listAssets view with
                                                                    | Packages.Err Packages.Revoked -> errRevoked
                                                                    | Packages.Err _ -> errNoEnt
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
                                                                                | Ok hi, Ok lo when hi = rsi && lo = rdx ->
                                                                                    matchedPath <- info.Path
                                                                                    matchedData <- Some data
                                                                                | _ -> ()
                                                                            ai <- ai + 1
                                                                        if revErr then
                                                                            errRevoked
                                                                        else
                                                                            match matchedData with
                                                                            | None ->
                                                                                sawPkgUnknownRejected <- true
                                                                                errNoEnt
                                                                            | Some data ->
                                                                                let frozen = freezeAssetBytes data
                                                                                if frozen = noFrozenBuf then
                                                                                    errNoMem
                                                                                else
                                                                                    let szBuf = Array.zeroCreate<byte> 8
                                                                                    putI64LE szBuf 0 (int64 data.Length)
                                                                                    match writeGuest sb r10 szBuf 0 8 with
                                                                                    | Error e ->
                                                                                        bufFrozenRelease frozen
                                                                                        mapUserProcessErr e
                                                                                    | Ok () ->
                                                                                        let handle = nextAssetId
                                                                                        if nextAssetId < 0x7FFFFFFFFFFFFFFEL then
                                                                                            nextAssetId <- nextAssetId + 1L
                                                                                        assetIds.[slot] <- handle
                                                                                        assetBufs.[slot] <- frozen
                                                                                        if matchedPath = pkgHelloPath then
                                                                                            sawPkgVerified <- true
                                                                                        elif matchedPath = pkgConfigPath then
                                                                                            sawPkgSecondAsset <- true
                                                                                        putS "[PAL-PROBE] Packages/1 hash-matched asset opened: "
                                                                                        putS matchedPath
                                                                                        nl ()
                                                                                        handle
                                                elif rax = sysPkgReadAsset then
                                                    let assetReadLimit = if runtimeMode then runtimeMaxAssetReadBytes else maxAssetReadBytes
                                                    if rdi <= 0L || rsi < 0L || r10 < 0L || r10 > assetReadLimit then
                                                        errInval
                                                    elif r10 > 0L && rdx = 0L then
                                                        errInval
                                                    else
                                                        let slot = findAssetSlot rdi
                                                        if slot < 0 then
                                                            errNoEnt
                                                        else
                                                            if assetHasBytes.[slot] then
                                                                let data = assetBytes.[slot]
                                                                let total = data.Length
                                                                if rsi > int64 total then
                                                                    errInval
                                                                else
                                                                    let avail = int64 total - rsi
                                                                    let toRead = if r10 < avail then int r10 else int avail
                                                                    if toRead = 0 then
                                                                        0L
                                                                    else
                                                                        match writeGuest sb rdx data (int rsi) toRead with
                                                                        | Error e -> mapUserProcessErr e
                                                                        | Ok () -> int64 toRead
                                                            else
                                                                let fb = assetBufs.[slot]
                                                                let total = bufFrozenLength fb
                                                                if total < 0 then
                                                                    errNoEnt
                                                                elif rsi > int64 total then
                                                                    errInval
                                                                else
                                                                    let avail = int64 total - rsi
                                                                    let toRead = if r10 < avail then int r10 else int avail
                                                                    if toRead = 0 then
                                                                        0L
                                                                    else
                                                                        let outBuf = Array.zeroCreate<byte> toRead
                                                                        let mutable copyOk = true
                                                                        let mutable k = 0
                                                                        while k < toRead && copyOk do
                                                                            let v = bufFrozenRd8 fb ((int rsi + k) * 1<bytes>)
                                                                            if v < 0 then
                                                                                copyOk <- false
                                                                            else
                                                                                outBuf.[k] <- byte (v &&& 0xFF)
                                                                                k <- k + 1
                                                                        if not copyOk then
                                                                            errNoEnt
                                                                        else
                                                                            match writeGuest sb rdx outBuf 0 toRead with
                                                                            | Error e -> mapUserProcessErr e
                                                                            | Ok () -> int64 toRead
                                                elif rax = sysPkgCloseAsset then
                                                    if rdi <= 0L then
                                                        errInval
                                                    else
                                                        let slot = findAssetSlot rdi
                                                        if slot < 0 then
                                                            errNoEnt
                                                        else
                                                            if assetBufs.[slot] <> noFrozenBuf then
                                                                bufFrozenRelease assetBufs.[slot]
                                                                assetBufs.[slot] <- noFrozenBuf
                                                            assetBytes.[slot] <- [||]
                                                            assetHasBytes.[slot] <- false
                                                            assetIds.[slot] <- 0L
                                                            sawPkgReadClosed <- true
                                                            0L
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
                                                elif rax = sysWriteLog then
                                                    if rdi <> logCapHandle then
                                                        errPerm
                                                    elif rdx < 0L || rdx > maxLogWriteBytes then
                                                        errInval
                                                    elif rdx = 0L then
                                                        0L
                                                    elif rsi = 0L then
                                                        errInval
                                                    else
                                                        let logLen = int rdx
                                                        let logBuf = Array.zeroCreate<byte> logLen
                                                        match readGuest sb rsi logBuf 0 logLen with
                                                        | Error e -> mapUserProcessErr e
                                                        | Ok () ->
                                                            emitSanitizedLog logBuf logLen
                                                            sawLogWrite <- true
                                                            rdx
                                                elif rax = sysVfsOpen then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 1
                                                            errRevoked
                                                        elif r10 <= 0L || (r10 &&& (~~~(vfsRightRead ||| vfsRightWrite))) <> 0L then
                                                            errInval
                                                        elif (r10 &&& vfsRightWrite) <> 0L && VfsScope.grantRights g <> VfsScope.ReadWrite then
                                                            errPerm
                                                        else
                                                            match readAndValidateVfsPath rsi rdx false with
                                                            | Error err -> err
                                                            | Ok relPath ->
                                                                let slot = findFreeVfsFdSlot ()
                                                                if slot < 0 then
                                                                    errNoMem
                                                                else
                                                                    let existsRes =
                                                                        match VfsScope.stat g relPath with
                                                                        | VfsScope.Ok st ->
                                                                            if st.Kind = VfsScope.Dir then Error errInval
                                                                            else Ok ()
                                                                        | VfsScope.Err VfsScope.NotFound ->
                                                                            if (r10 &&& vfsRightWrite) <> 0L then
                                                                                match VfsScope.write g relPath [||] with
                                                                                | VfsScope.Ok () -> Ok ()
                                                                                | VfsScope.Err e -> Error (mapVfsErr e)
                                                                            else
                                                                                Error errNoEnt
                                                                        | VfsScope.Err e -> Error (mapVfsErr e)
                                                                    match existsRes with
                                                                    | Error err -> err
                                                                    | Ok () ->
                                                                        let fd = nextVfsFd
                                                                        if nextVfsFd < 0x7FFFFFFFFFFFFFFEL then
                                                                            nextVfsFd <- nextVfsFd + 1L
                                                                        vfsFdIds.[slot] <- fd
                                                                        vfsFdCaps.[slot] <- rdi
                                                                        vfsFdPaths.[slot] <- relPath
                                                                        vfsFdRights.[slot] <- r10
                                                                        sawVfsOpened <- true
                                                                        fd
                                                elif rax = sysVfsRead then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 2
                                                            errRevoked
                                                        elif rsi <= 0L || rdx < 0L || r8 < 0L || r8 > maxVfsReadBytes then
                                                            errInval
                                                        elif r8 > 0L && r10 = 0L then
                                                            errInval
                                                        else
                                                            let slot = findVfsFdSlot rdi rsi
                                                            if slot < 0 then
                                                                errNoEnt
                                                            elif (vfsFdRights.[slot] &&& vfsRightRead) = 0L then
                                                                errPerm
                                                            else
                                                                match VfsScope.read g vfsFdPaths.[slot] with
                                                                | VfsScope.Err e -> mapVfsErr e
                                                                | VfsScope.Ok data ->
                                                                    let total = int64 data.Length
                                                                    if rdx > total then
                                                                        errInval
                                                                    else
                                                                        let avail = total - rdx
                                                                        let toRead = if r8 < avail then int r8 else int avail
                                                                        if toRead = 0 then
                                                                            0L
                                                                        else
                                                                            match writeGuest sb r10 data (int rdx) toRead with
                                                                            | Error e -> mapUserProcessErr e
                                                                            | Ok () ->
                                                                                sawVfsRead <- true
                                                                                int64 toRead
                                                elif rax = sysVfsWrite then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 4
                                                            errRevoked
                                                        elif rsi <= 0L || rdx < 0L || r8 < 0L || r8 > maxVfsWriteBytes then
                                                            errInval
                                                        elif r8 > 0L && r10 = 0L then
                                                            errInval
                                                        elif rdx > vfsFileBytesLimit || r8 > vfsFileBytesLimit - rdx then
                                                            errNoMem
                                                        else
                                                            let slot = findVfsFdSlot rdi rsi
                                                            if slot < 0 then
                                                                errNoEnt
                                                            elif (vfsFdRights.[slot] &&& vfsRightWrite) = 0L then
                                                                errPerm
                                                            else
                                                                let relPath = vfsFdPaths.[slot]
                                                                match VfsScope.read g relPath with
                                                                | VfsScope.Err e -> mapVfsErr e
                                                                | VfsScope.Ok curData ->
                                                                    let writeLen = int r8
                                                                    if writeLen = 0 then
                                                                        0L
                                                                    else
                                                                        let inBuf = Array.zeroCreate<byte> writeLen
                                                                        match readGuest sb r10 inBuf 0 writeLen with
                                                                        | Error e -> mapUserProcessErr e
                                                                        | Ok () ->
                                                                            let endPos = int rdx + writeLen
                                                                            let newLen = if endPos > curData.Length then endPos else curData.Length
                                                                            let nextData = Array.zeroCreate<byte> newLen
                                                                            let mutable ci = 0
                                                                            while ci < curData.Length do
                                                                                nextData.[ci] <- curData.[ci]
                                                                                ci <- ci + 1
                                                                            let mutable wi = 0
                                                                            let dstBase = int rdx
                                                                            while wi < writeLen do
                                                                                nextData.[dstBase + wi] <- inBuf.[wi]
                                                                                wi <- wi + 1
                                                                            match VfsScope.write g relPath nextData with
                                                                            | VfsScope.Err VfsScope.QuotaExceeded ->
                                                                                sawVfsWriteQuotaRejected <- true
                                                                                errNoMem
                                                                            | VfsScope.Err e -> mapVfsErr e
                                                                            | VfsScope.Ok () ->
                                                                                sawVfsWrote <- true
                                                                                r8
                                                elif rax = sysVfsStat then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 8
                                                            errRevoked
                                                        elif r10 = 0L then
                                                            errInval
                                                        else
                                                            match readAndValidateVfsPath rsi rdx true with
                                                            | Error err -> err
                                                            | Ok relPath ->
                                                                match VfsScope.stat g relPath with
                                                                | VfsScope.Err e -> mapVfsErr e
                                                                | VfsScope.Ok st ->
                                                                    let stBuf = Array.zeroCreate<byte> 16
                                                                    let isDirVal = if st.Kind = VfsScope.Dir then 1L else 0L
                                                                    putU32LE stBuf 0 isDirVal
                                                                    putU32LE stBuf 4 0L
                                                                    putI64LE stBuf 8 st.Size
                                                                    match writeGuest sb r10 stBuf 0 16 with
                                                                    | Error e -> mapUserProcessErr e
                                                                    | Ok () ->
                                                                        sawVfsStatted <- true
                                                                        0L
                                                elif rax = sysVfsClose then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            errRevoked
                                                        elif rsi <= 0L then
                                                            errInval
                                                        else
                                                            let slot = findVfsFdSlot rdi rsi
                                                            if slot < 0 then
                                                                sawVfsDoubleCloseRejected <- true
                                                                errNoEnt
                                                            else
                                                                match vfsChannel with
                                                                | Some (_, respPath) when vfsFdPaths.[slot] = respPath && (vfsFdRights.[slot] &&& vfsRightWrite) <> 0L ->
                                                                    workerRespReady <- true
                                                                | _ -> ()
                                                                vfsFdIds.[slot] <- 0L
                                                                vfsFdCaps.[slot] <- 0L
                                                                vfsFdPaths.[slot] <- ""
                                                                vfsFdRights.[slot] <- 0L
                                                                sawVfsClosed <- true
                                                                0L
                                                elif rax = sysVfsUnlink then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 16
                                                            errRevoked
                                                        else
                                                            match readAndValidateVfsPath rsi rdx false with
                                                            | Error err -> err
                                                            | Ok relPath ->
                                                                match VfsScope.delete g relPath with
                                                                | VfsScope.Err e -> mapVfsErr e
                                                                | VfsScope.Ok () ->
                                                                    sawVfsUnlinked <- true
                                                                    0L
                                                elif rax = sysVfsMkdir then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 32
                                                            errRevoked
                                                        elif VfsScope.grantRights g <> VfsScope.ReadWrite then
                                                            errPerm
                                                        else
                                                            match readAndValidateVfsPath rsi rdx false with
                                                            | Error err -> err
                                                            | Ok relPath ->
                                                                match VfsScope.mkdir g relPath with
                                                                | VfsScope.Err VfsScope.EntryLimitExceeded ->
                                                                    sawVfsMkdirQuotaRejected <- true
                                                                    errNoMem
                                                                | VfsScope.Err e -> mapVfsErr e
                                                                | VfsScope.Ok () ->
                                                                    sawVfsMkdir <- true
                                                                    0L
                                                elif rax = sysVfsList then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 64
                                                            errRevoked
                                                        elif r8 < 0L || r8 > maxVfsListEntries then
                                                            errInval
                                                        elif r8 > 0L && r10 = 0L then
                                                            errInval
                                                        elif r8 > 0L && not (isWritableUserSpan r10 (r8 * vfsDirentBytes)) then
                                                            errAcces
                                                        elif r9 <> 0L && (r9 &&& 7L) <> 0L then
                                                            errInval
                                                        elif r9 <> 0L && not (isWritableUserSpan r9 8L) then
                                                            errAcces
                                                        elif r9 <> 0L && r10 <> 0L && r8 > 0L && r9 < r10 + r8 * vfsDirentBytes && (r9 + 8L) > r10 then
                                                            errInval
                                                        else
                                                            match readAndValidateVfsPath rsi rdx true with
                                                            | Error err -> err
                                                            | Ok relPath ->
                                                                match VfsScope.list g relPath with
                                                                | VfsScope.Err e -> mapVfsErr e
                                                                | VfsScope.Ok entries ->
                                                                    let total = entries.Length
                                                                    let maxE = int r8
                                                                    let toWrite = if maxE < total then maxE else total
                                                                    let writeEntriesErr =
                                                                        if toWrite = 0 then 0L
                                                                        else
                                                                            let recBytes = int vfsDirentBytes
                                                                            let outBuf = Array.zeroCreate<byte> (toWrite * recBytes)
                                                                            let mutable ei = 0
                                                                            while ei < toWrite do
                                                                                let ent = entries.[ei]
                                                                                let baseOff = ei * recBytes
                                                                                let isDirVal = if ent.Kind = VfsScope.Dir then 1L else 0L
                                                                                let nameStr = ent.Name
                                                                                let rawLen = nameStr.Length
                                                                                let nLen = if rawLen > VfsScope.maxSegmentLen then VfsScope.maxSegmentLen else rawLen
                                                                                putU32LE outBuf baseOff isDirVal
                                                                                putU32LE outBuf (baseOff + 4) (int64 nLen)
                                                                                putI64LE outBuf (baseOff + 8) ent.Size
                                                                                let mutable ni = 0
                                                                                while ni < nLen do
                                                                                    outBuf.[baseOff + 16 + ni] <- byte (int nameStr.[ni])
                                                                                    ni <- ni + 1
                                                                                ei <- ei + 1
                                                                            match writeGuest sb r10 outBuf 0 outBuf.Length with
                                                                            | Ok () -> 0L
                                                                            | Error e -> mapUserProcessErr e
                                                                    if writeEntriesErr <> 0L then
                                                                        writeEntriesErr
                                                                    else
                                                                        let writeTotalErr =
                                                                            if r9 = 0L then 0L
                                                                            else
                                                                                let totBuf = Array.zeroCreate<byte> 8
                                                                                putI64LE totBuf 0 (int64 total)
                                                                                match writeGuest sb r9 totBuf 0 8 with
                                                                                | Ok () -> 0L
                                                                                | Error e -> mapUserProcessErr e
                                                                        if writeTotalErr <> 0L then
                                                                            writeTotalErr
                                                                        else
                                                                            sawVfsListed <- true
                                                                            int64 toWrite
                                                elif rax = sysVfsRename then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 128
                                                            errRevoked
                                                        elif VfsScope.grantRights g <> VfsScope.ReadWrite then
                                                            errPerm
                                                        else
                                                            match readAndValidateVfsPath rsi rdx false with
                                                            | Error err -> err
                                                            | Ok oldRelPath ->
                                                                match readAndValidateVfsPath r10 r8 false with
                                                                | Error err -> err
                                                                | Ok newRelPath ->
                                                                    match VfsScope.rename g oldRelPath newRelPath with
                                                                    | VfsScope.Err e -> mapVfsErr e
                                                                    | VfsScope.Ok () ->
                                                                        sawVfsRenamed <- true
                                                                        0L
                                                elif rax = sysVfsTruncate then
                                                    match resolveVfsGrant rdi with
                                                    | None ->
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    | Some g ->
                                                        if not (VfsScope.isLive g) then
                                                            recordVfsRevoked rdi 256
                                                            errRevoked
                                                        elif VfsScope.grantRights g <> VfsScope.ReadWrite then
                                                            errPerm
                                                        elif rsi <= 0L || rdx < 0L then
                                                            errInval
                                                        elif rdx > vfsFileBytesLimit then
                                                            errNoMem
                                                        else
                                                            let slot = findVfsFdSlot rdi rsi
                                                            if slot < 0 then
                                                                errNoEnt
                                                            elif (vfsFdRights.[slot] &&& vfsRightWrite) = 0L then
                                                                errPerm
                                                            else
                                                                // Read/write syscalls are stateless positional ops (no hidden per-fd cursor),
                                                                // so shrinking safely leaves read(offset == new_size) == 0 and offset > new_size == -RBT_EINVAL.
                                                                match VfsScope.truncate g vfsFdPaths.[slot] rdx with
                                                                | VfsScope.Err VfsScope.QuotaExceeded ->
                                                                    sawVfsTruncateQuotaRejected <- true
                                                                    errNoMem
                                                                | VfsScope.Err e -> mapVfsErr e
                                                                | VfsScope.Ok () ->
                                                                    sawVfsTruncated <- true
                                                                    0L
                                                elif rax = sysVfsRevoke then
                                                    if rdi <> vfsChildCapHandle then
                                                        sawVfsBadCapRejected <- true
                                                        errPerm
                                                    else
                                                        VfsScope.revoke vfsChildGrant
                                                        sawVfsRevoked <- true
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
                                                else
                                                    errNoSys

                                        let mutable nextIdx = 0
                                        let mutable steps = 0
                                        let stepLoop (stopOnResp: bool) (stepLimit: int) : unit =
                                            let mutable batchSteps = 0
                                            let mutable idleSleep = false
                                            let hasChanPending () =
                                                match workerHostChanOpt with
                                                | Some ch -> (OsChan.poll ch &&& OsChan.PollReadable) <> 0
                                                | None -> false
                                            while (not stopOnResp || (not workerRespReady && not (hasChanPending ()))) && not guestExited && faultInfo.IsNone && not killedInfo && not deadlocked && not idleSleep && batchSteps < stepLimit && steps < maxSteps do
                                                let nowT = int64 (nowUs ())
                                                let mutable ti = 0
                                                while ti < threads.Count do
                                                    match threads.[ti].State with
                                                    | ThreadState.BlockedOnFutex va ->
                                                        let wth = threads.[ti]
                                                        if not wth.InSignalFrame && (wth.PendingSignals &&& ~~~wth.SignalMask &&& supportedSignalMask) <> 0L then
                                                            wth.State <- ThreadState.Ready
                                                            threadFutexDeadlines.[ti] <- 0L
                                                            if wth.HwState <> kptrNull then
                                                                kWr64 wth.HwState 0<bytes> errIntr
                                                        elif va = chanWaitSentinelVa then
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
                                                    let mutable minIdx = -1
                                                    let mutable minDl = 0L
                                                    let mutable di = 0
                                                    while di < count do
                                                        match threads.[di].State with
                                                        | ThreadState.BlockedOnFutex _ when threadFutexDeadlines.[di] > 0L ->
                                                            let dl = threadFutexDeadlines.[di]
                                                            if minIdx < 0 || dl < minDl then
                                                                minIdx <- di
                                                                minDl <- dl
                                                        | _ -> ()
                                                        di <- di + 1
                                                    if surfPages > 0 && stopOnResp then
                                                        if minIdx >= 0 && minDl > nowT then
                                                            if batchSteps = 0 then
                                                                let waitMs = min 4L (max 1L ((minDl - nowT + 999L) / 1000L))
                                                                syncUntil Never (deadlineInMs (waitMs * 1L<ms>)) |> ignore
                                                            idleSleep <- true
                                                        elif minIdx < 0 then
                                                            if batchSteps = 0 then
                                                                syncUntil Never (deadlineInMs 4L<ms>) |> ignore
                                                            idleSleep <- true
                                                        else
                                                            let wth = threads.[minIdx]
                                                            let isChanWait = match wth.State with ThreadState.BlockedOnFutex v -> v = chanWaitSentinelVa | _ -> false
                                                            wth.State <- ThreadState.Ready
                                                            threadFutexDeadlines.[minIdx] <- 0L
                                                            if wth.HwState <> kptrNull then
                                                                kWr64 wth.HwState 0<bytes> (if isChanWait then 0L else errTimedOut)
                                                            picked <- minIdx
                                                    elif minIdx >= 0 then
                                                        let wth = threads.[minIdx]
                                                        let isChanWait = match wth.State with ThreadState.BlockedOnFutex v -> v = chanWaitSentinelVa | _ -> false
                                                        wth.State <- ThreadState.Ready
                                                        threadFutexDeadlines.[minIdx] <- 0L
                                                        if wth.HwState <> kptrNull then
                                                            kWr64 wth.HwState 0<bytes> (if isChanWait then 0L else errTimedOut)
                                                        picked <- minIdx
                                                if picked < 0 then
                                                    if not idleSleep then
                                                        deadlocked <- true
                                                else
                                                    let th = threads.[picked]
                                                    nextIdx <- (picked + 1) % count
                                                    steps <- steps + 1
                                                    batchSteps <- batchSteps + 1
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
                                            Shm.closeAllForOwner chanOwnerId
                                            let mutable mi = 0
                                            while mi < maxMemfdHandles do
                                                match memfdHandles.[mi] with
                                                | Some sr ->
                                                    releaseSharedRegion sr
                                                    memfdHandles.[mi] <- None
                                                | None -> ()
                                                mi <- mi + 1
                                            releaseAllAssets ()
                                            closeAllVfsFds ()
                                            if blkDma <> 0 then bdevBufFree blkDma
                                            if blkHandle <> 0 then bdevClose blkHandle
                                            match netStateOpt with
                                            | Some st -> palNetCloseAll st
                                            | None -> ()
                                            VfsScope.revoke vfsGrandchildGrant
                                            VfsScope.revoke vfsChildGrant
                                            VfsScope.revoke vfsGrant
                                            VfsScope.retire vfsProvider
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
                                        | Some hostCh, _ ->
                                            let mutable closed = false
                                            let pumpUntilPending (stepLimit: int) : Result<unit, string> =
                                                if closed then Error "chan worker closed"
                                                else
                                                    let mutable totalPumped = 0
                                                    let mutable donePump = false
                                                    let hostReadable () = (OsChan.poll hostCh &&& OsChan.PollReadable) <> 0
                                                    while not donePump && not (hostReadable ()) && not guestExited && faultInfo.IsNone && not killedInfo && totalPumped < stepLimit do
                                                        deadlocked <- false
                                                        let slice = if stepLimit - totalPumped < 65536 then stepLimit - totalPumped else 65536
                                                        stepLoop true slice
                                                        totalPumped <- totalPumped + slice
                                                        if deadlocked then donePump <- true
                                                    if hostReadable () then Ok ()
                                                    else
                                                        match faultInfo with
                                                        | Some (vec, err, cr2) ->
                                                            Error ("worker fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                        | None when guestExited ->
                                                            Error ("worker exited code=" + string exitCode)
                                                        | None when killedInfo ->
                                                            Error "worker killed"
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
                                                    if not guestExited && faultInfo.IsNone then
                                                        deadlocked <- false
                                                        stepLoop false 4096
                                                    cleanupAll ()
                                            if surfPages > 0 then
                                                match getRegionBackingPages sb surfVa surfPages with
                                                | None ->
                                                    cleanupAll ()
                                                    Error "surface backing pages unavailable"
                                                | Some surfBackingPages ->
                                                    let copySurfaceRect (dst: KPtr) (rx: int) (ry: int) (rw: int) (rh: int) : bool =
                                                        if kIsNull dst then false
                                                        else
                                                            let cx0 = if rx < 0 then 0 else min surfW rx
                                                            let cy0 = if ry < 0 then 0 else min surfH ry
                                                            let cw = if rw <= 0 then surfW else min (surfW - cx0) rw
                                                            let ch = if rh <= 0 then surfH else min (surfH - cy0) rh
                                                            if cw <= 0 || ch <= 0 then false
                                                            else
                                                                let full = (cx0 = 0 && cy0 = 0 && cw = surfW && ch = surfH)
                                                                if full then
                                                                    let mutable off = 0
                                                                    while off < surfBytes do
                                                                        let pg = surfBackingPages.[off >>> 12]
                                                                        let pgOff = off &&& 4095
                                                                        let n = min (4096 - pgOff) (surfBytes - off)
                                                                        kCopy (kAdd dst (off * 1<bytes>)) (kAdd pg (pgOff * 1<bytes>)) (n * 1<bytes>)
                                                                        off <- off + n
                                                                else
                                                                    let rowBytes = cw * 4
                                                                    let mutable yy = cy0
                                                                    let endY = cy0 + ch
                                                                    while yy < endY do
                                                                        let rowStart = yy * surfStride + cx0 * 4
                                                                        let mutable rem = rowBytes
                                                                        let mutable cur = rowStart
                                                                        while rem > 0 do
                                                                            let pg = surfBackingPages.[cur >>> 12]
                                                                            let pgOff = cur &&& 4095
                                                                            let n = min (4096 - pgOff) rem
                                                                            kCopy (kAdd dst (cur * 1<bytes>)) (kAdd pg (pgOff * 1<bytes>)) (n * 1<bytes>)
                                                                            cur <- cur + n
                                                                            rem <- rem - n
                                                                        yy <- yy + 1
                                                                true
                                                    let pumpSlice (maxSteps: int) : Result<bool, string> =
                                                        if closed then Ok false
                                                        elif guestExited then Ok false
                                                        elif killedInfo then Error "surface worker killed"
                                                        else
                                                            match faultInfo with
                                                            | Some (vec, err, cr2) ->
                                                                Error ("surface worker fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                            | None ->
                                                                deadlocked <- false
                                                                steps <- 0
                                                                let slice = if maxSteps <= 0 then 16384 else maxSteps
                                                                stepLoop true slice
                                                                if guestExited then Ok false
                                                                elif killedInfo then Error "surface worker killed"
                                                                else
                                                                    match faultInfo with
                                                                    | Some (vec, err, cr2) ->
                                                                        Error ("surface worker fault vec=" + string vec + " err=" + string err + " cr2=" + string cr2 + " rip=" + string faultRip + " lastSys=" + string lastSyscall)
                                                                    | None -> Ok true
                                                    Ok (Some (SurfaceWorker { Channel = hostCh; Width = surfW; Height = surfH; Stride = surfStride; PumpSlice = pumpSlice; CopySurfaceRect = copySurfaceRect; Close = closeFn }))
                                            else
                                                Ok (Some (ChanWorker { Channel = hostCh; PumpUntilPending = pumpUntilPending; Close = closeFn }))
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
                                                                | None ->
                                                                    Error "worker step limit reached"
                                                let closeFn () =
                                                    if not closed then
                                                        closed <- true
                                                        if not guestExited && faultInfo.IsNone then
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
                                          | None when seenMask <> allSyscallsMask ->
                                              putS "[PAL-PROBE] FAIL: missing syscalls mask=0x"
                                              putxL (int64 seenMask)
                                              nl ()
                                          | None when not sawFaultUpcall ->
                                              fail "#PF upcall was not triggered"
                                          | None when not sawWriteWatchUpcall ->
                                              fail "#PF write-watch RO->RW upcall was not triggered"
                                          | None when not sawOldProtReturned ->
                                              fail "RBT_SYS_PROTECT_PAGES old_prot out-param was not exercised"
                                          | None when not sawPkgVerified ->
                                              fail "Packages/1 hello.txt hash lookup verification did not run"
                                          | None when not sawPkgSecondAsset ->
                                              fail "Packages/1 config.txt hash lookup verification did not run"
                                          | None when not sawPkgUnknownRejected ->
                                              fail "Packages/1 unknown-hash ENOENT rejection did not run"
                                          | None when not sawPkgBadCapRejected ->
                                              fail "Packages/1 wrong-capability EPERM rejection did not run"
                                          | None when not sawPkgReadClosed ->
                                              fail "Packages/1 asset handle close did not run"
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
                                          | None when not sawVfsOpened ->
                                              fail "VfsScope open did not run"
                                          | None when not sawVfsWrote ->
                                              fail "VfsScope write did not run"
                                          | None when not sawVfsRead ->
                                              fail "VfsScope read did not run"
                                          | None when not sawVfsStatted ->
                                              fail "VfsScope stat did not run"
                                          | None when not sawVfsClosed ->
                                              fail "VfsScope close did not run"
                                          | None when not sawVfsUnlinked ->
                                              fail "VfsScope unlink did not run"
                                          | None when not sawVfsMkdir ->
                                              fail "VfsScope mkdir did not run"
                                          | None when not sawVfsListed ->
                                              fail "VfsScope list did not run"
                                          | None when not sawVfsRenamed ->
                                              fail "VfsScope rename did not run"
                                          | None when not sawVfsTruncated ->
                                              fail "VfsScope truncate did not run"
                                          | None when not sawVfsRevoked ->
                                              fail "VfsScope child revoke did not run"
                                          | None when vfsRevokedOpsMask <> 0x1FF ->
                                              putS "[PAL-PROBE] FAIL: VfsScope revoked-child ops incomplete mask=0x"
                                              putxL (int64 vfsRevokedOpsMask)
                                              nl ()
                                          | None when vfsGcRevokedOpsMask <> 0x1FF ->
                                              putS "[PAL-PROBE] FAIL: VfsScope revoked-grandchild ops incomplete mask=0x"
                                              putxL (int64 vfsGcRevokedOpsMask)
                                              nl ()
                                          | None when not sawVfsWriteQuotaRejected ->
                                              fail "VfsScope write QuotaExceeded ENOMEM rejection did not run"
                                          | None when not sawVfsTruncateQuotaRejected ->
                                              fail "VfsScope truncate QuotaExceeded ENOMEM rejection did not run"
                                          | None when not sawVfsMkdirQuotaRejected ->
                                              fail "VfsScope mkdir EntryLimitExceeded ENOMEM rejection did not run"
                                          | None when not sawVfsBadCapRejected ->
                                              fail "VfsScope wrong-capability EPERM rejection did not run"
                                          | None when not sawVfsPathEscapeRejected ->
                                              fail "VfsScope path-escape EPERM rejection did not run"
                                          | None when not sawVfsDoubleCloseRejected ->
                                              fail "VfsScope double-close/invalid-fd rejection did not run"
                                          | None ->
                                              putS "[PAL-PROBE] ALL 30 syscalls exercised in "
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
                                          Ok None

let openSurfaceWorker (gate: Ring3Gate) (elfBytes: byte[]) (rpkBytesOpt: byte[] option) (width: int) (height: int) (ringBytes: int) : Result<SurfaceWorkerSession, string> =
    if ringBytes < OsChan.MinRingBytes || ringBytes > OsChan.MaxRingBytes then
        Error "invalid channel ring size"
    elif width <= 0 || width > 4096 || height <= 0 || height > 4096 then
        Error "invalid surface dimensions"
    else
        match runWithPkgCore gate elfBytes rpkBytesOpt true None ringBytes (Some (width, height)) None false with
        | Ok (Some (SurfaceWorker sess)) -> Ok sess
        | Ok _ -> Error "surface worker did not return session"
        | Error msg -> Error msg

let openChanWorker (gate: Ring3Gate) (elfBytes: byte[]) (ringBytes: int) : Result<ChanWorkerSession, string> =
    if ringBytes < OsChan.MinRingBytes || ringBytes > OsChan.MaxRingBytes then
        Error "invalid channel ring size"
    else
        match runWithPkgCore gate elfBytes None true None ringBytes None None false with
        | Ok (Some (ChanWorker sess)) -> Ok sess
        | Ok _ -> Error "chan worker did not return session"
        | Error msg -> Error msg

let openVfsWorker (gate: Ring3Gate) (elfBytes: byte[]) (reqPath: string) (respPath: string) : Result<VfsWorkerSession, string> =
    match runWithPkgCore gate elfBytes None true (Some (reqPath, respPath)) 0 None None false with
    | Ok (Some (VfsWorker sess)) -> Ok sess
    | Ok _ -> Error "vfs worker did not return session"
    | Error msg -> Error msg

let runWithNetAndBlk (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) (pkgGrantBuf: FrozenBuf) (pkgBufSize: int<bytes>) (netEpOpt: NetEndpoint option) (wantBlk: bool) : unit =
    let guestMode = readFwStringTrimmed "opt/fsc/pal-guest-mode" 63
    let runtimeMode = guestMode = "runtime"
    let grantLen = bufFrozenLength elfGrant
    let rpkBytesOpt =
        if runtimeMode && pkgGrantBuf <> noFrozenBuf && int pkgBufSize >= 8 && bufFrozenLength pkgGrantBuf >= int pkgBufSize then
            let b = bufFrozenBytes pkgGrantBuf (int pkgBufSize)
            bufFrozenRelease pkgGrantBuf
            b
        else
            if pkgGrantBuf <> noFrozenBuf then bufFrozenRelease pkgGrantBuf
            None
    if elfGrant = noFrozenBuf || int elfSize < 64 || grantLen < int elfSize then
        if elfGrant <> noFrozenBuf then bufFrozenRelease elfGrant
        match netEpOpt with
        | Some ep -> netCloseEndpoint ep
        | None -> ()
        fail "missing or truncated opt/fsc/pal-guest ELF"
    else
        let elfBytesOpt = bufFrozenBytes elfGrant (int elfSize)
        bufFrozenRelease elfGrant
        match elfBytesOpt with
        | None ->
            match netEpOpt with
            | Some ep -> netCloseEndpoint ep
            | None -> ()
            fail "failed to copy pal-guest ELF from FrozenBuf"
        | Some elfBytes ->
            match runWithPkgCore gate elfBytes rpkBytesOpt runtimeMode None 0 None netEpOpt wantBlk with
            | Ok _ -> ()
            | Error _ -> ()

let runWithPkg (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) (pkgGrantBuf: FrozenBuf) (pkgBufSize: int<bytes>) : unit =
    runWithNetAndBlk gate elfGrant elfSize pkgGrantBuf pkgBufSize None false

let run (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) : unit =
    runWithPkg gate elfGrant elfSize noFrozenBuf 0<bytes>
