/// Module 2: Virtual Memory & Section Manager (`NtVad.fs`).
///
/// Implements the NT Virtual Address Descriptor (VAD) table and Section/Mapping manager
/// in 100% pure F#:
///   - Tracks Free / Reserved / Committed spans per region with exact page protections
///     (NOACCESS, RO, RW, RX, plus PAGE_GUARD modifier)
///   - Strict W^X enforcement everywhere: PAGE_EXECUTE_READWRITE (0x40) and
///     PAGE_EXECUTE_WRITECOPY (0x80) ALWAYS fail closed with STATUS_ACCESS_DENIED /
///     ERROR_ACCESS_DENIED
///   - Low-VA (< 4 GiB) allocator mode for PML4[0] / Crysis CNodeAllocator
///   - PAGE_GUARD one-shot fault handling: clears guard bit on first access, emits
///     STATUS_GUARD_PAGE_VIOLATION, and auto-commits the next downward stack guard
///     page up to StackBase - StackReserve (updating TEB.StackLimit)
///   - Section objects backed by off-heap `EnvBuf` (`BufRef` + GC cleaners):
///     multiple views share coherent backing memory; refcounted via `EnvBuf.retain`
///   - Exports: NtAllocateVirtualMemory, NtFreeVirtualMemory, NtProtectVirtualMemory,
///     NtQueryVirtualMemory, VirtualAlloc, VirtualAllocEx, VirtualFree, VirtualProtect,
///     VirtualQuery, NtCreateSection, NtMapViewOfSection, NtUnmapViewOfSection,
///     CreateFileMappingW, MapViewOfFile, MapViewOfFileEx, UnmapViewOfFile.
module NtVad

open EnvironmentBuffers
open NtPal
open NtHandleTable

// ============================================================================
// Constants
// ============================================================================

[<Literal>]
let LowVaLimit = 0x100000000L // 4 GiB (PML4[0] boundary)

[<Literal>]
let FileMapCopy = 0x0001L
[<Literal>]
let FileMapWrite = 0x0002L
[<Literal>]
let FileMapRead = 0x0004L
[<Literal>]
let FileMapAllAccess = 0x000F001FL
[<Literal>]
let FileMapExecute = 0x0020L

[<Literal>]
let SecCommit = 0x08000000L
[<Literal>]
let SecImage = 0x01000000L
[<Literal>]
let SecReserve = 0x04000000L

[<Literal>]
let MemoryBasicInformation = 0L

// ============================================================================
// VAD & Section Internal Types
// ============================================================================

type VadPageState =
    | PageStateFree = 0
    | PageStateReserved = 1
    | PageStateCommitted = 2

type VadRegionKind =
    | VadPrivate = 1
    | VadMapped = 2
    | VadImage = 3

[<NoEquality; NoComparison>]
type VadSpan = {
    mutable Offset: int64
    mutable Size: int64
    mutable State: VadPageState
    mutable Protect: int64
}

[<NoEquality; NoComparison>]
type VadRegion = {
    mutable Active: bool
    mutable BaseAddr: int64
    mutable RegionSize: int64
    mutable AllocProtect: int64
    mutable Kind: VadRegionKind
    mutable IsLowVa: bool
    mutable IsStack: bool
    mutable StackBase: int64
    mutable StackReserve: int64
    mutable SectionId: int
    mutable SectionOffset: int64
    mutable ViewBuf: BufRef option
    mutable OwnOsAlloc: bool
    mutable Spans: VadSpan[]
    mutable SpanCount: int
}

[<NoEquality; NoComparison>]
type SectionEntry = {
    mutable Active: bool
    mutable MaxSize: int64
    mutable Protect: int64
    mutable AllocAttrs: int64
    mutable BackingFileHandle: int64
    mutable BackingBuf: BufRef option
    mutable NameCodes: int[]
}

let private mkEmptyVad () : VadRegion =
    { Active = false
      BaseAddr = 0L
      RegionSize = 0L
      AllocProtect = 0L
      Kind = VadRegionKind.VadPrivate
      IsLowVa = false
      IsStack = false
      StackBase = 0L
      StackReserve = 0L
      SectionId = -1
      SectionOffset = 0L
      ViewBuf = None
      OwnOsAlloc = false
      Spans = [||]
      SpanCount = 0 }

let private mkEmptySection () : SectionEntry =
    { Active = false
      MaxSize = 0L
      Protect = 0L
      AllocAttrs = 0L
      BackingFileHandle = 0L
      BackingBuf = None
      NameCodes = [||] }

let mutable private vads : VadRegion[] = Array.init 64 (fun _ -> mkEmptyVad ())
let mutable private vadCount = 0

let mutable private sections : SectionEntry[] = Array.init 32 (fun _ -> mkEmptySection ())
let mutable private sectionCount = 0

// Low-VA (< 4 GiB) allocator settings & cursor
let mutable private lowVaModeEnabled = false
let mutable private lowVaProbeCursor = 0x20000000L // 512 MiB start inside PML4[0]

// Telemetry & hooks
let mutable private wxDenialCount = 0L
let mutable private guardFaultCount = 0L
let mutable private stackAutoCommitCount = 0L
let mutable private lastGuardFaultAddr = 0L
let mutable private stackLimitUpdateHook : (int64 -> int64 -> unit) option = None

let setLowVaAllocatorMode (enabled: bool) : unit =
    lowVaModeEnabled <- enabled

let getLowVaAllocatorMode () : bool = lowVaModeEnabled
let getWxDenialCount () : int64 = wxDenialCount
let getGuardFaultCount () : int64 = guardFaultCount
let getStackAutoCommitCount () : int64 = stackAutoCommitCount
let getLastGuardFaultAddr () : int64 = lastGuardFaultAddr

let bindStackLimitUpdateHook (fn: int64 -> int64 -> unit) : unit =
    stackLimitUpdateHook <- Some fn

