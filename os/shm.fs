module Shm

// ============================================================================
// Shm/1: generic zero-copy shared-memory capability (os/shm.fs).
//
// Backed by UserProcess.SharedRegion (strict W^X, umLoan refcounted physical
// frames in kernel builds, pure byte[][] pages under HOST_TEST).
//
// Key invariants:
//   - Refcounted ShmCore keeps the underlying SharedRegion HandleLive = true
//     until every ShmCap handle and queued OsChan sidecar reference drops.
//   - Each ShmCap carries its own attenuated ShmRights (Read, Write, Seal)
//     and an idempotent Closed flag so double-close cannot underflow RefCount.
//   - seal() permanently sets Core.Sealed = true: subsequent writes and RW
//     mappings are rejected on ALL capabilities referencing the same region.
//     It is refused while any alias is, or could be reprotected to, RW.
//   - ExecRead mappings require Core.Sealed = true (strict W^X over lifetime).
//   - revoke() immediately marks Core.Revoked = true and releases the backing
//     creator handle (existing ring-3 mappings remain valid until unmapped).
//   - Per-owner handle table isolates ring-3 handle namespaces strictly.
//
// Pure F# subset compatible with rbt-compiler; compiles under dotnet fsi with
// -d:HOST_TEST for host unit verification.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Page
#endif

open UserProcess

[<Literal>]
let PageSize = 4096

[<Literal>]
let PageSize64 = 4096L

// Rights bitmask values (shared across syscalls and CapRpc "rights").
[<Literal>]
let RightRead = 1

[<Literal>]
let RightWrite = 2

[<Literal>]
let RightSeal = 4

[<Literal>]
let RightMaskAll = 7

// Extra status bit reported by CapRpc "rights" once permanently sealed.
[<Literal>]
let StatusSealed = 8

// Optional creation flag allowing simultaneous RW + RX dual-VA mappings
// (strict W^X per VA; zero RWX pages) for JIT runtimes such as CoreCLR.
[<Literal>]
let RightDualExec = 16

// Error codes matching CapRpc (os/cap_rpc.fs).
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

type ShmError =
    | Revoked
    | Denied
    | ReadOnly
    | Sealed
    | OutOfBounds
    | InvalidArg
    | NotFound
    | BudgetExceeded
    | BackendError

type ShmResult<'T> =
    | Ok of 'T
    | Err of ShmError

type ShmRights = {
    CanRead: bool
    CanWrite: bool
    CanSeal: bool
}

let fullRights : ShmRights =
    { CanRead = true; CanWrite = true; CanSeal = true }

let readOnlyRights : ShmRights =
    { CanRead = true; CanWrite = false; CanSeal = false }

let readWriteRights : ShmRights =
    { CanRead = true; CanWrite = true; CanSeal = false }

let rightsToMask (r: ShmRights) : int =
    let mutable m = 0
    if r.CanRead then m <- m ||| RightRead
    if r.CanWrite then m <- m ||| RightWrite
    if r.CanSeal then m <- m ||| RightSeal
    m

let rightsOfMask (mask: int) : ShmResult<ShmRights> =
    if (mask &&& ~~~RightMaskAll) <> 0 then
        Err InvalidArg
    else
        Ok {
            CanRead = (mask &&& RightRead) <> 0
            CanWrite = (mask &&& RightWrite) <> 0
            CanSeal = (mask &&& RightSeal) <> 0
        }

type ShmCore = {
    Id: int64
    Region: SharedRegion
    Pages: int
    SizeBytes: int64
    AllowDualExec: bool
    /// NoAccess dual-exec aliases that protectPages may still turn into RW.
    /// RwMapCount does not cover these; unmap or reap clears Region.Shared.
    Reservations: ResizeArray<Region>
    mutable Sealed: bool
    mutable Revoked: bool
    mutable RefCount: int64
#if HOST_TEST
    LockObj: obj
#else
    LockPage: KPtr
#endif
}

type ShmCap = {
    Core: ShmCore
    Rights: ShmRights
    mutable Closed: bool
}

