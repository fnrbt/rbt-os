/// Module 4: Win64 `.pdata`/`.xdata` SEH/VEH Engine + PE32+ Dynamic Loader (`NtSehPe.fs`).
///
/// Implements in 100% pure F# (ZERO C production code):
///   1. Full Win64 PE32+ Dynamic Loader:
///      - DOS / NT / COFF / OptionalHeader64 parsing
///      - Strict W^X section mapping via NtVad (.text RX, .rdata RO, .data/.bss RW;
///        rejects any section with both WRITE and EXECUTE with STATUS_ACCESS_DENIED)
///      - Base relocations (DIR64, HIGHLOW, ABSOLUTE)
///      - Export Directory (by name, ordinal, AND forwarded `DLL.Func` / `DLL.#Ord`)
///      - Import Directory (IAT patching by name & ordinal + delay-load hook table)
///      - Static TLS Directory (`IMAGE_DIRECTORY_ENTRY_TLS` template copy via EnvBuf +
///        `AddressOfCallBacks` invocation)
///      - SxS embedded manifest (`RT_MANIFEST = 24`) XML parser for WinSxS assembly resolution
///      - API: LdrLoadDll, LoadLibraryExW, LoadLibraryW, LoadLibraryA, GetModuleHandleExW,
///        GetModuleHandleW, GetProcAddress, FreeLibrary, GetModuleFileNameW
///   2. Win64 Table-Based SEH + VEH Engine:
///      - `.pdata` (`RUNTIME_FUNCTION`) binary search + dynamic `RtlAddFunctionTable` /
///        `RtlDeleteFunctionTable` / `RtlLookupFunctionEntry`
///      - `.xdata` (`UNWIND_INFO` v1/v2 + all `UNWIND_CODE` opcodes: PUSH_NONVOL,
///        ALLOC_LARGE, ALLOC_SMALL, SET_FPREG, SAVE_NONVOL, SAVE_NONVOL_FAR,
///        EPILOG, SAVE_XMM128, SAVE_XMM128_FAR, PUSH_MACHFRAME, plus EHANDLER,
///        UHANDLER, CHAININFO)
///      - RtlAddVectoredExceptionHandler / RtlRemoveVectoredExceptionHandler
///      - RtlVirtualUnwind, RtlDispatchException, RtlUnwindEx, RaiseException,
///        SetUnhandledExceptionFilter.
module NtSehPe

open EnvironmentBuffers
open NtPal
open NtVad
open NtSync

// ============================================================================
// PE32+ & SEH/VEH Constants
// ============================================================================

[<Literal>]
let ImageDosSignature = 0x5A4D
[<Literal>]
let ImageNtSignature = 0x00004550
[<Literal>]
let ImageFileMachineAmd64 = 0x8664
[<Literal>]
let ImageNtOptionalHdr64Magic = 0x020B

[<Literal>]
let ImageDirExport = 0
[<Literal>]
let ImageDirImport = 1
[<Literal>]
let ImageDirResource = 2
[<Literal>]
let ImageDirException = 3
[<Literal>]
let ImageDirBaseReloc = 5
[<Literal>]
let ImageDirTls = 9
[<Literal>]
let ImageDirDelayImport = 13

[<Literal>]
let ImageScnMemExecute = 0x20000000L
[<Literal>]
let ImageScnMemRead = 0x40000000L
[<Literal>]
let ImageScnMemWrite = 0x80000000L

[<Literal>]
let ImageRelBasedAbsolute = 0
[<Literal>]
let ImageRelBasedHighLow = 3
[<Literal>]
let ImageRelBasedDir64 = 10

[<Literal>]
let DllProcessDetach = 0L
[<Literal>]
let DllProcessAttach = 1L

[<Literal>]
let DontResolveDllReferences = 0x00000001L
[<Literal>]
let LoadLibraryAsDatafile = 0x00000002L
[<Literal>]
let GetModuleHandleExFlagFromAddress = 0x00000004L
[<Literal>]
let GetModuleHandleExFlagUnchangedRefCount = 0x00000002L

// UNWIND_INFO flags & opcodes
[<Literal>]
let UnwFlagNHandler = 0
[<Literal>]
let UnwFlagEHandler = 1
[<Literal>]
let UnwFlagUHandler = 2
[<Literal>]
let UnwFlagChainInfo = 4

[<Literal>]
let UwopPushNonvol = 0
[<Literal>]
let UwopAllocLarge = 1
[<Literal>]
let UwopAllocSmall = 2
[<Literal>]
let UwopSetFpReg = 3
[<Literal>]
let UwopSaveNonvol = 4
[<Literal>]
let UwopSaveNonvolFar = 5
[<Literal>]
let UwopEpilog = 6
[<Literal>]
let UwopSpareCode = 7
[<Literal>]
let UwopSaveXmm128 = 8
[<Literal>]
let UwopSaveXmm128Far = 9
[<Literal>]
let UwopPushMachFrame = 10

// Exception & disposition constants
[<Literal>]
let ExceptionContinueExecution = -1L
[<Literal>]
let ExceptionContinueSearch = 0L
[<Literal>]
let ExceptionExecuteHandler = 1L

[<Literal>]
let DispContinueExecution = 0L
[<Literal>]
let DispContinueSearch = 1L
[<Literal>]
let DispNestedException = 2L
[<Literal>]
let DispCollidedUnwind = 3L

[<Literal>]
let ExceptionNoncontinuable = 0x1
[<Literal>]
let ExceptionUnwinding = 0x2
[<Literal>]
let ExceptionTargetUnwind = 0x20

// Windows x64 CONTEXT offsets
[<Literal>]
let CtxOffRax = 0x78L
[<Literal>]
let CtxOffRsp = 0x98L
[<Literal>]
let CtxOffRip = 0xF8L
[<Literal>]
let CtxOffXmm0 = 0x1A0L
[<Literal>]
let CtxSizeBytes = 0x4D0L

// ============================================================================
// Dynamic Function Tables & Loaded Module Registry
// ============================================================================

[<NoEquality; NoComparison>]
type private DynFuncTable = {
    mutable Active: bool
    mutable TableAddr: int64
    mutable EntryCount: int
    mutable BaseAddr: int64
    mutable ImageEnd: int64
}

[<NoEquality; NoComparison>]
type SxsAssemblyInfo = {
    NameCodes: int[]
    VersionCodes: int[]
    ArchCodes: int[]
    TokenCodes: int[]
}

[<NoEquality; NoComparison>]
type LoadedModule = {
    mutable Active: bool
    mutable ImageBase: int64
    mutable ImageSize: int64
    mutable EntryPoint: int64
    mutable RefCount: int
    mutable OwnMapping: bool
    mutable NameCodes: int[]
    mutable FullPathCodes: int[]
    mutable ExportDirRva: int64
    mutable ExportDirSize: int64
    mutable PdataRva: int64
    mutable PdataSize: int64
    mutable TlsIndex: int
    mutable TlsBlockBuf: BufRef option
    mutable TlsCallbackCount: int
    mutable DelayImportCount: int
    mutable SxsDeps: SxsAssemblyInfo[]
}

let private mkEmptyDynTable () : DynFuncTable =
    { Active = false; TableAddr = 0L; EntryCount = 0; BaseAddr = 0L; ImageEnd = 0L }

let private mkEmptyModule () : LoadedModule =
    { Active = false
      ImageBase = 0L
      ImageSize = 0L
      EntryPoint = 0L
      RefCount = 0
      OwnMapping = false
      NameCodes = [||]
      FullPathCodes = [||]
      ExportDirRva = 0L
      ExportDirSize = 0L
      PdataRva = 0L
      PdataSize = 0L
      TlsIndex = -1
      TlsBlockBuf = None
      TlsCallbackCount = 0
      DelayImportCount = 0
      SxsDeps = [||] }

let mutable private dynTables : DynFuncTable[] = Array.init 32 (fun _ -> mkEmptyDynTable ())
let mutable private dynTableCount = 0

let mutable private modules : LoadedModule[] = Array.init 32 (fun _ -> mkEmptyModule ())
let mutable private moduleCount = 0

// Optional image file reader hook (bound by NtFileDirect or Wine9 test harness):
//   fn(pathCodes: int[]) -> BufRef option
let mutable private imageFileReaderHook : (int[] -> BufRef option) option = None
// Optional host symbol resolver hook for external system DLL imports (e.g. kernel32):
//   fn(dllCodes: int[], procCodes: int[], ordinal: int) -> int64
let mutable private externalImportResolverHook : (int[] -> int[] -> int -> int64) option = None
// WinSxS root prefix for manifest-resolved assemblies
let mutable private winSxsRootCodes : int[] = stringToCodes "C:\\Windows\\WinSxS\\"

let bindImageFileReader (fn: int[] -> BufRef option) : unit =
    imageFileReaderHook <- Some fn

let bindExternalImportResolver (fn: int[] -> int[] -> int -> int64) : unit =
    externalImportResolverHook <- Some fn

// ============================================================================
// Vectored Exception Handlers (VEH) & Unhandled Exception Filter
// ============================================================================

[<NoEquality; NoComparison>]
type private VehEntry = {
    mutable Active: bool
    mutable HandleId: int64
    mutable HandlerFn: int64
}

let mutable private vehList : VehEntry[] = Array.init 16 (fun _ -> { Active = false; HandleId = 0L; HandlerFn = 0L })
let mutable private vehCount = 0
let mutable private vehNextId = 0x5000L
let mutable private unhandledExceptionFilterFn = 0L

