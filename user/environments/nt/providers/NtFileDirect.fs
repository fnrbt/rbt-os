/// Module 5: Direct `NtFileWire` File I/O + Overlapped/IOCP (`NtFileDirect.fs`).
///
/// Implements capability-enforced direct NT & Win32 file I/O in 100% pure F#:
///   - Strict path canonicalization (`\??\C:\...`, `\\?\...`, relative paths against CWD,
///     `.`/`..` normalization) confined strictly to granted `Vfs/1` / `NtFileWire` root
///     capabilities — ZERO ambient filesystem escape (`STATUS_ACCESS_DENIED` on escape!)
///   - Bulk read/write staging & backing storage strictly off-heap via `EnvironmentBuffers`
///     (`EnvBuf` `BufRef` + GC cleaners — zero GC heap churn, 0 leaks)
///   - Dual backend: RBT-OS `NtFileWire` 4096-byte frame protocol + capability-jailed
///     off-heap `EnvBuf` VFS for Host/Wine9 verification
///   - Overlapped I/O (`OVERLAPPED`) posting completions directly to `NtSync` IOCP handles
///     and signaling `OVERLAPPED.hEvent`
///   - Exports: NtCreateFile, NtReadFile, NtWriteFile, NtQueryInformationFile,
///     NtSetInformationFile, NtQueryDirectoryFile, NtFlushBuffersFile, CreateFileW,
///     ReadFile, WriteFile, SetFilePointerEx, GetFileSizeEx, GetFileAttributesExW,
///     FindFirstFileExW, FindNextFileW, FindClose, CreateDirectoryW, DeleteFileW,
///     MoveFileExW, GetOverlappedResult.
module NtFileDirect

open EnvironmentBuffers
open NtPal
open NtHandleTable
open NtSync
open NtSehPe

// ============================================================================
// Constants
// ============================================================================

// Vfs/1 Capability Rights
[<Literal>]
let VfsRightRead = 0x01L
[<Literal>]
let VfsRightWrite = 0x02L
[<Literal>]
let VfsRightCreate = 0x04L
[<Literal>]
let VfsRightDelete = 0x08L
[<Literal>]
let VfsRightList = 0x10L
[<Literal>]
let VfsRightAll = 0x1FL

// NT File Disposition values
[<Literal>]
let FileSupersede = 0L
[<Literal>]
let FileOpen = 1L
[<Literal>]
let FileCreate = 2L
[<Literal>]
let FileOpenIf = 3L
[<Literal>]
let FileOverwrite = 4L
[<Literal>]
let FileOverwriteIf = 5L

// Win32 CreateFile disposition values
[<Literal>]
let CreateNew = 1L
[<Literal>]
let CreateAlways = 2L
[<Literal>]
let OpenExisting = 3L
[<Literal>]
let OpenAlways = 4L
[<Literal>]
let TruncateExisting = 5L

// Win32 Access & Attribute flags
[<Literal>]
let GenericRead = 0x80000000L
[<Literal>]
let GenericWrite = 0x40000000L
[<Literal>]
let FileReadData = 0x0001L
[<Literal>]
let FileWriteData = 0x0002L
[<Literal>]
let FileAppendData = 0x0004L
[<Literal>]
let DeleteAccess = 0x00010000L

[<Literal>]
let FileAttributeReadOnly = 0x00000001L
[<Literal>]
let FileAttributeDirectory = 0x00000010L
[<Literal>]
let FileAttributeNormal = 0x00000080L
[<Literal>]
let FileFlagOverlapped = 0x40000000L
[<Literal>]
let FileDirectoryFile = 0x00000001L

// MoveFileEx flags
[<Literal>]
let MoveFileReplaceExisting = 0x00000001L

// SetFilePointerEx methods
[<Literal>]
let FileBegin = 0L
[<Literal>]
let FileCurrent = 1L
[<Literal>]
let FileEnd = 2L

// FileInformationClass
[<Literal>]
let FileBasicInformation = 4L
[<Literal>]
let FileStandardInformation = 5L
[<Literal>]
let FileDispositionInformation = 13L
[<Literal>]
let FilePositionInformation = 14L
[<Literal>]
let FileEndOfFileInformation = 20L

// NtFileWire opcodes
[<Literal>]
let WireOpCreate = 1
[<Literal>]
let WireOpRead = 3
[<Literal>]
let WireOpWrite = 4
[<Literal>]
let WireOpQueryInfo = 5
[<Literal>]
let WireOpSetInfo = 6
[<Literal>]
let WireOpQueryDir = 7
[<Literal>]
let WireOpFlush = 8
[<Literal>]
let WireOpClose = 13

// Invalid file handle value for Win32 CreateFileW / FindFirstFileExW
[<Literal>]
let InvalidHandleValue = -1L

// ============================================================================
// Capability Root Grants (`Vfs/1` / `NtFileWire`)
// ============================================================================

[<NoEquality; NoComparison>]
type private CapRootGrant = {
    mutable Active: bool
    mutable CapId: int64
    mutable RootCodes: int[]   // Canonical prefix without trailing backslash, e.g. "C:\Sandbox"
    mutable Rights: int64
}

let mutable private capRoots : CapRootGrant[] =
    Array.init 16 (fun _ -> { Active = false; CapId = 0L; RootCodes = [||]; Rights = 0L })
let mutable private capRootCount = 0
let mutable private currentDirCodes : int[] = stringToCodes "C:\\App"
let mutable private capDenialCount = 0L
let mutable private bulkBytesStaged = 0L

let getCapDenialCount () : int64 = capDenialCount
let getBulkBytesStaged () : int64 = bulkBytesStaged

// ============================================================================
// Strict Path Canonicalization & Capability Enforcement
// ============================================================================

/// Strip NT/Win32 device prefixes (`\??\`, `\\?\`, `\\.\`), convert `/` to `\`,
/// join relative paths with CWD, and collapse `.` and `..` segments cleanly.
/// Returns `None` if the path attempts to traverse above the root (`..` underflow)
/// or is syntactically malformed.
let canonicalizeNtPath (rawCodes: int[]) : int[] option =
    if rawCodes.Length = 0 then None
    else
        // 1. Strip prefix \??\ or \\?\ or \\.\
        let stripped =
            if rawCodes.Length >= 4 &&
               rawCodes.[0] = int '\\' && rawCodes.[1] = int '?' && rawCodes.[2] = int '?' && rawCodes.[3] = int '\\' then
                sliceCodes rawCodes 4 (rawCodes.Length - 4)
            elif rawCodes.Length >= 4 &&
                 rawCodes.[0] = int '\\' && rawCodes.[1] = int '\\' &&
                 (rawCodes.[2] = int '?' || rawCodes.[2] = int '.') && rawCodes.[3] = int '\\' then
                sliceCodes rawCodes 4 (rawCodes.Length - 4)
            else rawCodes

        // Normalize '/' -> '\'
        let norm = Array.zeroCreate<int> stripped.Length
        let mutable i = 0
        while i < stripped.Length do
            norm.[i] <- if stripped.[i] = int '/' then int '\\' else stripped.[i]
            i <- i + 1

        // 2. Resolve against CWD if relative (no "X:" drive prefix)
        let hasDrive = norm.Length >= 2 && norm.[1] = int ':'
        let full =
            if hasDrive then
                // Uppercase drive letter
                let driveChar = if norm.[0] >= 97 && norm.[0] <= 122 then norm.[0] - 32 else norm.[0]
                let copy = Array.init norm.Length (fun k -> norm.[k])
                copy.[0] <- driveChar
                copy
            elif norm.Length > 0 && norm.[0] = int '\\' then
                // Root-relative to CWD's drive
                if currentDirCodes.Length >= 2 && currentDirCodes.[1] = int ':' then
                    concatCodes (sliceCodes currentDirCodes 0 2) norm
                else norm
            else
                // Relative to CWD
                concatCodes (concatCodes currentDirCodes (stringToCodes "\\")) norm

        if full.Length < 2 || full.[1] <> int ':' then None
        else
            let drive = full.[0]
            if not ((drive >= 65 && drive <= 90) || (drive >= 97 && drive <= 122)) then None
            else
                let driveUpper = if drive >= 97 then drive - 32 else drive
                // Split path after "X:" into segments, resolving '.' and '..'
                let segs : int[][] = Array.zeroCreate 64
                let mutable segCount = 0
                let mutable escapedRoot = false
                let mutable pos = 2
                while pos < full.Length && not escapedRoot do
                    while pos < full.Length && full.[pos] = int '\\' do
                        pos <- pos + 1
                    if pos < full.Length then
                        let start = pos
                        while pos < full.Length && full.[pos] <> int '\\' do
                            pos <- pos + 1
                        let segLen = pos - start
                        if segLen = 1 && full.[start] = int '.' then
                            ()
                        elif segLen = 2 && full.[start] = int '.' && full.[start + 1] = int '.' then
                            if segCount = 0 then
                                escapedRoot <- true
                            else
                                segCount <- segCount - 1
                        else
                            if segCount < 64 then
                                segs.[segCount] <- sliceCodes full start segLen
                                segCount <- segCount + 1

                if escapedRoot then None
                else
                    // Reassemble canonical path "X:\seg1\seg2" (or "X:" if drive root)
                    let mutable totalLen = 2
                    let mutable s = 0
                    while s < segCount do
                        totalLen <- totalLen + 1 + segs.[s].Length
                        s <- s + 1
                    let out = Array.zeroCreate<int> totalLen
                    out.[0] <- driveUpper
                    out.[1] <- int ':'
                    let mutable dst = 2
                    let mutable k = 0
                    while k < segCount do
                        out.[dst] <- int '\\'
                        dst <- dst + 1
                        let seg = segs.[k]
                        let mutable c = 0
                        while c < seg.Length do
                            out.[dst] <- seg.[c]
                            dst <- dst + 1
                            c <- c + 1
                        k <- k + 1
                    Some out