let mutable private nextShmId = 1L
#if HOST_TEST
let private shmTableLockObj = obj ()
let private lockCore (core: ShmCore) = System.Threading.Monitor.Enter core.LockObj
let private unlockCore (core: ShmCore) = System.Threading.Monitor.Exit core.LockObj
let private lockTable () = System.Threading.Monitor.Enter shmTableLockObj
let private unlockTable () = System.Threading.Monitor.Exit shmTableLockObj
#else
let mutable private shmTableLockPage = kptrNull
let private lockCore (core: ShmCore) =
    if not (kIsNull core.LockPage) then spinLockK core.LockPage
let private unlockCore (core: ShmCore) =
    if not (kIsNull core.LockPage) then spinUnlockK core.LockPage
let private lockTable () =
    if kIsNull shmTableLockPage then
        let lp = pageAllocK ()
        if not (kIsNull lp) then
            kZero lp pageBytes
            shmTableLockPage <- lp
    if not (kIsNull shmTableLockPage) then spinLockK shmTableLockPage
let private unlockTable () =
    if not (kIsNull shmTableLockPage) then spinUnlockK shmTableLockPage
#endif

let private mapUserProcessErr (e: UserProcessError) : ShmError =
    match e with
    | UserProcess.Revoked -> Revoked
    | UserProcess.Denied -> Denied
    | UserProcess.BudgetExceeded | UserProcess.ProcessLimitExceeded -> BudgetExceeded
    | UserProcess.InvalidSegment | UserProcess.InvalidAddress -> InvalidArg
    | UserProcess.NotFound -> NotFound
    | UserProcess.NotDirectChild | UserProcess.CycleDetected | UserProcess.AlreadyExists | UserProcess.BackendError -> BackendError

let mapErrToCapRpc (e: ShmError) : int =
    match e with
    | Revoked | Denied | ReadOnly | Sealed -> rpcDenied
    | InvalidArg | OutOfBounds -> rpcBadType
    | NotFound -> rpcUnknown
    | BudgetExceeded -> rpcExhausted
    | BackendError -> rpcClosed

let private coreDecRefLocked (core: ShmCore) : bool =
    if core.RefCount > 0L then
        core.RefCount <- core.RefCount - 1L
    if core.RefCount = 0L then
        releaseSharedRegion core.Region
        true
    else
        false

/// Return true if `cap` is unclosed, unrevoked, and its backing region is live.
let private isLiveLocked (cap: ShmCap) : bool =
    not cap.Closed && not cap.Core.Revoked && cap.Core.Region.HandleLive && not cap.Core.Region.Freed

let isLive (cap: ShmCap) : bool =
    lockCore cap.Core
    let live = isLiveLocked cap
    unlockCore cap.Core
    live

/// Create a new Shm/1 capability backed by a refcounted UserProcess.SharedRegion.
/// When `allowDualExec` is true, simultaneous strict-W^X RW and RX views are permitted
/// prior to sealing (used by JIT runtimes such as CoreCLR).
let createWithDualExec (owner: Domain) (pages: int) (rights: ShmRights) (allowDualExec: bool) : ShmResult<ShmCap> =
    if pages <= 0 then
        Err InvalidArg
    else
        match createSharedRegion owner pages with
        | Result.Error e -> Err (mapUserProcessErr e)
        | Result.Ok sr ->
#if !HOST_TEST
            let lp = pageAllocK ()
            if kIsNull lp then
                releaseSharedRegion sr
                Err BackendError
            else
                kZero lp pageBytes
#endif
                lockTable ()
                let id = nextShmId
                nextShmId <- nextShmId + 1L
                unlockTable ()
                let core = {
                    Id = id
                    Region = sr
                    Pages = pages
                    SizeBytes = int64 pages * PageSize64
                    AllowDualExec = allowDualExec
                    Reservations = ResizeArray<Region>()
                    Sealed = false
                    Revoked = false
                    RefCount = 1L
#if HOST_TEST
                    LockObj = obj ()
#else
                    LockPage = lp
#endif
                }
                Ok {
                    Core = core
                    Rights = rights
                    Closed = false
                }

/// Create a new Shm/1 capability backed by a refcounted UserProcess.SharedRegion.
let create (owner: Domain) (pages: int) (rights: ShmRights) : ShmResult<ShmCap> =
    createWithDualExec owner pages rights false

/// Release this capability reference. Idempotent; frees backing handle when RefCount hits 0.
let release (cap: ShmCap) : unit =
    lockCore cap.Core
    let mutable lastRef = false
    if not cap.Closed then
        cap.Closed <- true
        lastRef <- coreDecRefLocked cap.Core
    unlockCore cap.Core