let rtlAddVectoredExceptionHandler (first: int64) (handlerFn: int64) : int64 =
    if handlerFn = 0L then 0L
    else
        palLockEnter ()
        let id = vehNextId
        vehNextId <- vehNextId + 4L
        if vehCount = vehList.Length then
            let old = vehList.Length
            vehList <- Array.init (old * 2) (fun idx ->
                if idx < old then vehList.[idx] else { Active = false; HandleId = 0L; HandlerFn = 0L })
        if first <> 0L then
            // Prepend at index 0
            let mutable i = vehCount
            while i > 0 do
                vehList.[i] <- vehList.[i - 1]
                i <- i - 1
            vehList.[0] <- { Active = true; HandleId = id; HandlerFn = handlerFn }
            vehCount <- vehCount + 1
        else
            vehList.[vehCount] <- { Active = true; HandleId = id; HandlerFn = handlerFn }
            vehCount <- vehCount + 1
        palLockExit ()
        id

let rtlRemoveVectoredExceptionHandler (handle: int64) : int64 =
    if handle = 0L then 0L
    else
        palLockEnter ()
        let mutable found = -1
        let mutable i = 0
        while i < vehCount && found < 0 do
            if vehList.[i].Active && vehList.[i].HandleId = handle then found <- i
            i <- i + 1
        if found >= 0 then
            let mutable j = found
            while j + 1 < vehCount do
                vehList.[j] <- vehList.[j + 1]
                j <- j + 1
            vehCount <- vehCount - 1
            vehList.[vehCount] <- { Active = false; HandleId = 0L; HandlerFn = 0L }
        palLockExit ()
        if found >= 0 then 1L else 0L

let setUnhandledExceptionFilter (filterFn: int64) : int64 =
    palLockEnter ()
    let prev = unhandledExceptionFilterFn
    unhandledExceptionFilterFn <- filterFn
    palLockExit ()
    prev

// ============================================================================
// `.pdata` Function Table Registration & Binary Search Lookup
// ============================================================================

let rtlAddFunctionTable (functionTable: int64) (entryCount: int64) (baseAddress: int64) : int64 =
    let cnt = int entryCount
    if functionTable = 0L || cnt <= 0 || baseAddress = 0L then 0L
    else
        palLockEnter ()
        let mutable slot = -1
        let mutable i = 0
        while i < dynTableCount && slot < 0 do
            if not dynTables.[i].Active then slot <- i
            i <- i + 1
        if slot < 0 then
            if dynTableCount = dynTables.Length then
                let old = dynTables.Length
                dynTables <- Array.init (old * 2) (fun idx ->
                    if idx < old then dynTables.[idx] else mkEmptyDynTable ())
            slot <- dynTableCount
            dynTableCount <- dynTableCount + 1
        // Compute max EndAddress RVA to bound range fast
        let mutable maxEnd = 0L
        let mutable k = 0
        while k < cnt do
            let endRva = int64 (ptrRead32 (functionTable + int64 (k * 12) + 4L)) &&& 0xFFFFFFFFL
            if endRva > maxEnd then maxEnd <- endRva
            k <- k + 1
        dynTables.[slot].Active <- true
        dynTables.[slot].TableAddr <- functionTable
        dynTables.[slot].EntryCount <- cnt
        dynTables.[slot].BaseAddr <- baseAddress
        dynTables.[slot].ImageEnd <- baseAddress + maxEnd
        palLockExit ()
        1L

let rtlDeleteFunctionTable (functionTable: int64) : int64 =
    if functionTable = 0L then 0L
    else
        palLockEnter ()
        let mutable ok = false
        let mutable i = 0
        while i < dynTableCount && not ok do
            if dynTables.[i].Active && dynTables.[i].TableAddr = functionTable then
                dynTables.[i].Active <- false
                ok <- true
            i <- i + 1
        palLockExit ()
        if ok then 1L else 0L

/// Binary search sorted `RUNTIME_FUNCTION[count]` array for `rva`.
let private binarySearchPdata (tableAddr: int64) (count: int) (rva: int64) : int64 =
    let mutable lo = 0
    let mutable hi = count - 1
    let mutable found = 0L
    while lo <= hi && found = 0L do
        let mid = lo + ((hi - lo) >>> 1)
        let entryAddr = tableAddr + int64 (mid * 12)
        let beginRva = int64 (ptrRead32 (entryAddr + 0L)) &&& 0xFFFFFFFFL
        let endRva = int64 (ptrRead32 (entryAddr + 4L)) &&& 0xFFFFFFFFL
        if rva < beginRva then
            hi <- mid - 1
        elif rva >= endRva then
            lo <- mid + 1
        else
            found <- entryAddr
    found

/// `RtlLookupFunctionEntry(ControlPc, ImageBaseOut, HistoryTable) -> PRUNTIME_FUNCTION`.
let rtlLookupFunctionEntry (controlPc: int64) (imageBaseOut: int64) (_historyTable: int64) : int64 =
    if controlPc = 0L then 0L
    else
        palLockEnter ()
        let mutable foundEntry = 0L
        let mutable foundBase = 0L

        // 1. Check loaded PE modules' `.pdata`
        let mutable m = 0
        while m < moduleCount && foundEntry = 0L do
            let md = modules.[m]
            if md.Active && md.PdataRva <> 0L && md.PdataSize >= 12L &&
               controlPc >= md.ImageBase && controlPc < md.ImageBase + md.ImageSize then
                let rva = controlPc - md.ImageBase
                let tableAddr = md.ImageBase + md.PdataRva
                let cnt = int (md.PdataSize / 12L)
                let rf = binarySearchPdata tableAddr cnt rva
                if rf <> 0L then
                    foundEntry <- rf
                    foundBase <- md.ImageBase
            m <- m + 1

        // 2. Check dynamic function tables (`RtlAddFunctionTable`)
        let mutable t = 0
        while t < dynTableCount && foundEntry = 0L do
            let dt = dynTables.[t]
            if dt.Active && controlPc >= dt.BaseAddr && controlPc < dt.ImageEnd then
                let rva = controlPc - dt.BaseAddr
                let rf = binarySearchPdata dt.TableAddr dt.EntryCount rva
                if rf <> 0L then
                    foundEntry <- rf
                    foundBase <- dt.BaseAddr
            t <- t + 1

        palLockExit ()
        if foundEntry <> 0L && imageBaseOut <> 0L then
            ptrWrite64 imageBaseOut foundBase
        foundEntry

// ============================================================================
// `.xdata` (`UNWIND_INFO` v1/v2) Virtual Unwinder: `RtlVirtualUnwind`
// ============================================================================

let private ctxGetReg (ctx: int64) (reg: int) : int64 =
    ptrRead64 (ctx + CtxOffRax + int64 (reg * 8))

let private ctxSetReg (ctx: int64) (reg: int) (value: int64) : unit =
    ptrWrite64 (ctx + CtxOffRax + int64 (reg * 8)) value

let private ctxSetIntPtr (ctxPtrs: int64) (reg: int) (stackSlotAddr: int64) : unit =
    if ctxPtrs <> 0L then
        ptrWrite64 (ctxPtrs + 0x80L + int64 (reg * 8)) stackSlotAddr

let private ctxSetXmmPtr (ctxPtrs: int64) (reg: int) (stackSlotAddr: int64) : unit =
    if ctxPtrs <> 0L then
        ptrWrite64 (ctxPtrs + int64 (reg * 8)) stackSlotAddr