// ============================================================================
// Span Splitting & Coalescing Helpers (called under palLockEnter)
// ============================================================================

let private findVadByAddrLocked (addr: int64) : int =
    let mutable i = 0
    let mutable found = -1
    while i < vadCount && found < 0 do
        let v = vads.[i]
        if v.Active && addr >= v.BaseAddr && addr < v.BaseAddr + v.RegionSize then
            found <- i
        i <- i + 1
    found

let private checkOverlapLocked (baseAddr: int64) (size: int64) : bool =
    let endAddr = baseAddr + size
    let mutable i = 0
    let mutable overlap = false
    while i < vadCount && not overlap do
        let v = vads.[i]
        if v.Active && baseAddr < v.BaseAddr + v.RegionSize && v.BaseAddr < endAddr then
            overlap <- true
        i <- i + 1
    overlap

let private allocVadSlotLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < vadCount && freeIdx < 0 do
        if not vads.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if vadCount = vads.Length then
            let oldLen = vads.Length
            let next = Array.init (oldLen * 2) (fun idx ->
                if idx < oldLen then vads.[idx] else mkEmptyVad ())
            vads <- next
        let idx = vadCount
        vadCount <- vadCount + 1
        idx

let private allocSectionSlotLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < sectionCount && freeIdx < 0 do
        if not sections.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if sectionCount = sections.Length then
            let oldLen = sections.Length
            let next = Array.init (oldLen * 2) (fun idx ->
                if idx < oldLen then sections.[idx] else mkEmptySection ())
            sections <- next
        let idx = sectionCount
        sectionCount <- sectionCount + 1
        idx

let private findSpanAtOffset (v: VadRegion) (off: int64) : int =
    let mutable i = 0
    let mutable found = -1
    while i < v.SpanCount && found < 0 do
        let s = v.Spans.[i]
        if off >= s.Offset && off < s.Offset + s.Size then found <- i
        i <- i + 1
    found

/// Update sub-range [reqOff, reqOff + reqSize) inside `v` with `newStateOpt` and `newProtOpt`,
/// returning the first span's previous protection.
let private updateVadRangeLocked
    (v: VadRegion)
    (reqOff: int64)
    (reqSize: int64)
    (newStateOpt: VadPageState option)
    (newProtOpt: int64 option) : int64 =
    let reqEnd = reqOff + reqSize
    let out = Array.zeroCreate<VadSpan> (v.SpanCount * 3 + 4)
    let mutable outCount = 0
    let mutable firstOldProt = -1L

    let pushSpan (off: int64) (sz: int64) (st: VadPageState) (prot: int64) =
        if sz > 0L then
            if outCount > 0 then
                let prev = out.[outCount - 1]
                if prev.Offset + prev.Size = off && prev.State = st && prev.Protect = prot then
                    prev.Size <- prev.Size + sz
                else
                    out.[outCount] <- { Offset = off; Size = sz; State = st; Protect = prot }
                    outCount <- outCount + 1
            else
                out.[outCount] <- { Offset = off; Size = sz; State = st; Protect = prot }
                outCount <- outCount + 1

    let mutable i = 0
    while i < v.SpanCount do
        let s = v.Spans.[i]
        let sStart = s.Offset
        let sEnd = s.Offset + s.Size
        if sEnd <= reqOff || sStart >= reqEnd then
            pushSpan sStart s.Size s.State s.Protect
        else
            if firstOldProt < 0L then firstOldProt <- s.Protect
            // Prefix before reqOff
            if sStart < reqOff then
                pushSpan sStart (reqOff - sStart) s.State s.Protect
            // Overlapping middle
            let ovStart = max sStart reqOff
            let ovEnd = min sEnd reqEnd
            let st = match newStateOpt with Some x -> x | None -> s.State
            let pr = match newProtOpt with Some p -> p | None -> s.Protect
            pushSpan ovStart (ovEnd - ovStart) st pr
            // Suffix after reqEnd
            if sEnd > reqEnd then
                pushSpan reqEnd (sEnd - reqEnd) s.State s.Protect
        i <- i + 1

    v.Spans <- out
    v.SpanCount <- outCount
    if firstOldProt < 0L then v.AllocProtect else firstOldProt

// ============================================================================
// Low-VA Allocation Helper (< 4 GiB)
// ============================================================================

let private allocOsVmPages (hint: int64) (size: int64) (allocType: int64) (winProt: int64) (wantLowVa: bool) : int64 =
    if getBackendKind () = PalBackendKind.RbtNativeBackend then
        palVmAlloc hint size allocType winProt wantLowVa
    elif hint <> 0L then
        palVmAlloc hint size allocType winProt wantLowVa
    elif not wantLowVa then
        palVmAlloc 0L size allocType winProt false
    else
        // Probe real < 4 GiB 64 KiB-aligned addresses inside PML4[0] (0x10000000 .. 0x7FFF0000)
        let mutable attempts = 0
        let mutable chosen = 0L
        let step = max AllocGranularity (alignUp size AllocGranularity)
        while attempts < 512 && chosen = 0L do
            let cand = lowVaProbeCursor
            lowVaProbeCursor <- lowVaProbeCursor + step
            if lowVaProbeCursor + size >= 0x7FF00000L then
                lowVaProbeCursor <- 0x10000000L
            let p = palVmAlloc cand size allocType winProt true
            if p <> 0L && p + size <= LowVaLimit then
                chosen <- p
            elif p <> 0L then
                let _ = palVmFree p 0L MemRelease
                ()
            attempts <- attempts + 1
        if chosen <> 0L then chosen
        else
            // Fallback (e.g., 64-bit Linux FSI host where HGlobal > 4 GiB)
            palVmAlloc 0L size allocType winProt true

// ============================================================================
// Strict W^X Check Helper
// ============================================================================

let private checkProtectionStrict (winProt: int64) : int64 =
    if isWxViolation winProt then
        wxDenialCount <- wxDenialCount + 1L
        StatusAccessDenied
    elif not (isValidWinProtect winProt) then
        StatusInvalidPageProtection
    else
        StatusSuccess

