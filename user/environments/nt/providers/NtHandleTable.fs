/// Module 1: Per-Process Typed DU Handle Table (`NtHandleTable.fs`).
///
/// Implements the NT kernel object header + per-process handle table in 100% pure F#:
///   - Typed Discriminated Union `NtObject` covering all 11 NT kernel object families:
///       FileObj | SectionObj | EventObj | MutexObj | SemaphoreObj | TimerObj |
///       IocpObj | ThreadObj | ProcessObj | RegKeyObj | TokenObj
///   - Two-tier model: refcounted `ObjectEntry` + per-handle `HandleSlot`
///     (`refCount`, `accessMask`, `inherit`, `protectFromClose`, `generation`)
///   - Standard NT handle encoding (non-zero multiples of 4: 4, 8, 12, ...)
///     plus pseudo-handles (`-1L` CurrentProcess, `-2L` CurrentThread)
///   - Atomic handle-table growth under PAL lock
///   - Cleaner-backed teardown: dropping an object's `BackingBuf: BufRef option` on
///     refCount == 0 delegates off-heap reclamation to `EnvironmentBuffers` GC cleaners!
///   - Exports: `NtClose`, `CloseHandle`, `NtDuplicateObject`, `DuplicateHandle`,
///     `GetHandleInformation`, `SetHandleInformation`, `CompareObjectHandles`.
module NtHandleTable

open EnvironmentBuffers
open NtPal

// ============================================================================
// Typed NT Kernel Object Discriminated Union
// ============================================================================

type NtObject =
    | FileObj of int
    | SectionObj of int
    | EventObj of int
    | MutexObj of int
    | SemaphoreObj of int
    | TimerObj of int
    | IocpObj of int
    | ThreadObj of int
    | ProcessObj of int
    | RegKeyObj of int
    | TokenObj of int

// ============================================================================
// Constants
// ============================================================================

[<Literal>]
let CurrentProcessPseudo = -1L

[<Literal>]
let CurrentThreadPseudo = -2L

[<Literal>]
let HandleFlagInherit = 0x00000001L

[<Literal>]
let HandleFlagProtectFromClose = 0x00000002L

[<Literal>]
let DuplicateCloseSource = 0x00000001L

[<Literal>]
let DuplicateSameAccess = 0x00000002L

[<Literal>]
let GenericAll = 0x10000000L

[<Literal>]
let StandardRightsAll = 0x001F0000L

[<Literal>]
let ProcessAllAccess = 0x001FFFFFL

[<Literal>]
let ThreadAllAccess = 0x001FFFFFL

// ============================================================================
// Internal Refcounted Object Table & Per-Process Handle Table
// ============================================================================

[<NoEquality; NoComparison>]
type private ObjectEntry = {
    mutable Active: bool
    mutable Gen: int
    mutable Obj: NtObject
    mutable RefCount: int
    mutable BackingBuf: BufRef option
    mutable OnZero: (NtObject -> unit) option
    mutable NextFree: int
}

[<NoEquality; NoComparison>]
type private HandleSlot = {
    mutable Active: bool
    mutable ObjectId: int
    mutable ObjectGen: int
    mutable AccessMask: int64
    mutable Inherit: bool
    mutable ProtectFromClose: bool
    mutable Generation: int
    mutable NextFree: int
}

let private mkEmptyObj () : ObjectEntry =
    { Active = false
      Gen = 1
      Obj = ProcessObj 0
      RefCount = 0
      BackingBuf = None
      OnZero = None
      NextFree = -1 }

let private mkEmptySlot () : HandleSlot =
    { Active = false
      ObjectId = -1
      ObjectGen = 0
      AccessMask = 0L
      Inherit = false
      ProtectFromClose = false
      Generation = 1
      NextFree = -1 }

let mutable private objects : ObjectEntry[] = Array.init 64 (fun _ -> mkEmptyObj ())
let mutable private objectCount = 0
let mutable private objectFreeHead = -1

let mutable private handles : HandleSlot[] = Array.init 64 (fun _ -> mkEmptySlot ())
let mutable private handleCount = 0
let mutable private handleFreeHead = -1

let mutable private liveHandleCount = 0
let mutable private liveObjectCount = 0
let mutable private tableGrowCount = 0

// Optional hook for resolving current thread ID -> ThreadObj handle target
let mutable private currentThreadObjResolver : (unit -> NtObject) option = None
let mutable private currentProcessObjId = 1