/// Execute one `UNWIND_INFO` block (handling chained info iteratively to avoid recursion depth limits).
/// `RtlVirtualUnwind(HandlerType, ImageBase, ControlPc, FunctionEntry, ContextRecord, HandlerDataOut, EstablisherFrameOut, ContextPointers) -> LanguageHandler`.
let rtlVirtualUnwind
    (handlerType: int64)
    (imageBase: int64)
    (controlPc: int64)
    (functionEntry: int64)
    (contextRecord: int64)
    (handlerDataOut: int64)
    (establisherFrameOut: int64)
    (contextPointers: int64) : int64 =
    if imageBase = 0L || functionEntry = 0L || contextRecord = 0L then 0L
    else
        let mutable curRf = functionEntry
        let mutable firstChain = true
        let mutable langHandler = 0L
        let mutable langData = 0L
        let mutable establisherFrame = ctxGetReg contextRecord 4 // default: current RSP
        let mutable machFramePopped = false
        let mutable chainDepth = 0

        let mutable keepChaining = true
        while keepChaining && chainDepth < 32 do
            chainDepth <- chainDepth + 1
            let beginRva = int64 (ptrRead32 (curRf + 0L)) &&& 0xFFFFFFFFL
            let rawUnwindRva = int64 (ptrRead32 (curRf + 8L)) &&& 0xFFFFFFFFL
            // Follow indirection if bit 0 is set (chained runtime function indirection)
            if (rawUnwindRva &&& 1L) <> 0L then
                curRf <- imageBase + (rawUnwindRva &&& (~~~1L))
            else
                let unwindAddr = imageBase + rawUnwindRva
                let verFlags = ptrRead8 (unwindAddr + 0L)
                let flags = (verFlags >>> 3) &&& 0x1F
                let prologSize = ptrRead8 (unwindAddr + 1L)
                let codeCount = ptrRead8 (unwindAddr + 2L)
                let frameByte = ptrRead8 (unwindAddr + 3L)
                let frameReg = frameByte &&& 0x0F
                let frameOff = ((frameByte >>> 4) &&& 0x0F) * 16

                let prologOff =
                    if firstChain then controlPc - (imageBase + beginRva)
                    else int64 prologSize + 1L // chained parent prolog already completed

                // Establisher frame calculation (only on the primary UNWIND_INFO)
                if firstChain then
                    if frameReg = 0 then
                        establisherFrame <- ctxGetReg contextRecord 4 // RSP
                    else
                        establisherFrame <- ctxGetReg contextRecord frameReg - int64 frameOff

                // Check for EHANDLER / UHANDLER on the primary entry when past prolog
                if firstChain && prologOff >= int64 prologSize && (flags &&& UnwFlagChainInfo) = 0 then
                    let wantE = (handlerType &&& int64 UnwFlagEHandler) <> 0L && (flags &&& UnwFlagEHandler) <> 0
                    let wantU = (handlerType &&& int64 UnwFlagUHandler) <> 0L && (flags &&& UnwFlagUHandler) <> 0
                    if wantE || wantU then
                        let alignedCodes = (codeCount + 1) &&& (~~~1)
                        let tailAddr = unwindAddr + 4L + int64 (alignedCodes * 2)
                        let handlerRva = int64 (ptrRead32 tailAddr) &&& 0xFFFFFFFFL
                        if handlerRva <> 0L then
                            langHandler <- imageBase + handlerRva
                            langData <- tailAddr + 4L

                // Determine frame base address for SAVE_NONVOL / SAVE_XMM128 offsets
                let frameBase =
                    if frameReg = 0 then ctxGetReg contextRecord 4
                    else ctxGetReg contextRecord frameReg

                // Walk UNWIND_CODEs
                let codesBase = unwindAddr + 4L
                let mutable idx = 0
                while idx < codeCount do
                    let codeAddr = codesBase + int64 (idx * 2)
                    let codeOff = int64 (ptrRead8 (codeAddr + 0L))
                    let opByte = ptrRead8 (codeAddr + 1L)
                    let op = opByte &&& 0x0F
                    let info = (opByte >>> 4) &&& 0x0F

                    // Determine slot count consumed by this opcode
                    let slots =
                        match op with
                        | UwopPushNonvol -> 1
                        | UwopAllocLarge -> if info = 0 then 2 else 3
                        | UwopAllocSmall -> 1
                        | UwopSetFpReg -> 1
                        | UwopSaveNonvol -> 2
                        | UwopSaveNonvolFar -> 3
                        | UwopEpilog -> 1
                        | UwopSpareCode -> 3
                        | UwopSaveXmm128 -> 2
                        | UwopSaveXmm128Far -> 3
                        | UwopPushMachFrame -> 1
                        | _ -> 1

                    // Apply unwind operation ONLY if ControlPc is at or past this prolog instruction
                    if prologOff >= codeOff then
                        match op with
                        | UwopPushNonvol ->
                            let rsp = ctxGetReg contextRecord 4
                            let savedVal = ptrRead64 rsp
                            ctxSetReg contextRecord info savedVal
                            ctxSetIntPtr contextPointers info rsp
                            ctxSetReg contextRecord 4 (rsp + 8L)
                        | UwopAllocLarge ->
                            let allocSize =
                                if info = 0 then
                                    int64 (ptrRead16 (codesBase + int64 ((idx + 1) * 2))) * 8L
                                else
                                    let lo16 = int64 (ptrRead16 (codesBase + int64 ((idx + 1) * 2)))
                                    let hi16 = int64 (ptrRead16 (codesBase + int64 ((idx + 2) * 2)))
                                    lo16 ||| (hi16 <<< 16)
                            let rsp = ctxGetReg contextRecord 4
                            ctxSetReg contextRecord 4 (rsp + allocSize)
                        | UwopAllocSmall ->
                            let allocSize = int64 ((info + 1) * 8)
                            let rsp = ctxGetReg contextRecord 4
                            ctxSetReg contextRecord 4 (rsp + allocSize)
                        | UwopSetFpReg ->
                            if frameReg <> 0 then
                                let fpVal = ctxGetReg contextRecord frameReg
                                ctxSetReg contextRecord 4 (fpVal - int64 frameOff)
                        | UwopSaveNonvol ->
                            let off = int64 (ptrRead16 (codesBase + int64 ((idx + 1) * 2))) * 8L
                            let slotAddr = frameBase + off
                            ctxSetReg contextRecord info (ptrRead64 slotAddr)
                            ctxSetIntPtr contextPointers info slotAddr
                        | UwopSaveNonvolFar ->
                            let lo16 = int64 (ptrRead16 (codesBase + int64 ((idx + 1) * 2)))
                            let hi16 = int64 (ptrRead16 (codesBase + int64 ((idx + 2) * 2)))
                            let off = lo16 ||| (hi16 <<< 16)
                            let slotAddr = frameBase + off
                            ctxSetReg contextRecord info (ptrRead64 slotAddr)
                            ctxSetIntPtr contextPointers info slotAddr
                        | UwopSaveXmm128 ->
                            let off = int64 (ptrRead16 (codesBase + int64 ((idx + 1) * 2))) * 16L
                            let slotAddr = frameBase + off
                            let xmmDst = contextRecord + CtxOffXmm0 + int64 (info * 16)
                            ptrWrite64 xmmDst (ptrRead64 slotAddr)
                            ptrWrite64 (xmmDst + 8L) (ptrRead64 (slotAddr + 8L))
                            ctxSetXmmPtr contextPointers info slotAddr
                        | UwopSaveXmm128Far ->
                            let lo16 = int64 (ptrRead16 (codesBase + int64 ((idx + 1) * 2)))
                            let hi16 = int64 (ptrRead16 (codesBase + int64 ((idx + 2) * 2)))
                            let off = lo16 ||| (hi16 <<< 16)
                            let slotAddr = frameBase + off
                            let xmmDst = contextRecord + CtxOffXmm0 + int64 (info * 16)
                            ptrWrite64 xmmDst (ptrRead64 slotAddr)
                            ptrWrite64 (xmmDst + 8L) (ptrRead64 (slotAddr + 8L))
                            ctxSetXmmPtr contextPointers info slotAddr
                        | UwopPushMachFrame ->
                            let rsp = ctxGetReg contextRecord 4
                            let errSkip = if info <> 0 then 8L else 0L
                            let retRip = ptrRead64 (rsp + errSkip)
                            let retRsp = ptrRead64 (rsp + errSkip + 24L)
                            ptrWrite64 (contextRecord + CtxOffRip) retRip
                            ctxSetReg contextRecord 4 retRsp
                            machFramePopped <- true
                        | _ -> ()

                    idx <- idx + slots

                // Follow UNW_FLAG_CHAININFO if present
                if (flags &&& UnwFlagChainInfo) <> 0 then
                    let alignedCodes = (codeCount + 1) &&& (~~~1)
                    curRf <- unwindAddr + 4L + int64 (alignedCodes * 2)
                    firstChain <- false
                else
                    keepChaining <- false

        // Pop return address from stack unless UWOP_PUSH_MACHFRAME already restored RIP/RSP
        if not machFramePopped then
            let rsp = ctxGetReg contextRecord 4
            let retAddr = ptrRead64 rsp
            ptrWrite64 (contextRecord + CtxOffRip) retAddr
            ctxSetReg contextRecord 4 (rsp + 8L)

        if establisherFrameOut <> 0L then ptrWrite64 establisherFrameOut establisherFrame
        if handlerDataOut <> 0L then ptrWrite64 handlerDataOut langData
        langHandler

// ============================================================================
// `RtlDispatchException`, `RtlUnwindEx`, `RaiseException`
// ============================================================================