/// Boundary-aware prefix match: `canonPath` must equal `rootPrefix` or start with `rootPrefix + "\"`.
let private isPathUnderRoot (canonPath: int[]) (rootPrefix: int[]) : bool =
    if rootPrefix.Length = 0 || canonPath.Length < rootPrefix.Length then false
    elif not (codesStartsWithIgnoreCase canonPath rootPrefix) then false
    elif canonPath.Length = rootPrefix.Length then true
    else canonPath.[rootPrefix.Length] = int '\\'

/// Check whether `canonPath` is inside at least one granted `Vfs/1` capability root
/// carrying all bits of `requiredRights`. Returns `Some capId` or `None` (fail closed!).
let private checkCapabilityLocked (canonPath: int[]) (requiredRights: int64) : int64 option =
    let mutable bestLen = -1
    let mutable bestCap = 0L
    let mutable bestRights = 0L
    let mutable i = 0
    while i < capRootCount do
        let g = capRoots.[i]
        if g.Active && isPathUnderRoot canonPath g.RootCodes then
            // Most specific matching root wins
            if g.RootCodes.Length > bestLen then
                bestLen <- g.RootCodes.Length
                bestCap <- g.CapId
                bestRights <- g.Rights
        i <- i + 1
    if bestLen >= 0 && (bestRights &&& requiredRights) = requiredRights then
        Some bestCap
    else
        capDenialCount <- capDenialCount + 1L
        None

/// Grant a `Vfs/1` / `NtFileWire` root capability using UTF-16 code array.
let grantVfsRootCapabilityCodes (rootCodes: int[]) (capId: int64) (rights: int64) : bool =
    match canonicalizeNtPath rootCodes with
    | None -> false
    | Some canon ->
        palLockEnter ()
        let mutable slot = -1
        let mutable i = 0
        while i < capRootCount && slot < 0 do
            if capRoots.[i].Active && codesEqualIgnoreCase capRoots.[i].RootCodes canon then slot <- i
            i <- i + 1
        if slot < 0 then
            let mutable j = 0
            while j < capRootCount && slot < 0 do
                if not capRoots.[j].Active then slot <- j
                j <- j + 1
        if slot < 0 then
            if capRootCount = capRoots.Length then
                let old = capRoots.Length
                capRoots <- Array.init (old * 2) (fun idx ->
                    if idx < old then capRoots.[idx] else { Active = false; CapId = 0L; RootCodes = [||]; Rights = 0L })
            slot <- capRootCount
            capRootCount <- capRootCount + 1
        capRoots.[slot].Active <- true
        capRoots.[slot].CapId <- capId
        capRoots.[slot].RootCodes <- canon
        capRoots.[slot].Rights <- rights
        palLockExit ()
        true

/// Grant a `Vfs/1` / `NtFileWire` root capability (e.g. `C:\Sandbox` with `VfsRightAll`).
let grantVfsRootCapability (rootPath: string) (capId: int64) (rights: int64) : bool =
    grantVfsRootCapabilityCodes (stringToCodes rootPath) capId rights

let setCurrentDirectoryCodes (pathCodes: int[]) : bool =
    match canonicalizeNtPath pathCodes with
    | Some canon ->
        palLockEnter ()
        currentDirCodes <- canon
        palLockExit ()
        true
    | None -> false

let setCurrentDirectory (path: string) : bool =
    setCurrentDirectoryCodes (stringToCodes path)

// ============================================================================
// Off-Heap EnvBuf VFS Nodes & Open File Handles
// ============================================================================

[<NoEquality; NoComparison>]
type private VfsNode = {
    mutable Active: bool
    mutable PathCodes: int[]
    mutable IsDir: bool
    mutable Attributes: int64
    mutable Size: int64
    mutable Capacity: int64
    mutable DataBuf: BufRef option   // Off-heap EnvBuf! Zero GC heap churn!
    mutable DeleteOnClose: bool
}

[<NoEquality; NoComparison>]
type private OpenFileEntry = {
    mutable Active: bool
    mutable NodeId: int
    mutable RemoteWireHandle: int64
    mutable CapId: int64
    mutable DesiredAccess: int64
    mutable Position: int64
    mutable OverlappedMode: bool
    mutable DirScanIndex: int
    mutable LastIoStatus: int64
    mutable LastIoBytes: int64
}

[<NoEquality; NoComparison>]
type private FindEnumEntry = {
    mutable Active: bool
    mutable DirPrefixCodes: int[]
    mutable PatternCodes: int[]
    mutable Matches: int[]
    mutable Cursor: int
}

let private mkEmptyNode () : VfsNode =
    { Active = false; PathCodes = [||]; IsDir = false; Attributes = FileAttributeNormal
      Size = 0L; Capacity = 0L; DataBuf = None; DeleteOnClose = false }

let private mkEmptyOpenFile () : OpenFileEntry =
    { Active = false; NodeId = -1; RemoteWireHandle = 0L; CapId = 0L; DesiredAccess = 0L
      Position = 0L; OverlappedMode = false; DirScanIndex = 0; LastIoStatus = 0L; LastIoBytes = 0L }

let private mkEmptyFindEnum () : FindEnumEntry =
    { Active = false; DirPrefixCodes = [||]; PatternCodes = [||]; Matches = [||]; Cursor = 0 }

let mutable private vfsNodes : VfsNode[] = Array.init 64 (fun _ -> mkEmptyNode ())
let mutable private vfsNodeCount = 0

let mutable private openFiles : OpenFileEntry[] = Array.init 64 (fun _ -> mkEmptyOpenFile ())
let mutable private openFileCount = 0

let mutable private findEnums : FindEnumEntry[] = Array.init 16 (fun _ -> mkEmptyFindEnum ())
let mutable private findEnumCount = 0

let private allocVfsNodeLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < vfsNodeCount && freeIdx < 0 do
        if not vfsNodes.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if vfsNodeCount = vfsNodes.Length then
            let old = vfsNodes.Length
            vfsNodes <- Array.init (old * 2) (fun idx -> if idx < old then vfsNodes.[idx] else mkEmptyNode ())
        let idx = vfsNodeCount
        vfsNodeCount <- vfsNodeCount + 1
        idx