// ============================================================================
// NT & Win32 Virtual Memory APIs
// ============================================================================

/// NT `NtAllocateVirtualMemory(ProcessHandle, *BaseAddress, ZeroBits, *RegionSize, AllocationType, Protect) -> NTSTATUS`.
let ntAllocateVirtualMemory
    (processHandle: int64)
    (baseAddrPtr: int64)
    (zeroBits: int64)
    (regionSizePtr: int64)
    (allocType: int64)
    (protect: int64) : int64 =
    if baseAddrPtr = 0L || regionSizePtr = 0L then StatusInvalidParameter
    else
        let validProc =
            isPseudoProcessHandle processHandle ||
            (match tryResolveObject processHandle with Some (ProcessObj _) -> true | _ -> false)
        if not validProc then StatusInvalidHandle
        else
            let protStatus = checkProtectionStrict protect
            if protStatus <> StatusSuccess then protStatus
            else
                let reqBase = ptrRead64 baseAddrPtr
                let reqSize = ptrRead64 regionSizePtr
                let doReserve = (allocType &&& MemReserve) <> 0L
                let doCommit = (allocType &&& MemCommit) <> 0L
                if reqSize <= 0L || (not doReserve && not doCommit) then StatusInvalidParameter
                else
                    let alignedSize = alignUp reqSize PageSize
                    let wantLowVa = lowVaModeEnabled || zeroBits >= 32L || (zeroBits > 0L && zeroBits <= 32L && (allocType &&& MemTopDown) <> 0L)
                    palLockEnter ()
                    let mutable status = StatusSuccess
                    if doCommit && not doReserve && reqBase <> 0L then
                        // Commit pages inside an existing reserved VAD
                        let vIdx = findVadByAddrLocked reqBase
                        if vIdx < 0 then
                            status <- StatusMemoryNotAllocated
                        else
                            let v = vads.[vIdx]
                            let commitBase = alignDown reqBase PageSize
                            let commitEnd = alignUp (reqBase + reqSize) PageSize
                            let commitLen = commitEnd - commitBase
                            if commitEnd > v.BaseAddr + v.RegionSize then
                                status <- StatusConflictingAddresses
                            else
                                let osOk =
                                    if v.OwnOsAlloc then
                                        let p = palVmAlloc commitBase commitLen MemCommit protect v.IsLowVa
                                        p <> 0L
                                    else true
                                if not osOk then
                                    status <- StatusNoMemory
                                else
                                    let _ = updateVadRangeLocked v (commitBase - v.BaseAddr) commitLen (Some VadPageState.PageStateCommitted) (Some protect)
                                    ptrWrite64 baseAddrPtr commitBase
                                    ptrWrite64 regionSizePtr commitLen
                    else
                        // Reserve (and optionally commit) a new VAD region
                        let hint = if reqBase <> 0L then alignDown reqBase AllocGranularity else 0L
                        if hint <> 0L && checkOverlapLocked hint alignedSize then
                            status <- StatusConflictingAddresses
                        else
                            let osAllocType =
                                if doReserve && doCommit then MemReserve ||| MemCommit
                                elif doReserve then MemReserve
                                else MemReserve ||| MemCommit
                            // On Wine9/Windows, committing PAGE_GUARD works directly; reserving needs base prot without PAGE_GUARD
                            let osProt =
                                if doCommit then protect
                                else (protect &&& (~~~PageGuard))
                            let actualBase = allocOsVmPages hint alignedSize osAllocType osProt wantLowVa
                            if actualBase = 0L then
                                status <- StatusNoMemory
                            else
                                let vIdx = allocVadSlotLocked ()
                                let v = vads.[vIdx]
                                v.Active <- true
                                v.BaseAddr <- actualBase
                                v.RegionSize <- alignedSize
                                v.AllocProtect <- protect
                                v.Kind <- VadRegionKind.VadPrivate
                                v.IsLowVa <- wantLowVa || (actualBase + alignedSize <= LowVaLimit)
                                v.IsStack <- false
                                v.StackBase <- 0L
                                v.StackReserve <- 0L
                                v.SectionId <- -1
                                v.SectionOffset <- 0L
                                v.ViewBuf <- None
                                v.OwnOsAlloc <- true
                                let initState = if doCommit then VadPageState.PageStateCommitted else VadPageState.PageStateReserved
                                v.Spans <- [| { Offset = 0L; Size = alignedSize; State = initState; Protect = protect } |]
                                v.SpanCount <- 1
                                ptrWrite64 baseAddrPtr actualBase
                                ptrWrite64 regionSizePtr alignedSize
                    palLockExit ()
                    status