/// Dispatch an exception through:
///   1. Vectored Exception Handlers (VEH) in registration order
///   2. Stack-walking `.pdata`/`.xdata` table-based SEH `UNW_FLAG_EHANDLER` handlers
///   3. `SetUnhandledExceptionFilter` fallback
/// Returns 1 if handled (continue execution), 0 if unhandled.
let rtlDispatchException (exceptionRecord: int64) (contextRecord: int64) : int64 =
    if exceptionRecord = 0L || contextRecord = 0L then 0L
    else
        match allocRaw (CtxSizeBytes + 128L) with
        | None -> 0L
        | Some scratch ->
            let sBase = addr scratch
            let excPtrsAddr = sBase
            let dispCtxAddr = sBase + 16L
            let imgBaseOut = sBase + 80L
            let hDataOut = sBase + 88L
            let estFrameOut = sBase + 96L
            let unwindCtx = sBase + 128L

            ptrWrite64 (excPtrsAddr + 0L) exceptionRecord
            ptrWrite64 (excPtrsAddr + 8L) contextRecord

            // 1. Invoke Vectored Exception Handlers (snapshot under lock)
            palLockEnter ()
            let snapCnt = vehCount
            let snapFns = Array.init snapCnt (fun i -> vehList.[i].HandlerFn)
            palLockExit ()

            let mutable handled = false
            let mutable v = 0
            while v < snapCnt && not handled do
                if snapFns.[v] <> 0L then
                    let disp = callRaw1 snapFns.[v] excPtrsAddr
                    if int disp = -1 then
                        handled <- true
                v <- v + 1

            if handled then
                release scratch
                1L
            else
                // 2. Walk call stack using `.pdata` + `.xdata` (`RtlLookupFunctionEntry` + `RtlVirtualUnwind`)
                copyRaw unwindCtx contextRecord CtxSizeBytes
                let mutable depth = 0
                let mutable stopWalk = false
                while not handled && not stopWalk && depth < 64 do
                    depth <- depth + 1
                    let controlPc = ptrRead64 (unwindCtx + CtxOffRip)
                    if controlPc = 0L then
                        stopWalk <- true
                    else
                        ptrWrite64 imgBaseOut 0L
                        let rf = rtlLookupFunctionEntry controlPc imgBaseOut 0L
                        if rf = 0L then
                            // Leaf function: pop return address directly from [RSP]
                            let rsp = ctxGetReg unwindCtx 4
                            if rsp = 0L then stopWalk <- true
                            else
                                let retIp = ptrRead64 rsp
                                ptrWrite64 (unwindCtx + CtxOffRip) retIp
                                ctxSetReg unwindCtx 4 (rsp + 8L)
                        else
                            let imgBase = ptrRead64 imgBaseOut
                            ptrWrite64 hDataOut 0L
                            ptrWrite64 estFrameOut 0L
                            let langHandler =
                                rtlVirtualUnwind (int64 UnwFlagEHandler) imgBase controlPc rf unwindCtx hDataOut estFrameOut 0L
                            if langHandler <> 0L then
                                let estFrame = ptrRead64 estFrameOut
                                let hData = ptrRead64 hDataOut
                                ptrWrite64 (dispCtxAddr + 0L) controlPc
                                ptrWrite64 (dispCtxAddr + 8L) imgBase
                                ptrWrite64 (dispCtxAddr + 16L) rf
                                ptrWrite64 (dispCtxAddr + 24L) estFrame
                                ptrWrite64 (dispCtxAddr + 32L) 0L
                                ptrWrite64 (dispCtxAddr + 40L) contextRecord
                                ptrWrite64 (dispCtxAddr + 48L) langHandler
                                ptrWrite64 (dispCtxAddr + 56L) hData
                                let disp = callRaw4 langHandler exceptionRecord estFrame contextRecord dispCtxAddr
                                if int disp = int DispContinueExecution then
                                    handled <- true
                                elif int disp = int DispNestedException || int disp = int DispCollidedUnwind then
                                    ()
                if handled then
                    release scratch
                    1L
                else
                    // 3. Unhandled exception filter
                    let uef = unhandledExceptionFilterFn
                    let uefHandled =
                        if uef <> 0L then int (callRaw1 uef excPtrsAddr) = -1
                        else false
                    release scratch
                    if uefHandled then 1L else 0L

/// `RtlUnwindEx(TargetFrame, TargetIp, ExceptionRecord, ReturnValue, OriginalContext, HistoryTable)`:
/// Walks stack invoking `UNW_FLAG_UHANDLER` termination/finally handlers until `EstablisherFrame >= TargetFrame`.
let rtlUnwindEx
    (targetFrame: int64)
    (targetIp: int64)
    (exceptionRecord: int64)
    (returnValue: int64)
    (contextRecord: int64)
    (_historyTable: int64) : int64 =
    if contextRecord = 0L then 0L
    else
        match allocRaw 256L with
        | None -> 0L
        | Some scratch ->
            let sBase = addr scratch
            let dispCtxAddr = sBase
            let imgBaseOut = sBase + 64L
            let hDataOut = sBase + 72L
            let estFrameOut = sBase + 80L
            let synthExc = sBase + 96L

            let excRec =
                if exceptionRecord <> 0L then exceptionRecord
                else
                    zeroRaw synthExc 152L
                    ptrWrite32 (synthExc + 0L) (int StatusUnsuccessful)
                    synthExc

            let mutable unwindCount = 0L
            let mutable doneUnwind = false
            let mutable depth = 0
            while not doneUnwind && depth < 64 do
                depth <- depth + 1
                let controlPc = ptrRead64 (contextRecord + CtxOffRip)
                if controlPc = 0L then doneUnwind <- true
                else
                    ptrWrite64 imgBaseOut 0L
                    let rf = rtlLookupFunctionEntry controlPc imgBaseOut 0L
                    if rf = 0L then
                        let rsp = ctxGetReg contextRecord 4
                        if rsp = 0L then doneUnwind <- true
                        else
                            let retIp = ptrRead64 rsp
                            ptrWrite64 (contextRecord + CtxOffRip) retIp
                            ctxSetReg contextRecord 4 (rsp + 8L)
                    else
                        let imgBase = ptrRead64 imgBaseOut
                        ptrWrite64 hDataOut 0L
                        ptrWrite64 estFrameOut 0L
                        let langHandler =
                            rtlVirtualUnwind (int64 UnwFlagUHandler) imgBase controlPc rf contextRecord hDataOut estFrameOut 0L
                        let estFrame = ptrRead64 estFrameOut
                        let isTarget = targetFrame <> 0L && estFrame >= targetFrame
                        if langHandler <> 0L then
                            let oldFlags = ptrRead32 (excRec + 4L)
                            let newFlags = oldFlags ||| ExceptionUnwinding ||| (if isTarget then ExceptionTargetUnwind else 0)
                            ptrWrite32 (excRec + 4L) newFlags
                            ptrWrite64 (dispCtxAddr + 0L) controlPc
                            ptrWrite64 (dispCtxAddr + 8L) imgBase
                            ptrWrite64 (dispCtxAddr + 16L) rf
                            ptrWrite64 (dispCtxAddr + 24L) estFrame
                            ptrWrite64 (dispCtxAddr + 32L) targetIp
                            ptrWrite64 (dispCtxAddr + 40L) contextRecord
                            ptrWrite64 (dispCtxAddr + 48L) langHandler
                            ptrWrite64 (dispCtxAddr + 56L) (ptrRead64 hDataOut)
                            let _ = callRaw4 langHandler excRec estFrame contextRecord dispCtxAddr
                            unwindCount <- unwindCount + 1L
                        if isTarget then
                            ptrWrite64 (contextRecord + CtxOffRax) returnValue
                            if targetIp <> 0L then ptrWrite64 (contextRecord + CtxOffRip) targetIp
                            doneUnwind <- true
            release scratch
            unwindCount

let raiseException (dwExceptionCode: int64) (dwExceptionFlags: int64) (nNumberOfArguments: int64) (lpArguments: int64) : int64 =
    match allocRaw (CtxSizeBytes + 160L) with
    | None -> 0L
    | Some scratch ->
        let excRec = addr scratch
        let ctxRec = excRec + 160L
        ptrWrite32 (excRec + 0L) (int dwExceptionCode)
        ptrWrite32 (excRec + 4L) (int dwExceptionFlags)
        ptrWrite64 (excRec + 8L) 0L
        ptrWrite64 (excRec + 16L) 0L
        let nArgs = if lpArguments = 0L then 0 else min 15 (max 0 (int nNumberOfArguments))
        ptrWrite32 (excRec + 24L) nArgs
        let mutable i = 0
        while i < nArgs do
            ptrWrite64 (excRec + 32L + int64 (i * 8)) (ptrRead64 (lpArguments + int64 (i * 8)))
            i <- i + 1
        let handled = rtlDispatchException excRec ctxRec
        release scratch
        handled

// ============================================================================
// SxS Embedded Manifest Parser (Resource Directory Type 24 = RT_MANIFEST)
// ============================================================================

let private findAsciiSubstr (buf: int64) (len: int) (startIdx: int) (needle: int[]) : int =
    if needle.Length = 0 || startIdx < 0 || startIdx + needle.Length > len then -1
    else
        let last = len - needle.Length
        let mutable i = startIdx
        let mutable found = -1
        while i <= last && found < 0 do
            let mutable j = 0
            let mutable eq = true
            while j < needle.Length && eq do
                if ptrRead8 (buf + int64 (i + j)) <> needle.[j] then eq <- false
                j <- j + 1
            if eq then found <- i
            i <- i + 1
        found

let private extractXmlAttr (buf: int64) (tagStart: int) (tagEnd: int) (attrName: string) : int[] =
    let pat = stringToCodes (attrName + "=\"")
    let pos = findAsciiSubstr buf tagEnd tagStart pat
    if pos < 0 then [||]
    else
        let vStart = pos + pat.Length
        let mutable vEnd = vStart
        while vEnd < tagEnd && ptrRead8 (buf + int64 vEnd) <> int '"' do
            vEnd <- vEnd + 1
        let n = vEnd - vStart
        let out = Array.zeroCreate<int> n
        let mutable i = 0
        while i < n do
            out.[i] <- ptrRead8 (buf + int64 (vStart + i))
            i <- i + 1
        out

/// Parse embedded `<dependentAssembly><assemblyIdentity .../></dependentAssembly>` entries from manifest XML.
let parseSxsManifestXml (xmlAddr: int64) (xmlLen: int) : SxsAssemblyInfo[] =
    if xmlAddr = 0L || xmlLen <= 0 then [||]
    else
        let tagOpen = stringToCodes "<assemblyIdentity"
        let results = Array.zeroCreate<SxsAssemblyInfo> 16
        let mutable count = 0
        let mutable pos = 0
        while pos < xmlLen && count < 16 do
            let hit = findAsciiSubstr xmlAddr xmlLen pos tagOpen
            if hit < 0 then
                pos <- xmlLen
            else
                let mutable tagEnd = hit + tagOpen.Length
                while tagEnd < xmlLen && ptrRead8 (xmlAddr + int64 tagEnd) <> int '>' do
                    tagEnd <- tagEnd + 1
                let name = extractXmlAttr xmlAddr hit tagEnd "name"
                let ver = extractXmlAttr xmlAddr hit tagEnd "version"
                let arch = extractXmlAttr xmlAddr hit tagEnd "processorArchitecture"
                let tok = extractXmlAttr xmlAddr hit tagEnd "publicKeyToken"
                if name.Length > 0 then
                    results.[count] <- { NameCodes = name; VersionCodes = ver; ArchCodes = arch; TokenCodes = tok }
                    count <- count + 1
                pos <- tagEnd + 1
        if count = 0 then [||]
        else Array.init count (fun i -> results.[i])