let private allocOpenFileLocked () : int =
    let mutable i = 0
    let mutable freeIdx = -1
    while i < openFileCount && freeIdx < 0 do
        if not openFiles.[i].Active then freeIdx <- i
        i <- i + 1
    if freeIdx >= 0 then freeIdx
    else
        if openFileCount = openFiles.Length then
            let old = openFiles.Length
            openFiles <- Array.init (old * 2) (fun idx -> if idx < old then openFiles.[idx] else mkEmptyOpenFile ())
        let idx = openFileCount
        openFileCount <- openFileCount + 1
        idx

let private findNodeByPathLocked (canonCodes: int[]) : int =
    let mutable i = 0
    let mutable found = -1
    while i < vfsNodeCount && found < 0 do
        if vfsNodes.[i].Active && codesEqualIgnoreCase vfsNodes.[i].PathCodes canonCodes then
            found <- i
        i <- i + 1
    found

let private getParentPathCodes (canonCodes: int[]) : int[] =
    let mutable lastSep = -1
    let mutable i = 0
    while i < canonCodes.Length do
        if canonCodes.[i] = int '\\' then lastSep <- i
        i <- i + 1
    if lastSep <= 2 then sliceCodes canonCodes 0 2
    else sliceCodes canonCodes 0 lastSep

let private getLeafNameCodes (canonCodes: int[]) : int[] =
    let mutable lastSep = -1
    let mutable i = 0
    while i < canonCodes.Length do
        if canonCodes.[i] = int '\\' then lastSep <- i
        i <- i + 1
    if lastSep >= 0 then sliceCodes canonCodes (lastSep + 1) (canonCodes.Length - lastSep - 1)
    else canonCodes

let private ensureDirChainLocked (dirCodes: int[]) : unit =
    // Create missing parent directory nodes along `dirCodes` inside granted root
    let mutable i = 2
    while i <= dirCodes.Length do
        if i = dirCodes.Length || dirCodes.[i] = int '\\' then
            let prefix = sliceCodes dirCodes 0 i
            if findNodeByPathLocked prefix < 0 then
                let nid = allocVfsNodeLocked ()
                vfsNodes.[nid].Active <- true
                vfsNodes.[nid].PathCodes <- prefix
                vfsNodes.[nid].IsDir <- true
                vfsNodes.[nid].Attributes <- FileAttributeDirectory
                vfsNodes.[nid].Size <- 0L
                vfsNodes.[nid].Capacity <- 0L
                vfsNodes.[nid].DataBuf <- None
                vfsNodes.[nid].DeleteOnClose <- false
        i <- i + 1

/// Resize a VfsNode's off-heap `EnvBuf` backing cleanly (old buffer dropped for cleaner/immediate release).
let private ensureNodeCapacityLocked (node: VfsNode) (needed: int64) : bool =
    if needed <= node.Capacity && node.DataBuf.IsSome then true
    else
        let newCap = max PageSize (alignUp (max needed (node.Capacity * 2L)) PageSize)
        match allocRaw newCap with
        | None -> false
        | Some newBuf ->
            match node.DataBuf with
            | Some oldBuf ->
                if node.Size > 0L then
                    let _ = copyBytes newBuf 0L oldBuf 0L node.Size
                    ()
                release oldBuf
            | None -> ()
            node.DataBuf <- Some newBuf
            node.Capacity <- newCap
            true

let private deleteNodeLocked (nid: int) : unit =
    if nid >= 0 && nid < vfsNodeCount && vfsNodes.[nid].Active then
        match vfsNodes.[nid].DataBuf with
        | Some b -> release b
        | None -> ()
        vfsNodes.[nid] <- mkEmptyNode ()

/// Teardown callback invoked when the last handle to a `FileObj` is closed!
let private onFileHandleZero (obj: NtObject) : unit =
    match obj with
    | FileObj fid ->
        palLockEnter ()
        if fid >= 0 && fid < openFileCount && openFiles.[fid].Active then
            let ofe = openFiles.[fid]
            let wireH = ofe.RemoteWireHandle
            let nid = ofe.NodeId
            openFiles.[fid] <- mkEmptyOpenFile ()
            if nid >= 0 && nid < vfsNodeCount && vfsNodes.[nid].Active && vfsNodes.[nid].DeleteOnClose then
                deleteNodeLocked nid
            palLockExit ()
            if wireH <> 0L && getBackendKind () = PalBackendKind.RbtNativeBackend then
                match allocRaw NtFileWireFrameBytes with
                | Some frame ->
                    let fa = addr frame
                    ptrWrite32 (fa + 0L) (int NtFileWireMagic)
                    ptrWrite32 (fa + 4L) WireOpClose
                    ptrWrite64 (fa + 8L) wireH
                    let _ = rbtFileWireTransact fa
                    release frame
                | None -> ()
        else
            palLockExit ()
    | _ -> ()

let seedVfsFileFromRawCodes (pathCodes: int[]) (srcAddr: int64) (len: int64) : bool =
    match canonicalizeNtPath pathCodes with
    | None -> false
    | Some canon ->
        palLockEnter ()
        match checkCapabilityLocked canon (VfsRightWrite ||| VfsRightCreate) with
        | None ->
            palLockExit ()
            false
        | Some _ ->
            let parent = getParentPathCodes canon
            ensureDirChainLocked parent
            let existing = findNodeByPathLocked canon
            let nid = if existing >= 0 then existing else allocVfsNodeLocked ()
            let node = vfsNodes.[nid]
            node.Active <- true
            node.PathCodes <- canon
            node.IsDir <- false
            node.Attributes <- FileAttributeNormal
            node.DeleteOnClose <- false
            let ok =
                if len <= 0L then
                    node.Size <- 0L
                    true
                elif ensureNodeCapacityLocked node len then
                    match node.DataBuf with
                    | Some b ->
                        let copied = copyFromRaw b 0L srcAddr len
                        if copied then node.Size <- len
                        copied
                    | None -> false
                else false
            palLockExit ()
            ok

/// Seed a file into a granted capability root directly from raw memory (used by Wine 9 / FSI
/// tests to populate a compiled Win64 DLL or fixture file strictly inside a granted root).
let seedVfsFileFromRaw (pathStr: string) (srcAddr: int64) (len: int64) : bool =
    seedVfsFileFromRawCodes (stringToCodes pathStr) srcAddr len

/// Capability-enforced file reader hook for `NtSehPe` (`LoadLibraryExW`):
/// reads an entire PE image into a caller-owned `EnvBuf` strictly after checking `VfsRightRead`!
let readFileIntoEnvBufForLoader (pathCodes: int[]) : BufRef option =
    match canonicalizeNtPath pathCodes with
    | None -> None
    | Some canon ->
        palLockEnter ()
        let res =
            match checkCapabilityLocked canon VfsRightRead with
            | None -> None
            | Some _ ->
                let nid = findNodeByPathLocked canon
                if nid < 0 || vfsNodes.[nid].IsDir || vfsNodes.[nid].Size <= 0L then None
                else
                    let node = vfsNodes.[nid]
                    match node.DataBuf with
                    | None -> None
                    | Some srcBuf ->
                        match allocRaw node.Size with
                        | None -> None
                        | Some copyBuf ->
                            if copyBytes copyBuf 0L srcBuf 0L node.Size then Some copyBuf
                            else
                                release copyBuf
                                None
        palLockExit ()
        res

// ============================================================================
// Direct `NtFileWire` Native Backend Framing Helpers
// ============================================================================

let private wireOpen (capId: int64) (canonCodes: int[]) (desiredAccess: int64) (disposition: int64) : int64 * int64 =
    match allocRaw NtFileWireFrameBytes with
    | None -> (0L, StatusNoMemory)
    | Some frame ->
        let fa = addr frame
        ptrWrite32 (fa + 0L) (int NtFileWireMagic)
        ptrWrite32 (fa + 4L) WireOpCreate
        ptrWrite64 (fa + 8L) capId
        ptrWrite64 (fa + 16L) desiredAccess
        ptrWrite64 (fa + 24L) disposition
        let nameLen = min canonCodes.Length 1024
        ptrWrite32 (fa + 88L) (nameLen * 2)
        let mutable i = 0
        while i < nameLen do
            ptrWrite16 (fa + NtFileWireHeaderBytes + int64 (i * 2)) canonCodes.[i]
            i <- i + 1
        let tx = rbtFileWireTransact fa
        let status = if tx = 0L then int64 (ptrRead32 (fa + 32L)) else StatusUnsuccessful
        let remoteH = if status = StatusSuccess then ptrRead64 (fa + 8L) else 0L
        release frame
        (remoteH, status)

