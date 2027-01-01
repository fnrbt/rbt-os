module MemRegionCap

// ============================================================================
// OS-Wide Unified Memory Region & Hierarchical Budget Capabilities (os/mem_region_cap.fs).
//
// Non-special memory authority shared identically across:
//   - Native applications & caches
//   - GPU buffers & scanout imports
//   - Ring-3 address spaces
//   - Hypervisor VMMs, SHM BAR windows, virtio-balloon, and virtio-mem
//
// Architectural invariants (os/ARCHITECTURE.md):
//   - ZERO ambient authority and ZERO global mutable state.
//   - All bulk memory stays strictly off-heap (cleaner-backed BufRef, FrozenBuf,
//     or explicitly accounted physical frames in kernel; page arrays in HOST_TEST).
//   - Strictly monotonic attenuation on BOTH MemRegionCap and MemBudgetCap:
//       * slice (offset, len)         -> narrower bounded sub-region
//       * attenuateRights (subset)    -> strictly non-escalating rights
//       * deriveRevocable ()          -> child generation-tagged capability
//         that can be revoked independently without disturbing parent or siblings
//       * attenuateBudget (subLimit)  -> child budget tree whose allocations
//         charge both child and ancestors, rejecting non-monotonic ceilings
//   - Generic MemoryPressure notification port propagated down the budget tree
//     so caches, apps, virtio-balloon, and virtio-mem share one pressure protocol.
//   - Deterministic, idempotent release with zero ref/quota leaks on revocation.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Page
#endif

[<Literal>]
let PageSize = 4096

[<Literal>]
let PageSize64 = 4096L

[<Literal>]
let HugePageSize = 2097152

[<Literal>]
let HugePageSize64 = 2097152L

[<Literal>]
let RightRead = 1

[<Literal>]
let RightWrite = 2

[<Literal>]
let RightMapGuest = 4

[<Literal>]
let RightGpuImport = 8

[<Literal>]
let RightRevocable = 16

[<Literal>]
let RightMaskAll = 31

type MemRights = {
    Read: bool
    Write: bool
    MapGuest: bool
    GpuImport: bool
    Revocable: bool
}

let rightsNone : MemRights =
    { Read = false; Write = false; MapGuest = false; GpuImport = false; Revocable = false }

let rightsAll : MemRights =
    { Read = true; Write = true; MapGuest = true; GpuImport = true; Revocable = true }

let rightsReadOnly : MemRights =
    { Read = true; Write = false; MapGuest = false; GpuImport = false; Revocable = false }

let rightsReadWrite : MemRights =
    { Read = true; Write = true; MapGuest = false; GpuImport = false; Revocable = true }

let rightsGuestMapRw : MemRights =
    { Read = true; Write = true; MapGuest = true; GpuImport = false; Revocable = true }

let rightsGuestMapRo : MemRights =
    { Read = true; Write = false; MapGuest = true; GpuImport = false; Revocable = true }

let rightsGpuImportRw : MemRights =
    { Read = true; Write = true; MapGuest = true; GpuImport = true; Revocable = true }

let rightsToMask (r: MemRights) : int =
    let mutable m = 0
    if r.Read then m <- m ||| RightRead
    if r.Write then m <- m ||| RightWrite
    if r.MapGuest then m <- m ||| RightMapGuest
    if r.GpuImport then m <- m ||| RightGpuImport
    if r.Revocable then m <- m ||| RightRevocable
    m

let rightsSubsetOf (requested: MemRights) (held: MemRights) : bool =
    (not requested.Read || held.Read) &&
    (not requested.Write || held.Write) &&
    (not requested.MapGuest || held.MapGuest) &&
    (not requested.GpuImport || held.GpuImport) &&
    (not requested.Revocable || held.Revocable)

let rightsIntersect (a: MemRights) (b: MemRights) : MemRights =
    { Read = a.Read && b.Read
      Write = a.Write && b.Write
      MapGuest = a.MapGuest && b.MapGuest
      GpuImport = a.GpuImport && b.GpuImport
      Revocable = a.Revocable && b.Revocable }

type MemError =
    | Revoked
    | Denied
    | OutOfBounds
    | QuotaExceeded
    | NonMonotonicAttenuation
    | InvalidArg
    | BackingUnavailable

type MemResult<'T> =
    | Ok of 'T
    | Err of MemError

let rightsOfMask (mask: int) : MemResult<MemRights> =
    if (mask &&& ~~~RightMaskAll) <> 0 then Err InvalidArg
    else
        Ok {
            Read = (mask &&& RightRead) <> 0
            Write = (mask &&& RightWrite) <> 0
            MapGuest = (mask &&& RightMapGuest) <> 0
            GpuImport = (mask &&& RightGpuImport) <> 0
            Revocable = (mask &&& RightRevocable) <> 0
        }