#if !HOST_TEST
    if lastRef && not (kIsNull cap.Core.LockPage) then
        pageFreeK cap.Core.LockPage
#else
    ignore lastRef
#endif

/// Clone a live capability reference with the same rights (increments RefCount).
let clone (cap: ShmCap) : ShmResult<ShmCap> =
    lockCore cap.Core
    let res =
        if not (isLiveLocked cap) then
            Err Revoked
        elif cap.Core.RefCount >= System.Int64.MaxValue then
            Err BudgetExceeded
        else
            cap.Core.RefCount <- cap.Core.RefCount + 1L
            Ok {
                Core = cap.Core
                Rights = cap.Rights
                Closed = false
            }
    unlockCore cap.Core
    res

/// Derive a capability with attenuated rights (cannot escalate any bit).
let attenuate (cap: ShmCap) (requested: ShmRights) : ShmResult<ShmCap> =
    lockCore cap.Core
    let res =
        if not (isLiveLocked cap) then
            Err Revoked
        elif cap.Core.RefCount >= System.Int64.MaxValue then
            Err BudgetExceeded
        else
            let eff = {
                CanRead = cap.Rights.CanRead && requested.CanRead
                CanWrite = cap.Rights.CanWrite && requested.CanWrite && not cap.Core.Sealed
                CanSeal = cap.Rights.CanSeal && requested.CanSeal
            }
            cap.Core.RefCount <- cap.Core.RefCount + 1L
            Ok {
                Core = cap.Core
                Rights = eff
                Closed = false
            }
    unlockCore cap.Core
    res

/// Derive a permanently read-only view (drops Write and Seal rights).
let attenuateReadOnly (cap: ShmCap) : ShmResult<ShmCap> =
    attenuate cap readOnlyRights

let private pruneReservations (core: ShmCore) : unit =
    let mutable i = core.Reservations.Count - 1
    while i >= 0 do
        if core.Reservations.[i].Shared.IsNone then core.Reservations.RemoveAt i
        i <- i - 1

/// True while any alias is RW or can still be reprotected to RW.
let private hasWritableAlias (core: ShmCore) : bool =
    pruneReservations core
    core.Region.RwMapCount > 0 || core.Reservations.Count > 0

/// Permanently seal the backing region immutable.
/// Once sealed, writes and RW mappings are rejected across ALL handles to this region.
/// Denied while any writable alias exists, including on dual-exec regions.
/// Idempotent when already sealed.
let seal (cap: ShmCap) : ShmResult<unit> =
    lockCore cap.Core
    let res =
        if not (isLiveLocked cap) then
            Err Revoked
        elif not cap.Rights.CanSeal then
            Err Denied
        elif hasWritableAlias cap.Core then
            Err Denied
        elif cap.Core.Sealed then
            Ok ()
        else
            cap.Core.Sealed <- true
            cap.Core.Region.Sealed <- true
            Ok ()
    unlockCore cap.Core
    res

/// Return the number of active ReadWrite mappings referencing this region.
let activeRwMapCount (cap: ShmCap) : int =
    lockCore cap.Core
    let n = cap.Core.Region.RwMapCount
    unlockCore cap.Core
    n

/// Return true if the backing region has been permanently sealed.
let isSealed (cap: ShmCap) : bool =
    lockCore cap.Core
    let s = cap.Core.Sealed
    unlockCore cap.Core
    s

/// Immediately revoke the backing region across all handles.
/// Releases the underlying SharedRegion handle; existing ring-3 mappings stay
/// safe until unmapped or reaped, while new maps and ring-0 I/O are rejected.
let revoke (cap: ShmCap) : unit =
    lockCore cap.Core
    if not cap.Core.Revoked then
        cap.Core.Revoked <- true
        releaseSharedRegion cap.Core.Region
    unlockCore cap.Core

/// Return the effective rights mask (bit 0=Read, 1=Write [cleared if sealed], 2=Seal, 3=Sealed).
let effectiveRightsMask (cap: ShmCap) : int =
    let mutable m = 0
    if cap.Rights.CanRead then m <- m ||| RightRead
    if cap.Rights.CanWrite && not cap.Core.Sealed then m <- m ||| RightWrite
    if cap.Rights.CanSeal then m <- m ||| RightSeal
    if cap.Core.Sealed then m <- m ||| StatusSealed
    m