let bindCurrentThreadObjResolver (fn: unit -> NtObject) : unit =
    currentThreadObjResolver <- Some fn

let setCurrentProcessObjId (pid: int) : unit =
    currentProcessObjId <- pid

// ============================================================================
// Handle Encoding / Decoding (NT multiples of 4, non-zero)
// ============================================================================

let inline encodeHandle (slotIdx: int) : int64 =
    int64 ((slotIdx + 1) * 4)

let inline decodeHandleSlot (h: int64) : int =
    if h <= 0L || (h &&& 3L) <> 0L then -1
    else
        let idx64 = (h >>> 2) - 1L
        if idx64 < 0L || idx64 >= int64 handleCount then -1
        else int idx64

let isPseudoProcessHandle (h: int64) : bool =
    h = CurrentProcessPseudo

let isPseudoThreadHandle (h: int64) : bool =
    h = CurrentThreadPseudo

// ============================================================================
// Table Growth Helpers (called under palLockEnter)
// ============================================================================

let private allocObjectIdLocked () : int =
    if objectFreeHead >= 0 then
        let id = objectFreeHead
        objectFreeHead <- objects.[id].NextFree
        objects.[id].NextFree <- -1
        id
    else
        if objectCount = objects.Length then
            let oldLen = objects.Length
            let next = Array.init (oldLen * 2) (fun i ->
                if i < oldLen then objects.[i] else mkEmptyObj ())
            objects <- next
        let id = objectCount
        objectCount <- objectCount + 1
        id

let private allocHandleSlotLocked () : int =
    if handleFreeHead >= 0 then
        let idx = handleFreeHead
        handleFreeHead <- handles.[idx].NextFree
        handles.[idx].NextFree <- -1
        idx
    else
        if handleCount = handles.Length then
            let oldLen = handles.Length
            let next = Array.init (oldLen * 2) (fun i ->
                if i < oldLen then handles.[i] else mkEmptySlot ())
            handles <- next
            tableGrowCount <- tableGrowCount + 1
        let idx = handleCount
        handleCount <- handleCount + 1
        idx

let private releaseObjectLocked (objId: int) (objGen: int) : (NtObject * (NtObject -> unit)) option =
    if objId < 0 || objId >= objectCount then None
    else
        let oe = objects.[objId]
        if not oe.Active || oe.Gen <> objGen || oe.RefCount <= 0 then None
        else
            oe.RefCount <- oe.RefCount - 1
            if oe.RefCount = 0 then
                let targetObj = oe.Obj
                let cb = oe.OnZero
                oe.Active <- false
                oe.Gen <- oe.Gen + 1
                if oe.Gen <= 0 then oe.Gen <- 1
                // Cleaner-backed teardown: simply drop BackingBuf reference; EnvBuf GC cleaner reclaims!
                oe.BackingBuf <- None
                oe.OnZero <- None
                oe.NextFree <- objectFreeHead
                objectFreeHead <- objId
                liveObjectCount <- liveObjectCount - 1
                match cb with
                | Some f -> Some (targetObj, f)
                | None -> None
            else
                None

// ============================================================================
// Public Kernel Object & Handle Operations
// ============================================================================

/// Create a new refcounted kernel object + handle entry in the process handle table.
let createHandle
    (obj: NtObject)
    (accessMask: int64)
    (inheritHandle: bool)
    (backingBuf: BufRef option)
    (onZero: (NtObject -> unit) option) : int64 =
    palLockEnter ()
    let objId = allocObjectIdLocked ()
    let oe = objects.[objId]
    oe.Active <- true
    oe.Obj <- obj
    oe.RefCount <- 1
    oe.BackingBuf <- backingBuf
    oe.OnZero <- onZero
    liveObjectCount <- liveObjectCount + 1

    let slotIdx = allocHandleSlotLocked ()
    let hs = handles.[slotIdx]
    hs.Active <- true
    hs.ObjectId <- objId
    hs.ObjectGen <- oe.Gen
    hs.AccessMask <- accessMask
    hs.Inherit <- inheritHandle
    hs.ProtectFromClose <- false
    liveHandleCount <- liveHandleCount + 1
    let h = encodeHandle slotIdx
    palLockExit ()
    h

