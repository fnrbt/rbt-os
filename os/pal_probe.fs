module PalProbe

open UmSandbox

// ============================================================================
// Live KVM / QEMU probe for freestanding ring-3 capability PAL guests
// (user/dotnet-pal/test_pal_guest.elf).
//
// Parses a standard ET_EXEC ELF64 image passed as an immutable FrozenBuf grant
// from kernel boot, maps RX/RW PT_LOAD segments into an UmSandbox domain with
// strict W^X, provisions a RAM-backed Packages/1 store, and runs a cooperative
// round-robin multi-thread scheduler over UmSandbox.resumeThreadWithGate
// servicing all 19 RBT_SYS_* capability syscalls (user/dotnet-pal/rbt_pal.h).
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

// Negated error codes matching user/dotnet-pal/rbt_pal.h.
[<Literal>]
let private errPerm = -1L
[<Literal>]
let private errNoEnt = -2L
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
let private maxSegBytes = 16777216L // 16 MiB per PT_LOAD sanity cap
[<Literal>]
let private mainStackPages = 4      // 16 KiB writable main stack
[<Literal>]
let private heapPoolPages = 16      // 64 KiB anonymous RW/RO/NoAccess pool
[<Literal>]
let private dualHeadroomPages = 16  // dynamic DualCodeWx headroom
[<Literal>]
let private maxSchedulerSteps = 4096
[<Literal>]
let private pkgCapHandle = 1L
[<Literal>]
let private logCapHandle = 2L
[<Literal>]
let private maxOpenAssets = 16
[<Literal>]
let private maxAssetReadBytes = 65536L
[<Literal>]
let private maxLogWriteBytes = 256L
[<Literal>]
let private allSyscallsMask = 0x7FFFF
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

let private putI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    let u = uint64 v
    let mutable i = 0
    while i < 8 do
        buf.[off + i] <- byte ((u >>> (i * 8)) &&& 0xFFUL)
        i <- i + 1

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

let private mapSandboxErr (e: SandboxError) : int64 =
    match e with
    | Revoked -> errRevoked
    | Denied -> errAcces
    | BudgetExceeded | SandboxLimitExceeded -> errNoMem
    | InvalidSegment | InvalidAddress -> errInval
    | NotFound -> errNoEnt
    | NotDirectChild | CycleDetected | AlreadyExists | BackendError -> errPerm

let private protToPerm (prot: int64) : PagePerm option =
    if prot = protNoAccess then Some NoAccess
    elif prot = protReadOnly then Some ReadOnly
    elif prot = protReadWrite then Some ReadWrite
    elif prot = protExecRead then Some ExecRead
    else None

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

let private rangesOverlap (aStart: int64) (aPages: int) (bStart: int64) (bPages: int) : bool =
    let aEnd = aStart + int64 aPages * pageBytes64
    let bEnd = bStart + int64 bPages * pageBytes64
    aStart < bEnd && bStart < aEnd

// Parse a standard ET_EXEC ELF64 x86-64 image into validated UmSandbox SegmentSpecs.
// Rejects W+X segments, unaligned VAs, truncated offsets, and non-EXEC images.
let private parseElf64 (elf: byte[]) : Result<struct (int64 * SegmentSpec[]), string> =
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
                    elif pMemsz <= 0L || pMemsz > maxSegBytes then
                        errMsg <- Some "ELF PT_LOAD memsz out of range"
                    elif pFilesz < 0L || pFilesz > pMemsz then
                        errMsg <- Some "ELF PT_LOAD filesz > memsz"
                    elif pOffset < 0L || pOffset > fileLen - pFilesz then
                        errMsg <- Some "ELF PT_LOAD offset/filesz out of bounds"
                    else
                        let pages = int ((pMemsz + 4095L) / 4096L)
                        let kind = if hasX then CodeRx else PrivateRwNx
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
                i <- i + 1
            match errMsg with
            | Some msg -> Error msg
            | None when segs.Count = 0 -> Error "ELF has no PT_LOAD segments"
            | None ->
                let arr = Array.zeroCreate<SegmentSpec> segs.Count
                let mutable j = 0
                while j < segs.Count do
                    arr.[j] <- segs.[j]
                    j <- j + 1
                Ok (struct (entryVa, arr))