// ============================================================================
// Hierarchical generation-tagged revocation tree
// ============================================================================

type RevocationNode = {
    Generation: int64
    Parent: RevocationNode option
    mutable Revoked: bool
    Children: ResizeArray<RevocationNode>
    OnRevoke: ResizeArray<unit -> unit>
    NextGenRef: int64 array // 1-element shared monotonic counter per authority tree
}

let createRootRevocation () : RevocationNode =
    { Generation = 1L
      Parent = None
      Revoked = false
      Children = ResizeArray<RevocationNode>()
      OnRevoke = ResizeArray<unit -> unit>()
      NextGenRef = [| 2L |] }

let rec isNodeLive (node: RevocationNode) : bool =
    if node.Revoked then false
    else
        match node.Parent with
        | None -> true
        | Some p -> isNodeLive p

let deriveRevocationChild (parent: RevocationNode) : MemResult<RevocationNode> =
    if not (isNodeLive parent) then Err Revoked
    else
        let gen = parent.NextGenRef.[0]
        parent.NextGenRef.[0] <- gen + 1L
        let child = {
            Generation = gen
            Parent = Some parent
            Revoked = false
            Children = ResizeArray<RevocationNode>()
            OnRevoke = ResizeArray<unit -> unit>()
            NextGenRef = parent.NextGenRef
        }
        parent.Children.Add child
        Ok child

let registerRevocationHook (node: RevocationNode) (hook: unit -> unit) : MemResult<unit> =
    if not (isNodeLive node) then Err Revoked
    else
        node.OnRevoke.Add hook
        Ok ()

let rec revokeNode (node: RevocationNode) : unit =
    if not node.Revoked then
        node.Revoked <- true
        // Revoke children first so leaf mappings/resources tear down cleanly.
        let mutable i = node.Children.Count - 1
        while i >= 0 do
            revokeNode node.Children.[i]
            i <- i - 1
        node.Children.Clear ()
        // Fire hooks on this node deterministically.
        let mutable j = 0
        while j < node.OnRevoke.Count do
            node.OnRevoke.[j] ()
            j <- j + 1
        node.OnRevoke.Clear ()

/// Control token allowing an issuer to revoke a derived child even if the child
/// itself was attenuated to Revocable = false.
type RevokeToken = {
    Node: RevocationNode
}

let revokeWithToken (token: RevokeToken) : unit =
    revokeNode token.Node

let isTokenLive (token: RevokeToken) : bool =
    isNodeLive token.Node

// ============================================================================
// Generic MemoryPressure notification port (OS-wide)
// ============================================================================

type PressureLevel =
    | Normal
    | Moderate
    | Critical
    | ReclaimTarget of int64
    | Relieved
    | SoftShrink
    | UrgentShrink

type MemoryPressureEvent = {
    BudgetId: int64
    Level: PressureLevel
    CurrentBytes: int64
    MaxBytes: int64
    RequestedReclaimBytes: int64
}

type PressureSubscription = {
    Id: int64
    mutable Active: bool
    Notify: MemoryPressureEvent -> unit
}

// ============================================================================
// Off-heap / page-backed storage representation
// ============================================================================

type MemBacking =
    | ByteBacking of byte[] * int64 * (unit -> unit)
    | PageArrayBacking of byte[][] * int64 * (unit -> unit)
#if !HOST_TEST
    | HostBufBacking of BufRef * int64
    | HostFrozenBacking of FrozenBuf * int64
    | HostPhysBacking of PAddr[] * int64 * (PAddr[] -> unit)
#endif

let backingLength (backing: MemBacking) : int64 =
    match backing with
    | ByteBacking (_, len, _) -> len
    | PageArrayBacking (_, len, _) -> len
#if !HOST_TEST
    | HostBufBacking (_, len) -> len
    | HostFrozenBacking (_, len) -> len
    | HostPhysBacking (_, len, _) -> len
#endif

let private releaseBacking (backing: MemBacking) : unit =
    match backing with
    | ByteBacking (_, _, onRelease) -> onRelease ()
    | PageArrayBacking (_, _, onRelease) -> onRelease ()
#if !HOST_TEST
    | HostBufBacking (bufRef, _) ->
        // Cleaner-backed BufRef automatically releases on GC/exit; explicit
        // release is safe because bufRef.BufH is only held by this core.
        ignore bufRef
    | HostFrozenBacking (frozen, _) ->
        bufFrozenRelease frozen
    | HostPhysBacking (pages, _, onRelease) ->
        onRelease pages
#endif

// ============================================================================
// Hierarchical MemBudgetCap & MemRegionCap types
// ============================================================================

type MemBudgetCap = {
    Id: int64
    MinBytes: int64
    MaxBytes: int64
    Parent: MemBudgetCap option
    RevNode: RevocationNode
    mutable CurrentBytes: int64
    mutable PeakBytes: int64
    Children: ResizeArray<MemBudgetCap>
    Subscribers: ResizeArray<PressureSubscription>
    AllocBacking: int64 -> MemRights -> MemResult<MemBacking>
    NextIdRef: int64 array
}