let pageCount (cap: ShmCap) : int =
    cap.Core.Pages

let sizeBytes (cap: ShmCap) : int64 =
    cap.Core.SizeBytes

let regionId (cap: ShmCap) : int64 =
    cap.Core.Id

let refCount64 (cap: ShmCap) : int64 =
    lockCore cap.Core
    let c = cap.Core.RefCount
    unlockCore cap.Core
    c

let refCount (cap: ShmCap) : int =
    let c = refCount64 cap
    if c > int64 System.Int32.MaxValue then System.Int32.MaxValue else int c

/// Validate that mapping `[offsetPages, offsetPages + mapPages)` with `perm`
/// satisfies capability liveness, rights, sealed state, and strict W^X.
let private checkMapPermLocked (cap: ShmCap) (offsetPages: int) (mapPages: int) (perm: PagePerm) : ShmResult<unit> =
    if not (isLiveLocked cap) then
        Err Revoked
    elif mapPages <= 0 || offsetPages < 0 || offsetPages > cap.Core.Pages - mapPages then
        Err OutOfBounds
    else
        match perm with
        // A NoAccess alias can be reprotected later, so it needs at least Read.
        | UserProcess.NoAccess
        | UserProcess.ReadOnly
        | UserProcess.GuardReadOnly ->
            if cap.Rights.CanRead then Ok () else Err Denied
        | UserProcess.ReadWrite
        | UserProcess.GuardReadWrite ->
            if cap.Core.Sealed then Err Sealed
            elif not cap.Rights.CanWrite then Err ReadOnly
            elif not cap.Rights.CanRead then Err Denied
            elif not cap.Core.AllowDualExec && cap.Core.Region.RxMapCount > 0 then Err Denied
            else Ok ()
        | UserProcess.ExecRead ->
            // Strict W^X across lifetime by default; AllowDualExec permits dual-VA JIT views.
            if not cap.Rights.CanRead then Err Denied
            elif not cap.Core.AllowDualExec && (not cap.Core.Sealed || hasWritableAlias cap.Core) then Err Denied
            else Ok ()

let checkMapPerm (cap: ShmCap) (offsetPages: int) (mapPages: int) (perm: PagePerm) : ShmResult<unit> =
    lockCore cap.Core
    let res = checkMapPermLocked cap offsetPages mapPages perm
    unlockCore cap.Core
    res

/// protectPages bounds a SharedAlias by its DefaultPerm but leaves a NoAccess
/// default unbounded. Pin the default to what `cap` allows, so a reservation can
/// neither escalate rights nor become RW after seal. Pages stay NoAccess.
let private boundReservation (cap: ShmCap) (r: Region) : unit =
    let core = cap.Core
    if core.Sealed then
        r.DefaultPerm <- UserProcess.ExecRead
    elif not cap.Rights.CanWrite then
        r.DefaultPerm <- if core.AllowDualExec then UserProcess.ExecRead else UserProcess.ReadOnly
    elif core.AllowDualExec then
        // JIT reservations may become RW or RX; seal is denied until unmapped.
        pruneReservations core
        core.Reservations.Add r
    else
        // Counted as an RW alias; unmap and reap decrement by DefaultPerm.
        r.DefaultPerm <- UserProcess.ReadWrite
        core.Region.RwMapCount <- core.Region.RwMapCount + 1

/// Map a subrange of this Shm/1 capability into ring-3 process `sb` at `userVa`,
/// enforcing ShmRights, sealed immutability, and strict W^X (umLoan refcounted pages).
let mapInto
    (cap: ShmCap)
    (sb: UserProc)
    (userVa: int64)
    (offsetPages: int)
    (mapPages: int)
    (perm: PagePerm)
    : ShmResult<int> =
    lockCore cap.Core
    let res =
        match checkMapPermLocked cap offsetPages mapPages perm with
        | Err e -> Err e
        | Ok () ->
            let mapRes =
                if cap.Core.AllowDualExec then
                    mapSharedRegionAllowDual sb cap.Core.Region userVa offsetPages mapPages perm
                else
                    mapSharedRegion sb cap.Core.Region userVa offsetPages mapPages perm
            match mapRes with
            | Result.Error e -> Err (mapUserProcessErr e)
            | Result.Ok regionIdx ->
                if perm = UserProcess.NoAccess then boundReservation cap sb.Regions.[regionIdx]
                Ok regionIdx
    unlockCore cap.Core
    res