/// NT `NtFreeVirtualMemory(ProcessHandle, *BaseAddress, *RegionSize, FreeType) -> NTSTATUS`.
let ntFreeVirtualMemory
    (processHandle: int64)
    (baseAddrPtr: int64)
    (regionSizePtr: int64)
    (freeType: int64) : int64 =
    if baseAddrPtr = 0L || regionSizePtr = 0L then StatusInvalidParameter
    else
        let validProc =
            isPseudoProcessHandle processHandle ||
            (match tryResolveObject processHandle with Some (ProcessObj _) -> true | _ -> false)
        if not validProc then StatusInvalidHandle
        else
            let reqBase = ptrRead64 baseAddrPtr
            let reqSize = ptrRead64 regionSizePtr
            let isRelease = (freeType &&& MemRelease) <> 0L
            let isDecommit = (freeType &&& MemDecommit) <> 0L
            if reqBase = 0L || (isRelease = isDecommit) then StatusInvalidParameter
            else
                palLockEnter ()
                let vIdx = findVadByAddrLocked reqBase
                let mutable status = StatusSuccess
                if vIdx < 0 then
                    status <- StatusMemoryNotAllocated
                else
                    let v = vads.[vIdx]
                    if isRelease then
                        if reqSize <> 0L && (reqBase <> v.BaseAddr || alignUp reqSize PageSize <> v.RegionSize) then
                            status <- StatusUnableToFreeVm
                        elif v.Kind = VadRegionKind.VadMapped then
                            status <- StatusUnableToFreeVm
                        else
                            if v.OwnOsAlloc then
                                let _ = palVmFree v.BaseAddr 0L MemRelease
                                ()
                            ptrWrite64 baseAddrPtr v.BaseAddr
                            ptrWrite64 regionSizePtr v.RegionSize
                            v.Active <- false
                            v.ViewBuf <- None
                            v.Spans <- [||]
                            v.SpanCount <- 0
                    else
                        // MEM_DECOMMIT
                        let dBase = alignDown reqBase PageSize
                        let dLen =
                            if reqSize = 0L then (v.BaseAddr + v.RegionSize) - dBase
                            else alignUp (reqBase + reqSize) PageSize - dBase
                        if dBase + dLen > v.BaseAddr + v.RegionSize then
                            status <- StatusInvalidParameter
                        else
                            if v.OwnOsAlloc then
                                let _ = palVmFree dBase dLen MemDecommit
                                ()
                            let _ = updateVadRangeLocked v (dBase - v.BaseAddr) dLen (Some VadPageState.PageStateReserved) (Some PageNoAccess)
                            ptrWrite64 baseAddrPtr dBase
                            ptrWrite64 regionSizePtr dLen
                palLockExit ()
                status

/// NT `NtProtectVirtualMemory(ProcessHandle, *BaseAddress, *RegionSize, NewProtect, OldProtectOut) -> NTSTATUS`.
let ntProtectVirtualMemory
    (processHandle: int64)
    (baseAddrPtr: int64)
    (regionSizePtr: int64)
    (newProtect: int64)
    (oldProtectOut: int64) : int64 =
    if baseAddrPtr = 0L || regionSizePtr = 0L || oldProtectOut = 0L then StatusInvalidParameter
    else
        let validProc =
            isPseudoProcessHandle processHandle ||
            (match tryResolveObject processHandle with Some (ProcessObj _) -> true | _ -> false)
        if not validProc then StatusInvalidHandle
        else
            let protStatus = checkProtectionStrict newProtect
            if protStatus <> StatusSuccess then protStatus
            else
                let reqBase = ptrRead64 baseAddrPtr
                let reqSize = ptrRead64 regionSizePtr
                if reqBase = 0L || reqSize <= 0L then StatusInvalidParameter
                else
                    let pBase = alignDown reqBase PageSize
                    let pEnd = alignUp (reqBase + reqSize) PageSize
                    let pLen = pEnd - pBase
                    palLockEnter ()
                    let vIdx = findVadByAddrLocked pBase
                    let mutable status = StatusSuccess
                    if vIdx < 0 then
                        // Address belongs to an externally mapped PE image or stack (already W^X-checked above)
                        let osOk = palVmProtect pBase pLen newProtect oldProtectOut
                        if osOk then
                            if oldProtectOut <> 0L && ptrRead32 oldProtectOut = 0 then
                                ptrWrite32 oldProtectOut (int PageReadWrite)
                            ptrWrite64 baseAddrPtr pBase
                            ptrWrite64 regionSizePtr pLen
                        else
                            status <- StatusInvalidPageProtection
                    else
                        let v = vads.[vIdx]
                        if pEnd > v.BaseAddr + v.RegionSize then
                            status <- StatusNotCommitted
                        else
                            // Verify every overlapping span is committed
                            let reqOff = pBase - v.BaseAddr
                            let reqOffEnd = reqOff + pLen
                            let mutable allCommitted = true
                            let mutable i = 0
                            while i < v.SpanCount && allCommitted do
                                let s = v.Spans.[i]
                                if s.Offset < reqOffEnd && s.Offset + s.Size > reqOff then
                                    if s.State <> VadPageState.PageStateCommitted then
                                        allCommitted <- false
                                i <- i + 1
                            if not allCommitted then
                                status <- StatusNotCommitted
                            else
                                let osOk = palVmProtect pBase pLen newProtect oldProtectOut
                                if not osOk then
                                    status <- StatusInvalidPageProtection
                                else
                                    let oldProt = updateVadRangeLocked v reqOff pLen None (Some newProtect)
                                    ptrWrite32 oldProtectOut (int oldProt)
                                    ptrWrite64 baseAddrPtr pBase
                                    ptrWrite64 regionSizePtr pLen
                    palLockExit ()
                    status