and MemRegionCore = {
    Id: int64
    Backing: MemBacking
    TotalBytes: int64
    OwnerBudget: MemBudgetCap option
    mutable ActiveRefs: int
    mutable QuotaReturned: bool
    mutable BackingReleased: bool
}

and MemRegionCap = {
    Core: MemRegionCore
    Offset: int64
    Length: int64
    Rights: MemRights
    RevNode: RevocationNode
    mutable Closed: bool
}

// ============================================================================
// Budget tree accounting & pressure propagation
// ============================================================================

let isBudgetLive (budget: MemBudgetCap) : bool =
    isNodeLive budget.RevNode

let budgetRemaining (budget: MemBudgetCap) : int64 =
    let rem = budget.MaxBytes - budget.CurrentBytes
    if rem < 0L then 0L else rem

let rec private checkBudgetChain (budget: MemBudgetCap) (bytes: int64) : MemResult<unit> =
    if not (isBudgetLive budget) then Err Revoked
    elif bytes > budget.MaxBytes - budget.CurrentBytes then Err QuotaExceeded
    else
        match budget.Parent with
        | None -> Ok ()
        | Some p -> checkBudgetChain p bytes

let rec private chargeBudgetChain (budget: MemBudgetCap) (bytes: int64) : unit =
    budget.CurrentBytes <- budget.CurrentBytes + bytes
    if budget.CurrentBytes > budget.PeakBytes then
        budget.PeakBytes <- budget.CurrentBytes
    match budget.Parent with
    | None -> ()
    | Some p -> chargeBudgetChain p bytes

let rec private creditBudgetChain (budget: MemBudgetCap) (bytes: int64) : unit =
    let next = budget.CurrentBytes - bytes
    budget.CurrentBytes <- if next < 0L then 0L else next
    match budget.Parent with
    | None -> ()
    | Some p -> creditBudgetChain p bytes

let rec private isBudgetAncestor (ancestor: MemBudgetCap) (candidate: MemBudgetCap) : bool =
    if ancestor.Id = candidate.Id then true
    else
        match candidate.Parent with
        | None -> false
        | Some p -> isBudgetAncestor ancestor p

let private nextBudgetId (budget: MemBudgetCap) : int64 =
    let id = budget.NextIdRef.[0]
    budget.NextIdRef.[0] <- id + 1L
    id

/// Charge `bytes` against `budget` and all ancestor budgets, strictly enforcing
/// `MaxBytes` at every level in the hierarchy.
let chargeBudget (budget: MemBudgetCap) (bytes: int64) : MemResult<unit> =
    if bytes < 0L then Err InvalidArg
    elif bytes = 0L then
        if isBudgetLive budget then Ok () else Err Revoked
    else
        match checkBudgetChain budget bytes with
        | Err e -> Err e
        | Ok () ->
            chargeBudgetChain budget bytes
            Ok ()

/// Credit `bytes` back to `budget` and all ancestor budgets (clamped at 0).
let creditBudget (budget: MemBudgetCap) (bytes: int64) : MemResult<unit> =
    if bytes < 0L then Err InvalidArg
    elif not (isBudgetLive budget) then Err Revoked
    else
        if bytes > 0L then creditBudgetChain budget bytes
        Ok ()

/// Emit a generic MemoryPressure notification to this budget's subscribers and
/// recursively to all live child budgets in the hierarchy.
let rec notifyPressure (budget: MemBudgetCap) (level: PressureLevel) : unit =
    if isBudgetLive budget then
        let reclaim =
            match level with
            | ReclaimTarget n -> if n > 0L then n else 0L
            | Critical | UrgentShrink ->
                let over = budget.CurrentBytes - budget.MinBytes
                if over > 0L then over else 0L
            | Moderate | SoftShrink ->
                let over = budget.CurrentBytes - budget.MinBytes
                if over > 0L then over / 2L else 0L
            | Normal | Relieved -> 0L
        let ev : MemoryPressureEvent = {
            BudgetId = budget.Id
            Level = level
            CurrentBytes = budget.CurrentBytes
            MaxBytes = budget.MaxBytes
            RequestedReclaimBytes = reclaim
        }
        let mutable i = 0
        while i < budget.Subscribers.Count do
            let sub = budget.Subscribers.[i]
            if sub.Active then sub.Notify ev
            i <- i + 1
        let mutable c = 0
        while c < budget.Children.Count do
            let child = budget.Children.[c]
            if isBudgetLive child then notifyPressure child level
            c <- c + 1