/// Walk PE Resource Directory (`DataDirectory[2]`) for `RT_MANIFEST` (type ID 24).
let private findEmbeddedManifest (imageBase: int64) (resRva: int64) (resSize: int64) : (int64 * int) option =
    if resRva = 0L || resSize < 16L then None
    else
        let resRoot = imageBase + resRva
        let findSubdir (dirAddr: int64) (wantId: int) : int64 =
            let numNamed = ptrRead16 (dirAddr + 12L)
            let numId = ptrRead16 (dirAddr + 14L)
            let total = numNamed + numId
            let mutable i = 0
            let mutable found = 0L
            while i < total && found = 0L do
                let eAddr = dirAddr + 16L + int64 (i * 8)
                let nameOrId = ptrRead32 (eAddr + 0L)
                let offToData = ptrRead32 (eAddr + 4L)
                if wantId < 0 || nameOrId = wantId then
                    found <- int64 offToData &&& 0xFFFFFFFFL
                i <- i + 1
            found
        // Level 1: Type = 24 (RT_MANIFEST)
        let lvl1 = findSubdir resRoot 24
        if (lvl1 &&& 0x80000000L) = 0L then None
        else
            // Level 2: first resource ID (1 for EXE, 2 for DLL, etc.)
            let lvl2 = findSubdir (resRoot + (lvl1 &&& 0x7FFFFFFFL)) -1
            if (lvl2 &&& 0x80000000L) = 0L then None
            else
                // Level 3: first language -> IMAGE_RESOURCE_DATA_ENTRY (OffsetToData, Size)
                let lvl3 = findSubdir (resRoot + (lvl2 &&& 0x7FFFFFFFL)) -1
                if lvl3 = 0L || (lvl3 &&& 0x80000000L) <> 0L then None
                else
                    let dataEntry = resRoot + lvl3
                    let dataRva = int64 (ptrRead32 (dataEntry + 0L)) &&& 0xFFFFFFFFL
                    let dataSz = ptrRead32 (dataEntry + 4L)
                    if dataRva > 0L && dataSz > 0 then Some (imageBase + dataRva, dataSz)
                    else None

// ============================================================================
// PE32+ Module Registry, Export Resolution (Name / Ordinal / Forwarder) & Loader
// ============================================================================

let private extractBaseName (pathCodes: int[]) : int[] =
    let mutable lastSep = -1
    let mutable i = 0
    while i < pathCodes.Length do
        if pathCodes.[i] = int '\\' || pathCodes.[i] = int '/' then lastSep <- i
        i <- i + 1
    if lastSep >= 0 then sliceCodes pathCodes (lastSep + 1) (pathCodes.Length - lastSep - 1)
    else pathCodes

let private ensureDllExtension (nameCodes: int[]) : int[] =
    let mutable hasDot = false
    let mutable i = 0
    while i < nameCodes.Length do
        if nameCodes.[i] = int '.' then hasDot <- true
        i <- i + 1
    if hasDot then nameCodes
    else concatCodes nameCodes (stringToCodes ".dll")

let private allocModuleSlotLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < moduleCount && freeIdx < 0 do
        if not modules.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if moduleCount = modules.Length then
            let old = modules.Length
            modules <- Array.init (old * 2) (fun idx -> if idx < old then modules.[idx] else mkEmptyModule ())
        let idx = moduleCount
        moduleCount <- moduleCount + 1
        idx

let private findModuleByBaseLocked (imageBase: int64) : int =
    let mutable i = 0
    let mutable found = -1
    while i < moduleCount && found < 0 do
        if modules.[i].Active && modules.[i].ImageBase = imageBase then found <- i
        i <- i + 1
    found

let private findModuleByNameLocked (nameCodes: int[]) : int =
    let targetBase = extractBaseName nameCodes
    let targetWithDll = ensureDllExtension targetBase
    // Map legacy wsock32.dll dynamically onto ws2_32.dll when ws2_32.dll is loaded
    let wsockAlias =
        if codesEqualIgnoreCase targetWithDll (stringToCodes "wsock32.dll") then
            stringToCodes "ws2_32.dll"
        else [||]
    let mutable i = 0
    let mutable found = -1
    while i < moduleCount && found < 0 do
        let m = modules.[i]
        if m.Active then
            if codesEqualIgnoreCase m.NameCodes targetBase ||
               codesEqualIgnoreCase m.NameCodes targetWithDll ||
               codesEqualIgnoreCase m.FullPathCodes nameCodes ||
               (wsockAlias.Length > 0 && codesEqualIgnoreCase m.NameCodes wsockAlias) then
                found <- i
        i <- i + 1
    found

/// Register an already-mapped Win64 PE32+ image (e.g. main executable or Wine host DLL)
/// so its `.pdata`/`.xdata` and Export Directory are immediately searchable by our
/// `RtlLookupFunctionEntry`, `GetModuleHandleW`, and `GetProcAddress`!
let registerExistingPeModule (imageBase: int64) (nameCodes: int[]) (fullPathCodes: int[]) : int64 =
    if imageBase = 0L then 0L
    elif ptrRead16 imageBase <> ImageDosSignature then 0L
    else
        let lfNew = int64 (ptrRead32 (imageBase + 0x3CL))
        if lfNew <= 0L || ptrRead32 (imageBase + lfNew) <> ImageNtSignature then 0L
        else
            let optBase = imageBase + lfNew + 24L
            if ptrRead16 optBase <> ImageNtOptionalHdr64Magic then 0L
            else
                let imgSize = int64 (ptrRead32 (optBase + 56L)) &&& 0xFFFFFFFFL
                let entryRva = int64 (ptrRead32 (optBase + 16L)) &&& 0xFFFFFFFFL
                let dirBase = optBase + 112L
                let expRva = int64 (ptrRead32 (dirBase + int64 (ImageDirExport * 8))) &&& 0xFFFFFFFFL
                let expSize = int64 (ptrRead32 (dirBase + int64 (ImageDirExport * 8) + 4L)) &&& 0xFFFFFFFFL
                let resRva = int64 (ptrRead32 (dirBase + int64 (ImageDirResource * 8))) &&& 0xFFFFFFFFL
                let resSize = int64 (ptrRead32 (dirBase + int64 (ImageDirResource * 8) + 4L)) &&& 0xFFFFFFFFL
                let pdataRva = int64 (ptrRead32 (dirBase + int64 (ImageDirException * 8))) &&& 0xFFFFFFFFL
                let pdataSize = int64 (ptrRead32 (dirBase + int64 (ImageDirException * 8) + 4L)) &&& 0xFFFFFFFFL
                let sxs =
                    match findEmbeddedManifest imageBase resRva resSize with
                    | Some (mAddr, mLen) -> parseSxsManifestXml mAddr mLen
                    | None -> [||]
                palLockEnter ()
                let existing = findModuleByBaseLocked imageBase
                let slot = if existing >= 0 then existing else allocModuleSlotLocked ()
                let md = modules.[slot]
                md.Active <- true
                md.ImageBase <- imageBase
                md.ImageSize <- imgSize
                md.EntryPoint <- if entryRva <> 0L then imageBase + entryRva else 0L
                md.RefCount <- if existing >= 0 then md.RefCount + 1 else 1
                md.OwnMapping <- false
                md.NameCodes <- if nameCodes.Length > 0 then nameCodes else extractBaseName fullPathCodes
                md.FullPathCodes <- if fullPathCodes.Length > 0 then fullPathCodes else nameCodes
                md.ExportDirRva <- expRva
                md.ExportDirSize <- expSize
                md.PdataRva <- pdataRva
                md.PdataSize <- pdataSize
                md.TlsIndex <- -1
                md.TlsBlockBuf <- None
                md.TlsCallbackCount <- 0
                md.DelayImportCount <- 0
                md.SxsDeps <- sxs
                palLockExit ()
                imageBase

let private parseDecimalCodes (codes: int[]) (startIdx: int) : int =
    let mutable acc = 0
    let mutable i = startIdx
    while i < codes.Length do
        let c = codes.[i]
        if c >= 48 && c <= 57 then
            acc <- acc * 10 + (c - 48)
        i <- i + 1
    acc