/// NT `NtQueryVirtualMemory(ProcessHandle, BaseAddress, InfoClass, Buffer, Length, ReturnLengthOut) -> NTSTATUS`.
/// Writes Windows x64 `MEMORY_BASIC_INFORMATION` (48 bytes):
///   +0x00 BaseAddress (8)
///   +0x08 AllocationBase (8)
///   +0x10 AllocationProtect (4)
///   +0x14 PartitionId (2) / pad (2)
///   +0x18 RegionSize (8)
///   +0x20 State (4)
///   +0x24 Protect (4)
///   +0x28 Type (4)
///   +0x2C pad (4)
let ntQueryVirtualMemory
    (processHandle: int64)
    (baseAddr: int64)
    (infoClass: int64)
    (outBuf: int64)
    (bufLen: int64)
    (retLenOut: int64) : int64 =
    if outBuf = 0L || infoClass <> MemoryBasicInformation then StatusInvalidParameter
    elif bufLen < 48L then StatusBufferTooSmall
    else
        let validProc =
            isPseudoProcessHandle processHandle ||
            (match tryResolveObject processHandle with Some (ProcessObj _) -> true | _ -> false)
        if not validProc then StatusInvalidHandle
        else
            let pageBase = alignDown baseAddr PageSize
            palLockEnter ()
            let vIdx = findVadByAddrLocked pageBase
            if vIdx < 0 then
                // Free region
                ptrWrite64 (outBuf + 0L) pageBase
                ptrWrite64 (outBuf + 8L) 0L
                ptrWrite32 (outBuf + 16L) 0
                ptrWrite32 (outBuf + 20L) 0
                ptrWrite64 (outBuf + 24L) PageSize
                ptrWrite32 (outBuf + 32L) (int MemFree)
                ptrWrite32 (outBuf + 36L) (int PageNoAccess)
                ptrWrite32 (outBuf + 40L) 0
                ptrWrite32 (outBuf + 44L) 0
            else
                let v = vads.[vIdx]
                let off = pageBase - v.BaseAddr
                let sIdx = findSpanAtOffset v off
                let span = if sIdx >= 0 then v.Spans.[sIdx] else v.Spans.[0]
                let remSize = (span.Offset + span.Size) - off
                let winState =
                    match span.State with
                    | VadPageState.PageStateCommitted -> MemCommit
                    | VadPageState.PageStateReserved -> MemReserve
                    | _ -> MemFree
                let winType =
                    match v.Kind with
                    | VadRegionKind.VadPrivate -> MemPrivate
                    | VadRegionKind.VadMapped -> MemMapped
                    | VadRegionKind.VadImage -> MemImage
                    | _ -> MemPrivate
                ptrWrite64 (outBuf + 0L) pageBase
                ptrWrite64 (outBuf + 8L) v.BaseAddr
                ptrWrite32 (outBuf + 16L) (int v.AllocProtect)
                ptrWrite32 (outBuf + 20L) 0
                ptrWrite64 (outBuf + 24L) remSize
                ptrWrite32 (outBuf + 32L) (int winState)
                ptrWrite32 (outBuf + 36L) (int (if span.State = VadPageState.PageStateCommitted then span.Protect else 0L))
                ptrWrite32 (outBuf + 40L) (int winType)
                ptrWrite32 (outBuf + 44L) 0
            palLockExit ()
            if retLenOut <> 0L then ptrWrite64 retLenOut 48L
            StatusSuccess

// ---- Win32 Virtual* Wrappers ------------------------------------------------

let virtualAllocEx (hProcess: int64) (lpAddress: int64) (dwSize: int64) (flAllocationType: int64) (flProtect: int64) : int64 =
    match allocRaw 16L with
    | None ->
        setLastError ErrorNotEnoughMemory
        0L
    | Some scratch ->
        let basePtr = addr scratch
        let sizePtr = basePtr + 8L
        ptrWrite64 basePtr lpAddress
        ptrWrite64 sizePtr dwSize
        let zeroBits = if lowVaModeEnabled then 32L else 0L
        let st = ntAllocateVirtualMemory hProcess basePtr zeroBits sizePtr flAllocationType flProtect
        let res = if st = StatusSuccess then ptrRead64 basePtr else 0L
        release scratch
        if st <> StatusSuccess then
            setLastError (ntStatusToWin32Error st)
        res

let virtualAlloc (lpAddress: int64) (dwSize: int64) (flAllocationType: int64) (flProtect: int64) : int64 =
    virtualAllocEx CurrentProcessPseudo lpAddress dwSize flAllocationType flProtect

let virtualFree (lpAddress: int64) (dwSize: int64) (dwFreeType: int64) : int64 =
    match allocRaw 16L with
    | None ->
        setLastError ErrorNotEnoughMemory
        0L
    | Some scratch ->
        let basePtr = addr scratch
        let sizePtr = basePtr + 8L
        ptrWrite64 basePtr lpAddress
        ptrWrite64 sizePtr dwSize
        let st = ntFreeVirtualMemory CurrentProcessPseudo basePtr sizePtr dwFreeType
        release scratch
        if st = StatusSuccess then 1L
        else
            setLastError (ntStatusToWin32Error st)
            0L

let virtualProtect (lpAddress: int64) (dwSize: int64) (flNewProtect: int64) (lpflOldProtect: int64) : int64 =
    match allocRaw 16L with
    | None ->
        setLastError ErrorNotEnoughMemory
        0L
    | Some scratch ->
        let basePtr = addr scratch
        let sizePtr = basePtr + 8L
        ptrWrite64 basePtr lpAddress
        ptrWrite64 sizePtr dwSize
        let st = ntProtectVirtualMemory CurrentProcessPseudo basePtr sizePtr flNewProtect lpflOldProtect
        release scratch
        if st = StatusSuccess then 1L
        else
            setLastError (ntStatusToWin32Error st)
            0L

let virtualQuery (lpAddress: int64) (lpBuffer: int64) (dwLength: int64) : int64 =
    match allocRaw 8L with
    | None ->
        setLastError ErrorNotEnoughMemory
        0L
    | Some scratch ->
        let retPtr = addr scratch
        ptrWrite64 retPtr 0L
        let st = ntQueryVirtualMemory CurrentProcessPseudo lpAddress MemoryBasicInformation lpBuffer dwLength retPtr
        let retLen = ptrRead64 retPtr
        release scratch
        if st = StatusSuccess then retLen
        else
            setLastError (ntStatusToWin32Error st)
            0L

// ============================================================================
// Stack Allocation & PAGE_GUARD One-Shot Fault Integration
// ============================================================================