let private wireReadWrite (op: int) (remoteH: int64) (offset: int64) (userBuf: int64) (length: int64) : int64 * int64 =
    match allocRaw NtFileWireFrameBytes with
    | None -> (0L, StatusNoMemory)
    | Some frame ->
        let fa = addr frame
        let mutable doneBytes = 0L
        let mutable status = StatusSuccess
        let mutable keepGoing = true
        while keepGoing && doneBytes < length do
            let chunk = min NtFileWirePayloadBytes (length - doneBytes)
            zeroRaw fa NtFileWireHeaderBytes
            ptrWrite32 (fa + 0L) (int NtFileWireMagic)
            ptrWrite32 (fa + 4L) op
            ptrWrite64 (fa + 8L) remoteH
            ptrWrite64 (fa + 16L) (offset + doneBytes)
            ptrWrite64 (fa + 24L) chunk
            if op = WireOpWrite then
                copyRaw (fa + NtFileWireHeaderBytes) (userBuf + doneBytes) chunk
            let tx = rbtFileWireTransact fa
            if tx <> 0L then
                status <- StatusUnsuccessful
                keepGoing <- false
            else
                let st = int64 (ptrRead32 (fa + 32L))
                let got = ptrRead64 (fa + 40L)
                if st <> StatusSuccess then
                    status <- st
                    keepGoing <- false
                else
                    if op = WireOpRead && got > 0L then
                        copyRaw (userBuf + doneBytes) (fa + NtFileWireHeaderBytes) got
                    doneBytes <- doneBytes + got
                    bulkBytesStaged <- bulkBytesStaged + got
                    if got < chunk then keepGoing <- false
        release frame
        (doneBytes, status)

// ============================================================================
// Core NT File APIs (`NtCreateFile`, `NtReadFile`, `NtWriteFile`, ...)
// ============================================================================

let private writeIoStatus (ioStatusBlock: int64) (status: int64) (info: int64) : unit =
    if ioStatusBlock <> 0L then
        ptrWrite64 (ioStatusBlock + 0L) status
        ptrWrite64 (ioStatusBlock + 8L) info

let private requiredVfsRightsForAccess (desiredAccess: int64) (disposition: int64) : int64 =
    let mutable r = 0L
    if (desiredAccess &&& (GenericRead ||| FileReadData ||| 0x00120089L)) <> 0L then r <- r ||| VfsRightRead
    if (desiredAccess &&& (GenericWrite ||| FileWriteData ||| FileAppendData)) <> 0L then r <- r ||| VfsRightWrite
    if (desiredAccess &&& DeleteAccess) <> 0L then r <- r ||| VfsRightDelete
    if disposition = FileCreate || disposition = FileOpenIf || disposition = FileSupersede || disposition = FileOverwriteIf then
        r <- r ||| VfsRightCreate
    if r = 0L then VfsRightRead else r

let ntCreateFileInternal
    (fileHandleOut: int64)
    (desiredAccess: int64)
    (pathCodes: int[])
    (ioStatusBlock: int64)
    (fileAttributes: int64)
    (disposition: int64)
    (createOptions: int64)
    (overlappedMode: bool) : int64 =
    if fileHandleOut = 0L then StatusInvalidParameter
    else
        match canonicalizeNtPath pathCodes with
        | None ->
            capDenialCount <- capDenialCount + 1L
            writeIoStatus ioStatusBlock StatusAccessDenied 0L
            StatusAccessDenied
        | Some canon ->
            let reqRights = requiredVfsRightsForAccess desiredAccess disposition
            palLockEnter ()
            match checkCapabilityLocked canon reqRights with
            | None ->
                palLockExit ()
                writeIoStatus ioStatusBlock StatusAccessDenied 0L
                StatusAccessDenied
            | Some capId ->
                if getBackendKind () = PalBackendKind.RbtNativeBackend then
                    palLockExit ()
                    let remoteH, st = wireOpen capId canon desiredAccess disposition
                    if st <> StatusSuccess then
                        writeIoStatus ioStatusBlock st 0L
                        st
                    else
                        palLockEnter ()
                        let fid = allocOpenFileLocked ()
                        openFiles.[fid].Active <- true
                        openFiles.[fid].NodeId <- -1
                        openFiles.[fid].RemoteWireHandle <- remoteH
                        openFiles.[fid].CapId <- capId
                        openFiles.[fid].DesiredAccess <- desiredAccess
                        openFiles.[fid].Position <- 0L
                        openFiles.[fid].OverlappedMode <- overlappedMode
                        palLockExit ()
                        let h = createHandle (FileObj fid) desiredAccess false None (Some onFileHandleZero)
                        ptrWrite64 fileHandleOut h
                        writeIoStatus ioStatusBlock StatusSuccess 1L
                        StatusSuccess
                else
                    let isDirReq = (createOptions &&& FileDirectoryFile) <> 0L
                    let existing = findNodeByPathLocked canon
                    let mutable status = StatusSuccess
                    let mutable targetNid = existing
                    let mutable infoCode = 1L // FILE_OPENED
                    if existing >= 0 then
                        let node = vfsNodes.[existing]
                        if disposition = FileCreate then
                            status <- StatusObjectNameCollision
                        elif not isDirReq && node.IsDir && (desiredAccess &&& (GenericWrite ||| FileWriteData)) <> 0L then
                            status <- StatusFileIsADirectory
                        elif disposition = FileSupersede || disposition = FileOverwrite || disposition = FileOverwriteIf then
                            node.Size <- 0L
                            infoCode <- 3L // FILE_OVERWRITTEN
                    else
                        if disposition = FileOpen || disposition = FileOverwrite then
                            status <- StatusObjectNameNotFound
                        else
                            let parent = getParentPathCodes canon
                            ensureDirChainLocked parent
                            let nid = allocVfsNodeLocked ()
                            vfsNodes.[nid].Active <- true
                            vfsNodes.[nid].PathCodes <- canon
                            vfsNodes.[nid].IsDir <- isDirReq
                            vfsNodes.[nid].Attributes <-
                                if isDirReq then FileAttributeDirectory
                                elif fileAttributes <> 0L then fileAttributes
                                else FileAttributeNormal
                            vfsNodes.[nid].Size <- 0L
                            vfsNodes.[nid].Capacity <- 0L
                            vfsNodes.[nid].DataBuf <- None
                            vfsNodes.[nid].DeleteOnClose <- false
                            targetNid <- nid
                            infoCode <- 2L // FILE_CREATED

                    if status <> StatusSuccess then
                        palLockExit ()
                        writeIoStatus ioStatusBlock status 0L
                        status
                    else
                        let fid = allocOpenFileLocked ()
                        openFiles.[fid].Active <- true
                        openFiles.[fid].NodeId <- targetNid
                        openFiles.[fid].RemoteWireHandle <- 0L
                        openFiles.[fid].CapId <- capId
                        openFiles.[fid].DesiredAccess <- desiredAccess
                        openFiles.[fid].Position <- 0L
                        openFiles.[fid].OverlappedMode <- overlappedMode
                        openFiles.[fid].DirScanIndex <- 0
                        palLockExit ()
                        let h = createHandle (FileObj fid) desiredAccess false None (Some onFileHandleZero)
                        ptrWrite64 fileHandleOut h
                        writeIoStatus ioStatusBlock StatusSuccess infoCode
                        StatusSuccess