let subscribePressure (budget: MemBudgetCap) (handler: MemoryPressureEvent -> unit) : MemResult<PressureSubscription> =
    if not (isBudgetLive budget) then Err Revoked
    else
        let sub : PressureSubscription = {
            Id = nextBudgetId budget
            Active = true
            Notify = handler
        }
        budget.Subscribers.Add sub
        Ok sub

let unsubscribePressure (sub: PressureSubscription) : unit =
    sub.Active <- false

/// Create a root MemBudgetCap with an explicit backing allocator.
let createBudget (minBytes: int64) (maxBytes: int64) (allocBacking: int64 -> MemRights -> MemResult<MemBacking>) : MemResult<MemBudgetCap> =
    if minBytes < 0L || maxBytes < minBytes then Err InvalidArg
    else
        Ok {
            Id = 1L
            MinBytes = minBytes
            MaxBytes = maxBytes
            Parent = None
            RevNode = createRootRevocation ()
            CurrentBytes = 0L
            PeakBytes = 0L
            Children = ResizeArray<MemBudgetCap>()
            Subscribers = ResizeArray<PressureSubscription>()
            AllocBacking = allocBacking
            NextIdRef = [| 2L |]
        }

/// Create an in-memory page-backed budget (usable in HOST_TEST and pure tests).
let createPageArrayBudget (minBytes: int64) (maxBytes: int64) (onAlloc: unit -> unit) (onFree: unit -> unit) : MemResult<MemBudgetCap> =
    let alloc (bytes: int64) (_rights: MemRights) : MemResult<MemBacking> =
        if bytes <= 0L || bytes > 268435456L then Err InvalidArg
        else
            let pageCount = int ((bytes + PageSize64 - 1L) / PageSize64)
            let pages = Array.init pageCount (fun _ -> Array.zeroCreate<byte> PageSize)
            onAlloc ()
            Ok (PageArrayBacking (pages, bytes, onFree))
    createBudget minBytes maxBytes alloc

#if !HOST_TEST
/// Create a kernel physical-page budget backed by 4 KiB kernel pages (off-heap).
let createKernelPhysBudget (minBytes: int64) (maxBytes: int64) : MemResult<MemBudgetCap> =
    let alloc (bytes: int64) (_rights: MemRights) : MemResult<MemBacking> =
        if bytes <= 0L || (bytes &&& (PageSize64 - 1L)) <> 0L then Err InvalidArg
        else
            let count = int (bytes / PageSize64)
            let pages = Array.zeroCreate<PAddr> count
            let mutable i = 0
            let mutable ok = true
            while i < count && ok do
                let p = pageAllocK ()
                if kIsNull p then ok <- false
                else
                    kZero p pageBytes
                    pages.[i] <- paddrOfKva p
                    i <- i + 1
            if not ok then
                let mutable j = 0
                while j < i do
                    pageFreeK (kvaOfPaddr pages.[j])
                    j <- j + 1
                Err BackingUnavailable
            else
                let freePages (ps: PAddr[]) =
                    let mutable k = 0
                    while k < ps.Length do
                        if int64 ps.[k] <> 0L then
                            pageFreeK (kvaOfPaddr ps.[k])
                            ps.[k] <- paddrOf 0L
                        k <- k + 1
                Ok (HostPhysBacking (pages, bytes, freePages))
    createBudget minBytes maxBytes alloc

/// Create a kernel cleaner-backed BufRef budget for general OS allocations.
let createKernelBufBudget (minBytes: int64) (maxBytes: int64) : MemResult<MemBudgetCap> =
    let alloc (bytes: int64) (_rights: MemRights) : MemResult<MemBacking> =
        if bytes <= 0L || bytes > int64 bufMaxBytes then Err InvalidArg
        else
            let h = bufAlloc (int bytes)
            if h = 0 then Err BackingUnavailable
            else
                let bufRef = bufHold h
                Ok (HostBufBacking (bufRef, bytes))
    createBudget minBytes maxBytes alloc
#endif

/// Strictly monotonic narrowing of a MemBudgetCap into a child budget.
/// Rejects subMax > parent.MaxBytes, subMin < 0, subMax < subMin, or revoked parent.
/// Allocations against the child charge both the child and all ancestors up to root.
let attenuateBudget (parent: MemBudgetCap) (subMin: int64) (subMax: int64) : MemResult<MemBudgetCap> =
    if not (isBudgetLive parent) then Err Revoked
    elif subMin < 0L || subMax < subMin || subMax > parent.MaxBytes then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild parent.RevNode with
        | Err e -> Err e
        | Ok childRev ->
            let child : MemBudgetCap = {
                Id = nextBudgetId parent
                MinBytes = subMin
                MaxBytes = subMax
                Parent = Some parent
                RevNode = childRev
                CurrentBytes = 0L
                PeakBytes = 0L
                Children = ResizeArray<MemBudgetCap>()
                Subscribers = ResizeArray<PressureSubscription>()
                AllocBacking = parent.AllocBacking
                NextIdRef = parent.NextIdRef
            }
            parent.Children.Add child
            Ok child