/// Reserve a thread stack of `reserveBytes` and commit the top `commitBytes` + 1 guard page
/// immediately below `StackLimit`. Returns `(stackBase, stackLimit, regionBase)`.
let allocateThreadStack (reserveBytes: int64) (commitBytes: int64) : (int64 * int64 * int64) option =
    let res = alignUp (max reserveBytes (64L * 1024L)) AllocGranularity
    let com = alignUp (max commitBytes (2L * PageSize)) PageSize
    let comClamped = min com (res - PageSize)
    let regionBase = virtualAlloc 0L res MemReserve PageReadWrite
    if regionBase = 0L then None
    else
        let stackBase = regionBase + res
        let commitBase = stackBase - comClamped
        let guardPage = commitBase - PageSize
        let pCommit = virtualAlloc commitBase comClamped MemCommit PageReadWrite
        if pCommit = 0L then
            let _ = virtualFree regionBase 0L MemRelease
            None
        else
            let pGuard = virtualAlloc guardPage PageSize MemCommit (PageReadWrite ||| PageGuard)
            if pGuard = 0L then
                let _ = virtualFree regionBase 0L MemRelease
                None
            else
                palLockEnter ()
                let vIdx = findVadByAddrLocked regionBase
                if vIdx >= 0 then
                    let v = vads.[vIdx]
                    v.IsStack <- true
                    v.StackBase <- stackBase
                    v.StackReserve <- res
                palLockExit ()
                Some (stackBase, commitBase, regionBase)

/// One-shot PAGE_GUARD fault handler (called from RBT-OS #PF upcall or Wine/FSI fault bridge):
///   - If `faultAddr` hits a committed page carrying `PAGE_GUARD`:
///       1. Clears `PAGE_GUARD` on that page (VAD + underlying OS protection)
///       2. If inside a thread stack VAD, auto-commits the next downward guard page
///          (`faultPage - PageSize`) up to `StackBase - StackReserve` and updates TEB.StackLimit!
///       3. Emits `STATUS_GUARD_PAGE_VIOLATION` (0x80000001).
///   - Otherwise returns `STATUS_ACCESS_VIOLATION` (0xC0000005).
let handlePageFault (faultAddr: int64) (_isWrite: bool) : int64 =
    let faultPage = alignDown faultAddr PageSize
    palLockEnter ()
    let vIdx = findVadByAddrLocked faultPage
    let mutable status = StatusAccessViolation
    let mutable newStackLimit = 0L
    let mutable notifyStackBase = 0L
    if vIdx >= 0 then
        let v = vads.[vIdx]
        let off = faultPage - v.BaseAddr
        let sIdx = findSpanAtOffset v off
        if sIdx >= 0 then
            let sp = v.Spans.[sIdx]
            if sp.State = VadPageState.PageStateCommitted && (sp.Protect &&& PageGuard) <> 0L then
                let clearedProt = sp.Protect &&& (~~~PageGuard)
                // Clear PAGE_GUARD one-shot bit in OS page table & VAD
                let mutable oldDummy = 0L
                match allocRaw 8L with
                | Some tmp ->
                    let _ = palVmProtect faultPage PageSize clearedProt (addr tmp)
                    oldDummy <- ptrRead64 (addr tmp)
                    release tmp
                | None -> ()
                let _ = updateVadRangeLocked v off PageSize None (Some clearedProt)
                guardFaultCount <- guardFaultCount + 1L
                lastGuardFaultAddr <- faultAddr
                status <- StatusGuardPageViolation

                // Auto-commit next downward stack guard page up to StackBase - StackReserve
                if v.IsStack then
                    let nextGuardPage = faultPage - PageSize
                    let minAllowed = v.StackBase - v.StackReserve
                    if nextGuardPage >= minAllowed then
                        let nextOff = nextGuardPage - v.BaseAddr
                        let nextIdx = findSpanAtOffset v nextOff
                        if nextIdx >= 0 && v.Spans.[nextIdx].State = VadPageState.PageStateReserved then
                            let ok =
                                if v.OwnOsAlloc then
                                    palVmAlloc nextGuardPage PageSize MemCommit (PageReadWrite ||| PageGuard) v.IsLowVa <> 0L
                                else true
                            if ok then
                                let _ = updateVadRangeLocked v nextOff PageSize (Some VadPageState.PageStateCommitted) (Some (PageReadWrite ||| PageGuard))
                                stackAutoCommitCount <- stackAutoCommitCount + 1L
                                notifyStackBase <- v.StackBase
                                newStackLimit <- faultPage
    palLockExit ()
    if newStackLimit <> 0L then
        match stackLimitUpdateHook with
        | Some fn -> fn notifyStackBase newStackLimit
        | None -> ()
    status

/// Mark an existing VAD region as a PE image (used by NtSehPe loader).
let markVadAsImage (baseAddr: int64) : bool =
    palLockEnter ()
    let vIdx = findVadByAddrLocked baseAddr
    let ok =
        if vIdx >= 0 then
            vads.[vIdx].Kind <- VadRegionKind.VadImage
            true
        else false
    palLockExit ()
    ok

let isVadLowVa (baseAddr: int64) : bool =
    palLockEnter ()
    let vIdx = findVadByAddrLocked baseAddr
    let res = if vIdx >= 0 then vads.[vIdx].IsLowVa else false
    palLockExit ()
    res

// ============================================================================
// Section & View Mapping APIs (EnvBuf Off-Heap Refcounted Backing)
// ============================================================================

let private onSectionZero (obj: NtObject) : unit =
    match obj with
    | SectionObj sid ->
        palLockEnter ()
        if sid >= 0 && sid < sectionCount && sections.[sid].Active then
            sections.[sid].Active <- false
            sections.[sid].BackingBuf <- None
            sections.[sid].NameCodes <- [||]
        palLockExit ()
    | _ -> ()