/// NT `NtCreateFile(...) -> NTSTATUS`.
/// Reads `OBJECT_ATTRIBUTES.ObjectName` (`UNICODE_STRING*` at `+16`).
let ntCreateFile
    (fileHandleOut: int64)
    (desiredAccess: int64)
    (objectAttributes: int64)
    (ioStatusBlock: int64)
    (_allocationSize: int64)
    (fileAttributes: int64)
    (_shareAccess: int64)
    (createDisposition: int64)
    (createOptions: int64)
    (_eaBuffer: int64)
    (_eaLength: int64) : int64 =
    if objectAttributes = 0L then StatusInvalidParameter
    else
        let objNamePtr = ptrRead64 (objectAttributes + 16L)
        let pathCodes = readUnicodeStringCodes objNamePtr 1024
        ntCreateFileInternal fileHandleOut desiredAccess pathCodes ioStatusBlock fileAttributes createDisposition createOptions false

/// Core bulk read/write helper staged strictly through off-heap `EnvBuf` (zero GC churn!).
let private doFileReadWrite
    (fileHandle: int64)
    (isWrite: bool)
    (eventHandle: int64)
    (ioStatusBlock: int64)
    (userBuf: int64)
    (reqLen: int64)
    (byteOffsetPtr: int64)
    (overlappedPtr: int64) : int64 * int64 =
    if reqLen < 0L || (reqLen > 0L && userBuf = 0L) then
        (0L, StatusInvalidParameter)
    else
        match tryResolveObject fileHandle with
        | Some (FileObj fid) ->
            palLockEnter ()
            if fid < 0 || fid >= openFileCount || not openFiles.[fid].Active then
                palLockExit ()
                (0L, StatusInvalidHandle)
            else
                let ofe = openFiles.[fid]
                let hasExplicitOff = byteOffsetPtr <> 0L || overlappedPtr <> 0L
                let offset =
                    if overlappedPtr <> 0L then
                        let lo = int64 (ptrRead32 (overlappedPtr + 16L)) &&& 0xFFFFFFFFL
                        let hi = int64 (ptrRead32 (overlappedPtr + 20L)) &&& 0xFFFFFFFFL
                        (hi <<< 32) ||| lo
                    elif byteOffsetPtr <> 0L then
                        ptrRead64 byteOffsetPtr
                    else
                        ofe.Position

                if ofe.RemoteWireHandle <> 0L && getBackendKind () = PalBackendKind.RbtNativeBackend then
                    let remoteH = ofe.RemoteWireHandle
                    palLockExit ()
                    let op = if isWrite then WireOpWrite else WireOpRead
                    let xfer, st = wireReadWrite op remoteH offset userBuf reqLen
                    if st = StatusSuccess && not hasExplicitOff then
                        palLockEnter ()
                        if openFiles.[fid].Active then openFiles.[fid].Position <- offset + xfer
                        palLockExit ()
                    writeIoStatus ioStatusBlock st xfer
                    if eventHandle <> 0L then let _ = setEvent eventHandle in ()
                    (xfer, st)
                else
                    let nid = ofe.NodeId
                    if nid < 0 || nid >= vfsNodeCount || not vfsNodes.[nid].Active then
                        palLockExit ()
                        (0L, StatusInvalidHandle)
                    elif vfsNodes.[nid].IsDir then
                        palLockExit ()
                        (0L, StatusFileIsADirectory)
                    else
                        let node = vfsNodes.[nid]
                        let mutable xfer = 0L
                        let mutable status = StatusSuccess
                        if isWrite then
                            let endPos = offset + reqLen
                            if reqLen > 0L then
                                // Stage bulk write through an off-heap EnvBuf staging buffer (cleaner-safe!)
                                match allocRaw reqLen with
                                | None -> status <- StatusNoMemory
                                | Some stageBuf ->
                                    if not (copyFromRaw stageBuf 0L userBuf reqLen) then
                                        status <- StatusAccessViolation
                                    elif not (ensureNodeCapacityLocked node endPos) then
                                        status <- StatusNoMemory
                                    else
                                        match node.DataBuf with
                                        | Some dstBuf ->
                                            let _ = copyBytes dstBuf offset stageBuf 0L reqLen
                                            if endPos > node.Size then node.Size <- endPos
                                            xfer <- reqLen
                                            bulkBytesStaged <- bulkBytesStaged + reqLen
                                        | None -> status <- StatusNoMemory
                                    release stageBuf
                        else
                            if offset >= node.Size then
                                xfer <- 0L
                                status <- StatusEndOfFile
                            else
                                let avail = min reqLen (node.Size - offset)
                                if avail > 0L then
                                    match allocRaw avail with
                                    | None -> status <- StatusNoMemory
                                    | Some stageBuf ->
                                        match node.DataBuf with
                                        | Some srcBuf ->
                                            let _ = copyBytes stageBuf 0L srcBuf offset avail
                                            if copyToRaw stageBuf 0L userBuf avail then
                                                xfer <- avail
                                                bulkBytesStaged <- bulkBytesStaged + avail
                                            else
                                                status <- StatusAccessViolation
                                        | None ->
                                            status <- StatusEndOfFile
                                        release stageBuf

                        if status = StatusSuccess && not hasExplicitOff then
                            ofe.Position <- offset + xfer
                        ofe.LastIoStatus <- status
                        ofe.LastIoBytes <- xfer
                        palLockExit ()

                        writeIoStatus ioStatusBlock status xfer
                        if overlappedPtr <> 0L then
                            ptrWrite64 (overlappedPtr + 0L) status
                            ptrWrite64 (overlappedPtr + 8L) xfer
                            let ovEvent = ptrRead64 (overlappedPtr + 24L)
                            let actualEvent = ovEvent &&& (~~~1L)
                            if actualEvent <> 0L then
                                let _ = setEvent actualEvent
                                ()
                            // Post directly to associated NtSync IOCP (unless low bit of hEvent suppresses IOCP)
                            if (ovEvent &&& 1L) = 0L then
                                let _ = postFileIoCompletion fileHandle xfer overlappedPtr
                                ()
                        elif eventHandle <> 0L then
                            let _ = setEvent eventHandle
                            ()
                        (xfer, status)
        | _ ->
            (0L, StatusInvalidHandle)

let ntReadFile
    (fileHandle: int64)
    (eventHandle: int64)
    (_apcRoutine: int64)
    (_apcContext: int64)
    (ioStatusBlock: int64)
    (buffer: int64)
    (length: int64)
    (byteOffsetPtr: int64)
    (_key: int64) : int64 =
    let _, st = doFileReadWrite fileHandle false eventHandle ioStatusBlock buffer length byteOffsetPtr 0L
    st

let ntWriteFile
    (fileHandle: int64)
    (eventHandle: int64)
    (_apcRoutine: int64)
    (_apcContext: int64)
    (ioStatusBlock: int64)
    (buffer: int64)
    (length: int64)
    (byteOffsetPtr: int64)
    (_key: int64) : int64 =
    let _, st = doFileReadWrite fileHandle true eventHandle ioStatusBlock buffer length byteOffsetPtr 0L
    st

let ntQueryInformationFile
    (fileHandle: int64)
    (ioStatusBlock: int64)
    (fileInfoBuf: int64)
    (length: int64)
    (infoClass: int64) : int64 =
    if fileInfoBuf = 0L then StatusInvalidParameter
    else
        match tryResolveObject fileHandle with
        | Some (FileObj fid) ->
            palLockEnter ()
            let mutable status = StatusSuccess
            let mutable written = 0L
            if fid < 0 || fid >= openFileCount || not openFiles.[fid].Active then
                status <- StatusInvalidHandle
            else
                let ofe = openFiles.[fid]
                let nid = ofe.NodeId
                if nid < 0 || nid >= vfsNodeCount || not vfsNodes.[nid].Active then
                    status <- StatusInvalidHandle
                else
                    let node = vfsNodes.[nid]
                    if infoClass = FileBasicInformation then
                        if length < 40L then status <- StatusBufferTooSmall
                        else
                            zeroRaw fileInfoBuf 40L
                            ptrWrite32 (fileInfoBuf + 32L) (int node.Attributes)
                            written <- 40L
                    elif infoClass = FileStandardInformation then
                        if length < 24L then status <- StatusBufferTooSmall
                        else
                            ptrWrite64 (fileInfoBuf + 0L) node.Capacity
                            ptrWrite64 (fileInfoBuf + 8L) node.Size
                            ptrWrite32 (fileInfoBuf + 16L) 1
                            ptrWrite8 (fileInfoBuf + 20L) (if node.DeleteOnClose then 1 else 0)
                            ptrWrite8 (fileInfoBuf + 21L) (if node.IsDir then 1 else 0)
                            written <- 24L
                    elif infoClass = FilePositionInformation then
                        if length < 8L then status <- StatusBufferTooSmall
                        else
                            ptrWrite64 (fileInfoBuf + 0L) ofe.Position
                            written <- 8L
                    else
                        status <- StatusNotSupported
            palLockExit ()
            writeIoStatus ioStatusBlock status written
            status
        | _ -> StatusInvalidHandle