/// Ring-0 raw page pointer access (requires live cap with CanRead).
#if HOST_TEST
let framePtr (cap: ShmCap) (pageIndex: int) : ShmResult<byte[]> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanRead then Err Denied
    elif pageIndex < 0 || pageIndex >= cap.Core.Pages then Err OutOfBounds
    else Ok cap.Core.Region.HostPages.[pageIndex]

let writableFramePtr (cap: ShmCap) (pageIndex: int) : ShmResult<byte[]> =
    lockCore cap.Core
    let res =
        if not (isLiveLocked cap) then Err Revoked
        elif cap.Core.Sealed then Err Sealed
        elif not cap.Rights.CanWrite then Err ReadOnly
        elif pageIndex < 0 || pageIndex >= cap.Core.Pages then Err OutOfBounds
        else Ok cap.Core.Region.HostPages.[pageIndex]
    unlockCore cap.Core
    res
#else
let framePtr (cap: ShmCap) (pageIndex: int) : ShmResult<KPtr> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanRead then Err Denied
    elif pageIndex < 0 || pageIndex >= cap.Core.Pages then Err OutOfBounds
    else
        let p = cap.Core.Region.Frames.[pageIndex]
        if p = kptrNull then Err BackendError else Ok p

/// Ring-0 writable raw page pointer access (enforces liveness, unsealed, CanWrite).
let writableFramePtr (cap: ShmCap) (pageIndex: int) : ShmResult<KPtr> =
    lockCore cap.Core
    let res =
        if not (isLiveLocked cap) then Err Revoked
        elif cap.Core.Sealed then Err Sealed
        elif not cap.Rights.CanWrite then Err ReadOnly
        elif pageIndex < 0 || pageIndex >= cap.Core.Pages then Err OutOfBounds
        else
            let p = cap.Core.Region.Frames.[pageIndex]
            if p = kptrNull then Err BackendError else Ok p
    unlockCore cap.Core
    res

/// Ring-0 direct KPtr -> Shm copy (enforces liveness, unsealed, CanWrite; zero byte[] staging).
let writeFromKPtr (cap: ShmCap) (offset: int64) (src: KPtr) (len: int) : ShmResult<unit> =
    lockCore cap.Core
    let res =
        if not (isLiveLocked cap) then Err Revoked
        elif cap.Core.Sealed then Err Sealed
        elif not cap.Rights.CanWrite then Err ReadOnly
        elif len < 0 || (len > 0 && kIsNull src) then Err InvalidArg
        elif offset < 0L || offset > cap.Core.SizeBytes || int64 len > cap.Core.SizeBytes - offset then Err OutOfBounds
        elif len = 0 then Ok ()
        else
            let mutable remBytes = len
            let mutable curOff = offset
            let mutable curSrc = 0
            while remBytes > 0 do
                let pageIdx = int (curOff / PageSize64)
                let inPage = int (curOff % PageSize64)
                let avail = PageSize - inPage
                let chunk = if remBytes < avail then remBytes else avail
                let pg = cap.Core.Region.Frames.[pageIdx]
                let dstPtr = kAdd pg (inPage * 1<bytes>)
                let srcPtr = kAdd src (curSrc * 1<bytes>)
                if paddrOfKva dstPtr <> paddrOfKva srcPtr then
                    kCopy dstPtr srcPtr (chunk * 1<bytes>)
                curOff <- curOff + int64 chunk
                curSrc <- curSrc + chunk
                remBytes <- remBytes - chunk
            Ok ()
    unlockCore cap.Core
    res
#endif

/// Ring-0 bounds-checked read from `[offset, offset + len)` into `dst[dstOff..]`.
let readBytes (cap: ShmCap) (offset: int64) (dst: byte[]) (dstOff: int) (len: int) : ShmResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanRead then Err Denied
    elif len < 0 || dstOff < 0 || dstOff > dst.Length - len then Err InvalidArg
    elif offset < 0L || offset > cap.Core.SizeBytes || int64 len > cap.Core.SizeBytes - offset then Err OutOfBounds
    elif len = 0 then Ok ()
    else
        let mutable remBytes = len
        let mutable curOff = offset
        let mutable curDst = dstOff
        while remBytes > 0 do
            let pageIdx = int (curOff / PageSize64)
            let inPage = int (curOff % PageSize64)
            let avail = PageSize - inPage
            let chunk = if remBytes < avail then remBytes else avail