/// NT `NtCreateSection(SectionHandleOut, DesiredAccess, ObjectAttributes, MaximumSizePtr, SectionPageProtection, AllocationAttributes, FileHandle) -> NTSTATUS`.
let ntCreateSection
    (sectionHandleOut: int64)
    (desiredAccess: int64)
    (_objAttrs: int64)
    (maxSizePtr: int64)
    (sectionProtect: int64)
    (allocAttrs: int64)
    (fileHandle: int64) : int64 =
    if sectionHandleOut = 0L then StatusInvalidParameter
    else
        let protStatus = checkProtectionStrict sectionProtect
        if protStatus <> StatusSuccess then protStatus
        else
            let rawMaxSize = if maxSizePtr <> 0L then ptrRead64 maxSizePtr else PageSize
            if rawMaxSize <= 0L then StatusInvalidParameter
            else
                let size = alignUp rawMaxSize PageSize
                match allocRaw size with
                | None -> StatusNoMemory
                | Some buf ->
                    palLockEnter ()
                    let sid = allocSectionSlotLocked ()
                    let se = sections.[sid]
                    se.Active <- true
                    se.MaxSize <- size
                    se.Protect <- sectionProtect
                    se.AllocAttrs <- if allocAttrs = 0L then SecCommit else allocAttrs
                    se.BackingFileHandle <- fileHandle
                    se.BackingBuf <- Some buf
                    se.NameCodes <- [||]
                    palLockExit ()
                    let h = createHandle (SectionObj sid) (if desiredAccess = 0L then FileMapAllAccess else desiredAccess) false None (Some onSectionZero)
                    ptrWrite64 sectionHandleOut h
                    StatusSuccess

/// NT `NtMapViewOfSection(SectionHandle, ProcessHandle, BaseAddressPtr, ZeroBits, CommitSize, SectionOffsetPtr, ViewSizePtr, InheritDisposition, AllocationType, Win32Protect) -> NTSTATUS`.
let ntMapViewOfSection
    (sectionHandle: int64)
    (processHandle: int64)
    (baseAddrPtr: int64)
    (zeroBits: int64)
    (_commitSize: int64)
    (sectionOffsetPtr: int64)
    (viewSizePtr: int64)
    (_inheritDisp: int64)
    (_allocType: int64)
    (winProtect: int64) : int64 =
    if baseAddrPtr = 0L || viewSizePtr = 0L then StatusInvalidParameter
    else
        let validProc =
            isPseudoProcessHandle processHandle ||
            (match tryResolveObject processHandle with Some (ProcessObj _) -> true | _ -> false)
        if not validProc then StatusInvalidHandle
        else
            let protStatus = checkProtectionStrict winProtect
            if protStatus <> StatusSuccess then protStatus
            else
                match tryResolveObject sectionHandle with
                | Some (SectionObj sid) ->
                    palLockEnter ()
                    let mutable status = StatusSuccess
                    if sid < 0 || sid >= sectionCount || not sections.[sid].Active then
                        status <- StatusInvalidHandle
                    else
                        let se = sections.[sid]
                        match se.BackingBuf with
                        | None -> status <- StatusNoMemory
                        | Some secBuf ->
                            let secOff = if sectionOffsetPtr <> 0L then ptrRead64 sectionOffsetPtr else 0L
                            let reqView = ptrRead64 viewSizePtr
                            let viewSz =
                                if reqView = 0L then se.MaxSize - secOff
                                else alignUp reqView PageSize
                            if secOff < 0L || viewSz <= 0L || secOff + viewSz > se.MaxSize then
                                status <- StatusInvalidParameter
                            else
                                let reqBase = ptrRead64 baseAddrPtr
                                // Retain the section's off-heap EnvBuf so the mapping stays alive
                                // even if the section handle is closed while the view is still mapped!
                                let viewBuf = retain secBuf
                                let baseVa =
                                    if reqBase = 0L && (winProtect &&& PageWriteCopy) = 0L then
                                        // Direct zero-copy coherent view into the off-heap EnvBuf!
                                        addr viewBuf + secOff
                                    else
                                        // Explicit base address or Copy-on-Write view: allocate private pages & copy
                                        let hint = if reqBase <> 0L then alignDown reqBase AllocGranularity else 0L
                                        let wantLowVa = lowVaModeEnabled || zeroBits >= 32L
                                        let p = allocOsVmPages hint viewSz (MemReserve ||| MemCommit) PageReadWrite wantLowVa
                                        if p <> 0L then
                                            copyRaw p (addr viewBuf + secOff) viewSz
                                            if (winProtect &&& 0xFFL) <> PageReadWrite then
                                                match allocRaw 8L with
                                                | Some tmp ->
                                                    let _ = palVmProtect p viewSz winProtect (addr tmp)
                                                    release tmp
                                                | None -> ()
                                        p
                                if baseVa = 0L then
                                    release viewBuf
                                    status <- StatusNoMemory
                                else
                                    let isDirect = (reqBase = 0L && (winProtect &&& PageWriteCopy) = 0L)
                                    let vIdx = allocVadSlotLocked ()
                                    let v = vads.[vIdx]
                                    v.Active <- true
                                    v.BaseAddr <- baseVa
                                    v.RegionSize <- viewSz
                                    v.AllocProtect <- winProtect
                                    v.Kind <- VadRegionKind.VadMapped
                                    v.IsLowVa <- baseVa + viewSz <= LowVaLimit
                                    v.IsStack <- false
                                    v.StackBase <- 0L
                                    v.StackReserve <- 0L
                                    v.SectionId <- sid
                                    v.SectionOffset <- secOff
                                    v.ViewBuf <- Some viewBuf
                                    v.OwnOsAlloc <- not isDirect
                                    v.Spans <- [| { Offset = 0L; Size = viewSz; State = VadPageState.PageStateCommitted; Protect = winProtect } |]
                                    v.SpanCount <- 1
                                    ptrWrite64 baseAddrPtr baseVa
                                    ptrWrite64 viewSizePtr viewSz
                    palLockExit ()
                    status
                | _ -> StatusInvalidHandle