let ntSetInformationFile
    (fileHandle: int64)
    (ioStatusBlock: int64)
    (fileInfoBuf: int64)
    (length: int64)
    (infoClass: int64) : int64 =
    if fileInfoBuf = 0L then StatusInvalidParameter
    else
        match tryResolveObject fileHandle with
        | Some (FileObj fid) ->
            palLockEnter ()
            let mutable status = StatusSuccess
            if fid < 0 || fid >= openFileCount || not openFiles.[fid].Active then
                status <- StatusInvalidHandle
            else
                let ofe = openFiles.[fid]
                let nid = ofe.NodeId
                if nid < 0 || nid >= vfsNodeCount || not vfsNodes.[nid].Active then
                    status <- StatusInvalidHandle
                else
                    let node = vfsNodes.[nid]
                    if infoClass = FilePositionInformation && length >= 8L then
                        let newPos = ptrRead64 fileInfoBuf
                        if newPos < 0L then status <- StatusInvalidParameter
                        else ofe.Position <- newPos
                    elif infoClass = FileEndOfFileInformation && length >= 8L then
                        let newEnd = ptrRead64 fileInfoBuf
                        if newEnd < 0L then status <- StatusInvalidParameter
                        elif newEnd > node.Capacity && not (ensureNodeCapacityLocked node newEnd) then status <- StatusNoMemory
                        else node.Size <- newEnd
                    elif infoClass = FileDispositionInformation && length >= 1L then
                        node.DeleteOnClose <- ptrRead8 fileInfoBuf <> 0
                    elif infoClass = FileBasicInformation && length >= 40L then
                        let attrs = int64 (ptrRead32 (fileInfoBuf + 32L)) &&& 0xFFFFFFFFL
                        if attrs <> 0L then node.Attributes <- attrs
                    else
                        status <- StatusNotSupported
            palLockExit ()
            writeIoStatus ioStatusBlock status 0L
            status
        | _ -> StatusInvalidHandle

let ntQueryDirectoryFile
    (fileHandle: int64)
    (_event: int64)
    (_apcRoutine: int64)
    (_apcContext: int64)
    (ioStatusBlock: int64)
    (fileInfoBuf: int64)
    (length: int64)
    (_fileInfoClass: int64)
    (returnSingleEntry: int64)
    (_fileNameUstr: int64)
    (restartScan: int64) : int64 =
    if fileInfoBuf = 0L || length < 72L then StatusInvalidParameter
    else
        match tryResolveObject fileHandle with
        | Some (FileObj fid) ->
            palLockEnter ()
            let mutable status = StatusNoMoreFiles
            let mutable written = 0L
            if fid < 0 || fid >= openFileCount || not openFiles.[fid].Active then
                status <- StatusInvalidHandle
            else
                let ofe = openFiles.[fid]
                let dirNid = ofe.NodeId
                if dirNid < 0 || dirNid >= vfsNodeCount || not vfsNodes.[dirNid].Active || not vfsNodes.[dirNid].IsDir then
                    status <- StatusNotADirectory
                else
                    if restartScan <> 0L then ofe.DirScanIndex <- 0
                    let dirPath = vfsNodes.[dirNid].PathCodes
                    let mutable outOff = 0L
                    let mutable prevEntryOff = -1L
                    let mutable i = ofe.DirScanIndex
                    let mutable stop = false
                    while i < vfsNodeCount && not stop do
                        let n = vfsNodes.[i]
                        if n.Active && i <> dirNid && codesEqualIgnoreCase (getParentPathCodes n.PathCodes) dirPath then
                            let leaf = getLeafNameCodes n.PathCodes
                            let nameBytes = int64 (leaf.Length * 2)
                            let entrySize = alignUp (64L + nameBytes) 8L
                            if outOff + entrySize <= length then
                                if prevEntryOff >= 0L then
                                    ptrWrite32 (fileInfoBuf + prevEntryOff) (int (outOff - prevEntryOff))
                                let eAddr = fileInfoBuf + outOff
                                zeroRaw eAddr 64L
                                ptrWrite64 (eAddr + 40L) n.Size
                                ptrWrite64 (eAddr + 48L) n.Capacity
                                ptrWrite32 (eAddr + 56L) (int n.Attributes)
                                ptrWrite32 (eAddr + 60L) (int nameBytes)
                                let mutable c = 0
                                while c < leaf.Length do
                                    ptrWrite16 (eAddr + 64L + int64 (c * 2)) leaf.[c]
                                    c <- c + 1
                                prevEntryOff <- outOff
                                outOff <- outOff + entrySize
                                written <- outOff
                                status <- StatusSuccess
                                ofe.DirScanIndex <- i + 1
                                if returnSingleEntry <> 0L then stop <- true
                            else
                                if written = 0L then status <- StatusBufferTooSmall
                                stop <- true
                        i <- i + 1
                    if not stop then ofe.DirScanIndex <- vfsNodeCount
            palLockExit ()
            writeIoStatus ioStatusBlock status written
            status
        | _ -> StatusInvalidHandle

let ntFlushBuffersFile (fileHandle: int64) (ioStatusBlock: int64) : int64 =
    match tryResolveObject fileHandle with
    | Some (FileObj fid) ->
        palLockEnter ()
        let ok = fid >= 0 && fid < openFileCount && openFiles.[fid].Active
        palLockExit ()
        let st = if ok then StatusSuccess else StatusInvalidHandle
        writeIoStatus ioStatusBlock st 0L
        st
    | _ -> StatusInvalidHandle

// ============================================================================
// Win32 File APIs
// ============================================================================

let createFileW
    (lpFileName: int64)
    (dwDesiredAccess: int64)
    (_dwShareMode: int64)
    (_lpSecAttr: int64)
    (dwCreationDisposition: int64)
    (dwFlagsAndAttributes: int64)
    (_hTemplateFile: int64) : int64 =
    if lpFileName = 0L then
        setLastError ErrorInvalidParameter
        InvalidHandleValue
    else
        let ntDisp =
            if dwCreationDisposition = CreateNew then FileCreate
            elif dwCreationDisposition = CreateAlways then FileOverwriteIf
            elif dwCreationDisposition = OpenExisting then FileOpen
            elif dwCreationDisposition = OpenAlways then FileOpenIf
            elif dwCreationDisposition = TruncateExisting then FileOverwrite
            else -1L
        if ntDisp < 0L then
            setLastError ErrorInvalidParameter
            InvalidHandleValue
        else
            let pathCodes = readUtf16Codes lpFileName 1024
            let overlapped = (dwFlagsAndAttributes &&& FileFlagOverlapped) <> 0L
            let attrs = dwFlagsAndAttributes &&& 0xFFFFL
            match allocRaw 24L with
            | None ->
                setLastError ErrorNotEnoughMemory
                InvalidHandleValue
            | Some scratch ->
                let hPtr = addr scratch
                let iosbPtr = hPtr + 8L
                ptrWrite64 hPtr 0L
                let st = ntCreateFileInternal hPtr dwDesiredAccess pathCodes iosbPtr attrs ntDisp 0L overlapped
                let h = ptrRead64 hPtr
                release scratch
                if st = StatusSuccess then h
                else
                    setLastError (ntStatusToWin32Error st)
                    InvalidHandleValue