#if HOST_TEST
            let pg = cap.Core.Region.HostPages.[pageIdx]
            let mutable i = 0
            while i < chunk do
                dst.[curDst + i] <- pg.[inPage + i]
                i <- i + 1
#else
            let pg = cap.Core.Region.Frames.[pageIdx]
            let mutable i = 0
            while i < chunk do
                dst.[curDst + i] <- byte (kRd8 pg ((inPage + i) * 1<bytes>))
                i <- i + 1
#endif
            curOff <- curOff + int64 chunk
            curDst <- curDst + chunk
            remBytes <- remBytes - chunk
        Ok ()

/// Ring-0 bounds-checked write from `src[srcOff..]` into `[offset, offset + len)`.
/// Rejects read-only and permanently sealed regions.
let writeBytes (cap: ShmCap) (offset: int64) (src: byte[]) (srcOff: int) (len: int) : ShmResult<unit> =
    lockCore cap.Core
    let res =
        if not (isLiveLocked cap) then Err Revoked
        elif cap.Core.Sealed then Err Sealed
        elif not cap.Rights.CanWrite then Err ReadOnly
        elif len < 0 || srcOff < 0 || srcOff > src.Length - len then Err InvalidArg
        elif offset < 0L || offset > cap.Core.SizeBytes || int64 len > cap.Core.SizeBytes - offset then Err OutOfBounds
        elif len = 0 then Ok ()
        else
            let mutable remBytes = len
            let mutable curOff = offset
            let mutable curSrc = srcOff
            while remBytes > 0 do
                let pageIdx = int (curOff / PageSize64)
                let inPage = int (curOff % PageSize64)
                let avail = PageSize - inPage
                let chunk = if remBytes < avail then remBytes else avail
#if HOST_TEST
                let pg = cap.Core.Region.HostPages.[pageIdx]
                let mutable i = 0
                while i < chunk do
                    pg.[inPage + i] <- src.[curSrc + i]
                    i <- i + 1
#else
                let pg = cap.Core.Region.Frames.[pageIdx]
                let mutable i = 0
                while i < chunk do
                    kWr8 pg ((inPage + i) * 1<bytes>) (int src.[curSrc + i])
                    i <- i + 1
#endif
                curOff <- curOff + int64 chunk
                curSrc <- curSrc + chunk
                remBytes <- remBytes - chunk
            Ok ()
    unlockCore cap.Core
    res

// ============================================================================
// Per-owner kernel handle table for ring-3 processes
// ============================================================================

type private HandleEntry = {
    mutable Cap: ShmCap option
    mutable OwnerId: int64
}

let private handleTable = ResizeArray<HandleEntry>()

let private findEntryLocked (handle: int64) : HandleEntry option =
    // Bound the full int64 before narrowing: high bits must not alias an entry.
    if handle <= 0L || handle > int64 handleTable.Count then None
    else Some handleTable.[int (handle - 1L)]

/// Register `cap` under `ownerId` and return a fresh positive per-owner handle.
/// Takes ownership of the caller's `cap` reference.
let registerHandle (ownerId: int64) (cap: ShmCap) : int64 =
    lockTable ()
    handleTable.Add { Cap = Some cap; OwnerId = ownerId }
    let h = int64 handleTable.Count
    unlockTable ()
    h

/// Look up a handle strictly scoped to `ownerId`.
let lookupHandle (ownerId: int64) (handle: int64) : ShmCap option =
    lockTable ()
    let res =
        match findEntryLocked handle with
        | Some e when e.OwnerId = ownerId -> e.Cap
        | _ -> None
    unlockTable ()
    res

/// Close and release a handle owned by `ownerId`. Returns false if missing or wrong owner.
let closeHandle (ownerId: int64) (handle: int64) : bool =
    lockTable ()
    let capToRelease =
        match findEntryLocked handle with
        | Some e when e.OwnerId = ownerId ->
            match e.Cap with
            | Some cap ->
                e.Cap <- None
                Some cap
            | None -> None
        | _ -> None
    unlockTable ()
    match capToRelease with
    | Some cap ->
        release cap
        true
    | None -> false

