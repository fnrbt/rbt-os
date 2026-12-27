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
    mutable Sealed: bool
    mutable Revoked: bool
    mutable RefCount: int
}

type ShmCap = {
    Core: ShmCore
    Rights: ShmRights
    mutable Closed: bool
}

let mutable private nextShmId = 1L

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

let private coreDecRef (core: ShmCore) : unit =
    if core.RefCount > 0 then
        core.RefCount <- core.RefCount - 1
    if core.RefCount = 0 then
        releaseSharedRegion core.Region

/// Return true if `cap` is unclosed, unrevoked, and its backing region is live.
let isLive (cap: ShmCap) : bool =
    not cap.Closed && not cap.Core.Revoked && cap.Core.Region.HandleLive && not cap.Core.Region.Freed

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
            let id = nextShmId
            nextShmId <- nextShmId + 1L
            let core = {
                Id = id
                Region = sr
                Pages = pages
                SizeBytes = int64 pages * PageSize64
                AllowDualExec = allowDualExec
                Sealed = false
                Revoked = false
                RefCount = 1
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
    if not cap.Closed then
        cap.Closed <- true
        coreDecRef cap.Core

/// Clone a live capability reference with the same rights (increments RefCount).
let clone (cap: ShmCap) : ShmResult<ShmCap> =
    if not (isLive cap) then
        Err Revoked
    else
        cap.Core.RefCount <- cap.Core.RefCount + 1
        Ok {
            Core = cap.Core
            Rights = cap.Rights
            Closed = false
        }

/// Derive a capability with attenuated rights (cannot escalate any bit).
let attenuate (cap: ShmCap) (requested: ShmRights) : ShmResult<ShmCap> =
    if not (isLive cap) then
        Err Revoked
    else
        let eff = {
            CanRead = cap.Rights.CanRead && requested.CanRead
            CanWrite = cap.Rights.CanWrite && requested.CanWrite && not cap.Core.Sealed
            CanSeal = cap.Rights.CanSeal && requested.CanSeal
        }
        cap.Core.RefCount <- cap.Core.RefCount + 1
        Ok {
            Core = cap.Core
            Rights = eff
            Closed = false
        }

/// Derive a permanently read-only view (drops Write and Seal rights).
let attenuateReadOnly (cap: ShmCap) : ShmResult<ShmCap> =
    attenuate cap readOnlyRights

/// Permanently seal the backing region immutable.
/// Once sealed, writes and RW mappings are rejected across ALL handles to this region.
/// Idempotent when already sealed.
let seal (cap: ShmCap) : ShmResult<unit> =
    if not (isLive cap) then
        Err Revoked
    elif not cap.Rights.CanSeal then
        Err Denied
    elif cap.Core.Sealed then
        Ok ()
    elif not cap.Core.AllowDualExec && cap.Core.Region.RwMapCount > 0 then
        Err Denied
    else
        cap.Core.Sealed <- true
        Ok ()

/// Return the number of active ReadWrite mappings referencing this region.
let activeRwMapCount (cap: ShmCap) : int =
    cap.Core.Region.RwMapCount

/// Return true if the backing region has been permanently sealed.
let isSealed (cap: ShmCap) : bool =
    cap.Core.Sealed

/// Immediately revoke the backing region across all handles.
/// Releases the underlying SharedRegion handle; existing ring-3 mappings stay
/// safe until unmapped or reaped, while new maps and ring-0 I/O are rejected.
let revoke (cap: ShmCap) : unit =
    if not cap.Core.Revoked then
        cap.Core.Revoked <- true
        releaseSharedRegion cap.Core.Region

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

let refCount (cap: ShmCap) : int =
    cap.Core.RefCount

/// Validate that mapping `[offsetPages, offsetPages + mapPages)` with `perm`
/// satisfies capability liveness, rights, sealed state, and strict W^X.
let checkMapPerm (cap: ShmCap) (offsetPages: int) (mapPages: int) (perm: PagePerm) : ShmResult<unit> =
    if not (isLive cap) then
        Err Revoked
    elif mapPages <= 0 || offsetPages < 0 || offsetPages > cap.Core.Pages - mapPages then
        Err OutOfBounds
    else
        match perm with
        | UserProcess.NoAccess -> Ok ()
        | UserProcess.ReadOnly ->
            if cap.Rights.CanRead then Ok () else Err Denied
        | UserProcess.ReadWrite ->
            if cap.Core.Sealed then Err Sealed
            elif not cap.Rights.CanWrite then Err ReadOnly
            elif not cap.Rights.CanRead then Err Denied
            else Ok ()
        | UserProcess.ExecRead ->
            // Strict W^X across lifetime by default; AllowDualExec permits dual-VA JIT views.
            if not cap.Rights.CanRead then Err Denied
            elif not cap.Core.AllowDualExec && (not cap.Core.Sealed || cap.Core.Region.RwMapCount > 0) then Err Denied
            else Ok ()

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
    match checkMapPerm cap offsetPages mapPages perm with
    | Err e -> Err e
    | Ok () ->
        match mapSharedRegion sb cap.Core.Region userVa offsetPages mapPages perm with
        | Result.Error e -> Err (mapUserProcessErr e)
        | Result.Ok regionIdx -> Ok regionIdx

/// Ring-0 raw page pointer access (requires live cap with CanRead).
#if HOST_TEST
let framePtr (cap: ShmCap) (pageIndex: int) : ShmResult<byte[]> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanRead then Err Denied
    elif pageIndex < 0 || pageIndex >= cap.Core.Pages then Err OutOfBounds
    else Ok cap.Core.Region.HostPages.[pageIndex]
#else
let framePtr (cap: ShmCap) (pageIndex: int) : ShmResult<KPtr> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.CanRead then Err Denied
    elif pageIndex < 0 || pageIndex >= cap.Core.Pages then Err OutOfBounds
    else
        let p = cap.Core.Region.Frames.[pageIndex]
        if p = kptrNull then Err BackendError else Ok p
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
    if not (isLive cap) then Err Revoked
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

// ============================================================================
// Per-owner kernel handle table for ring-3 processes
// ============================================================================

type private HandleEntry = {
    mutable Cap: ShmCap option
    mutable OwnerId: int64
}

let private handleTable = ResizeArray<HandleEntry>()

let private findEntry (handle: int64) : HandleEntry option =
    let idx = int (handle - 1L)
    if handle <= 0L || idx < 0 || idx >= handleTable.Count then None
    else Some handleTable.[idx]

/// Register `cap` under `ownerId` and return a fresh positive per-owner handle.
/// Takes ownership of the caller's `cap` reference.
/// Derive the handle directly from `handleTable.Count` so each spawned process's
/// isolated heap copy stays in sync with its own entry indices.
let registerHandle (ownerId: int64) (cap: ShmCap) : int64 =
    handleTable.Add { Cap = Some cap; OwnerId = ownerId }
    int64 handleTable.Count

/// Look up a handle strictly scoped to `ownerId`.
let lookupHandle (ownerId: int64) (handle: int64) : ShmCap option =
    match findEntry handle with
    | Some e when e.OwnerId = ownerId -> e.Cap
    | _ -> None

/// Close and release a handle owned by `ownerId`. Returns false if missing or wrong owner.
let closeHandle (ownerId: int64) (handle: int64) : bool =
    match findEntry handle with
    | Some e when e.OwnerId = ownerId ->
        match e.Cap with
        | Some cap ->
            e.Cap <- None
            release cap
            true
        | None -> false
    | _ -> false

/// Atomically transfer ownership of `handle` from `fromOwner` to `toOwner`,
/// invalidating the source handle and returning a fresh handle owned by `toOwner`.
/// Reference count stays unchanged (zero leak, zero double-free).
let transferHandle (fromOwner: int64) (handle: int64) (toOwner: int64) : ShmResult<int64> =
    match findEntry handle with
    | Some e when e.OwnerId = fromOwner ->
        match e.Cap with
        | None -> Err NotFound
        | Some cap ->
            if not (isLive cap) then
                Err Revoked
            else
                e.Cap <- None
                let newH = registerHandle toOwner cap
                Ok newH
    | _ -> Err NotFound

/// Close and release all Shm/1 handles belonging to `ownerId` (process teardown).
let closeAllForOwner (ownerId: int64) : unit =
    let mutable i = 0
    while i < handleTable.Count do
        let e = handleTable.[i]
        if e.OwnerId = ownerId then
            match e.Cap with
            | Some cap ->
                e.Cap <- None
                release cap
            | None -> ()
        i <- i + 1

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
    CapRpc.service "Shm/1" [|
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