let readFile
    (hFile: int64)
    (lpBuffer: int64)
    (nNumberOfBytesToRead: int64)
    (lpNumberOfBytesRead: int64)
    (lpOverlapped: int64) : int64 =
    let xfer, st = doFileReadWrite hFile false 0L 0L lpBuffer nNumberOfBytesToRead 0L lpOverlapped
    if lpNumberOfBytesRead <> 0L then ptrWrite32 lpNumberOfBytesRead (int xfer)
    if st = StatusSuccess || st = StatusEndOfFile then 1L
    else
        setLastError (ntStatusToWin32Error st)
        0L

let writeFile
    (hFile: int64)
    (lpBuffer: int64)
    (nNumberOfBytesToWrite: int64)
    (lpNumberOfBytesWritten: int64)
    (lpOverlapped: int64) : int64 =
    let xfer, st = doFileReadWrite hFile true 0L 0L lpBuffer nNumberOfBytesToWrite 0L lpOverlapped
    if lpNumberOfBytesWritten <> 0L then ptrWrite32 lpNumberOfBytesWritten (int xfer)
    if st = StatusSuccess then 1L
    else
        setLastError (ntStatusToWin32Error st)
        0L

let setFilePointerEx (hFile: int64) (liDistanceToMove: int64) (lpNewFilePointer: int64) (dwMoveMethod: int64) : int64 =
    match tryResolveObject hFile with
    | Some (FileObj fid) ->
        palLockEnter ()
        let mutable ok = false
        let mutable newPos = 0L
        if fid >= 0 && fid < openFileCount && openFiles.[fid].Active then
            let ofe = openFiles.[fid]
            let fileSize =
                if ofe.NodeId >= 0 && ofe.NodeId < vfsNodeCount && vfsNodes.[ofe.NodeId].Active then
                    vfsNodes.[ofe.NodeId].Size
                else 0L
            let cand =
                if dwMoveMethod = FileBegin then liDistanceToMove
                elif dwMoveMethod = FileCurrent then ofe.Position + liDistanceToMove
                elif dwMoveMethod = FileEnd then fileSize + liDistanceToMove
                else -1L
            if cand >= 0L then
                ofe.Position <- cand
                newPos <- cand
                ok <- true
        palLockExit ()
        if ok then
            if lpNewFilePointer <> 0L then ptrWrite64 lpNewFilePointer newPos
            1L
        else
            setLastError ErrorInvalidParameter
            0L
    | _ ->
        setLastError ErrorInvalidHandle
        0L

let getFileSizeEx (hFile: int64) (lpFileSize: int64) : int64 =
    if lpFileSize = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match tryResolveObject hFile with
        | Some (FileObj fid) ->
            palLockEnter ()
            let mutable ok = false
            let mutable sz = 0L
            if fid >= 0 && fid < openFileCount && openFiles.[fid].Active then
                let nid = openFiles.[fid].NodeId
                if nid >= 0 && nid < vfsNodeCount && vfsNodes.[nid].Active then
                    sz <- vfsNodes.[nid].Size
                    ok <- true
            palLockExit ()
            if ok then
                ptrWrite64 lpFileSize sz
                1L
            else
                setLastError ErrorInvalidHandle
                0L
        | _ ->
            setLastError ErrorInvalidHandle
            0L

/// `GetFileAttributesExW(lpFileName, fInfoLevelId, lpFileInformation) -> BOOL`.
/// Writes `WIN32_FILE_ATTRIBUTE_DATA` (36 bytes): +0 Attributes(4), +28 FileSizeHigh(4), +32 FileSizeLow(4).
let getFileAttributesExW (lpFileName: int64) (_infoLevel: int64) (lpFileInfo: int64) : int64 =
    if lpFileName = 0L || lpFileInfo = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let pathCodes = readUtf16Codes lpFileName 1024
        match canonicalizeNtPath pathCodes with
        | None ->
            capDenialCount <- capDenialCount + 1L
            setLastError ErrorAccessDenied
            0L
        | Some canon ->
            palLockEnter ()
            let mutable err = ErrorSuccess
            match checkCapabilityLocked canon VfsRightRead with
            | None -> err <- ErrorAccessDenied
            | Some _ ->
                let nid = findNodeByPathLocked canon
                if nid < 0 then err <- ErrorFileNotFound
                else
                    let node = vfsNodes.[nid]
                    zeroRaw lpFileInfo 36L
                    ptrWrite32 (lpFileInfo + 0L) (int node.Attributes)
                    ptrWrite32 (lpFileInfo + 28L) (int ((node.Size >>> 32) &&& 0xFFFFFFFFL))
                    ptrWrite32 (lpFileInfo + 32L) (int (node.Size &&& 0xFFFFFFFFL))
            palLockExit ()
            if err = ErrorSuccess then 1L
            else
                setLastError err
                0L

let createDirectoryW (lpPathName: int64) (_lpSecAttr: int64) : int64 =
    if lpPathName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match canonicalizeNtPath (readUtf16Codes lpPathName 1024) with
        | None ->
            capDenialCount <- capDenialCount + 1L
            setLastError ErrorAccessDenied
            0L
        | Some canon ->
            palLockEnter ()
            let mutable err = ErrorSuccess
            match checkCapabilityLocked canon VfsRightCreate with
            | None -> err <- ErrorAccessDenied
            | Some _ ->
                if findNodeByPathLocked canon >= 0 then err <- ErrorAlreadyExists
                else
                    let parent = getParentPathCodes canon
                    ensureDirChainLocked parent
                    let nid = allocVfsNodeLocked ()
                    vfsNodes.[nid].Active <- true
                    vfsNodes.[nid].PathCodes <- canon
                    vfsNodes.[nid].IsDir <- true
                    vfsNodes.[nid].Attributes <- FileAttributeDirectory
                    vfsNodes.[nid].Size <- 0L
                    vfsNodes.[nid].Capacity <- 0L
                    vfsNodes.[nid].DataBuf <- None
                    vfsNodes.[nid].DeleteOnClose <- false
            palLockExit ()
            if err = ErrorSuccess then 1L
            else
                setLastError err
                0L

let deleteFileW (lpFileName: int64) : int64 =
    if lpFileName = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match canonicalizeNtPath (readUtf16Codes lpFileName 1024) with
        | None ->
            capDenialCount <- capDenialCount + 1L
            setLastError ErrorAccessDenied
            0L
        | Some canon ->
            palLockEnter ()
            let mutable err = ErrorSuccess
            match checkCapabilityLocked canon VfsRightDelete with
            | None -> err <- ErrorAccessDenied
            | Some _ ->
                let nid = findNodeByPathLocked canon
                if nid < 0 then err <- ErrorFileNotFound
                elif vfsNodes.[nid].IsDir then err <- ErrorAccessDenied
                else deleteNodeLocked nid
            palLockExit ()
            if err = ErrorSuccess then 1L
            else
                setLastError err
                0L

let moveFileExW (lpExisting: int64) (lpNew: int64) (dwFlags: int64) : int64 =
    if lpExisting = 0L || lpNew = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        match canonicalizeNtPath (readUtf16Codes lpExisting 1024), canonicalizeNtPath (readUtf16Codes lpNew 1024) with
        | Some srcCanon, Some dstCanon ->
            palLockEnter ()
            let mutable err = ErrorSuccess
            match checkCapabilityLocked srcCanon (VfsRightRead ||| VfsRightDelete),
                  checkCapabilityLocked dstCanon (VfsRightWrite ||| VfsRightCreate) with
            | Some _, Some _ ->
                let srcNid = findNodeByPathLocked srcCanon
                let dstNid = findNodeByPathLocked dstCanon
                if srcNid < 0 then err <- ErrorFileNotFound
                elif dstNid >= 0 && (dwFlags &&& MoveFileReplaceExisting) = 0L then err <- ErrorAlreadyExists
                else
                    if dstNid >= 0 then deleteNodeLocked dstNid
                    ensureDirChainLocked (getParentPathCodes dstCanon)
                    vfsNodes.[srcNid].PathCodes <- dstCanon
            | _ -> err <- ErrorAccessDenied
            palLockExit ()
            if err = ErrorSuccess then 1L
            else
                setLastError err
                0L
        | _ ->
            capDenialCount <- capDenialCount + 1L
            setLastError ErrorAccessDenied
            0L