/// Atomically transfer ownership of `handle` from `fromOwner` to `toOwner`,
/// invalidating the source handle and returning a fresh handle owned by `toOwner`.
/// Reference count stays unchanged (zero leak, zero double-free).
let transferHandle (fromOwner: int64) (handle: int64) (toOwner: int64) : ShmResult<int64> =
    lockTable ()
    let res =
        match findEntryLocked handle with
        | Some e when e.OwnerId = fromOwner ->
            match e.Cap with
            | None -> Err NotFound
            | Some cap ->
                if not (isLive cap) then
                    Err Revoked
                else
                    e.Cap <- None
                    handleTable.Add { Cap = Some cap; OwnerId = toOwner }
                    Ok (int64 handleTable.Count)
        | _ -> Err NotFound
    unlockTable ()
    res

/// Close and release all Shm/1 handles belonging to `ownerId` (process teardown).
let closeAllForOwner (ownerId: int64) : unit =
    let toRelease = ResizeArray<ShmCap>()
    lockTable ()
    let mutable i = 0
    while i < handleTable.Count do
        let e = handleTable.[i]
        if e.OwnerId = ownerId then
            match e.Cap with
            | Some cap ->
                e.Cap <- None
                toRelease.Add cap
            | None -> ()
        i <- i + 1
    unlockTable ()
    for j = 0 to toRelease.Count - 1 do
        release toRelease.[j]

// ============================================================================
// CapRpc "Shm/1" service
//   2 "size"         (Empty -> Word)   : region size in bytes
//   3 "rights"       (Empty -> Word)   : effective rights + StatusSealed bit
//   4 "seal"         (Empty -> Bool)   : permanently seal region immutable
//   5 "attenuate_ro" (Empty -> Object) : derive a read-only "Shm/1" cap
// ============================================================================

/// Pure RVal dispatch helper usable in both kernel and HOST_TEST builds.
let dispatchRVal (cap: ShmCap) (methodName: string) (arg: CapRpc.RVal) : CapRpc.RVal * ShmCap option =
    match methodName, arg with
    | "size", CapRpc.REmpty ->
        if not (isLive cap) then (CapRpc.RError rpcDenied, None)
        else (CapRpc.RWord (sizeBytes cap), None)
    | "rights", CapRpc.REmpty ->
        if not (isLive cap) then (CapRpc.RError rpcDenied, None)
        else (CapRpc.RWord (int64 (effectiveRightsMask cap)), None)
    | "seal", CapRpc.REmpty ->
        match seal cap with
        | Ok () -> (CapRpc.RBool true, None)
        | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "attenuate_ro", CapRpc.REmpty ->
        match attenuateReadOnly cap with
        | Ok ro -> (CapRpc.REmpty, Some ro)
        | Err e -> (CapRpc.RError (mapErrToCapRpc e), None)
    | "size", _ | "rights", _ | "seal", _ | "attenuate_ro", _ ->
        (CapRpc.RError rpcBadType, None)
    | _ ->
        (CapRpc.RError rpcUnknown, None)

#if !HOST_TEST
let rec capRpcService (cap: ShmCap) : CapRpc.Value =
    CapRpc.serviceWithDrop "Shm/1" (fun () -> release cap) [|
        CapRpc.methodOf 2 "size" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            if not (isLive cap) then CapRpc.Error CapRpc.denied
            else CapRpc.Word (sizeBytes cap))
        CapRpc.methodOf 3 "rights" CapRpc.emptyKind CapRpc.wordKind (fun _ ->
            if not (isLive cap) then CapRpc.Error CapRpc.denied
            else CapRpc.Word (int64 (effectiveRightsMask cap)))
        CapRpc.methodOf 4 "seal" CapRpc.emptyKind CapRpc.boolKind (fun _ ->
            match seal cap with
            | Ok () -> CapRpc.Bool true
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
        CapRpc.methodOf 5 "attenuate_ro" CapRpc.emptyKind CapRpc.objectKind (fun _ ->
            match attenuateReadOnly cap with
            | Ok ro -> capRpcService ro
            | Err e -> CapRpc.Error (mapErrToCapRpc e))
    |]
#endif