/// Convenience overload preserving zero floor.
let attenuate (parent: MemBudgetCap) (subMax: int64) : MemResult<MemBudgetCap> =
    attenuateBudget parent 0L subMax

let revokeBudget (budget: MemBudgetCap) : unit =
    revokeNode budget.RevNode

// ============================================================================
// MemRegionCap lifecycle, monotonic attenuation, and data access
// ============================================================================

let isLive (cap: MemRegionCap) : bool =
    not cap.Closed && not cap.Core.BackingReleased && isNodeLive cap.RevNode

let generation (cap: MemRegionCap) : int64 =
    cap.RevNode.Generation

let regionLength (cap: MemRegionCap) : int64 =
    cap.Length

let regionOffset (cap: MemRegionCap) : int64 =
    cap.Offset

let regionRights (cap: MemRegionCap) : MemRights =
    cap.Rights

let activeRefCount (cap: MemRegionCap) : int =
    cap.Core.ActiveRefs

let private finalizeCoreIfUnused (core: MemRegionCore) : unit =
    if core.ActiveRefs <= 0 then
        if not core.BackingReleased then
            core.BackingReleased <- true
            releaseBacking core.Backing
        if not core.QuotaReturned then
            core.QuotaReturned <- true
            match core.OwnerBudget with
            | Some b -> creditBudgetChain b core.TotalBytes
            | None -> ()

/// Wrap an explicit backing into a standalone MemRegionCap (unbudgeted root).
let wrapBacking (id: int64) (backing: MemBacking) (rights: MemRights) : MemResult<MemRegionCap> =
    let len = backingLength backing
    if len <= 0L then Err InvalidArg
    else
        let core : MemRegionCore = {
            Id = id
            Backing = backing
            TotalBytes = len
            OwnerBudget = None
            ActiveRefs = 1
            QuotaReturned = false
            BackingReleased = false
        }
        Ok {
            Core = core
            Offset = 0L
            Length = len
            Rights = rights
            RevNode = createRootRevocation ()
            Closed = false
        }

#if !HOST_TEST
/// Wrap a kernel FrozenBuf as an immutable (read-only, non-writable) MemRegionCap.
let wrapFrozenBuf (id: int64) (frozen: FrozenBuf) (mapGuest: bool) : MemResult<MemRegionCap> =
    let len = int64 (bufFrozenLength frozen)
    if len <= 0L then Err InvalidArg
    else
        let rights = { Read = true; Write = false; MapGuest = mapGuest; GpuImport = false; Revocable = true }
        wrapBacking id (HostFrozenBacking (frozen, len)) rights

/// Wrap a cleaner-backed BufRef as an off-heap MemRegionCap.
let wrapBufRef (id: int64) (bufRef: BufRef) (rights: MemRights) : MemResult<MemRegionCap> =
    let len = int64 (bufCap bufRef.BufH)
    if len <= 0L then Err InvalidArg
    else wrapBacking id (HostBufBacking (bufRef, len)) rights
#endif

/// Allocate a quota-accounted MemRegionCap from a MemBudgetCap tree.
/// Charges the budget and every ancestor; if quota is exceeded, notifies
/// pressure subscribers with ReclaimTarget first and retries once.
let allocRegion (budget: MemBudgetCap) (bytes: int64) (rights: MemRights) : MemResult<MemRegionCap> =
    if bytes <= 0L then Err InvalidArg
    elif not (isBudgetLive budget) then Err Revoked
    else
        let admitted =
            match checkBudgetChain budget bytes with
            | Ok () -> Ok ()
            | Err QuotaExceeded ->
                notifyPressure budget (ReclaimTarget bytes)
                checkBudgetChain budget bytes
            | Err e -> Err e
        match admitted with
        | Err e -> Err e
        | Ok () ->
            match budget.AllocBacking bytes rights with
            | Err e -> Err e
            | Ok backing ->
                match deriveRevocationChild budget.RevNode with
                | Err e ->
                    releaseBacking backing
                    Err e
                | Ok revNode ->
                    chargeBudgetChain budget bytes
                    let core : MemRegionCore = {
                        Id = nextBudgetId budget
                        Backing = backing
                        TotalBytes = bytes
                        OwnerBudget = Some budget
                        ActiveRefs = 1
                        QuotaReturned = false
                        BackingReleased = false
                    }
                    Ok {
                        Core = core
                        Offset = 0L
                        Length = bytes
                        Rights = rights
                        RevNode = revNode
                        Closed = false
                    }

/// Release one capability reference deterministically and idempotently.
/// When the last reference drops, backing is freed and quota returns to the budget tree.
let release (cap: MemRegionCap) : unit =
    if not cap.Closed then
        cap.Closed <- true
        if cap.Core.ActiveRefs > 0 then
            cap.Core.ActiveRefs <- cap.Core.ActiveRefs - 1
        finalizeCoreIfUnused cap.Core