/// Resolve an export by name or ordinal, following forwarded `DLL.Func` / `DLL.#Ordinal` chains!
let rec resolveExportRecursive (imageBase: int64) (procNameCodes: int[]) (ordinal: int) (depth: int) : int64 =
    if imageBase = 0L || depth > 8 then 0L
    else
        palLockEnter ()
        let mIdx = findModuleByBaseLocked imageBase
        let regExpRva, regExpSize =
            if mIdx >= 0 then modules.[mIdx].ExportDirRva, modules.[mIdx].ExportDirSize
            else 0L, 0L
        palLockExit ()

        // Fallback: parse PE32+ Export Directory directly from imageBase if not yet registered
        let expRva, expSize =
            if regExpRva <> 0L && regExpSize >= 40L then regExpRva, regExpSize
            elif ptrRead16 imageBase = ImageDosSignature then
                let lfNew = int64 (ptrRead32 (imageBase + 0x3CL))
                if lfNew > 0L && ptrRead32 (imageBase + lfNew) = ImageNtSignature then
                    let optBase = imageBase + lfNew + 24L
                    if ptrRead16 optBase = ImageNtOptionalHdr64Magic then
                        let dirBase = optBase + 112L
                        let r = int64 (ptrRead32 (dirBase + int64 (ImageDirExport * 8))) &&& 0xFFFFFFFFL
                        let s = int64 (ptrRead32 (dirBase + int64 (ImageDirExport * 8) + 4L)) &&& 0xFFFFFFFFL
                        r, s
                    else 0L, 0L
                else 0L, 0L
            else 0L, 0L

        if expRva = 0L || expSize < 40L then 0L
        else
            let expDir = imageBase + expRva
            let ordBase = ptrRead32 (expDir + 16L)
            let numFuncs = ptrRead32 (expDir + 20L)
            let numNames = ptrRead32 (expDir + 24L)
            let funcsRva = int64 (ptrRead32 (expDir + 28L)) &&& 0xFFFFFFFFL
            let namesRva = int64 (ptrRead32 (expDir + 32L)) &&& 0xFFFFFFFFL
            let ordsRva = int64 (ptrRead32 (expDir + 36L)) &&& 0xFFFFFFFFL

            let mutable funcIdx = -1
            if procNameCodes.Length = 0 then
                // Lookup by ordinal
                let idx = ordinal - ordBase
                if idx >= 0 && idx < numFuncs then funcIdx <- idx
            else
                // Lookup by name over AddressOfNames
                let namesBase = imageBase + namesRva
                let ordsBase = imageBase + ordsRva
                let mutable i = 0
                while i < numNames && funcIdx < 0 do
                    let nRva = int64 (ptrRead32 (namesBase + int64 (i * 4))) &&& 0xFFFFFFFFL
                    let candCodes = readAsciiCodes (imageBase + nRva) 256
                    if codesEqual candCodes procNameCodes then
                        funcIdx <- ptrRead16 (ordsBase + int64 (i * 2)) &&& 0xFFFF
                    i <- i + 1

            if funcIdx < 0 || funcIdx >= numFuncs then 0L
            else
                let fnRva = int64 (ptrRead32 (imageBase + funcsRva + int64 (funcIdx * 4))) &&& 0xFFFFFFFFL
                if fnRva = 0L then 0L
                elif fnRva >= expRva && fnRva < expRva + expSize then
                    // Forwarded export! Format: "TARGETDLL.TargetFunc" or "TARGETDLL.#123" (e.g. "rbt_nt.rbt_nt_WSAStartup")
                    let fwdCodes = readAsciiCodes (imageBase + fnRva) 256
                    // Find last '.' so names like "api-ms-win-core.Func" or "rbt_nt.rbt_nt_Foo" parse cleanly
                    let mutable dotPos = -1
                    let mutable i = 0
                    while i < fwdCodes.Length do
                        if fwdCodes.[i] = int '.' then dotPos <- i
                        i <- i + 1
                    if dotPos <= 0 || dotPos + 1 >= fwdCodes.Length then 0L
                    else
                        let targetDll = ensureDllExtension (sliceCodes fwdCodes 0 dotPos)
                        let targetSym = sliceCodes fwdCodes (dotPos + 1) (fwdCodes.Length - dotPos - 1)
                        let isOrd = targetSym.Length >= 2 && targetSym.[0] = int '#'
                        let targetMod = loadModuleByCodes targetDll 0L
                        if targetMod <> 0L then
                            if isOrd then
                                resolveExportRecursive targetMod [||] (parseDecimalCodes targetSym 1) (depth + 1)
                            else
                                resolveExportRecursive targetMod targetSym 0 (depth + 1)
                        else
                            match externalImportResolverHook with
                            | Some resolver ->
                                if isOrd then resolver targetDll [||] (parseDecimalCodes targetSym 1)
                                else resolver targetDll targetSym 0
                            | None -> 0L
                else
                    imageBase + fnRva