// ---- Directory Enumeration (`FindFirstFileExW` / `FindNextFileW` / `FindClose`) ----

let private wildcardMatch (pattern: int[]) (name: int[]) : bool =
    let rec loop (pi: int) (ni: int) : bool =
        if pi = pattern.Length && ni = name.Length then true
        elif pi < pattern.Length && pattern.[pi] = int '*' then
            if loop (pi + 1) ni then true
            elif ni < name.Length then loop pi (ni + 1)
            else false
        elif pi < pattern.Length && ni < name.Length &&
             (pattern.[pi] = int '?' || toLowerAscii pattern.[pi] = toLowerAscii name.[ni]) then
            loop (pi + 1) (ni + 1)
        else false
    loop 0 0

/// Write `WIN32_FIND_DATAW` (592 bytes): +0 Attributes(4), +28 SizeHigh(4), +32 SizeLow(4), +44 cFileName[260].
let private writeFindDataW (outPtr: int64) (node: VfsNode) : unit =
    zeroRaw outPtr 592L
    ptrWrite32 (outPtr + 0L) (int node.Attributes)
    ptrWrite32 (outPtr + 28L) (int ((node.Size >>> 32) &&& 0xFFFFFFFFL))
    ptrWrite32 (outPtr + 32L) (int (node.Size &&& 0xFFFFFFFFL))
    let leaf = getLeafNameCodes node.PathCodes
    let _ = writeUtf16Codes (outPtr + 44L) 260 leaf
    ()

let findFirstFileExW
    (lpFileName: int64)
    (_fInfoLevelId: int64)
    (lpFindFileData: int64)
    (_fSearchOp: int64)
    (_lpSearchFilter: int64)
    (_dwAdditionalFlags: int64) : int64 =
    if lpFileName = 0L || lpFindFileData = 0L then
        setLastError ErrorInvalidParameter
        InvalidHandleValue
    else
        let rawCodes = readUtf16Codes lpFileName 1024
        match canonicalizeNtPath rawCodes with
        | None ->
            capDenialCount <- capDenialCount + 1L
            setLastError ErrorAccessDenied
            InvalidHandleValue
        | Some canon ->
            let dirPrefix = getParentPathCodes canon
            let pat = getLeafNameCodes canon
            palLockEnter ()
            match checkCapabilityLocked dirPrefix VfsRightList with
            | None ->
                palLockExit ()
                setLastError ErrorAccessDenied
                InvalidHandleValue
            | Some _ ->
                let matched = Array.zeroCreate<int> (max 1 vfsNodeCount)
                let mutable mCount = 0
                let mutable i = 0
                while i < vfsNodeCount do
                    let n = vfsNodes.[i]
                    if n.Active && codesEqualIgnoreCase (getParentPathCodes n.PathCodes) dirPrefix then
                        let leaf = getLeafNameCodes n.PathCodes
                        if leaf.Length > 0 && wildcardMatch pat leaf then
                            matched.[mCount] <- i
                            mCount <- mCount + 1
                    i <- i + 1
                if mCount = 0 then
                    palLockExit ()
                    setLastError ErrorFileNotFound
                    InvalidHandleValue
                else
                    // Allocate find enum slot
                    let mutable slot = -1
                    let mutable s = 0
                    while s < findEnumCount && slot < 0 do
                        if not findEnums.[s].Active then slot <- s
                        s <- s + 1
                    if slot < 0 then
                        if findEnumCount = findEnums.Length then
                            let old = findEnums.Length
                            findEnums <- Array.init (old * 2) (fun idx -> if idx < old then findEnums.[idx] else mkEmptyFindEnum ())
                        slot <- findEnumCount
                        findEnumCount <- findEnumCount + 1
                    findEnums.[slot].Active <- true
                    findEnums.[slot].DirPrefixCodes <- dirPrefix
                    findEnums.[slot].PatternCodes <- pat
                    findEnums.[slot].Matches <- Array.init mCount (fun k -> matched.[k])
                    findEnums.[slot].Cursor <- 1
                    writeFindDataW lpFindFileData vfsNodes.[matched.[0]]
                    palLockExit ()
                    0x70000L + int64 (slot * 4)

let findNextFileW (hFindFile: int64) (lpFindFileData: int64) : int64 =
    if lpFindFileData = 0L || hFindFile < 0x70000L || ((hFindFile - 0x70000L) &&& 3L) <> 0L then
        setLastError ErrorInvalidHandle
        0L
    else
        let slot = int ((hFindFile - 0x70000L) >>> 2)
        palLockEnter ()
        let mutable ok = false
        let mutable err = ErrorInvalidHandle
        if slot >= 0 && slot < findEnumCount && findEnums.[slot].Active then
            let fe = findEnums.[slot]
            if fe.Cursor < fe.Matches.Length then
                let nid = fe.Matches.[fe.Cursor]
                fe.Cursor <- fe.Cursor + 1
                if nid >= 0 && nid < vfsNodeCount && vfsNodes.[nid].Active then
                    writeFindDataW lpFindFileData vfsNodes.[nid]
                    ok <- true
                else err <- ErrorNoMoreFiles
            else
                err <- ErrorNoMoreFiles
        palLockExit ()
        if ok then 1L
        else
            setLastError err
            0L

let findClose (hFindFile: int64) : int64 =
    if hFindFile < 0x70000L || ((hFindFile - 0x70000L) &&& 3L) <> 0L then
        setLastError ErrorInvalidHandle
        0L
    else
        let slot = int ((hFindFile - 0x70000L) >>> 2)
        palLockEnter ()
        let ok = slot >= 0 && slot < findEnumCount && findEnums.[slot].Active
        if ok then findEnums.[slot] <- mkEmptyFindEnum ()
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidHandle
            0L

/// `GetOverlappedResult(hFile, lpOverlapped, lpNumberOfBytesTransferred, bWait) -> BOOL`.
let getOverlappedResult (hFile: int64) (lpOverlapped: int64) (lpNumberOfBytesOut: int64) (bWait: int64) : int64 =
    if lpOverlapped = 0L || lpNumberOfBytesOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        let mutable st = ptrRead64 (lpOverlapped + 0L)
        if st = StatusPending then
            if bWait = 0L then
                setLastError ErrorIoIncomplete
                0L
            else
                let ovEvent = ptrRead64 (lpOverlapped + 24L) &&& (~~~1L)
                let waitTarget = if ovEvent <> 0L then ovEvent else hFile
                let _ = waitForSingleObject waitTarget InfiniteTimeout
                st <- ptrRead64 (lpOverlapped + 0L)
                let bytes = ptrRead64 (lpOverlapped + 8L)
                ptrWrite32 lpNumberOfBytesOut (int bytes)
                if st = StatusSuccess || st = StatusEndOfFile then 1L
                else
                    setLastError (ntStatusToWin32Error st)
                    0L
        else
            let bytes = ptrRead64 (lpOverlapped + 8L)
            ptrWrite32 lpNumberOfBytesOut (int bytes)
            if st = StatusSuccess || st = StatusEndOfFile then 1L
            else
                setLastError (ntStatusToWin32Error st)
                0L

let initFileSubsystem () : unit =
    bindImageFileReader readFileIntoEnvBufForLoader

let resetForTests () : unit =
    palLockEnter ()
    let mutable i = 0
    while i < vfsNodeCount do
        deleteNodeLocked i
        i <- i + 1
    vfsNodeCount <- 0
    openFileCount <- 0
    findEnumCount <- 0
    capRootCount <- 0
    currentDirCodes <- stringToCodes "C:\\App"
    capDenialCount <- 0L
    bulkBytesStaged <- 0L
    palLockExit ()
    initFileSubsystem ()