/// NT `NtUnmapViewOfSection(ProcessHandle, BaseAddress) -> NTSTATUS`.
let ntUnmapViewOfSection (processHandle: int64) (baseAddr: int64) : int64 =
    let validProc =
        isPseudoProcessHandle processHandle ||
        (match tryResolveObject processHandle with Some (ProcessObj _) -> true | _ -> false)
    if not validProc then StatusInvalidHandle
    elif baseAddr = 0L then StatusNotMappedView
    else
        palLockEnter ()
        let vIdx = findVadByAddrLocked baseAddr
        let mutable status = StatusSuccess
        if vIdx < 0 || vads.[vIdx].Kind <> VadRegionKind.VadMapped then
            status <- StatusNotMappedView
        else
            let v = vads.[vIdx]
            if v.OwnOsAlloc then
                let _ = palVmFree v.BaseAddr 0L MemRelease
                ()
            // Drop the retained EnvBuf reference (deterministic release + cleaner-safe)
            match v.ViewBuf with
            | Some b -> release b
            | None -> ()
            v.ViewBuf <- None
            v.Active <- false
            v.Spans <- [||]
            v.SpanCount <- 0
        palLockExit ()
        status

// ---- Win32 File Mapping Wrappers --------------------------------------------

let createFileMappingW
    (hFile: int64)
    (_lpAttr: int64)
    (flProtect: int64)
    (dwMaxSizeHigh: int64)
    (dwMaxSizeLow: int64)
    (_lpName: int64) : int64 =
    let protStatus = checkProtectionStrict flProtect
    if protStatus <> StatusSuccess then
        setLastError (ntStatusToWin32Error protStatus)
        0L
    else
        let maxSize = ((dwMaxSizeHigh &&& 0xFFFFFFFFL) <<< 32) ||| (dwMaxSizeLow &&& 0xFFFFFFFFL)
        let effSize = if maxSize <= 0L then PageSize else maxSize
        match allocRaw 16L with
        | None ->
            setLastError ErrorNotEnoughMemory
            0L
        | Some scratch ->
            let hPtr = addr scratch
            let szPtr = hPtr + 8L
            ptrWrite64 hPtr 0L
            ptrWrite64 szPtr effSize
            let st = ntCreateSection hPtr FileMapAllAccess 0L szPtr flProtect SecCommit hFile
            let h = if st = StatusSuccess then ptrRead64 hPtr else 0L
            release scratch
            if st <> StatusSuccess then setLastError (ntStatusToWin32Error st)
            h

let mapViewOfFileEx
    (hFileMappingObject: int64)
    (dwDesiredAccess: int64)
    (dwFileOffsetHigh: int64)
    (dwFileOffsetLow: int64)
    (dwNumberOfBytesToMap: int64)
    (lpBaseAddress: int64) : int64 =
    // Strict W^X check on FileMapExecute + FileMapWrite combination!
    let wantExec = (dwDesiredAccess &&& FileMapExecute) <> 0L
    let wantWrite = (dwDesiredAccess &&& FileMapWrite) <> 0L
    let wantCopy = (dwDesiredAccess &&& FileMapCopy) <> 0L && not wantWrite
    let winProt =
        if wantExec && wantWrite then PageExecuteReadWrite
        elif wantExec && wantCopy then PageExecuteWriteCopy
        elif wantExec then PageExecuteRead
        elif wantWrite then PageReadWrite
        elif wantCopy then PageWriteCopy
        else PageReadOnly
    let protStatus = checkProtectionStrict winProt
    if protStatus <> StatusSuccess then
        setLastError (ntStatusToWin32Error protStatus)
        0L
    else
        let secOff = ((dwFileOffsetHigh &&& 0xFFFFFFFFL) <<< 32) ||| (dwFileOffsetLow &&& 0xFFFFFFFFL)
        match allocRaw 24L with
        | None ->
            setLastError ErrorNotEnoughMemory
            0L
        | Some scratch ->
            let basePtr = addr scratch
            let offPtr = basePtr + 8L
            let szPtr = basePtr + 16L
            ptrWrite64 basePtr lpBaseAddress
            ptrWrite64 offPtr secOff
            ptrWrite64 szPtr dwNumberOfBytesToMap
            let st = ntMapViewOfSection hFileMappingObject CurrentProcessPseudo basePtr 0L 0L offPtr szPtr 2L 0L winProt
            let viewBase = if st = StatusSuccess then ptrRead64 basePtr else 0L
            release scratch
            if st <> StatusSuccess then setLastError (ntStatusToWin32Error st)
            viewBase

let mapViewOfFile
    (hFileMappingObject: int64)
    (dwDesiredAccess: int64)
    (dwFileOffsetHigh: int64)
    (dwFileOffsetLow: int64)
    (dwNumberOfBytesToMap: int64) : int64 =
    mapViewOfFileEx hFileMappingObject dwDesiredAccess dwFileOffsetHigh dwFileOffsetLow dwNumberOfBytesToMap 0L

let unmapViewOfFile (lpBaseAddress: int64) : int64 =
    let st = ntUnmapViewOfSection CurrentProcessPseudo lpBaseAddress
    if st = StatusSuccess then 1L
    else
        setLastError (ntStatusToWin32Error st)
        0L

let getActiveVadCount () : int =
    palLockEnter ()
    let mutable c = 0
    let mutable i = 0
    while i < vadCount do
        if vads.[i].Active then c <- c + 1
        i <- i + 1
    palLockExit ()
    c

let resetForTests () : unit =
    palLockEnter ()
    let mutable i = 0
    while i < vadCount do
        let v = vads.[i]
        if v.Active then
            if v.OwnOsAlloc then let _ = palVmFree v.BaseAddr 0L MemRelease in ()
            match v.ViewBuf with Some b -> release b | None -> ()
            v.ViewBuf <- None
            v.Active <- false
        i <- i + 1
    vadCount <- 0
    let mutable j = 0
    while j < sectionCount do
        if sections.[j].Active then
            match sections.[j].BackingBuf with Some b -> release b | None -> ()
            sections.[j].BackingBuf <- None
            sections.[j].Active <- false
        j <- j + 1
    sectionCount <- 0
    lowVaModeEnabled <- false
    wxDenialCount <- 0L
    guardFaultCount <- 0L
    stackAutoCommitCount <- 0L
    lastGuardFaultAddr <- 0L
    palLockExit ()