/// Load a PE32+ image directly from raw bytes in memory (`rawAddr`, `rawSize`), enforcing
/// strict W^X on every section, applying base relocations, resolving imports + delay-load
/// metadata, initializing Static TLS + invoking TLS callbacks, parsing SxS manifests,
/// registering `.pdata`, and calling `DllMain`!
and loadPeImageFromMemory
    (rawAddr: int64)
    (rawSize: int64)
    (nameCodes: int[])
    (fullPathCodes: int[])
    (flags: int64) : int64 * int64 =
    if rawAddr = 0L || rawSize < 128L then (0L, StatusInvalidImageFormat)
    elif ptrRead16 rawAddr <> ImageDosSignature then (0L, StatusInvalidImageFormat)
    else
        let lfNew = int64 (ptrRead32 (rawAddr + 0x3CL))
        if lfNew <= 0L || lfNew + 264L > rawSize then (0L, StatusInvalidImageFormat)
        elif ptrRead32 (rawAddr + lfNew) <> ImageNtSignature then (0L, StatusInvalidImageFormat)
        else
            let coffBase = rawAddr + lfNew + 4L
            let machine = ptrRead16 (coffBase + 0L)
            let numSections = ptrRead16 (coffBase + 2L)
            let optSize = ptrRead16 (coffBase + 16L)
            let optBase = coffBase + 20L
            let optMagic = ptrRead16 optBase
            if machine <> ImageFileMachineAmd64 || optMagic <> ImageNtOptionalHdr64Magic then
                (0L, StatusInvalidImageFormat)
            else
                let entryRva = int64 (ptrRead32 (optBase + 16L)) &&& 0xFFFFFFFFL
                let prefBase = ptrRead64 (optBase + 24L)
                let sizeOfImage = int64 (ptrRead32 (optBase + 56L)) &&& 0xFFFFFFFFL
                let sizeOfHeaders = int64 (ptrRead32 (optBase + 60L)) &&& 0xFFFFFFFFL
                let secTableBase = optBase + int64 optSize

                // STRICT W^X PRE-CHECK: reject ANY section carrying both WRITE and EXECUTE!
                let mutable wxBad = false
                let mutable s0 = 0
                while s0 < numSections && not wxBad do
                    let sh = secTableBase + int64 (s0 * 40)
                    let chars = int64 (ptrRead32 (sh + 36L)) &&& 0xFFFFFFFFL
                    if (chars &&& ImageScnMemWrite) <> 0L && (chars &&& ImageScnMemExecute) <> 0L then
                        wxBad <- true
                    s0 <- s0 + 1

                if wxBad then
                    (0L, StatusAccessDenied)
                else
                    // Allocate virtual image space via NtVad (initially RW for staging & reloc)
                    let imageBase = virtualAlloc 0L sizeOfImage (MemReserve ||| MemCommit) PageReadWrite
                    if imageBase = 0L then
                        (0L, StatusNoMemory)
                    else
                        let _ = markVadAsImage imageBase
                        // Copy headers
                        let hdrCopy = min sizeOfHeaders rawSize
                        copyRaw imageBase rawAddr hdrCopy

                        // Copy each section
                        let mutable s = 0
                        while s < numSections do
                            let sh = secTableBase + int64 (s * 40)
                            let vAddr = int64 (ptrRead32 (sh + 12L)) &&& 0xFFFFFFFFL
                            let rawSz = int64 (ptrRead32 (sh + 16L)) &&& 0xFFFFFFFFL
                            let rawPtr = int64 (ptrRead32 (sh + 20L)) &&& 0xFFFFFFFFL
                            if rawSz > 0L && rawPtr + rawSz <= rawSize && vAddr + rawSz <= sizeOfImage then
                                copyRaw (imageBase + vAddr) (rawAddr + rawPtr) rawSz
                            s <- s + 1

                        let dirBase = optBase + 112L
                        let expRva = int64 (ptrRead32 (dirBase + int64 (ImageDirExport * 8))) &&& 0xFFFFFFFFL
                        let expSize = int64 (ptrRead32 (dirBase + int64 (ImageDirExport * 8) + 4L)) &&& 0xFFFFFFFFL
                        let impRva = int64 (ptrRead32 (dirBase + int64 (ImageDirImport * 8))) &&& 0xFFFFFFFFL
                        let impSize = int64 (ptrRead32 (dirBase + int64 (ImageDirImport * 8) + 4L)) &&& 0xFFFFFFFFL
                        let resRva = int64 (ptrRead32 (dirBase + int64 (ImageDirResource * 8))) &&& 0xFFFFFFFFL
                        let resSize = int64 (ptrRead32 (dirBase + int64 (ImageDirResource * 8) + 4L)) &&& 0xFFFFFFFFL
                        let pdataRva = int64 (ptrRead32 (dirBase + int64 (ImageDirException * 8))) &&& 0xFFFFFFFFL
                        let pdataSize = int64 (ptrRead32 (dirBase + int64 (ImageDirException * 8) + 4L)) &&& 0xFFFFFFFFL
                        let relocRva = int64 (ptrRead32 (dirBase + int64 (ImageDirBaseReloc * 8))) &&& 0xFFFFFFFFL
                        let relocSize = int64 (ptrRead32 (dirBase + int64 (ImageDirBaseReloc * 8) + 4L)) &&& 0xFFFFFFFFL
                        let tlsRva = int64 (ptrRead32 (dirBase + int64 (ImageDirTls * 8))) &&& 0xFFFFFFFFL
                        let tlsSize = int64 (ptrRead32 (dirBase + int64 (ImageDirTls * 8) + 4L)) &&& 0xFFFFFFFFL
                        let delayRva = int64 (ptrRead32 (dirBase + int64 (ImageDirDelayImport * 8))) &&& 0xFFFFFFFFL
                        let delaySize = int64 (ptrRead32 (dirBase + int64 (ImageDirDelayImport * 8) + 4L)) &&& 0xFFFFFFFFL

                        // Apply Base Relocations (DIR64, HIGHLOW, ABSOLUTE)
                        let delta = imageBase - prefBase
                        if delta <> 0L && relocRva <> 0L && relocSize >= 8L then
                            let mutable off = 0L
                            while off + 8L <= relocSize do
                                let blk = imageBase + relocRva + off
                                let pageRva = int64 (ptrRead32 (blk + 0L)) &&& 0xFFFFFFFFL
                                let blkSize = int64 (ptrRead32 (blk + 4L)) &&& 0xFFFFFFFFL
                                if blkSize < 8L then
                                    off <- relocSize
                                else
                                    let entryCount = int ((blkSize - 8L) / 2L)
                                    let mutable e = 0
                                    while e < entryCount do
                                        let item = ptrRead16 (blk + 8L + int64 (e * 2))
                                        let rType = (item >>> 12) &&& 0xF
                                        let rOff = int64 (item &&& 0xFFF)
                                        let patchAddr = imageBase + pageRva + rOff
                                        if rType = ImageRelBasedDir64 then
                                            ptrWrite64 patchAddr (ptrRead64 patchAddr + delta)
                                        elif rType = ImageRelBasedHighLow then
                                            ptrWrite32 patchAddr (ptrRead32 patchAddr + int delta)
                                        e <- e + 1
                                    off <- off + blkSize

                        let isDataOnly = (flags &&& (DontResolveDllReferences ||| LoadLibraryAsDatafile)) <> 0L

                        // Resolve Import Directory (IAT patching)
                        if not isDataOnly && impRva <> 0L && impSize >= 20L then
                            let mutable dOff = 0L
                            let mutable more = true
                            while more && dOff + 20L <= impSize do
                                let desc = imageBase + impRva + dOff
                                let origFirstThunk = int64 (ptrRead32 (desc + 0L)) &&& 0xFFFFFFFFL
                                let nameRva = int64 (ptrRead32 (desc + 12L)) &&& 0xFFFFFFFFL
                                let firstThunk = int64 (ptrRead32 (desc + 16L)) &&& 0xFFFFFFFFL
                                if nameRva = 0L && firstThunk = 0L then
                                    more <- false
                                else
                                    let dllName = readAsciiCodes (imageBase + nameRva) 256
                                    let depMod = loadModuleByCodes dllName 0L
                                    let lookupRva = if origFirstThunk <> 0L then origFirstThunk else firstThunk
                                    let mutable tIdx = 0L
                                    let mutable moreThunks = true
                                    while moreThunks do
                                        let thunkVal = ptrRead64 (imageBase + lookupRva + tIdx * 8L)
                                        if thunkVal = 0L then moreThunks <- false
                                        else
                                            let isOrdinal = (thunkVal &&& (1L <<< 63)) <> 0L
                                            let resolved =
                                                if isOrdinal then
                                                    let ord = int (thunkVal &&& 0xFFFFL)
                                                    let r1 = if depMod <> 0L then resolveExportRecursive depMod [||] ord 0 else 0L
                                                    if r1 <> 0L then r1
                                                    else
                                                        match externalImportResolverHook with
                                                        | Some f -> f dllName [||] ord
                                                        | None -> 0L
                                                else
                                                    let ibnRva = thunkVal &&& 0x7FFFFFFFL
                                                    let symName = readAsciiCodes (imageBase + ibnRva + 2L) 256
                                                    let r1 = if depMod <> 0L then resolveExportRecursive depMod symName 0 0 else 0L
                                                    if r1 <> 0L then r1
                                                    else
                                                        match externalImportResolverHook with
                                                        | Some f -> f dllName symName 0
                                                        | None -> 0L
                                            if resolved <> 0L then
                                                ptrWrite64 (imageBase + firstThunk + tIdx * 8L) resolved
                                            tIdx <- tIdx + 1L
                                    dOff <- dOff + 20L

                        // Count delay-load import descriptors (if present)
                        let mutable delayCnt = 0
                        if delayRva <> 0L && delaySize >= 32L then
                            let mutable ddOff = 0L
                            let mutable moreD = true
                            while moreD && ddOff + 32L <= delaySize do
                                let dd = imageBase + delayRva + ddOff
                                let dName = ptrRead32 (dd + 4L)
                                if dName = 0 then moreD <- false
                                else
                                    delayCnt <- delayCnt + 1
                                    ddOff <- ddOff + 32L

                        // Parse SxS embedded manifest (RT_MANIFEST = 24)
                        let sxsDeps =
                            match findEmbeddedManifest imageBase resRva resSize with
                            | Some (mAddr, mLen) -> parseSxsManifestXml mAddr mLen
                            | None -> [||]

                        // Static TLS Directory (`IMAGE_TLS_DIRECTORY64`): copy template into EnvBuf + collect callbacks
                        let mutable tlsSlot = -1
                        let mutable tlsBufOpt : BufRef option = None
                        let tlsCbs = Array.zeroCreate<int64> 16
                        let mutable tlsCbCount = 0
                        if not isDataOnly && tlsRva <> 0L && tlsSize >= 40L then
                            let tlsDir = imageBase + tlsRva
                            let rawStart = ptrRead64 (tlsDir + 0L)
                            let rawEnd = ptrRead64 (tlsDir + 8L)
                            let idxAddr = ptrRead64 (tlsDir + 16L)
                            let cbArrayAddr = ptrRead64 (tlsDir + 24L)
                            let zeroFill = int64 (ptrRead32 (tlsDir + 32L)) &&& 0xFFFFFFFFL
                            let rawLen = if rawEnd > rawStart then rawEnd - rawStart else 0L
                            let totalTlsLen = max 8L (rawLen + zeroFill)
                            let slotIdx = tlsAlloc ()
                            if slotIdx <> TlsOutOfIndexes then
                                tlsSlot <- int slotIdx
                                if idxAddr <> 0L then ptrWrite32 idxAddr tlsSlot
                                match allocRaw totalTlsLen with
                                | Some tb ->
                                    if rawLen > 0L && rawStart <> 0L then
                                        copyRaw (addr tb) rawStart rawLen
                                    let _ = tlsSetValue slotIdx (addr tb)
                                    tlsBufOpt <- Some tb
                                | None -> ()
                            if cbArrayAddr <> 0L then
                                let mutable ci = 0
                                let mutable moreCb = true
                                while moreCb && ci < 16 do
                                    let cbFn = ptrRead64 (cbArrayAddr + int64 (ci * 8))
                                    if cbFn = 0L then moreCb <- false
                                    else
                                        tlsCbs.[tlsCbCount] <- cbFn
                                        tlsCbCount <- tlsCbCount + 1
                                        ci <- ci + 1

                        // Seal every section to its strict W^X final protection via NtVad!
                        match allocRaw 8L with
                        | Some oldProtBuf ->
                            let _ = virtualProtect imageBase (alignUp sizeOfHeaders PageSize) PageReadOnly (addr oldProtBuf)
                            let mutable sp = 0
                            while sp < numSections do
                                let sh = secTableBase + int64 (sp * 40)
                                let vSize = int64 (ptrRead32 (sh + 8L)) &&& 0xFFFFFFFFL
                                let vAddr = int64 (ptrRead32 (sh + 12L)) &&& 0xFFFFFFFFL
                                let rawSz = int64 (ptrRead32 (sh + 16L)) &&& 0xFFFFFFFFL
                                let chars = int64 (ptrRead32 (sh + 36L)) &&& 0xFFFFFFFFL
                                let secLen = max vSize rawSz
                                if secLen > 0L then
                                    let finalProt =
                                        if (chars &&& ImageScnMemExecute) <> 0L then PageExecuteRead
                                        elif (chars &&& ImageScnMemWrite) <> 0L then PageReadWrite
                                        elif (chars &&& ImageScnMemRead) <> 0L then PageReadOnly
                                        else PageNoAccess
                                    let _ = virtualProtect (imageBase + vAddr) secLen finalProt (addr oldProtBuf)
                                    ()
                                sp <- sp + 1
                            release oldProtBuf
                        | None -> ()

                        // Register module in loaded module table BEFORE invoking TLS callbacks / DllMain
                        palLockEnter ()
                        let mSlot = allocModuleSlotLocked ()
                        let md = modules.[mSlot]
                        md.Active <- true
                        md.ImageBase <- imageBase
                        md.ImageSize <- sizeOfImage
                        md.EntryPoint <- if entryRva <> 0L then imageBase + entryRva else 0L
                        md.RefCount <- 1
                        md.OwnMapping <- true
                        md.NameCodes <- if nameCodes.Length > 0 then nameCodes else extractBaseName fullPathCodes
                        md.FullPathCodes <- if fullPathCodes.Length > 0 then fullPathCodes else nameCodes
                        md.ExportDirRva <- expRva
                        md.ExportDirSize <- expSize
                        md.PdataRva <- pdataRva
                        md.PdataSize <- pdataSize
                        md.TlsIndex <- tlsSlot
                        md.TlsBlockBuf <- tlsBufOpt
                        md.TlsCallbackCount <- tlsCbCount
                        md.DelayImportCount <- delayCnt
                        md.SxsDeps <- sxsDeps
                        palLockExit ()

                        // Execute Static TLS Callbacks (`DLL_PROCESS_ATTACH`)
                        if not isDataOnly then
                            let mutable c = 0
                            while c < tlsCbCount do
                                let _ = callRaw3 tlsCbs.[c] imageBase DllProcessAttach 0L
                                c <- c + 1
                            // Execute `DllMain(imageBase, DLL_PROCESS_ATTACH, 0)`
                            if entryRva <> 0L then
                                let _ = callRaw3 (imageBase + entryRva) imageBase DllProcessAttach 0L
                                ()

                        (imageBase, StatusSuccess)