/// Return a region to its budget (or an ancestor budget): revokes this cap's
/// revocation subtree, releases this handle, and if no references remain returns
/// the backing & quota immediately.
let returnRegion (budget: MemBudgetCap) (cap: MemRegionCap) : MemResult<unit> =
    match cap.Core.OwnerBudget with
    | None -> Err Denied
    | Some owner when not (isBudgetAncestor budget owner) -> Err Denied
    | Some _ ->
        revokeNode cap.RevNode
        release cap
        Ok ()

/// Monotonic rights attenuation: requested rights MUST be a subset of held rights.
/// Attempting to add any unheld right fails with NonMonotonicAttenuation.
/// Derives a child revocation node so revoking the child never disturbs the parent.
let attenuateRights (cap: MemRegionCap) (requested: MemRights) : MemResult<MemRegionCap> =
    if not (isLive cap) then Err Revoked
    elif not (rightsSubsetOf requested cap.Rights) then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild cap.RevNode with
        | Err e -> Err e
        | Ok childRev ->
            cap.Core.ActiveRefs <- cap.Core.ActiveRefs + 1
            Ok {
                Core = cap.Core
                Offset = cap.Offset
                Length = cap.Length
                Rights = requested
                RevNode = childRev
                Closed = false
            }

/// Monotonic bounds attenuation: returns a narrower bounded sub-region `[offset, offset + len)`.
/// Rejects negative offsets/lengths or ranges exceeding `cap.Length`.
let slice (cap: MemRegionCap) (offset: int64) (len: int64) : MemResult<MemRegionCap> =
    if not (isLive cap) then Err Revoked
    elif offset < 0L || len <= 0L || offset > cap.Length || len > cap.Length - offset then Err OutOfBounds
    else
        match deriveRevocationChild cap.RevNode with
        | Err e -> Err e
        | Ok childRev ->
            cap.Core.ActiveRefs <- cap.Core.ActiveRefs + 1
            Ok {
                Core = cap.Core
                Offset = cap.Offset + offset
                Length = len
                Rights = cap.Rights
                RevNode = childRev
                Closed = false
            }

/// Derive a child generation-tagged capability that can be revoked independently
/// without disturbing the parent or sibling derived capabilities.
let deriveRevocable (cap: MemRegionCap) : MemResult<MemRegionCap> =
    if not (isLive cap) then Err Revoked
    else
        match deriveRevocationChild cap.RevNode with
        | Err e -> Err e
        | Ok childRev ->
            cap.Core.ActiveRefs <- cap.Core.ActiveRefs + 1
            Ok {
                Core = cap.Core
                Offset = cap.Offset
                Length = cap.Length
                Rights = cap.Rights
                RevNode = childRev
                Closed = false
            }

/// Derive an independently revocable child with attenuated rights and an explicit
/// issuer RevokeToken (so the issuer can revoke the child even when child.Rights.Revocable = false).
let deriveRevocableWithControl (cap: MemRegionCap) (childRights: MemRights) : MemResult<MemRegionCap * RevokeToken> =
    if not (isLive cap) then Err Revoked
    elif not (rightsSubsetOf childRights cap.Rights) then Err NonMonotonicAttenuation
    else
        match deriveRevocationChild cap.RevNode with
        | Err e -> Err e
        | Ok childRev ->
            cap.Core.ActiveRefs <- cap.Core.ActiveRefs + 1
            let child = {
                Core = cap.Core
                Offset = cap.Offset
                Length = cap.Length
                Rights = childRights
                RevNode = childRev
                Closed = false
            }
            Ok (child, { Node = childRev })

/// Revoke this capability and all of its descendants (fires all registered revoke hooks).
/// Does NOT disturb the parent or sibling capabilities.
let revoke (cap: MemRegionCap) : MemResult<unit> =
    if cap.Closed then Err Revoked
    elif not cap.Rights.Revocable then Err Denied
    else
        revokeNode cap.RevNode
        Ok ()

let registerRevokeHook (cap: MemRegionCap) (hook: unit -> unit) : MemResult<unit> =
    if not (isLive cap) then Err Revoked
    else registerRevocationHook cap.RevNode hook

// ============================================================================
// Bounds- and rights-checked data access
// ============================================================================