/// Resolve a handle (including pseudo-handles -1 / -2) to its typed `NtObject`.
let tryResolveObject (h: int64) : NtObject option =
    if isPseudoProcessHandle h then Some (ProcessObj currentProcessObjId)
    elif isPseudoThreadHandle h then
        match currentThreadObjResolver with
        | Some f -> Some (f ())
        | None -> Some (ThreadObj (int (palGetCurrentTid ())))
    else
        palLockEnter ()
        let idx = decodeHandleSlot h
        let res =
            if idx < 0 then None
            else
                let hs = handles.[idx]
                if not hs.Active || hs.ObjectId < 0 || hs.ObjectId >= objectCount then None
                else
                    let oe = objects.[hs.ObjectId]
                    if oe.Active && oe.Gen = hs.ObjectGen && oe.RefCount > 0 then Some oe.Obj
                    else None
        palLockExit ()
        res

/// Resolve a handle and verify that it carries all bits in `requiredAccess`.
let tryResolveWithAccess (h: int64) (requiredAccess: int64) : NtObject option =
    if isPseudoProcessHandle h then Some (ProcessObj currentProcessObjId)
    elif isPseudoThreadHandle h then
        match currentThreadObjResolver with
        | Some f -> Some (f ())
        | None -> Some (ThreadObj (int (palGetCurrentTid ())))
    else
        palLockEnter ()
        let idx = decodeHandleSlot h
        let res =
            if idx < 0 then None
            else
                let hs = handles.[idx]
                if not hs.Active || (hs.AccessMask &&& requiredAccess) <> requiredAccess then None
                elif hs.ObjectId < 0 || hs.ObjectId >= objectCount then None
                else
                    let oe = objects.[hs.ObjectId]
                    if oe.Active && oe.Gen = hs.ObjectGen && oe.RefCount > 0 then Some oe.Obj
                    else None
        palLockExit ()
        res

/// Return the current reference count of the object referenced by `h` (0 if invalid).
let getObjectRefCount (h: int64) : int =
    palLockEnter ()
    let idx = decodeHandleSlot h
    let rc =
        if idx < 0 then 0
        else
            let hs = handles.[idx]
            if not hs.Active || hs.ObjectId < 0 || hs.ObjectId >= objectCount then 0
            else
                let oe = objects.[hs.ObjectId]
                if oe.Active && oe.Gen = hs.ObjectGen then oe.RefCount else 0
    palLockExit ()
    rc

/// Return the generation counter of a handle slot (for diagnostics/ABA proofs).
let getHandleGeneration (h: int64) : int =
    palLockEnter ()
    let idx = decodeHandleSlot h
    let gen = if idx >= 0 && handles.[idx].Active then handles.[idx].Generation else 0
    palLockExit ()
    gen

/// Attach or replace a `BufRef` owned by the kernel object behind `h`.
let setObjectBackingBuf (h: int64) (buf: BufRef option) : bool =
    palLockEnter ()
    let idx = decodeHandleSlot h
    let ok =
        if idx < 0 then false
        else
            let hs = handles.[idx]
            if not hs.Active || hs.ObjectId < 0 || hs.ObjectId >= objectCount then false
            else
                let oe = objects.[hs.ObjectId]
                if oe.Active && oe.Gen = hs.ObjectGen then
                    oe.BackingBuf <- buf
                    true
                else false
    palLockExit ()
    ok

/// Retrieve the `BufRef` owned by the kernel object behind `h` (if any).
let tryGetObjectBackingBuf (h: int64) : BufRef option =
    palLockEnter ()
    let idx = decodeHandleSlot h
    let res =
        if idx < 0 then None
        else
            let hs = handles.[idx]
            if not hs.Active || hs.ObjectId < 0 || hs.ObjectId >= objectCount then None
            else
                let oe = objects.[hs.ObjectId]
                if oe.Active && oe.Gen = hs.ObjectGen then oe.BackingBuf else None
    palLockExit ()
    res

// ============================================================================
// Standard NT / Win32 Handle APIs
// ============================================================================

/// NT `NtClose(HANDLE Handle) -> NTSTATUS`.
let ntClose (h: int64) : int64 =
    if h = 0L then StatusInvalidHandle
    elif isPseudoProcessHandle h || isPseudoThreadHandle h then
        // Pseudo-handles cannot be closed; Windows treats CloseHandle as a benign no-op.
        StatusSuccess
    else
        palLockEnter ()
        let idx = decodeHandleSlot h
        let mutable status = StatusSuccess
        let mutable teardown : (NtObject * (NtObject -> unit)) option = None
        if idx < 0 then
            status <- StatusInvalidHandle
        else
            let hs = handles.[idx]
            if not hs.Active then
                status <- StatusInvalidHandle
            elif hs.ProtectFromClose then
                status <- StatusHandleNotClosable
            else
                let objId = hs.ObjectId
                let objGen = hs.ObjectGen
                hs.Active <- false
                hs.ObjectId <- -1
                hs.ObjectGen <- 0
                hs.AccessMask <- 0L
                hs.Inherit <- false
                hs.ProtectFromClose <- false
                hs.Generation <- hs.Generation + 1
                if hs.Generation <= 0 then hs.Generation <- 1
                hs.NextFree <- handleFreeHead
                handleFreeHead <- idx
                liveHandleCount <- liveHandleCount - 1
                teardown <- releaseObjectLocked objId objGen
        palLockExit ()
        match teardown with
        | Some (obj, fn) -> fn obj
        | None -> ()
        status