// Provision a minimal RAM-backed Packages/1 store with package "pal-test"
// (UntrustedArtifact) containing "hello.txt" -> "from-packages-1", bound to
// closure "pal-profile", and return its read-only ClosureGrant.
let private provisionTestPackage () : Result<Packages.ClosureGrant, string> =
    let ram = BlockLease.createRamBackend 128
    match Packages.createStore ram 8 with
    | Packages.Err _ -> Error "Packages.createStore failed"
    | Packages.Ok store ->
        match Packages.beginStage store "pal-test" "1.0.0" Packages.UntrustedArtifact [||] [||] with
        | Packages.Err _ -> Error "Packages.beginStage failed"
        | Packages.Ok st ->
            match Packages.addAsset st "hello.txt" (asciiBytes "from-packages-1") with
            | Packages.Err _ -> Error "Packages.addAsset failed"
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

let run (gate: Ring3Gate) (elfGrant: FrozenBuf) (elfSize: int<bytes>) : unit =
    let grantLen = bufFrozenLength elfGrant
    if elfGrant = noFrozenBuf || int elfSize < 64 || grantLen < int elfSize then
        if elfGrant <> noFrozenBuf then bufFrozenRelease elfGrant
        fail "missing or truncated opt/fsc/pal-guest ELF"
    else
        let elfBytesOpt = bufFrozenBytes elfGrant (int elfSize)
        bufFrozenRelease elfGrant
        match elfBytesOpt with
        | None -> fail "failed to copy pal-guest ELF from FrozenBuf"
        | Some elfBytes ->
            match parseElf64 elfBytes with
            | Error msg -> fail msg
            | Ok (struct (entryVa, elfSegs)) ->
                putS "[PAL-PROBE] parsed ELF entry=0x"
                putxL entryVa
                putS " segments="
                putd elfSegs.Length
                nl ()

                let mainStackVa = userWindowBase + 0x30000L
                let mainStackTop = mainStackVa + int64 mainStackPages * pageBytes64 - 16L
                let heapPoolVa = userWindowBase + 0x40000L
                let dualVaBase = userWindowBase + 0x60000L
                let mutable nextDualVa = dualVaBase

                let mutable overlap = false
                let mutable elfPages = 0
                let mutable si = 0
                while si < elfSegs.Length do
                    let s = elfSegs.[si]
                    elfPages <- elfPages + s.Pages
                    if rangesOverlap s.UserVa s.Pages mainStackVa mainStackPages ||
                       rangesOverlap s.UserVa s.Pages heapPoolVa heapPoolPages ||
                       rangesOverlap s.UserVa s.Pages dualVaBase dualHeadroomPages then
                        overlap <- true
                    si <- si + 1
                if overlap then
                    fail "ELF segment overlaps probe stack, heap pool, or dual JIT window"
                else
                    match provisionTestPackage () with
                    | Error msg -> fail msg
                    | Ok pkgGrant ->
                        putS "[PAL-PROBE] Packages/1 store ready (pal-test/hello.txt)\n"
                        let expectedAsset = asciiBytes "from-packages-1"
                        let budgetPages = elfPages + mainStackPages + heapPoolPages + dualHeadroomPages
                        let root = createRootWithThreads budgetPages 1 8
                        match bindGate root gate with
                        | Error e ->
                            revokeDomain root
                            failCode "bindGate failed" (mapSandboxErr e)
                        | Ok () ->
                            let allSegs = Array.zeroCreate<SegmentSpec> (elfSegs.Length + 2)
                            let mutable ai = 0
                            while ai < elfSegs.Length do
                                allSegs.[ai] <- elfSegs.[ai]
                                ai <- ai + 1
                            allSegs.[elfSegs.Length] <- {
                                UserVa = mainStackVa
                                Pages = mainStackPages
                                Kind = PrivateRwNx
                                InitialBytes = None
                            }
                            allSegs.[elfSegs.Length + 1] <- {
                                UserVa = heapPoolVa
                                Pages = heapPoolPages
                                Kind = PrivateRwNx
                                InitialBytes = None
                            }
                            match spawn root allSegs entryVa mainStackVa with
                            | Error e ->
                                revokeDomain root
                                failCode "UmSandbox.spawn failed" (mapSandboxErr e)
                            | Ok sb ->
                                // Keep heap pool NoAccess until guest allocates via SYS_ALLOC_PAGES.
                                match protectPages sb heapPoolVa heapPoolPages NoAccess with
                                | Error e ->
                                    revokeDomain root
                                    failCode "initial heap pool NoAccess failed" (mapSandboxErr e)
                                | Ok () ->
                                    match spawnThread sb entryVa mainStackTop pkgCapHandle with
                                    | Error e ->
                                        revokeDomain root
                                        failCode "main spawnThread failed" (mapSandboxErr e)
                                    | Ok mainThread ->
                                        let poolUsed = Array.zeroCreate<bool> heapPoolPages
                                        let dualRegionIds = ResizeArray<int>()
                                        let mutable dualPagesUsed = 0
                                        let assetIds = Array.create maxOpenAssets 0L
                                        let assetBufs = Array.create maxOpenAssets noFrozenBuf
                                        let mutable nextAssetId = 1L
                                        let threads = ResizeArray<SandboxThread>()
                                        threads.Add mainThread

                                        let mutable seenMask = 0
                                        let mutable sawFaultUpcall = false
                                        let mutable sawPkgVerified = false
                                        let mutable sawPkgReadClosed = false
                                        let mutable sawDualJitSealed = false
                                        let mutable sawLogWrite = false
                                        let mutable guestExited = false
                                        let mutable exitCode = -1L
                                        let mutable lastSyscall = 0L
                                        let mutable faultInfo : (int * int64 * int64) option = None
                                        let mutable killedInfo = false
                                        let mutable deadlocked = false
                                        let rngFallback : RngFallback = { Seed = 0UL; Warned = false }

                                        let markSeen (nr: int64) =
                                            let idx = int (nr - sysAllocPages)
                                            if idx >= 0 && idx < 19 then
                                                seenMask <- seenMask ||| (1 <<< idx)

                                        let isTrackedDualRegion (rid: int) : bool =
                                            let mutable found = false
                                            let mutable i = 0
                                            while i < dualRegionIds.Count && not found do
                                                if dualRegionIds.[i] = rid then found <- true
                                                i <- i + 1
                                            found

                                        let findAssetSlot (handle: int64) : int =
                                            if handle <= 0L then -1
                                            else
                                                let mutable found = -1
                                                let mutable i = 0
                                                while i < maxOpenAssets && found < 0 do
                                                    if assetIds.[i] = handle && assetBufs.[i] <> noFrozenBuf then
                                                        found <- i
                                                    i <- i + 1
                                                found

                                        let findFreeAssetSlot () : int =
                                            let mutable found = -1
                                            let mutable i = 0
                                            while i < maxOpenAssets && found < 0 do
                                                if assetIds.[i] = 0L && assetBufs.[i] = noFrozenBuf then
                                                    found <- i
                                                i <- i + 1
                                            found

                                        let releaseAllAssets () : unit =
                                            let mutable i = 0
                                            while i < maxOpenAssets do
                                                if assetBufs.[i] <> noFrozenBuf then
                                                    bufFrozenRelease assetBufs.[i]
                                                    assetBufs.[i] <- noFrozenBuf
                                                assetIds.[i] <- 0L
                                                i <- i + 1

                                        let allocDualChecked (hintVa: int64) (pageCount: int) : Result<struct (int * int64), int64> =
                                            if pageCount <= 0 || pageCount > dualHeadroomPages then
                                                Error errInval
                                            elif dualPagesUsed + pageCount > dualHeadroomPages then
                                                Error errNoMem
                                            else
                                                let bytes = int64 pageCount * pageBytes64
                                                let va = if hintVa = 0L then nextDualVa else hintVa
                                                if (va &&& 4095L) <> 0L || va < 0L || va > maxCanonicalUserEnd - bytes then
                                                    Error errInval
                                                else
                                                    match allocDualRegion sb va pageCount with
                                                    | Error e -> Error (mapSandboxErr e)
                                                    | Ok regionId ->
                                                        dualRegionIds.Add regionId
                                                        dualPagesUsed <- dualPagesUsed + pageCount
                                                        let allocEnd = va + bytes
                                                        if allocEnd > nextDualVa then
                                                            nextDualVa <- allocEnd
                                                        Ok (struct (regionId, va))

                                        let allocHeap (pageCount: int) (perm: PagePerm) : int64 =
                                            if pageCount <= 0 || pageCount > heapPoolPages then
                                                errInval
                                            elif perm = ExecRead then
                                                match allocDualChecked 0L pageCount with
                                                | Ok (struct (_, va)) -> va
                                                | Error err -> err
                                            else
                                                let mutable found = -1
                                                let mutable start = 0
                                                while start <= heapPoolPages - pageCount && found < 0 do
                                                    let mutable freeRun = true
                                                    let mutable off = 0
                                                    while off < pageCount && freeRun do
                                                        if poolUsed.[start + off] then freeRun <- false
                                                        off <- off + 1
                                                    if freeRun then found <- start
                                                    start <- start + 1
                                                if found < 0 then
                                                    errNoMem
                                                else
                                                    let va = heapPoolVa + int64 found * pageBytes64
                                                    match protectPages sb va pageCount perm with
                                                    | Error e -> mapSandboxErr e
                                                    | Ok () ->
                                                        let mutable k = 0
                                                        while k < pageCount do
                                                            poolUsed.[found + k] <- true
                                                            k <- k + 1
                                                        va

                                        let freeHeap (userVa: int64) (pageCount: int) : int64 =
                                            if pageCount <= 0 || (userVa &&& 4095L) <> 0L then
                                                errInval
                                            else
                                                let rel = userVa - heapPoolVa
                                                if rel < 0L then
                                                    errInval
                                                else
                                                    let start = int (rel / pageBytes64)
                                                    if start < 0 || start + pageCount > heapPoolPages then
                                                        errInval
                                                    else
                                                        match protectPages sb userVa pageCount NoAccess with
                                                        | Error e -> mapSandboxErr e
                                                        | Ok () ->
                                                            let mutable k = 0
                                                            while k < pageCount do
                                                                poolUsed.[start + k] <- false
                                                                k <- k + 1
                                                            0L

                                        let makeHandler (th: SandboxThread) : SyscallHandler =
                                            fun rax rdi rsi rdx r10 _r8 _r9 ->
                                                lastSyscall <- rax
                                                markSeen rax
                                                if rax = sysAllocPages then
                                                    match protToPerm rdx with
                                                    | None -> errInval
                                                    | Some perm ->
                                                        if rsi <= 0L || rsi > int64 heapPoolPages then errInval
                                                        else allocHeap (int rsi) perm
                                                elif rax = sysFreePages then
                                                    if rsi <= 0L || rsi > int64 heapPoolPages then errInval
                                                    else freeHeap rdi (int rsi)
                                                elif rax = sysProtectPages then
                                                    match protToPerm rdx with
                                                    | None -> errInval
                                                    | Some perm ->
                                                        if rsi <= 0L || rsi > int64 (heapPoolPages + dualHeadroomPages) then
                                                            errInval
                                                        else
                                                            match protectPages sb rdi (int rsi) perm with
                                                            | Error e -> mapSandboxErr e
                                                            | Ok () ->
                                                                if sb.InFaultUpcall then
                                                                    sawFaultUpcall <- true
                                                                    putS "[PAL-PROBE] #PF fault upcall restored guard page\n"
                                                                0L
                                                elif rax = sysSpawnThread then
                                                    match spawnThread sb rdi rsi rdx with
                                                    | Error e -> mapSandboxErr e
                                                    | Ok childTh ->
                                                        threads.Add childTh
                                                        int64 childTh.Id
                                                elif rax = sysExitThread then
                                                    if sb.InFaultUpcall then
                                                        sawFaultUpcall <- true
                                                        completeFaultUpcall sb
                                                    exitThread th rdi
                                                    0L
                                                elif rax = sysFutexWait then
                                                    let expected = int32 (rsi &&& 0xFFFFFFFFL)
                                                    match futexWait sb th rdi expected with
                                                    | Ok true -> 0L
                                                    | Ok false -> errAgain
                                                    | Error e -> mapSandboxErr e
                                                elif rax = sysFutexWake then
                                                    let maxWake =
                                                        if rsi <= 0L then 0
                                                        elif rsi > 0x7FFFFFFFL then 0x7FFFFFFF
                                                        else int rsi
                                                    match futexWake sb rdi maxWake with
                                                    | Ok n -> int64 n
                                                    | Error e -> mapSandboxErr e
                                                elif rax = sysSetFsBase then
                                                    match setThreadFsBase th rdi with
                                                    | Ok () -> 0L
                                                    | Error e -> mapSandboxErr e
                                                elif rax = sysRegisterFaultUpcall then
                                                    match registerFaultUpcall sb rdi with
                                                    | Ok () -> 0L
                                                    | Error e -> mapSandboxErr e
                                                elif rax = sysClockNowNs then
                                                    let ns = int64 (nowUs ()) * 1000L
                                                    let outBuf = Array.zeroCreate<byte> 8
                                                    putI64LE outBuf 0 ns
                                                    match writeGuest sb rdi outBuf 0 8 with
                                                    | Ok () -> 0L
                                                    | Error e -> mapSandboxErr e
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
                                                            | Error e -> mapSandboxErr e
                                                elif rax = sysPkgOpenAsset then
                                                    if rdi <> pkgCapHandle then
                                                        errPerm
                                                    elif r10 = 0L then
                                                        errInval
                                                    else
                                                        let slot = findFreeAssetSlot ()
                                                        if slot < 0 then
                                                            errNoMem
                                                        else
                                                            match Packages.resolve pkgGrant "pal-test" with
                                                            | Packages.Err Packages.Revoked -> errRevoked
                                                            | Packages.Err _ -> errNoEnt
                                                            | Packages.Ok view ->
                                                                match Packages.openAsset view "hello.txt" with
                                                                | Packages.Err Packages.Revoked -> errRevoked
                                                                | Packages.Err _ -> errNoEnt
                                                                | Packages.Ok data ->
                                                                    if not (bytesEqual data expectedAsset) then
                                                                        errNoEnt
                                                                    else
                                                                        let frozen = freezeAssetBytes data
                                                                        if frozen = noFrozenBuf then
                                                                            errNoMem
                                                                        else
                                                                            let szBuf = Array.zeroCreate<byte> 8
                                                                            putI64LE szBuf 0 (int64 data.Length)
                                                                            match writeGuest sb r10 szBuf 0 8 with
                                                                            | Error e ->
                                                                                bufFrozenRelease frozen
                                                                                mapSandboxErr e
                                                                            | Ok () ->
                                                                                let handle = nextAssetId
                                                                                if nextAssetId < 0x7FFFFFFFFFFFFFFEL then
                                                                                    nextAssetId <- nextAssetId + 1L
                                                                                assetIds.[slot] <- handle
                                                                                assetBufs.[slot] <- frozen
                                                                                sawPkgVerified <- true
                                                                                putS "[PAL-PROBE] Packages/1 hello.txt opened as FrozenBuf\n"
                                                                                handle
                                                elif rax = sysPkgReadAsset then
                                                    if rdi <= 0L || rsi < 0L || r10 < 0L || r10 > maxAssetReadBytes then
                                                        errInval
                                                    elif r10 > 0L && rdx = 0L then
                                                        errInval
                                                    else
                                                        let slot = findAssetSlot rdi
                                                        if slot < 0 then
                                                            errNoEnt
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
                                                                        | Error e -> mapSandboxErr e
                                                                        | Ok () -> int64 toRead
                                                elif rax = sysPkgCloseAsset then
                                                    if rdi <= 0L then
                                                        errInval
                                                    else
                                                        let slot = findAssetSlot rdi
                                                        if slot < 0 then
                                                            errNoEnt
                                                        else
                                                            bufFrozenRelease assetBufs.[slot]
                                                            assetBufs.[slot] <- noFrozenBuf
                                                            assetIds.[slot] <- 0L
                                                            sawPkgReadClosed <- true
                                                            0L
                                                elif rax = sysAllocDualCode then
                                                    if rsi <= 0L || rsi > int64 dualHeadroomPages || rdx = 0L then
                                                        errInval
                                                    else
                                                        let zeroBuf = Array.zeroCreate<byte> 8
                                                        match writeGuest sb rdx zeroBuf 0 8 with
                                                        | Error e -> mapSandboxErr e
                                                        | Ok () ->
                                                            match allocDualChecked rdi (int rsi) with
                                                            | Error err -> err
                                                            | Ok (struct (regionId, va)) ->
                                                                let vaBuf = Array.zeroCreate<byte> 8
                                                                putI64LE vaBuf 0 va
                                                                match writeGuest sb rdx vaBuf 0 8 with
                                                                | Error e -> mapSandboxErr e
                                                                | Ok () -> int64 regionId
                                                elif rax = sysWriteDualCode then
                                                    let maxDualBytes = int64 dualHeadroomPages * pageBytes64
                                                    if rdi < 0L || rdi > 0x7FFFFFFFL || rsi < 0L || r10 < 0L then
                                                        errInval
                                                    elif r10 > maxDualBytes || rsi > maxDualBytes - r10 then
                                                        errInval
                                                    elif r10 > 0L && rdx = 0L then
                                                        errInval
                                                    else
                                                        let rid = int rdi
                                                        if not (isTrackedDualRegion rid) then
                                                            errAcces
                                                        elif r10 = 0L then
                                                            match writeDualCode sb rid (int rsi) [||] with
                                                            | Ok () -> 0L
                                                            | Error e -> mapSandboxErr e
                                                        else
                                                            let codeLen = int r10
                                                            let codeBuf = Array.zeroCreate<byte> codeLen
                                                            match readGuest sb rdx codeBuf 0 codeLen with
                                                            | Error e -> mapSandboxErr e
                                                            | Ok () ->
                                                                match writeDualCode sb rid (int rsi) codeBuf with
                                                                | Ok () -> 0L
                                                                | Error e -> mapSandboxErr e
                                                elif rax = sysSealCodeRx then
                                                    if rdi < 0L || rdi > 0x7FFFFFFFL then
                                                        errInval
                                                    else
                                                        let rid = int rdi
                                                        if not (isTrackedDualRegion rid) then
                                                            errAcces
                                                        else
                                                            match sealRegionRx sb rid with
                                                            | Ok () ->
                                                                sawDualJitSealed <- true
                                                                putS "[PAL-PROBE] DualCodeWx region sealed to immutable CodeRx\n"
                                                                0L
                                                            | Error e -> mapSandboxErr e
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
                                                        | Error e -> mapSandboxErr e
                                                        | Ok () ->
                                                            emitSanitizedLog logBuf logLen
                                                            sawLogWrite <- true
                                                            rdx
                                                elif rax = sysExit then
                                                    guestExited <- true
                                                    exitCode <- rdi
                                                    rdi
                                                else
                                                    errNoSys

                                        let mutable nextIdx = 0
                                        let mutable steps = 0
                                        while not guestExited && faultInfo.IsNone && not killedInfo && not deadlocked && steps < maxSchedulerSteps do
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
                                                deadlocked <- true
                                            else
                                                let th = threads.[picked]
                                                nextIdx <- (picked + 1) % count
                                                steps <- steps + 1
                                                let stop = resumeThreadWithGate gate th (makeHandler th)
                                                match stop with
                                                | SyscallReturn _ -> ()
                                                | Exited code ->
                                                    if th.Id = mainThread.Id then
                                                        guestExited <- true
                                                        exitCode <- code
                                                | Faulted (vec, err, cr2) ->
                                                    faultInfo <- Some (vec, err, cr2)
                                                | Killed ->
                                                    killedInfo <- true

                                        releaseAllAssets ()
                                        revokeDomain root

                                        match faultInfo with
                                        | Some (vec, err, cr2) ->
                                            putS "[PAL-PROBE] FAIL: guest faulted vec="
                                            putd vec
                                            putS " err=0x"
                                            putxL err
                                            putS " cr2=0x"
                                            putxL cr2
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
                                        | None when seenMask <> allSyscallsMask ->
                                            putS "[PAL-PROBE] FAIL: missing syscalls mask=0x"
                                            putxL (int64 seenMask)
                                            nl ()
                                        | None when not sawFaultUpcall ->
                                            fail "#PF upcall was not triggered"
                                        | None when not sawPkgVerified ->
                                            fail "Packages/1 asset verification did not run"
                                        | None when not sawPkgReadClosed ->
                                            fail "Packages/1 asset handle close did not run"
                                        | None when not sawDualJitSealed ->
                                            fail "DualCodeWx seal to CodeRx did not run"
                                        | None when not sawLogWrite ->
                                            fail "capability log write did not run"
                                        | None ->
                                            putS "[PAL-PROBE] ALL 19 syscalls exercised in "
                                            putd steps
                                            putS " steps\n"
                                            putS "[PAL-PROBE] ALL PASS\n"