let readBytes (cap: MemRegionCap) (offset: int64) (dst: byte[]) (dstOff: int) (len: int) : MemResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.Read then Err Denied
    elif len < 0 || dstOff < 0 || dstOff > dst.Length - len then Err InvalidArg
    elif offset < 0L || offset > cap.Length || int64 len > cap.Length - offset then Err OutOfBounds
    elif len = 0 then Ok ()
    else
        let absOff = cap.Offset + offset
        match cap.Core.Backing with
        | ByteBacking (buf, _, _) ->
            let start = int absOff
            let mutable i = 0
            while i < len do
                dst.[dstOff + i] <- buf.[start + i]
                i <- i + 1
            Ok ()
        | PageArrayBacking (pages, _, _) ->
            let mutable rem = len
            let mutable cur = absOff
            let mutable outPos = dstOff
            while rem > 0 do
                let pgIdx = int (cur / PageSize64)
                let inPg = int (cur % PageSize64)
                let avail = PageSize - inPg
                let chunk = if rem < avail then rem else avail
                let pg = pages.[pgIdx]
                let mutable i = 0
                while i < chunk do
                    dst.[outPos + i] <- pg.[inPg + i]
                    i <- i + 1
                cur <- cur + int64 chunk
                outPos <- outPos + chunk
                rem <- rem - chunk
            Ok ()
#if !HOST_TEST
        | HostBufBacking (bufRef, _) ->
            let start = int absOff
            let mutable i = 0
            while i < len do
                dst.[dstOff + i] <- byte (bufRd8 bufRef.BufH (start + i))
                i <- i + 1
            Ok ()
        | HostFrozenBacking (frozen, _) ->
            let start = int absOff
            let mutable i = 0
            while i < len do
                dst.[dstOff + i] <- byte (bufFrozenRd8 frozen ((start + i) * 1<bytes>))
                i <- i + 1
            Ok ()
        | HostPhysBacking (pages, _, _) ->
            let mutable rem = len
            let mutable cur = absOff
            let mutable outPos = dstOff
            while rem > 0 do
                let pgIdx = int (cur / PageSize64)
                let inPg = int (cur % PageSize64)
                let avail = PageSize - inPg
                let chunk = if rem < avail then rem else avail
                let pg = kvaOfPaddr pages.[pgIdx]
                let mutable i = 0
                while i < chunk do
                    dst.[outPos + i] <- byte (kRd8 pg ((inPg + i) * 1<bytes>))
                    i <- i + 1
                cur <- cur + int64 chunk
                outPos <- outPos + chunk
                rem <- rem - chunk
            Ok ()
#endif

let writeBytes (cap: MemRegionCap) (offset: int64) (src: byte[]) (srcOff: int) (len: int) : MemResult<unit> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.Write then Err Denied
    elif len < 0 || srcOff < 0 || srcOff > src.Length - len then Err InvalidArg
    elif offset < 0L || offset > cap.Length || int64 len > cap.Length - offset then Err OutOfBounds
    elif len = 0 then Ok ()
    else
        let absOff = cap.Offset + offset
        match cap.Core.Backing with
        | ByteBacking (buf, _, _) ->
            let start = int absOff
            let mutable i = 0
            while i < len do
                buf.[start + i] <- src.[srcOff + i]
                i <- i + 1
            Ok ()
        | PageArrayBacking (pages, _, _) ->
            let mutable rem = len
            let mutable cur = absOff
            let mutable inPos = srcOff
            while rem > 0 do
                let pgIdx = int (cur / PageSize64)
                let inPg = int (cur % PageSize64)
                let avail = PageSize - inPg
                let chunk = if rem < avail then rem else avail
                let pg = pages.[pgIdx]
                let mutable i = 0
                while i < chunk do
                    pg.[inPg + i] <- src.[inPos + i]
                    i <- i + 1
                cur <- cur + int64 chunk
                inPos <- inPos + chunk
                rem <- rem - chunk
            Ok ()
#if !HOST_TEST
        | HostBufBacking (bufRef, _) ->
            let start = int absOff
            let mutable i = 0
            while i < len do
                bufWr8 bufRef.BufH (start + i) (int src.[srcOff + i])
                i <- i + 1
            Ok ()
        | HostFrozenBacking _ ->
            Err Denied
        | HostPhysBacking (pages, _, _) ->
            let mutable rem = len
            let mutable cur = absOff
            let mutable inPos = srcOff
            while rem > 0 do
                let pgIdx = int (cur / PageSize64)
                let inPg = int (cur % PageSize64)
                let avail = PageSize - inPg
                let chunk = if rem < avail then rem else avail
                let pg = kvaOfPaddr pages.[pgIdx]
                let mutable i = 0
                while i < chunk do
                    kWr8 pg ((inPg + i) * 1<bytes>) (int src.[inPos + i])
                    i <- i + 1
                cur <- cur + int64 chunk
                inPos <- inPos + chunk
                rem <- rem - chunk
            Ok ()
#endif