/// Win32 `CloseHandle(HANDLE hObject) -> BOOL`.
let closeHandle (h: int64) : int64 =
    let st = ntClose h
    if st = StatusSuccess then 1L
    else
        setLastError (ntStatusToWin32Error st)
        0L

/// NT `NtDuplicateObject(SourceProcessHandle, SourceHandle, TargetProcessHandle, TargetHandleOut, DesiredAccess, HandleAttributes, Options) -> NTSTATUS`.
let ntDuplicateObject
    (sourceProcess: int64)
    (sourceHandle: int64)
    (targetProcess: int64)
    (targetHandleOut: int64)
    (desiredAccess: int64)
    (handleAttributes: int64)
    (options: int64) : int64 =
    // Single-process handle table: accept current process pseudo-handle (-1) or valid ProcessObj handle
    let validProc (ph: int64) =
        if isPseudoProcessHandle ph then true
        else
            match tryResolveObject ph with
            | Some (ProcessObj _) -> true
            | _ -> false
    if not (validProc sourceProcess) then StatusInvalidHandle
    elif targetHandleOut <> 0L && not (validProc targetProcess) then StatusInvalidHandle
    else
        let inheritFlag = (handleAttributes &&& 0x2L) <> 0L || (handleAttributes &&& HandleFlagInherit) <> 0L
        let closeSource = (options &&& DuplicateCloseSource) <> 0L
        let sameAccess = (options &&& DuplicateSameAccess) <> 0L

        if isPseudoProcessHandle sourceHandle || isPseudoThreadHandle sourceHandle then
            let obj =
                if isPseudoProcessHandle sourceHandle then ProcessObj currentProcessObjId
                else
                    match currentThreadObjResolver with
                    | Some f -> f ()
                    | None -> ThreadObj (int (palGetCurrentTid ()))
            let access =
                if sameAccess then
                    if isPseudoProcessHandle sourceHandle then ProcessAllAccess else ThreadAllAccess
                else desiredAccess
            if targetHandleOut <> 0L then
                let nh = createHandle obj access inheritFlag None None
                ptrWrite64 targetHandleOut nh
            StatusSuccess
        else
            palLockEnter ()
            let srcIdx = decodeHandleSlot sourceHandle
            let mutable status = StatusSuccess
            let mutable teardown : (NtObject * (NtObject -> unit)) option = None
            if srcIdx < 0 || not handles.[srcIdx].Active then
                status <- StatusInvalidHandle
            else
                let srcSlot = handles.[srcIdx]
                let objId = srcSlot.ObjectId
                let objGen = srcSlot.ObjectGen
                if objId < 0 || objId >= objectCount || not objects.[objId].Active || objects.[objId].Gen <> objGen then
                    status <- StatusInvalidHandle
                elif closeSource && srcSlot.ProtectFromClose then
                    status <- StatusHandleNotClosable
                else
                    let oe = objects.[objId]
                    // Increment refcount BEFORE optional closeSource so object cannot hit 0 prematurely!
                    if targetHandleOut <> 0L then
                        oe.RefCount <- oe.RefCount + 1
                        let newIdx = allocHandleSlotLocked ()
                        let dstSlot = handles.[newIdx]
                        dstSlot.Active <- true
                        dstSlot.ObjectId <- objId
                        dstSlot.ObjectGen <- objGen
                        dstSlot.AccessMask <- if sameAccess then srcSlot.AccessMask else desiredAccess
                        dstSlot.Inherit <- inheritFlag
                        dstSlot.ProtectFromClose <- false
                        liveHandleCount <- liveHandleCount + 1
                        ptrWrite64 targetHandleOut (encodeHandle newIdx)
                    if closeSource then
                        srcSlot.Active <- false
                        srcSlot.ObjectId <- -1
                        srcSlot.ObjectGen <- 0
                        srcSlot.AccessMask <- 0L
                        srcSlot.Inherit <- false
                        srcSlot.ProtectFromClose <- false
                        srcSlot.Generation <- srcSlot.Generation + 1
                        if srcSlot.Generation <= 0 then srcSlot.Generation <- 1
                        srcSlot.NextFree <- handleFreeHead
                        handleFreeHead <- srcIdx
                        liveHandleCount <- liveHandleCount - 1
                        teardown <- releaseObjectLocked objId objGen
            palLockExit ()
            match teardown with
            | Some (obj, fn) -> fn obj
            | None -> ()
            status