and loadModuleByCodes (pathCodes: int[]) (flags: int64) : int64 =
    if pathCodes.Length = 0 then 0L
    else
        palLockEnter ()
        let existing = findModuleByNameLocked pathCodes
        let existingBase =
            if existing >= 0 then
                modules.[existing].RefCount <- modules.[existing].RefCount + 1
                modules.[existing].ImageBase
            else 0L
        palLockExit ()
        if existingBase <> 0L then existingBase
        else
            match imageFileReaderHook with
            | None -> 0L
            | Some reader ->
                let tryLoad (candidate: int[]) =
                    match reader candidate with
                    | Some rawBuf ->
                        let baseAddr, st = loadPeImageFromMemory (addr rawBuf) (length rawBuf) (extractBaseName candidate) candidate flags
                        release rawBuf
                        if st <> StatusSuccess then setLastError (ntStatusToWin32Error st)
                        baseAddr
                    | None -> 0L
                let direct = tryLoad pathCodes
                if direct <> 0L then direct
                else
                    // Try WinSxS probe path if not found directly
                    let sxsCandidate = concatCodes winSxsRootCodes (ensureDllExtension (extractBaseName pathCodes))
                    tryLoad sxsCandidate

// ============================================================================
// Standard NT / Win32 Loader Exports
// ============================================================================

let ldrLoadDll (_pathToFile: int64) (flagsPtr: int64) (moduleFileNameUstr: int64) (moduleHandleOut: int64) : int64 =
    if moduleFileNameUstr = 0L || moduleHandleOut = 0L then StatusInvalidParameter
    else
        let pathCodes = readUnicodeStringCodes moduleFileNameUstr 512
        let flags = if flagsPtr <> 0L then int64 (ptrRead32 flagsPtr) &&& 0xFFFFFFFFL else 0L
        let hMod = loadModuleByCodes pathCodes flags
        if hMod <> 0L then
            ptrWrite64 moduleHandleOut hMod
            StatusSuccess
        else
            let err = getLastError ()
            if err = ErrorAccessDenied then StatusAccessDenied else StatusDllNotFound

let loadLibraryExW (lpLibFileName: int64) (_hFile: int64) (dwFlags: int64) : int64 =
    if lpLibFileName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pathCodes = readUtf16Codes lpLibFileName 512
        let h = loadModuleByCodes pathCodes dwFlags
        if h = 0L && getLastError () = ErrorSuccess then setLastError ErrorModNotFound
        h

let loadLibraryW (lpLibFileName: int64) : int64 =
    loadLibraryExW lpLibFileName 0L 0L

let loadLibraryA (lpLibFileName: int64) : int64 =
    if lpLibFileName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pathCodes = readAsciiCodes lpLibFileName 512
        let h = loadModuleByCodes pathCodes 0L
        if h = 0L && getLastError () = ErrorSuccess then setLastError ErrorModNotFound
        h

let getModuleHandleExW (dwFlags: int64) (lpModuleName: int64) (phModuleOut: int64) : int64 =
    if phModuleOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let fromAddr = (dwFlags &&& GetModuleHandleExFlagFromAddress) <> 0L
        let unchanged = (dwFlags &&& GetModuleHandleExFlagUnchangedRefCount) <> 0L
        palLockEnter ()
        let mutable foundIdx = -1
        if lpModuleName = 0L then
            // Main executable module (first registered module)
            let mutable i = 0
            while i < moduleCount && foundIdx < 0 do
                if modules.[i].Active then foundIdx <- i
                i <- i + 1
        elif fromAddr then
            let mutable i = 0
            while i < moduleCount && foundIdx < 0 do
                let m = modules.[i]
                if m.Active && lpModuleName >= m.ImageBase && lpModuleName < m.ImageBase + m.ImageSize then
                    foundIdx <- i
                i <- i + 1
        else
            let codes = readUtf16Codes lpModuleName 512
            foundIdx <- findModuleByNameLocked codes
        let resBase =
            if foundIdx >= 0 then
                if not unchanged then modules.[foundIdx].RefCount <- modules.[foundIdx].RefCount + 1
                modules.[foundIdx].ImageBase
            else 0L
        palLockExit ()
        if resBase <> 0L then
            ptrWrite64 phModuleOut resBase
            1L
        else
            ptrWrite64 phModuleOut 0L
            setLastError ErrorModNotFound
            0L

let getModuleHandleW (lpModuleName: int64) : int64 =
    match allocRaw 8L with
    | None -> 0L
    | Some scratch ->
        let ok = getModuleHandleExW GetModuleHandleExFlagUnchangedRefCount lpModuleName (addr scratch)
        let h = if ok <> 0L then ptrRead64 (addr scratch) else 0L
        release scratch
        h

let getProcAddress (hModule: int64) (lpProcName: int64) : int64 =
    if hModule = 0L || lpProcName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let res =
            if (lpProcName &&& (~~~0xFFFFL)) = 0L then
                resolveExportRecursive hModule [||] (int (lpProcName &&& 0xFFFFL)) 0
            else
                let nameCodes = readAsciiCodes lpProcName 256
                resolveExportRecursive hModule nameCodes 0 0
        if res = 0L then setLastError ErrorProcNotFound
        res

let freeLibrary (hLibModule: int64) : int64 =
    if hLibModule = 0L then
        setLastError ErrorInvalidHandle
        0L
    else
        palLockEnter ()
        let idx = findModuleByBaseLocked hLibModule
        let mutable ok = false
        let mutable unloadEntry = 0L
        let mutable unloadOwn = false
        let mutable unloadTlsIdx = -1
        if idx >= 0 then
            let m = modules.[idx]
            ok <- true
            m.RefCount <- m.RefCount - 1
            if m.RefCount <= 0 then
                unloadEntry <- m.EntryPoint
                unloadOwn <- m.OwnMapping
                unloadTlsIdx <- m.TlsIndex
                match m.TlsBlockBuf with Some b -> release b | None -> ()
                m.TlsBlockBuf <- None
                m.Active <- false
                m.SxsDeps <- [||]
        palLockExit ()
        if not ok then
            setLastError ErrorInvalidHandle
            0L
        else
            if unloadOwn then
                if unloadEntry <> 0L then
                    let _ = callRaw3 unloadEntry hLibModule DllProcessDetach 0L
                    ()
                if unloadTlsIdx >= 0 then
                    let _ = tlsFree (int64 unloadTlsIdx)
                    ()
                let _ = virtualFree hLibModule 0L MemRelease
                ()
            1L

let getModuleFileNameW (hModule: int64) (lpFilename: int64) (nSize: int64) : int64 =
    if lpFilename = 0L || nSize <= 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let idx =
            if hModule = 0L then
                let mutable f = -1
                let mutable i = 0
                while i < moduleCount && f < 0 do
                    if modules.[i].Active then f <- i
                    i <- i + 1
                f
            else findModuleByBaseLocked hModule
        let pathCodes = if idx >= 0 then modules.[idx].FullPathCodes else [||]
        palLockExit ()
        if pathCodes.Length = 0 then
            setLastError ErrorModNotFound
            0L
        else
            int64 (writeUtf16Codes lpFilename (int nSize) pathCodes)

let getModuleSxsDeps (hModule: int64) : SxsAssemblyInfo[] =
    palLockEnter ()
    let idx = findModuleByBaseLocked hModule
    let deps = if idx >= 0 then modules.[idx].SxsDeps else [||]
    palLockExit ()
    deps

let getModuleTlsCallbackCount (hModule: int64) : int =
    palLockEnter ()
    let idx = findModuleByBaseLocked hModule
    let c = if idx >= 0 then modules.[idx].TlsCallbackCount else 0
    palLockExit ()
    c

let resetForTests () : unit =
    palLockEnter ()
    let mutable i = 0
    while i < moduleCount do
        let m = modules.[i]
        if m.Active then
            match m.TlsBlockBuf with Some b -> release b | None -> ()
            if m.OwnMapping then let _ = virtualFree m.ImageBase 0L MemRelease in ()
            modules.[i] <- mkEmptyModule ()
        i <- i + 1
    moduleCount <- 0
    let mutable t = 0
    while t < dynTableCount do
        dynTables.[t] <- mkEmptyDynTable ()
        t <- t + 1
    dynTableCount <- 0
    vehCount <- 0
    unhandledExceptionFilterFn <- 0L
    palLockExit ()