#if !HOST_TEST
/// Extract physical frame addresses for a page-aligned guest-mappable capability.
/// Strictly requires live capability AND MapGuest right.
let guestPhysFrames (cap: MemRegionCap) : MemResult<PAddr[]> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.MapGuest then Err Denied
    elif (cap.Offset &&& (PageSize64 - 1L)) <> 0L || (cap.Length &&& (PageSize64 - 1L)) <> 0L then Err InvalidArg
    else
        let startPage = int (cap.Offset / PageSize64)
        let count = int (cap.Length / PageSize64)
        match cap.Core.Backing with
        | HostPhysBacking (pages, _, _) ->
            if startPage + count > pages.Length then Err OutOfBounds
            else Ok (Array.init count (fun i -> pages.[startPage + i]))
        | HostBufBacking (bufRef, totalLen) ->
            if bufRef.BufH <= 0 || int64 (startPage + count) * PageSize64 > totalLen then Err OutOfBounds
            else
                let out = Array.zeroCreate<PAddr> count
                let mutable i = 0
                let mutable ok = true
                while i < count && ok do
                    let p = bufPagePtr bufRef.BufH ((startPage + i) * PageSize)
                    if kIsNull p then ok <- false
                    else
                        out.[i] <- paddrOfKva p
                        i <- i + 1
                if ok then Ok out else Err BackingUnavailable
        | HostFrozenBacking (frozen, totalLen) ->
            if int64 (startPage + count) * PageSize64 > totalLen then Err OutOfBounds
            else
                let out = Array.zeroCreate<PAddr> count
                let mutable i = 0
                let mutable ok = true
                while i < count && ok do
                    let pa = bufFrozenFrame frozen (((startPage + i) * PageSize) * 1<bytes>)
                    if int64 pa = 0L then ok <- false
                    else
                        out.[i] <- pa
                        i <- i + 1
                if ok then Ok out else Err BackingUnavailable
        | _ -> Err BackingUnavailable

/// Zero-copy extraction of the underlying kernel `BufH` handle when backed by `HostBufBacking`
/// at offset 0 (for direct zero-copy compositor presentation via `gpuQueueFrame`).
let tryGetHostBufHandle (cap: MemRegionCap) : int option =
    if not (isLive cap) || not cap.Rights.Read || cap.Offset <> 0L then None
    else
        match cap.Core.Backing with
        | HostBufBacking (bufRef, _) when bufRef.BufH > 0 -> Some bufRef.BufH
        | _ -> None
#endif

/// Extract page-aligned host byte[] frames for mock/in-memory guest mapping tests.
let guestMockFrames (cap: MemRegionCap) : MemResult<byte[][]> =
    if not (isLive cap) then Err Revoked
    elif not cap.Rights.MapGuest then Err Denied
    elif (cap.Offset &&& (PageSize64 - 1L)) <> 0L || (cap.Length &&& (PageSize64 - 1L)) <> 0L then Err InvalidArg
    else
        let startPage = int (cap.Offset / PageSize64)
        let count = int (cap.Length / PageSize64)
        match cap.Core.Backing with
        | PageArrayBacking (pages, _, _) ->
            if startPage + count > pages.Length then Err OutOfBounds
            else Ok (Array.init count (fun i -> pages.[startPage + i]))
        | _ -> Err BackingUnavailable

// ============================================================================
// ProtocolGen Wire Adapters (lib/protocols/MemBudget.protocol.fs)
// ============================================================================

let pressureLevelToWire (level: PressureLevel) : int =
    match level with
    | Normal | Relieved -> 0
    | Moderate | SoftShrink -> 1
    | Critical | UrgentShrink -> 2
    | ReclaimTarget _ -> 3

let memErrorToWireStatus (e: MemError) : int =
    match e with
    | Revoked -> 1
    | Denied -> 2
    | OutOfBounds -> 3
    | QuotaExceeded -> 4
    | NonMonotonicAttenuation -> 5
    | InvalidArg -> 6
    | BackingUnavailable -> 7

let pressureEventToWire (ev: MemoryPressureEvent) : MemBudget.PressureNotice =
    { Level = pressureLevelToWire ev.Level
      CurrentBytes = ev.CurrentBytes
      MaxBytes = ev.MaxBytes
      RequestedReclaimBytes = ev.RequestedReclaimBytes }

let regionSpecToWire (cap: MemRegionCap) : MemBudget.RegionSpec =
    { OffsetBytes = cap.Offset
      LengthBytes = cap.Length
      RightsMask = rightsToMask cap.Rights
      Generation = generation cap }

/// Serve scalar MemBudget.Request messages directly against a MemBudgetCap.
let dispatchBudgetWire (budget: MemBudgetCap) (req: MemBudget.Request) : MemBudget.Response =
    if not (isBudgetLive budget) then MemBudget.Denied (memErrorToWireStatus Revoked)
    else
        match req with
        | MemBudget.QueryBudget ->
            MemBudget.BudgetStatus (budget.MinBytes, budget.MaxBytes, budget.CurrentBytes)
        | _ ->
            MemBudget.Denied (memErrorToWireStatus Denied)