/// Win32 `DuplicateHandle(hSourceProcessHandle, hSourceHandle, hTargetProcessHandle, lpTargetHandle, dwDesiredAccess, bInheritHandle, dwOptions) -> BOOL`.
let duplicateHandle
    (sourceProcess: int64)
    (sourceHandle: int64)
    (targetProcess: int64)
    (targetHandleOut: int64)
    (desiredAccess: int64)
    (inheritHandle: int64)
    (options: int64) : int64 =
    let attrs = if inheritHandle <> 0L then HandleFlagInherit else 0L
    let st = ntDuplicateObject sourceProcess sourceHandle targetProcess targetHandleOut desiredAccess attrs options
    if st = StatusSuccess then 1L
    else
        setLastError (ntStatusToWin32Error st)
        0L

/// Win32 `GetHandleInformation(hObject, lpdwFlags) -> BOOL`.
let getHandleInformation (h: int64) (flagsOut: int64) : int64 =
    if flagsOut = 0L then
        setLastError ErrorInvalidParameter
        0L
    else
        palLockEnter ()
        let idx = decodeHandleSlot h
        let ok =
            if idx < 0 || not handles.[idx].Active then false
            else
                let hs = handles.[idx]
                let mutable flags = 0
                if hs.Inherit then flags <- flags ||| int HandleFlagInherit
                if hs.ProtectFromClose then flags <- flags ||| int HandleFlagProtectFromClose
                ptrWrite32 flagsOut flags
                true
        palLockExit ()
        if ok then 1L
        else
            setLastError ErrorInvalidHandle
            0L

/// Win32 `SetHandleInformation(hObject, dwMask, dwFlags) -> BOOL`.
let setHandleInformation (h: int64) (mask: int64) (flags: int64) : int64 =
    palLockEnter ()
    let idx = decodeHandleSlot h
    let ok =
        if idx < 0 || not handles.[idx].Active then false
        else
            let hs = handles.[idx]
            if (mask &&& HandleFlagInherit) <> 0L then
                hs.Inherit <- (flags &&& HandleFlagInherit) <> 0L
            if (mask &&& HandleFlagProtectFromClose) <> 0L then
                hs.ProtectFromClose <- (flags &&& HandleFlagProtectFromClose) <> 0L
            true
    palLockExit ()
    if ok then 1L
    else
        setLastError ErrorInvalidHandle
        0L

/// Win10 `CompareObjectHandles(hFirstObjectHandle, hSecondObjectHandle) -> BOOL`.
let compareObjectHandles (h1: int64) (h2: int64) : int64 =
    if h1 = h2 && (isPseudoProcessHandle h1 || isPseudoThreadHandle h1) then 1L
    else
        palLockEnter ()
        let i1 = decodeHandleSlot h1
        let i2 = decodeHandleSlot h2
        let eq =
            if i1 < 0 || i2 < 0 then false
            else
                let s1 = handles.[i1]
                let s2 = handles.[i2]
                s1.Active && s2.Active && s1.ObjectId = s2.ObjectId && s1.ObjectGen = s2.ObjectGen
        palLockExit ()
        if eq then 1L else 0L

// ============================================================================
// Diagnostics / Stats
// ============================================================================

let getLiveHandleCount () : int = liveHandleCount
let getLiveObjectCount () : int = liveObjectCount
let getTableCapacity () : int = handles.Length
let getTableGrowCount () : int = tableGrowCount

let resetForTests () : unit =
    palLockEnter ()
    objects <- Array.init 64 (fun _ -> mkEmptyObj ())
    objectCount <- 0
    objectFreeHead <- -1
    handles <- Array.init 64 (fun _ -> mkEmptySlot ())
    handleCount <- 0
    handleFreeHead <- -1
    liveHandleCount <- 0
    liveObjectCount <- 0
    tableGrowCount <- 0
    palLockExit ()
