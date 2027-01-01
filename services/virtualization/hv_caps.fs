module HvCaps

// ============================================================================
// Non-Special Hypervisor Capabilities (services/virtualization/hv_caps.fs).
//
// Built strictly on the OS-wide MemRegionCap / MemBudgetCap primitives:
//   - VmSpaceCap        : owns guest physical address space + MemBudgetCap
//   - DmaViewCap        : attenuated, revocable, bounds/rights-checked DMA view
//   - ShmWindowCap      : bounded SHM BAR mapping window (MapGuest-only,
//                         overlap/OOB-checked, atomic unmap on revoke)
//   - IrqInjectCap      : attenuated capability raising ONLY its own MSI vector
//   - VmSpaceReclaimCap : balloon/virtio-mem RAM reclaim capability into budget
//   - PciSlotCap        : complete per-slot device authority bundle
//   - EntropyCap        : rate-limited, revocable CSPRNG capability
//   - VmSpec / PciDeviceFactory : non-special VMM composition (zero ambient lookup)
//
// Zero global mutable state, zero [<NoAlloc>], zero ambient authority.
// Compiles cleanly in freestanding Ring-0 kernel (x64 & ARM64) and HOST_TEST.
// ============================================================================

open MemRegionCap

#if HOST_TEST
#if !HOST_UNITS
[<Measure>] type bytes
#endif
[<Measure>] type guestpa
[<Measure>] type guestiova
let guestPA (raw: int64) : int64<guestpa> = raw * 1L<guestpa>
let guestIOVA (raw: int64) : int64<guestiova> = raw * 1L<guestiova>
#else
open Units
open Addr
open Page
open Vmx
open HvDev
open HvMsi
open HvPci
open HvVirtio
#endif

// ============================================================================
// Common Capability Result & Rights Types
// ============================================================================

type HvCapError =
    | Revoked
    | Denied
    | OutOfBounds
    | Overlap
    | MissingRight
    | QuotaExceeded
    | NonMonotonicAttenuation
    | RateLimited
    | InvalidArg
    | BackingError

type HvCapResult<'T> =
    | Ok of 'T
    | Err of HvCapError

let mapMemError (e: MemError) : HvCapError =
    match e with
    | MemError.Revoked -> Revoked
    | MemError.Denied -> Denied
    | MemError.OutOfBounds -> OutOfBounds
    | MemError.QuotaExceeded -> QuotaExceeded
    | MemError.NonMonotonicAttenuation -> NonMonotonicAttenuation
    | MemError.InvalidArg -> InvalidArg
    | MemError.BackingUnavailable -> BackingError

type DmaRights = {
    Read: bool
    Write: bool
}

let dmaReadOnly : DmaRights = { Read = true; Write = false }
let dmaWriteOnly : DmaRights = { Read = false; Write = true }
let dmaReadWrite : DmaRights = { Read = true; Write = true }

let dmaRightsSubset (requested: DmaRights) (held: DmaRights) : bool =
    (not requested.Read || held.Read) && (not requested.Write || held.Write)

// ============================================================================
// DmaViewCap — generation-tagged, revocable, bounded guest DMA capability
// ============================================================================

type DmaOps = {
    ReadBytes: int64<guestpa> -> byte[] -> int -> int -> HvCapResult<unit>
    WriteBytes: int64<guestpa> -> byte[] -> int -> int -> HvCapResult<unit>
}

type DmaViewCap = {
    Generation: int64
    GpaStart: int64<guestpa>
    GpaLen: int64<bytes>
    Rights: DmaRights
    IommuDomain: int option
    RevNode: RevocationNode
    Ops: DmaOps
}

let dmaIsLive (view: DmaViewCap) : bool =
    isNodeLive view.RevNode

let dmaRevoke (view: DmaViewCap) : unit =
    revokeNode view.RevNode

let private dmaCheckBounds (view: DmaViewCap) (gpa: int64<guestpa>) (len: int) : bool =
    let startRaw = int64 view.GpaStart
    let gpaRaw = int64 gpa
    let lenRaw = int64 len
    let spanRaw = int64 view.GpaLen
    len >= 0 && gpaRaw >= startRaw && (gpaRaw - startRaw) <= spanRaw && lenRaw <= spanRaw - (gpaRaw - startRaw)

let dmaRead (view: DmaViewCap) (gpa: int64<guestpa>) (dst: byte[]) (dstOff: int) (len: int) : HvCapResult<unit> =
    if not (dmaIsLive view) then Err Revoked
    elif not view.Rights.Read then Err MissingRight
    elif len < 0 || dstOff < 0 || dstOff > dst.Length - len then Err InvalidArg
    elif not (dmaCheckBounds view gpa len) then Err OutOfBounds
    elif len = 0 then Ok ()
    else view.Ops.ReadBytes gpa dst dstOff len

let dmaWrite (view: DmaViewCap) (gpa: int64<guestpa>) (src: byte[]) (srcOff: int) (len: int) : HvCapResult<unit> =
    if not (dmaIsLive view) then Err Revoked
    elif not view.Rights.Write then Err MissingRight
    elif len < 0 || srcOff < 0 || srcOff > src.Length - len then Err InvalidArg
    elif not (dmaCheckBounds view gpa len) then Err OutOfBounds
    elif len = 0 then Ok ()
    else view.Ops.WriteBytes gpa src srcOff len

let dmaReadU16 (view: DmaViewCap) (gpa: int64<guestpa>) : HvCapResult<uint16> =
    let buf = Array.zeroCreate<byte> 2
    match dmaRead view gpa buf 0 2 with
    | Err e -> Err e
    | Ok () -> Ok (uint16 buf.[0] ||| (uint16 buf.[1] <<< 8))

let dmaReadU32 (view: DmaViewCap) (gpa: int64<guestpa>) : HvCapResult<uint32> =
    let buf = Array.zeroCreate<byte> 4
    match dmaRead view gpa buf 0 4 with
    | Err e -> Err e
    | Ok () ->
        Ok (uint32 buf.[0] ||| (uint32 buf.[1] <<< 8) ||| (uint32 buf.[2] <<< 16) ||| (uint32 buf.[3] <<< 24))

let dmaReadU64 (view: DmaViewCap) (gpa: int64<guestpa>) : HvCapResult<uint64> =
    let buf = Array.zeroCreate<byte> 8
    match dmaRead view gpa buf 0 8 with
    | Err e -> Err e
    | Ok () ->
        let lo = uint64 (uint32 buf.[0] ||| (uint32 buf.[1] <<< 8) ||| (uint32 buf.[2] <<< 16) ||| (uint32 buf.[3] <<< 24))
        let hi = uint64 (uint32 buf.[4] ||| (uint32 buf.[5] <<< 8) ||| (uint32 buf.[6] <<< 16) ||| (uint32 buf.[7] <<< 24))
        Ok (lo ||| (hi <<< 32))

let dmaWriteU16 (view: DmaViewCap) (gpa: int64<guestpa>) (value: uint16) : HvCapResult<unit> =
    let buf = [| byte (value &&& 0xFFus); byte ((value >>> 8) &&& 0xFFus) |]
    dmaWrite view gpa buf 0 2

let dmaWriteU32 (view: DmaViewCap) (gpa: int64<guestpa>) (value: uint32) : HvCapResult<unit> =
    let buf = [|
        byte (value &&& 0xFFu)
        byte ((value >>> 8) &&& 0xFFu)
        byte ((value >>> 16) &&& 0xFFu)
        byte ((value >>> 24) &&& 0xFFu)
    |]
    dmaWrite view gpa buf 0 4

let dmaWriteU64 (view: DmaViewCap) (gpa: int64<guestpa>) (value: uint64) : HvCapResult<unit> =
    let buf = [|
        byte (value &&& 0xFFUL)
        byte ((value >>> 8) &&& 0xFFUL)
        byte ((value >>> 16) &&& 0xFFUL)
        byte ((value >>> 24) &&& 0xFFUL)
        byte ((value >>> 32) &&& 0xFFUL)
        byte ((value >>> 40) &&& 0xFFUL)
        byte ((value >>> 48) &&& 0xFFUL)
        byte ((value >>> 56) &&& 0xFFUL)
    |]
    dmaWrite view gpa buf 0 8

/// Strictly monotonic narrowing of an existing DmaViewCap.
let attenuateExistingDmaView
    (parent: DmaViewCap)
    (subStart: int64<guestpa>)
    (subLen: int64<bytes>)
    (subRights: DmaRights)
    : HvCapResult<DmaViewCap> =
    if not (dmaIsLive parent) then Err Revoked
    elif not (dmaRightsSubset subRights parent.Rights) then Err NonMonotonicAttenuation
    else
        let pStart = int64 parent.GpaStart
        let pLen = int64 parent.GpaLen
        let sStart = int64 subStart
        let sLen = int64 subLen
        if sLen < 0L || sStart < pStart || (sStart - pStart) > pLen || sLen > pLen - (sStart - pStart) then
            Err NonMonotonicAttenuation
        else
            match deriveRevocationChild parent.RevNode with
            | MemResult.Err e -> Err (mapMemError e)
            | MemResult.Ok childRev ->
                Ok {
                    Generation = childRev.Generation
                    GpaStart = subStart
                    GpaLen = subLen
                    Rights = subRights
                    IommuDomain = parent.IommuDomain
                    RevNode = childRev
                    Ops = parent.Ops
                }

// ============================================================================
// ShmWindowCap — strictly bounded SHM BAR mapping window
// ============================================================================

type ShmMappingEntry = {
    WindowOffset: int64
    Length: int64
    MappedGpa: int64<guestpa>
    HeldRegion: MemRegionCap
    mutable Active: bool
}

type ShmWindowCap = {
    BarSlot: int
    BaseGpa: int64<guestpa>
    MaxBytes: int64<bytes>
    RevNode: RevocationNode
    Mappings: ResizeArray<ShmMappingEntry>
    MapRegionPages: int64<guestpa> -> MemRegionCap -> HvCapResult<unit>
    UnmapRegionPages: int64<guestpa> -> int64<bytes> -> unit
}

let shmWindowIsLive (win: ShmWindowCap) : bool =
    isNodeLive win.RevNode

let shmActiveMappings (win: ShmWindowCap) : int =
    let mutable count = 0
    let mutable i = 0
    while i < win.Mappings.Count do
        if win.Mappings.[i].Active then count <- count + 1
        i <- i + 1
    count

let shmMappedBytes (win: ShmWindowCap) : int64 =
    let mutable total = 0L
    let mutable i = 0
    while i < win.Mappings.Count do
        if win.Mappings.[i].Active then total <- total + win.Mappings.[i].Length
        i <- i + 1
    total

let private shmUnmapEntry (win: ShmWindowCap) (entry: ShmMappingEntry) : unit =
    if entry.Active then
        entry.Active <- false
        win.UnmapRegionPages entry.MappedGpa (entry.Length * 1L<bytes>)
        MemRegionCap.release entry.HeldRegion

let private shmUnmapAllEntries (win: ShmWindowCap) : unit =
    let mutable i = win.Mappings.Count - 1
    while i >= 0 do
        shmUnmapEntry win win.Mappings.[i]
        i <- i - 1
    win.Mappings.Clear ()

/// Map a MemRegionCap strictly inside this SHM BAR window.
/// Enforces:
///   - Live window and live region
///   - MemRights.MapGuest MUST be set
///   - Page-aligned offset & non-zero page-aligned length
///   - Strict [0, MaxBytes) window bounds (no OOB, no overflow)
///   - Zero overlap with existing active mappings
///   - Automatic atomic unmap if either the region OR the window is revoked
let shmMap (win: ShmWindowCap) (windowOffset: int64) (region: MemRegionCap) : HvCapResult<int64<guestpa>> =
    if not (shmWindowIsLive win) then Err Revoked
    elif not (MemRegionCap.isLive region) then Err Revoked
    elif not region.Rights.MapGuest then Err MissingRight
    else
        let len = region.Length
        let maxB = int64 win.MaxBytes
        if windowOffset < 0L || len <= 0L || (windowOffset &&& (PageSize64 - 1L)) <> 0L || (len &&& (PageSize64 - 1L)) <> 0L then
            Err InvalidArg
        elif windowOffset > maxB || len > maxB - windowOffset then
            Err OutOfBounds
        else
            let newEnd = windowOffset + len
            let mutable overlaps = false
            let mutable i = 0
            while i < win.Mappings.Count && not overlaps do
                let e = win.Mappings.[i]
                if e.Active then
                    let eEnd = e.WindowOffset + e.Length
                    if windowOffset < eEnd && newEnd > e.WindowOffset then overlaps <- true
                i <- i + 1
            if overlaps then Err Overlap
            else
                // Retain a derived child reference so the mapping cannot lose backing
                // while active, and revoking `region` automatically triggers unmap.
                match MemRegionCap.deriveRevocable region with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok held ->
                    let gpa = guestPA (int64 win.BaseGpa + windowOffset)
                    match win.MapRegionPages gpa held with
                    | Err e ->
                        MemRegionCap.release held
                        Err e
                    | Ok () ->
                        let entry : ShmMappingEntry = {
                            WindowOffset = windowOffset
                            Length = len
                            MappedGpa = gpa
                            HeldRegion = held
                            Active = true
                        }
                        win.Mappings.Add entry
                        // Register atomic unmap hook if the source region is revoked.
                        match MemRegionCap.registerRevokeHook held (fun () -> shmUnmapEntry win entry) with
                        | MemResult.Ok () -> Ok gpa
                        | MemResult.Err e ->
                            shmUnmapEntry win entry
                            Err (mapMemError e)

let shmUnmap (win: ShmWindowCap) (windowOffset: int64) : HvCapResult<unit> =
    let mutable found = -1
    let mutable i = 0
    while i < win.Mappings.Count && found < 0 do
        let e = win.Mappings.[i]
        if e.Active && e.WindowOffset = windowOffset then found <- i
        i <- i + 1
    if found < 0 then Err OutOfBounds
    else
        shmUnmapEntry win win.Mappings.[found]
        win.Mappings.RemoveAt found
        Ok ()

let shmRevoke (win: ShmWindowCap) : unit =
    // Revocation hook registered on win.RevNode invokes shmUnmapAllEntries atomically.
    revokeNode win.RevNode

// ============================================================================
// IrqInjectCap — attenuated capability raising ONLY its own MSI/IRQ vector
// ============================================================================

type IrqInjectCap = {
    Vector: int
    RevNode: RevocationNode
    RaiseVector: int -> unit
}

let irqIsLive (irq: IrqInjectCap) : bool =
    isNodeLive irq.RevNode

let irqRaise (irq: IrqInjectCap) : HvCapResult<unit> =
    if not (irqIsLive irq) then Err Revoked
    else
        irq.RaiseVector irq.Vector
        Ok ()

let irqRevoke (irq: IrqInjectCap) : unit =
    revokeNode irq.RevNode

// ============================================================================
// VmSpaceReclaimCap — balloon / virtio-mem RAM page reclaim into MemBudgetCap
// ============================================================================

type VmSpaceReclaimCap = {
    Budget: MemBudgetCap
    RamBytes: int64<bytes>
    RevNode: RevocationNode
    ReclaimPagesFn: int64<guestpa> -> int -> HvCapResult<int64>
    RestorePagesFn: int64<guestpa> -> int -> HvCapResult<int64>
    ReclaimHugepageFn: int64<guestpa> -> HvCapResult<int64>
    RestoreHugepageFn: int64<guestpa> -> HvCapResult<int64>
    mutable ReclaimedBytes: int64
    mutable ReclaimedHugepages: int
    mutable Reclaimed4KPages: int
    mutable RestoredHugepages: int
}

let reclaimIsLive (cap: VmSpaceReclaimCap) : bool =
    isNodeLive cap.RevNode && isBudgetLive cap.Budget

let reclaimRevoke (cap: VmSpaceReclaimCap) : unit =
    revokeNode cap.RevNode

let private reclaimCheckRange (cap: VmSpaceReclaimCap) (gpaStart: int64<guestpa>) (lenBytes: int64) : bool =
    let start = int64 gpaStart
    let ram = int64 cap.RamBytes
    start >= 0L && lenBytes > 0L &&
    (start &&& (PageSize64 - 1L)) = 0L && (lenBytes &&& (PageSize64 - 1L)) = 0L &&
    start <= ram && lenBytes <= ram - start

let reclaimGuestPages (cap: VmSpaceReclaimCap) (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
    if not (reclaimIsLive cap) then Err Revoked
    elif pageCount <= 0 || (int64 gpaStart &&& (PageSize64 - 1L)) <> 0L then Err InvalidArg
    else
        let lenBytes = int64 pageCount * PageSize64
        if not (reclaimCheckRange cap gpaStart lenBytes) then Err OutOfBounds
        else
            match cap.ReclaimPagesFn gpaStart pageCount with
            | Err e -> Err e
            | Ok bytesReclaimed ->
                cap.ReclaimedBytes <- cap.ReclaimedBytes + bytesReclaimed
                cap.Reclaimed4KPages <- cap.Reclaimed4KPages + int (bytesReclaimed / PageSize64)
                Ok bytesReclaimed

let restoreGuestPages (cap: VmSpaceReclaimCap) (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
    if not (reclaimIsLive cap) then Err Revoked
    elif pageCount <= 0 || (int64 gpaStart &&& (PageSize64 - 1L)) <> 0L then Err InvalidArg
    else
        let lenBytes = int64 pageCount * PageSize64
        if not (reclaimCheckRange cap gpaStart lenBytes) then Err OutOfBounds
        else
            match cap.RestorePagesFn gpaStart pageCount with
            | Err e -> Err e
            | Ok bytesRestored ->
                let next = cap.ReclaimedBytes - bytesRestored
                cap.ReclaimedBytes <- if next < 0L then 0L else next
                Ok bytesRestored

/// Reclaim a page-aligned guest physical range `[gpaStart, gpaStart + lengthBytes)`,
/// recognizing whole 2 MiB-aligned hugepages and reclaiming them intact via
/// `ReclaimHugepageFn` (without fragmenting hugepages!) while handling leading
/// and trailing 4 KiB subranges via `ReclaimPagesFn`.
let reclaimGuestRange (cap: VmSpaceReclaimCap) (gpaStart: int64<guestpa>) (lengthBytes: int64) : HvCapResult<int64> =
    if not (reclaimIsLive cap) then Err Revoked
    elif lengthBytes <= 0L || (int64 gpaStart &&& (PageSize64 - 1L)) <> 0L || (lengthBytes &&& (PageSize64 - 1L)) <> 0L then
        Err InvalidArg
    elif not (reclaimCheckRange cap gpaStart lengthBytes) then
        Err OutOfBounds
    else
        let mutable cur = int64 gpaStart
        let endGpa = cur + lengthBytes
        let mutable totalReclaimed = 0L
        let mutable err : HvCapError option = None
        while cur < endGpa && err.IsNone do
            let rem = endGpa - cur
            if (cur &&& (HugePageSize64 - 1L)) = 0L && rem >= HugePageSize64 then
                match cap.ReclaimHugepageFn (guestPA cur) with
                | Ok got ->
                    if got = HugePageSize64 then
                        cap.ReclaimedHugepages <- cap.ReclaimedHugepages + 1
                    elif got > 0L then
                        cap.Reclaimed4KPages <- cap.Reclaimed4KPages + int (got / PageSize64)
                    cap.ReclaimedBytes <- cap.ReclaimedBytes + got
                    totalReclaimed <- totalReclaimed + got
                    cur <- cur + HugePageSize64
                | Err e -> err <- Some e
            else
                let next2M = (cur + HugePageSize64) &&& ~~~(HugePageSize64 - 1L)
                let stopAt = if next2M < endGpa then next2M else endGpa
                let chunkBytes = stopAt - cur
                let pages = int (chunkBytes / PageSize64)
                match cap.ReclaimPagesFn (guestPA cur) pages with
                | Ok got ->
                    cap.ReclaimedBytes <- cap.ReclaimedBytes + got
                    cap.Reclaimed4KPages <- cap.Reclaimed4KPages + int (got / PageSize64)
                    totalReclaimed <- totalReclaimed + got
                    cur <- stopAt
                | Err e -> err <- Some e
        match err with
        | Some e -> Err e
        | None -> Ok totalReclaimed

/// Restore/plug a page-aligned guest physical range `[gpaStart, gpaStart + lengthBytes)`,
/// using whole 2 MiB hugepages where aligned and 4 KiB pages for unaligned edges.
/// Strictly enforces `MemBudgetCap.MaxBytes` via the backend's budget check.
let restoreGuestRange (cap: VmSpaceReclaimCap) (gpaStart: int64<guestpa>) (lengthBytes: int64) : HvCapResult<int64> =
    if not (reclaimIsLive cap) then Err Revoked
    elif lengthBytes <= 0L || (int64 gpaStart &&& (PageSize64 - 1L)) <> 0L || (lengthBytes &&& (PageSize64 - 1L)) <> 0L then
        Err InvalidArg
    elif not (reclaimCheckRange cap gpaStart lengthBytes) then
        Err OutOfBounds
    else
        let mutable cur = int64 gpaStart
        let endGpa = cur + lengthBytes
        let mutable totalRestored = 0L
        let mutable err : HvCapError option = None
        while cur < endGpa && err.IsNone do
            let rem = endGpa - cur
            if (cur &&& (HugePageSize64 - 1L)) = 0L && rem >= HugePageSize64 then
                match cap.RestoreHugepageFn (guestPA cur) with
                | Ok got ->
                    if got = HugePageSize64 then
                        cap.RestoredHugepages <- cap.RestoredHugepages + 1
                    let next = cap.ReclaimedBytes - got
                    cap.ReclaimedBytes <- if next < 0L then 0L else next
                    totalRestored <- totalRestored + got
                    cur <- cur + HugePageSize64
                | Err e -> err <- Some e
            else
                let next2M = (cur + HugePageSize64) &&& ~~~(HugePageSize64 - 1L)
                let stopAt = if next2M < endGpa then next2M else endGpa
                let chunkBytes = stopAt - cur
                let pages = int (chunkBytes / PageSize64)
                match cap.RestorePagesFn (guestPA cur) pages with
                | Ok got ->
                    let next = cap.ReclaimedBytes - got
                    cap.ReclaimedBytes <- if next < 0L then 0L else next
                    totalRestored <- totalRestored + got
                    cur <- stopAt
                | Err e -> err <- Some e
        match err with
        | Some e -> Err e
        | None -> Ok totalRestored

// ============================================================================
// VmSpaceCap — capability owning guest physical space + MemBudgetCap
// ============================================================================

type ShmWindowReservation = {
    BarSlot: int
    BaseGpa: int64<guestpa>
    MaxBytes: int64<bytes>
    RevNode: RevocationNode
}

type VmSpaceBackend = {
    RamBytes: int64<bytes>
    DmaOps: DmaOps
    MapShmPages: int64<guestpa> -> MemRegionCap -> HvCapResult<unit>
    UnmapShmPages: int64<guestpa> -> int64<bytes> -> unit
    RaiseIrq: int -> unit
    ReclaimPages: MemBudgetCap -> int64<guestpa> -> int -> HvCapResult<int64>
    RestorePages: MemBudgetCap -> int64<guestpa> -> int -> HvCapResult<int64>
    ReclaimHugepage: MemBudgetCap -> int64<guestpa> -> HvCapResult<int64>
    RestoreHugepage: MemBudgetCap -> int64<guestpa> -> HvCapResult<int64>
}

type VmSpaceCap = {
    VmId: int
    Budget: MemBudgetCap
    RevNode: RevocationNode
    Backend: VmSpaceBackend
    ShmWindows: ResizeArray<ShmWindowReservation>
}

let vmSpaceIsLive (space: VmSpaceCap) : bool =
    isNodeLive space.RevNode && isBudgetLive space.Budget

let createVmSpace (vmId: int) (budget: MemBudgetCap) (backend: VmSpaceBackend) : HvCapResult<VmSpaceCap> =
    if not (isBudgetLive budget) then Err Revoked
    else
        match deriveRevocationChild budget.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok revNode ->
            Ok {
                VmId = vmId
                Budget = budget
                RevNode = revNode
                Backend = backend
                ShmWindows = ResizeArray<ShmWindowReservation>()
            }

let revokeVmSpace (space: VmSpaceCap) : unit =
    revokeNode space.RevNode

/// Attenuate a bounded, rights-checked, generation-tagged DmaViewCap from VmSpaceCap.
let attenuateDmaView
    (space: VmSpaceCap)
    (gpaStart: int64<guestpa>)
    (gpaLen: int64<bytes>)
    (rights: DmaRights)
    (iommuDomainOpt: int option)
    : HvCapResult<DmaViewCap> =
    if not (vmSpaceIsLive space) then Err Revoked
    elif not rights.Read && not rights.Write then Err InvalidArg
    else
        let startRaw = int64 gpaStart
        let lenRaw = int64 gpaLen
        let ramRaw = int64 space.Backend.RamBytes
        if startRaw < 0L || lenRaw <= 0L || startRaw > ramRaw || lenRaw > ramRaw - startRaw then
            Err OutOfBounds
        else
            match deriveRevocationChild space.RevNode with
            | MemResult.Err e -> Err (mapMemError e)
            | MemResult.Ok childRev ->
                Ok {
                    Generation = childRev.Generation
                    GpaStart = gpaStart
                    GpaLen = gpaLen
                    Rights = rights
                    IommuDomain = iommuDomainOpt
                    RevNode = childRev
                    Ops = space.Backend.DmaOps
                }

/// Attenuate a strictly bounded SHM BAR window from VmSpaceCap.
/// Rejects unaligned/zero windows or overlap with existing live SHM windows.
let attenuateShmWindow
    (space: VmSpaceCap)
    (barSlot: int)
    (baseGpa: int64<guestpa>)
    (maxBytes: int64<bytes>)
    : HvCapResult<ShmWindowCap> =
    if not (vmSpaceIsLive space) then Err Revoked
    else
        let baseRaw = int64 baseGpa
        let maxRaw = int64 maxBytes
        if barSlot < 0 || barSlot > 5 || baseRaw < 0L || maxRaw <= 0L ||
           (baseRaw &&& (PageSize64 - 1L)) <> 0L || (maxRaw &&& (PageSize64 - 1L)) <> 0L then
            Err InvalidArg
        else
            let newEnd = baseRaw + maxRaw
            let mutable overlaps = false
            let mutable i = 0
            while i < space.ShmWindows.Count && not overlaps do
                let w = space.ShmWindows.[i]
                if isNodeLive w.RevNode then
                    let wStart = int64 w.BaseGpa
                    let wEnd = wStart + int64 w.MaxBytes
                    if baseRaw < wEnd && newEnd > wStart then overlaps <- true
                i <- i + 1
            if overlaps then Err Overlap
            else
                match deriveRevocationChild space.RevNode with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok childRev ->
                    let win : ShmWindowCap = {
                        BarSlot = barSlot
                        BaseGpa = baseGpa
                        MaxBytes = maxBytes
                        RevNode = childRev
                        Mappings = ResizeArray<ShmMappingEntry>()
                        MapRegionPages = space.Backend.MapShmPages
                        UnmapRegionPages = space.Backend.UnmapShmPages
                    }
                    // Register atomic unmap on window OR parent VmSpace revocation.
                    match registerRevocationHook childRev (fun () -> shmUnmapAllEntries win) with
                    | MemResult.Err e ->
                        revokeNode childRev
                        Err (mapMemError e)
                    | MemResult.Ok () ->
                        space.ShmWindows.Add {
                            BarSlot = barSlot
                            BaseGpa = baseGpa
                            MaxBytes = maxBytes
                            RevNode = childRev
                        }
                        Ok win

/// Attenuate an IrqInjectCap that can raise ONLY `msiVector`.
let attenuateIrq (space: VmSpaceCap) (msiVector: int) : HvCapResult<IrqInjectCap> =
    if not (vmSpaceIsLive space) then Err Revoked
    elif msiVector < 0 || msiVector > 255 then Err InvalidArg
    else
        match deriveRevocationChild space.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            Ok {
                Vector = msiVector
                RevNode = childRev
                RaiseVector = space.Backend.RaiseIrq
            }

/// Attenuate a VmSpaceReclaimCap that can ONLY unmap/reclaim guest RAM pages back into `budget`.
let attenuateReclaim (space: VmSpaceCap) (budget: MemBudgetCap) : HvCapResult<VmSpaceReclaimCap> =
    if not (vmSpaceIsLive space) then Err Revoked
    elif not (isBudgetLive budget) then Err Revoked
    else
        match deriveRevocationChild space.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            Ok {
                Budget = budget
                RamBytes = space.Backend.RamBytes
                RevNode = childRev
                ReclaimPagesFn = space.Backend.ReclaimPages budget
                RestorePagesFn = space.Backend.RestorePages budget
                ReclaimHugepageFn = space.Backend.ReclaimHugepage budget
                RestoreHugepageFn = space.Backend.RestoreHugepage budget
                ReclaimedBytes = 0L
                ReclaimedHugepages = 0
                Reclaimed4KPages = 0
                RestoredHugepages = 0
            }

// ============================================================================
// PciSlotCap — complete per-PCI-slot device authority bundle
// ============================================================================

type PciBdf = {
    Bus: int
    Device: int
    Function: int
}

type PciTrapPort = {
    ReadConfig: int -> int -> int64
    WriteConfig: int -> int -> int64 -> unit
    ReadBar: int -> int64 -> int -> int64
    WriteBar: int -> int64 -> int -> int64 -> unit
}

let inertPciTrapPort : PciTrapPort = {
    ReadConfig = fun _ _ -> -1L
    WriteConfig = fun _ _ _ -> ()
    ReadBar = fun _ _ _ -> -1L
    WriteBar = fun _ _ _ _ -> ()
}

type PciSlotCap = {
    Slot: int
    Bdf: PciBdf
    TrapPort: PciTrapPort
    DmaView: DmaViewCap
    ShmWindow: ShmWindowCap option
    Irq: IrqInjectCap
    RevNode: RevocationNode
    Revoke: unit -> unit
}

let pciSlotIsLive (slot: PciSlotCap) : bool =
    isNodeLive slot.RevNode && dmaIsLive slot.DmaView && irqIsLive slot.Irq

let pciSlotRevoke (slot: PciSlotCap) : unit =
    slot.Revoke ()

/// Construct a PciSlotCap whose single Revoke action atomically revokes
/// its DmaView, ShmWindow (unmapping all SHM pages), Irq, and slot RevNode.
let createPciSlotCap
    (slot: int)
    (bdf: PciBdf)
    (trapPort: PciTrapPort)
    (dmaView: DmaViewCap)
    (shmWindow: ShmWindowCap option)
    (irq: IrqInjectCap)
    : HvCapResult<PciSlotCap> =
    if slot < 0 || not (dmaIsLive dmaView) || not (irqIsLive irq) then Err InvalidArg
    else
        let slotRev = createRootRevocation ()
        let doRevoke () =
            revokeNode slotRev
            dmaRevoke dmaView
            irqRevoke irq
            match shmWindow with
            | Some win -> shmRevoke win
            | None -> ()
        Ok {
            Slot = slot
            Bdf = bdf
            TrapPort = trapPort
            DmaView = dmaView
            ShmWindow = shmWindow
            Irq = irq
            RevNode = slotRev
            Revoke = doRevoke
        }

// ============================================================================
// EntropyCap — rate-limited, revocable, attenuable CSPRNG capability
// ============================================================================

type EntropyCap = {
    RevNode: RevocationNode
    MaxBytesPerFill: int
    mutable RemainingQuotaBytes: int64
    RefillLimitBytes: int64
    FillFn: byte[] -> int -> int -> bool
    mutable BytesIssued: int64
}

let entropyIsLive (cap: EntropyCap) : bool =
    isNodeLive cap.RevNode

let revokeEntropy (cap: EntropyCap) : unit =
    revokeNode cap.RevNode

let createEntropyCap
    (maxBytesPerFill: int)
    (quotaBytes: int64)
    (fillFn: byte[] -> int -> int -> bool)
    : HvCapResult<EntropyCap> =
    if maxBytesPerFill <= 0 || quotaBytes < 0L then Err InvalidArg
    else
        Ok {
            RevNode = createRootRevocation ()
            MaxBytesPerFill = maxBytesPerFill
            RemainingQuotaBytes = quotaBytes
            RefillLimitBytes = quotaBytes
            FillFn = fillFn
            BytesIssued = 0L
        }

/// Create a deterministic/seeded pure-F# CSPRNG-style stream EntropyCap (useful for
/// HOST_TEST and fallback seeding; uses SplitMix64 mixing state local to the cap).
let createStreamEntropyCap (seed: uint64) (maxBytesPerFill: int) (quotaBytes: int64) : HvCapResult<EntropyCap> =
    let state = [| if seed = 0UL then 0x9E3779B97F4A7C15UL else seed |]
    let nextWord () =
        state.[0] <- state.[0] + 0x9E3779B97F4A7C15UL
        let mutable z = state.[0]
        z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
        z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
        z ^^^ (z >>> 31)
    let fill (dst: byte[]) (offset: int) (len: int) =
        let mutable i = 0
        while i < len do
            let w = nextWord ()
            let mutable b = 0
            while b < 8 && i < len do
                dst.[offset + i] <- byte ((w >>> (b * 8)) &&& 0xFFUL)
                i <- i + 1
                b <- b + 1
        true
    createEntropyCap maxBytesPerFill quotaBytes fill

#if !HOST_TEST
/// Create a Ring-0 kernel EntropyCap backed by Crypto.cryptoRandom (hardware RDRAND/RDSEED
/// or kernel CSPRNG) with explicit per-fill cap and quota, zero ambient device access.
let createKernelEntropyCap (maxBytesPerFill: int) (quotaBytes: int64) : HvCapResult<EntropyCap> =
    let seed = uint64 (cycles ()) ^^^ 0x517CC1B727220A95UL
    let state = [| if seed = 0UL then 0x9E3779B97F4A7C15UL else seed |]
    let nextMix () =
        state.[0] <- state.[0] + 0x9E3779B97F4A7C15UL + uint64 (cycles ())
        let mutable z = state.[0]
        z <- (z ^^^ (z >>> 30)) * 0xBF58476D1CE4E5B9UL
        z <- (z ^^^ (z >>> 27)) * 0x94D049BB133111EBUL
        z ^^^ (z >>> 31)
    let fill (dst: byte[]) (offset: int) (len: int) =
        // Use a single small stack/page scratch buffer when hardware RNG is available,
        // mixed with cycle-derived SplitMix64 so we never fail on platforms without RDRAND.
        let scratch = pageAllocK ()
        let mutable pos = 0
        if not (kIsNull scratch) then
            while pos < len do
                let chunk = min (len - pos) 4096
                let hwOk = Crypto.cryptoRandom scratch chunk = 0
                if hwOk then
                    let mutable i = 0
                    while i < chunk do
                        dst.[offset + pos + i] <- byte (kRd8 scratch (i * 1<bytes>))
                        i <- i + 1
                else
                    let mutable i = 0
                    while i < chunk do
                        let w = nextMix ()
                        let mutable b = 0
                        while b < 8 && i < chunk do
                            dst.[offset + pos + i] <- byte ((w >>> (b * 8)) &&& 0xFFUL)
                            i <- i + 1
                            b <- b + 1
                pos <- pos + chunk
            pageFreeK scratch
            true
        else
            while pos < len do
                let w = nextMix ()
                let mutable b = 0
                while b < 8 && pos < len do
                    dst.[offset + pos] <- byte ((w >>> (b * 8)) &&& 0xFFUL)
                    pos <- pos + 1
                    b <- b + 1
            true
    createEntropyCap maxBytesPerFill quotaBytes fill
#endif

let fillEntropy (cap: EntropyCap) (dst: byte[]) (offset: int) (len: int) : HvCapResult<int> =
    if not (entropyIsLive cap) then Err Revoked
    elif len < 0 || offset < 0 || offset > dst.Length - len then Err InvalidArg
    elif len = 0 then Ok 0
    elif cap.RemainingQuotaBytes <= 0L then Err RateLimited
    else
        let byFill = if len < cap.MaxBytesPerFill then len else cap.MaxBytesPerFill
        let byQuota =
            if int64 byFill <= cap.RemainingQuotaBytes then byFill
            else int cap.RemainingQuotaBytes
        if byQuota <= 0 then Err RateLimited
        elif not (cap.FillFn dst offset byQuota) then Err BackingError
        else
            cap.RemainingQuotaBytes <- cap.RemainingQuotaBytes - int64 byQuota
            cap.BytesIssued <- cap.BytesIssued + int64 byQuota
            Ok byQuota

let refillEntropyQuota (cap: EntropyCap) (addBytes: int64) : HvCapResult<unit> =
    if not (entropyIsLive cap) then Err Revoked
    elif addBytes < 0L then Err InvalidArg
    else
        let next = cap.RemainingQuotaBytes + addBytes
        cap.RemainingQuotaBytes <- if next > cap.RefillLimitBytes then cap.RefillLimitBytes else next
        Ok ()

/// Monotonically attenuate an EntropyCap with a tighter per-fill cap & quota.
let attenuateEntropy (parent: EntropyCap) (subMaxPerFill: int) (subQuota: int64) : HvCapResult<EntropyCap> =
    if not (entropyIsLive parent) then Err Revoked
    elif subMaxPerFill <= 0 || subQuota < 0L || subMaxPerFill > parent.MaxBytesPerFill || subQuota > parent.RefillLimitBytes then
        Err NonMonotonicAttenuation
    else
        match deriveRevocationChild parent.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            let fill (dst: byte[]) (offset: int) (len: int) =
                match fillEntropy parent dst offset len with
                | Ok n -> n = len
                | Err _ -> false
            Ok {
                RevNode = childRev
                MaxBytesPerFill = subMaxPerFill
                RemainingQuotaBytes = subQuota
                RefillLimitBytes = subQuota
                FillFn = fill
                BytesIssued = 0L
            }

// ============================================================================
// In-Memory Mock VmSpace Backend (for out-of-VMM litmus tests — zero VMX/SVM!)
// ============================================================================

type MockMappedPage = {
    Gpa: int64<guestpa>
    Frame: byte[]
    Writable: bool
}

type MockVmSpaceHost = {
    Ram: byte[]
    PageResident: bool[]
    ShmPages: ResizeArray<MockMappedPage>
    IrqCounts: int[]
    mutable ReclaimedPages: int
    mutable RestoredPages: int
    mutable ReclaimedHugepages: int
    mutable Reclaimed4KPages: int
    mutable RestoredHugepages: int
    AccountBudget: bool
}

let private buildMockVmSpace
    (vmId: int)
    (ramBytes: int)
    (initialResidentBytes: int)
    (accountBudget: bool)
    (budget: MemBudgetCap)
    : HvCapResult<VmSpaceCap * MockVmSpaceHost> =
    if ramBytes <= 0 || (ramBytes &&& (PageSize - 1)) <> 0 ||
       initialResidentBytes < 0 || initialResidentBytes > ramBytes ||
       (initialResidentBytes &&& (PageSize - 1)) <> 0 then
        Err InvalidArg
    else
        let charged =
            if accountBudget && initialResidentBytes > 0 then
                match chargeBudget budget (int64 initialResidentBytes) with
                | MemResult.Ok () -> Ok ()
                | MemResult.Err e -> Err (mapMemError e)
            else Ok ()
        match charged with
        | Err e -> Err e
        | Ok () ->
            let totalPages = ramBytes / PageSize
            let initPages = initialResidentBytes / PageSize
            let resident = Array.init totalPages (fun i -> i < initPages)
            let host : MockVmSpaceHost = {
                Ram = Array.zeroCreate<byte> ramBytes
                PageResident = resident
                ShmPages = ResizeArray<MockMappedPage>()
                IrqCounts = Array.zeroCreate<int> 256
                ReclaimedPages = 0
                RestoredPages = 0
                ReclaimedHugepages = 0
                Reclaimed4KPages = 0
                RestoredHugepages = 0
                AccountBudget = accountBudget
            }
            let dmaOps : DmaOps = {
                ReadBytes = fun gpa dst dstOff len ->
                    let start = int (int64 gpa)
                    if start < 0 || start > host.Ram.Length - len then Err OutOfBounds
                    else
                        let mutable i = 0
                        while i < len do
                            dst.[dstOff + i] <- host.Ram.[start + i]
                            i <- i + 1
                        Ok ()
                WriteBytes = fun gpa src srcOff len ->
                    let start = int (int64 gpa)
                    if start < 0 || start > host.Ram.Length - len then Err OutOfBounds
                    else
                        let mutable i = 0
                        while i < len do
                            host.Ram.[start + i] <- src.[srcOff + i]
                            i <- i + 1
                        Ok ()
            }
            let mapShm (baseGpa: int64<guestpa>) (region: MemRegionCap) : HvCapResult<unit> =
                match MemRegionCap.guestMockFrames region with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok frames ->
                    let mutable i = 0
                    while i < frames.Length do
                        let pageGpa = guestPA (int64 baseGpa + int64 i * PageSize64)
                        host.ShmPages.Add { Gpa = pageGpa; Frame = frames.[i]; Writable = region.Rights.Write }
                        i <- i + 1
                    Ok ()
            let unmapShm (baseGpa: int64<guestpa>) (len: int64<bytes>) : unit =
                let lo = int64 baseGpa
                let hi = lo + int64 len
                let mutable i = host.ShmPages.Count - 1
                while i >= 0 do
                    let g = int64 host.ShmPages.[i].Gpa
                    if g >= lo && g < hi then host.ShmPages.RemoveAt i
                    i <- i - 1
            let raiseIrq (vec: int) =
                if vec >= 0 && vec < host.IrqCounts.Length then
                    host.IrqCounts.[vec] <- host.IrqCounts.[vec] + 1
            let reclaimPages (b: MemBudgetCap) (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
                let bytesTotal = int64 pageCount * PageSize64
                let start = int64 gpaStart
                if start < 0L || pageCount <= 0 || start > int64 ramBytes || bytesTotal > int64 ramBytes - start then
                    Err OutOfBounds
                else
                    let firstPage = int (start / PageSize64)
                    let mutable newlyReclaimed = 0
                    let mutable p = 0
                    while p < pageCount do
                        let pgIdx = firstPage + p
                        if host.PageResident.[pgIdx] then
                            host.PageResident.[pgIdx] <- false
                            let baseOff = pgIdx * PageSize
                            let mutable i = 0
                            while i < PageSize do
                                host.Ram.[baseOff + i] <- 0uy
                                i <- i + 1
                            newlyReclaimed <- newlyReclaimed + 1
                        p <- p + 1
                    let newlyBytes = int64 newlyReclaimed * PageSize64
                    if accountBudget && newlyBytes > 0L then
                        creditBudget b newlyBytes |> ignore
                    host.ReclaimedPages <- host.ReclaimedPages + newlyReclaimed
                    host.Reclaimed4KPages <- host.Reclaimed4KPages + newlyReclaimed
                    Ok newlyBytes
            let reclaimHugepage (b: MemBudgetCap) (gpaStart: int64<guestpa>) : HvCapResult<int64> =
                let start = int64 gpaStart
                if start < 0L || (start &&& (HugePageSize64 - 1L)) <> 0L || start > int64 ramBytes || HugePageSize64 > int64 ramBytes - start then
                    Err OutOfBounds
                else
                    let firstPage = int (start / PageSize64)
                    let pagesPer2M = HugePageSize / PageSize
                    let mutable allResident = true
                    let mutable p = 0
                    while p < pagesPer2M && allResident do
                        if not host.PageResident.[firstPage + p] then allResident <- false
                        p <- p + 1
                    if allResident then
                        let mutable i = 0
                        while i < pagesPer2M do
                            host.PageResident.[firstPage + i] <- false
                            i <- i + 1
                        let baseOff = int start
                        let mutable o = 0
                        while o < HugePageSize do
                            host.Ram.[baseOff + o] <- 0uy
                            o <- o + 1
                        if accountBudget then
                            creditBudget b HugePageSize64 |> ignore
                        host.ReclaimedPages <- host.ReclaimedPages + pagesPer2M
                        host.ReclaimedHugepages <- host.ReclaimedHugepages + 1
                        Ok HugePageSize64
                    else
                        reclaimPages b gpaStart pagesPer2M
            let restorePages (b: MemBudgetCap) (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
                let bytesTotal = int64 pageCount * PageSize64
                let start = int64 gpaStart
                if start < 0L || pageCount <= 0 || start > int64 ramBytes || bytesTotal > int64 ramBytes - start then
                    Err OutOfBounds
                else
                    let firstPage = int (start / PageSize64)
                    let mutable newlyNeeded = 0
                    let mutable p = 0
                    while p < pageCount do
                        if not host.PageResident.[firstPage + p] then newlyNeeded <- newlyNeeded + 1
                        p <- p + 1
                    let neededBytes = int64 newlyNeeded * PageSize64
                    let chargeOk =
                        if accountBudget && neededBytes > 0L then
                            match chargeBudget b neededBytes with
                            | MemResult.Ok () -> Ok ()
                            | MemResult.Err e -> Err (mapMemError e)
                        else Ok ()
                    match chargeOk with
                    | Err e -> Err e
                    | Ok () ->
                        let mutable i = 0
                        while i < pageCount do
                            host.PageResident.[firstPage + i] <- true
                            i <- i + 1
                        host.RestoredPages <- host.RestoredPages + newlyNeeded
                        Ok neededBytes
            let restoreHugepage (b: MemBudgetCap) (gpaStart: int64<guestpa>) : HvCapResult<int64> =
                let start = int64 gpaStart
                if start < 0L || (start &&& (HugePageSize64 - 1L)) <> 0L || start > int64 ramBytes || HugePageSize64 > int64 ramBytes - start then
                    Err OutOfBounds
                else
                    let firstPage = int (start / PageSize64)
                    let pagesPer2M = HugePageSize / PageSize
                    let mutable newlyNeeded = 0
                    let mutable p = 0
                    while p < pagesPer2M do
                        if not host.PageResident.[firstPage + p] then newlyNeeded <- newlyNeeded + 1
                        p <- p + 1
                    let neededBytes = int64 newlyNeeded * PageSize64
                    let chargeOk =
                        if accountBudget && neededBytes > 0L then
                            match chargeBudget b neededBytes with
                            | MemResult.Ok () -> Ok ()
                            | MemResult.Err e -> Err (mapMemError e)
                        else Ok ()
                    match chargeOk with
                    | Err e -> Err e
                    | Ok () ->
                        let mutable i = 0
                        while i < pagesPer2M do
                            host.PageResident.[firstPage + i] <- true
                            i <- i + 1
                        host.RestoredPages <- host.RestoredPages + newlyNeeded
                        if newlyNeeded = pagesPer2M then
                            host.RestoredHugepages <- host.RestoredHugepages + 1
                        Ok neededBytes
            let backend : VmSpaceBackend = {
                RamBytes = int64 ramBytes * 1L<bytes>
                DmaOps = dmaOps
                MapShmPages = mapShm
                UnmapShmPages = unmapShm
                RaiseIrq = raiseIrq
                ReclaimPages = reclaimPages
                RestorePages = restorePages
                ReclaimHugepage = reclaimHugepage
                RestoreHugepage = restoreHugepage
            }
            match createVmSpace vmId budget backend with
            | Err e ->
                if accountBudget && initialResidentBytes > 0 then
                    creditBudget budget (int64 initialResidentBytes) |> ignore
                Err e
            | Ok space -> Ok (space, host)

let createMockVmSpace
    (vmId: int)
    (ramBytes: int)
    (budget: MemBudgetCap)
    : HvCapResult<VmSpaceCap * MockVmSpaceHost> =
    buildMockVmSpace vmId ramBytes ramBytes false budget

/// Create a budget-accounted elastic mock VmSpace where `initialResidentBytes`
/// is charged to `budget` upfront, every reclaim credits `budget.CurrentBytes`
/// (with 2 MiB hugepage vs 4 KiB tracking and zero double-crediting), and every
/// restore/plug enforces `budget.MaxBytes` across the budget tree.
let createElasticMockVmSpace
    (vmId: int)
    (ramBytes: int)
    (initialResidentBytes: int)
    (budget: MemBudgetCap)
    : HvCapResult<VmSpaceCap * MockVmSpaceHost> =
    buildMockVmSpace vmId ramBytes initialResidentBytes true budget

/// Read bytes from a mapped SHM page in a MockVmSpaceHost (for test verification).
let mockShmReadByte (host: MockVmSpaceHost) (gpa: int64<guestpa>) : byte option =
    let pageGpa = int64 gpa &&& ~~~(PageSize64 - 1L)
    let pageOff = int (int64 gpa &&& (PageSize64 - 1L))
    let mutable found = None
    let mutable i = 0
    while i < host.ShmPages.Count && found.IsNone do
        if int64 host.ShmPages.[i].Gpa = pageGpa then
            found <- Some host.ShmPages.[i].Frame.[pageOff]
        i <- i + 1
    found

/// Read a contiguous guest byte range across mapped SHM pages in a MockVmSpaceHost.
let mockShmReadBytes (host: MockVmSpaceHost) (gpa: int64<guestpa>) (len: int) : byte[] option =
    if len < 0 then None
    elif len = 0 then Some [||]
    else
        let out = Array.zeroCreate<byte> len
        let mutable ok = true
        let mutable i = 0
        while i < len && ok do
            match mockShmReadByte host (guestPA (int64 gpa + int64 i)) with
            | Some b ->
                out.[i] <- b
                i <- i + 1
            | None -> ok <- false
        if ok then Some out else None

/// Write a byte to a mapped SHM page in a MockVmSpaceHost.
/// Enforces ReadOnly EPT write-protection: returns Err Denied if the mapped page is ReadOnly!
let mockShmWriteByte (host: MockVmSpaceHost) (gpa: int64<guestpa>) (value: byte) : HvCapResult<unit> =
    let pageGpa = int64 gpa &&& ~~~(PageSize64 - 1L)
    let pageOff = int (int64 gpa &&& (PageSize64 - 1L))
    let mutable foundIdx = -1
    let mutable i = 0
    while i < host.ShmPages.Count && foundIdx < 0 do
        if int64 host.ShmPages.[i].Gpa = pageGpa then foundIdx <- i
        i <- i + 1
    if foundIdx < 0 then Err OutOfBounds
    elif not host.ShmPages.[foundIdx].Writable then Err Denied
    else
        host.ShmPages.[foundIdx].Frame.[pageOff] <- value
        Ok ()

#if !HOST_TEST
// ============================================================================
// Ring-0 Kernel Adapters (wrapping live VM EPT/NPT + GuestDmaView + HvMsi)
// ============================================================================

/// Wrap a Ring-0 backend worker's GuestDmaView (bqTicket) as a DmaViewCap so
/// pure capability devices (like virtio-rng) run identically in Ring-0 workers!
let ofKernelBqDma (bq: KPtr) (maxRamBytes: int64<bytes>) (rights: DmaRights) : DmaViewCap =
    let rev = createRootRevocation ()
    let ops : DmaOps = {
        ReadBytes = fun gpa dst dstOff len ->
            let ok =
                bqTransferArray bq GuestDmaDirection.GuestDmaRead dst (fun visit ->
                    visit (int64 gpa) dstOff len)
            if ok then Ok () else Err OutOfBounds
        WriteBytes = fun gpa src srcOff len ->
            let ok =
                bqTransferArray bq GuestDmaDirection.GuestDmaWrite src (fun visit ->
                    visit (int64 gpa) srcOff len)
            if ok then Ok () else Err OutOfBounds
    }
    { Generation = rev.Generation
      GpaStart = guestPA 0L
      GpaLen = maxRamBytes
      Rights = rights
      IommuDomain = None
      RevNode = rev
      Ops = ops }

/// Wrap a Ring-0 VMM-owned VM block as a VmSpaceCap with real EPT/NPT SHM BAR
/// mapping/unmapping (hvNptMap4K / hvNptUnmap4K) and MSI-X IRQ injection!
let createKernelVmSpace (vm: KPtr) (slotForIrq: int) (budget: MemBudgetCap) : HvCapResult<VmSpaceCap> =
    let vmId = int (kRd64 vm (VM_ID * 1<bytes>))
    let vendor = int (kRd64 vm (VM_VENDOR * 1<bytes>))
    let root = kvaOfPaddr (paddrOf (kRd64 vm (VM_NPTROOT * 1<bytes>)))
    let ramSize = kRd64 vm (VM_RAMSIZE * 1<bytes>)
    let dmaOps : DmaOps = {
        ReadBytes = fun gpa dst dstOff len ->
            let mutable moved = 0
            let mutable ok = true
            while moved < len && ok do
                let at = int64 gpa + int64 moved
                let span = int (min (int64 (len - moved)) (0x200000L - (at &&& 0x1FFFFFL)))
                let h = hvVmRamHost vm (guestPA at) (int64 span * 1L<bytes>)
                if kIsNull h then ok <- false
                else
                    let mutable i = 0
                    while i < span do
                        dst.[dstOff + moved + i] <- byte (kRd8 h (i * 1<bytes>))
                        i <- i + 1
                    moved <- moved + span
            if ok then Ok () else Err OutOfBounds
        WriteBytes = fun gpa src srcOff len ->
            let mutable moved = 0
            let mutable ok = true
            while moved < len && ok do
                let at = int64 gpa + int64 moved
                let span = int (min (int64 (len - moved)) (0x200000L - (at &&& 0x1FFFFFL)))
                let h = hvVmRamHost vm (guestPA at) (int64 span * 1L<bytes>)
                if kIsNull h then ok <- false
                else
                    kCopyArrayBytes h src (srcOff + moved) span
                    moved <- moved + span
            if ok then Ok () else Err OutOfBounds
    }
    let mapShm (baseGpa: int64<guestpa>) (region: MemRegionCap) : HvCapResult<unit> =
        match MemRegionCap.guestPhysFrames region with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok frames ->
            let mutable i = 0
            let mutable ok = true
            while i < frames.Length && ok do
                let g = int64 baseGpa + int64 i * PageSize64
                let rc =
                    if region.Rights.Write then hvNptMap4K vendor root g frames.[i]
                    else hvNptMap4KRo vendor root g frames.[i]
                if rc <> 1 then ok <- false
                else i <- i + 1
            if ok then Ok ()
            else
                let mutable j = 0
                while j < i do
                    hvNptUnmap4K vendor root (int64 baseGpa + int64 j * PageSize64) |> ignore
                    j <- j + 1
                Err BackingError
    let unmapShm (baseGpa: int64<guestpa>) (len: int64<bytes>) : unit =
        let count = int (int64 len / PageSize64)
        let mutable i = 0
        while i < count do
            hvNptUnmap4K vendor root (int64 baseGpa + int64 i * PageSize64) |> ignore
            i <- i + 1
    let raiseIrq (vec: int) =
        if hvMsixEnabled vm slotForIrq then hvMsiRaise vm slotForIrq vec
        else pciSetIntx vm slotForIrq true
    let reclaimPages (b: MemBudgetCap) (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
        let mutable i = 0
        let mutable reclaimed = 0L
        let mutable lastGuestChunkBase = -1L
        while i < pageCount do
            let g = int64 gpaStart + int64 i * PageSize64
            let old = hvNptUnmap4K vendor root g
            if int64 old <> 0L then
                if not (pageTryFreeK (kvaOfPaddr old)) then
                    lastGuestChunkBase <- int64 old &&& ~~~0x1FFFFFL
                    if hvNptPruneEmptyPt root g then
                        pageFreeGuestRamP (paddrOf lastGuestChunkBase)
                reclaimed <- reclaimed + PageSize64
            i <- i + 1
        if reclaimed > 0L then creditBudget b reclaimed |> ignore
        Ok reclaimed
    let reclaimHugepage (b: MemBudgetCap) (gpaStart: int64<guestpa>) : HvCapResult<int64> =
        let g = int64 gpaStart
        let old2M = hvNptUnmap2M vendor root g
        if int64 old2M <> 0L then
            pageFreeGuestRamP old2M
            creditBudget b HugePageSize64 |> ignore
            Ok HugePageSize64
        else
            reclaimPages b gpaStart 512
    let restorePages (b: MemBudgetCap) (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
        let wantBytes = int64 pageCount * PageSize64
        match chargeBudget b wantBytes with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok () ->
            let mutable i = 0
            let mutable ok = true
            while i < pageCount && ok do
                let p = pageAllocK ()
                if kIsNull p then ok <- false
                else
                    kZero p pageBytes
                    if hvNptMap4K vendor root (int64 gpaStart + int64 i * PageSize64) (paddrOfKva p) <> 1 then
                        pageFreeK p
                        ok <- false
                    else i <- i + 1
            if ok then Ok wantBytes
            else
                let mutable j = 0
                while j < i do
                    let old = hvNptUnmap4K vendor root (int64 gpaStart + int64 j * PageSize64)
                    if int64 old <> 0L then pageFreeK (kvaOfPaddr old)
                    j <- j + 1
                creditBudget b wantBytes |> ignore
                Err BackingError
    let restoreHugepage (b: MemBudgetCap) (gpaStart: int64<guestpa>) : HvCapResult<int64> =
        match chargeBudget b HugePageSize64 with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok () ->
            let chunk = pageAllocGuestRamP ()
            if int64 chunk = 0L then
                creditBudget b HugePageSize64 |> ignore
                Err BackingError
            else
                kZero (kvaOfPaddr chunk) 0x200000<bytes>
                if hvNptMap2M vendor root (int64 gpaStart) chunk <> 1 then
                    pageFreeGuestRamP chunk
                    creditBudget b HugePageSize64 |> ignore
                    Err BackingError
                else Ok HugePageSize64
    let backend : VmSpaceBackend = {
        RamBytes = ramSize * 1L<bytes>
        DmaOps = dmaOps
        MapShmPages = mapShm
        UnmapShmPages = unmapShm
        RaiseIrq = raiseIrq
        ReclaimPages = reclaimPages
        RestorePages = restorePages
        ReclaimHugepage = reclaimHugepage
        RestoreHugepage = restoreHugepage
    }
    createVmSpace vmId budget backend

/// Create a standalone Ring-0 VmSpaceReclaimCap on a worker's own private heap,
/// strictly bounded to `[0, ramBytes)` and backed by real `hvNptUnmap2M` (whole
/// 2 MiB hugepage reclaim) and `hvNptUnmap4K` (4 KiB fallback).
let createKernelReclaimCap
    (vendor: int)
    (nptRoot: PAddr)
    (ramBytes: int64)
    (budget: MemBudgetCap)
    : HvCapResult<VmSpaceReclaimCap> =
    if not (isBudgetLive budget) then Err Revoked
    elif int64 nptRoot <= 0L || ramBytes <= 0L || (ramBytes &&& (PageSize64 - 1L)) <> 0L then Err InvalidArg
    else
        let root = kvaOfPaddr nptRoot
        match deriveRevocationChild budget.RevNode with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok childRev ->
            let reclaim4K (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
                let mutable i = 0
                let mutable reclaimed = 0L
                while i < pageCount do
                    let g = int64 gpaStart + int64 i * PageSize64
                    let old = hvNptUnmap4K vendor root g
                    if int64 old <> 0L then
                        if not (pageTryFreeK (kvaOfPaddr old)) then
                            let chunkBase = int64 old &&& ~~~0x1FFFFFL
                            if hvNptPruneEmptyPt root g then
                                pageFreeGuestRamP (paddrOf chunkBase)
                        reclaimed <- reclaimed + PageSize64
                    i <- i + 1
                if reclaimed > 0L then creditBudget budget reclaimed |> ignore
                Ok reclaimed
            let reclaim2M (gpaStart: int64<guestpa>) : HvCapResult<int64> =
                let g = int64 gpaStart
                let old2M = hvNptUnmap2M vendor root g
                if int64 old2M <> 0L then
                    pageFreeGuestRamP old2M
                    creditBudget budget HugePageSize64 |> ignore
                    Ok HugePageSize64
                else
                    reclaim4K gpaStart 512
            let restore4K (gpaStart: int64<guestpa>) (pageCount: int) : HvCapResult<int64> =
                let wantBytes = int64 pageCount * PageSize64
                match chargeBudget budget wantBytes with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok () ->
                    let mutable i = 0
                    let mutable ok = true
                    while i < pageCount && ok do
                        let p = pageAllocK ()
                        if kIsNull p then ok <- false
                        else
                            kZero p pageBytes
                            if hvNptMap4K vendor root (int64 gpaStart + int64 i * PageSize64) (paddrOfKva p) <> 1 then
                                pageFreeK p
                                ok <- false
                            else i <- i + 1
                    if ok then Ok wantBytes
                    else
                        let mutable j = 0
                        while j < i do
                            let old = hvNptUnmap4K vendor root (int64 gpaStart + int64 j * PageSize64)
                            if int64 old <> 0L then pageFreeK (kvaOfPaddr old)
                            j <- j + 1
                        creditBudget budget wantBytes |> ignore
                        Err BackingError
            let restore2M (gpaStart: int64<guestpa>) : HvCapResult<int64> =
                match chargeBudget budget HugePageSize64 with
                | MemResult.Err e -> Err (mapMemError e)
                | MemResult.Ok () ->
                    let chunk = pageAllocGuestRamP ()
                    if int64 chunk = 0L then
                        creditBudget budget HugePageSize64 |> ignore
                        Err BackingError
                    else
                        kZero (kvaOfPaddr chunk) 0x200000<bytes>
                        if hvNptMap2M vendor root (int64 gpaStart) chunk <> 1 then
                            pageFreeGuestRamP chunk
                            creditBudget budget HugePageSize64 |> ignore
                            Err BackingError
                        else Ok HugePageSize64
            Ok {
                Budget = budget
                RamBytes = ramBytes * 1L<bytes>
                RevNode = childRev
                ReclaimPagesFn = reclaim4K
                RestorePagesFn = restore4K
                ReclaimHugepageFn = reclaim2M
                RestoreHugepageFn = restore2M
                ReclaimedBytes = 0L
                ReclaimedHugepages = 0
                Reclaimed4KPages = 0
                RestoredHugepages = 0
            }

/// Create a standalone Ring-0 ShmWindowCap on a worker's own private Cheney heap,
/// strictly bounded to `[baseGpa, baseGpa + maxBytes)` and backed by real
/// `hvNptMap4K` / `hvNptMap4KRo` / `hvNptUnmap4K` EPT/NPT leaf mappings.
let createKernelShmWindow
    (vendor: int)
    (nptRoot: PAddr)
    (barSlot: int)
    (baseGpa: int64<guestpa>)
    (maxBytes: int64<bytes>)
    : HvCapResult<ShmWindowCap> =
    let maxRaw = int64 maxBytes
    if int64 nptRoot <= 0L || maxRaw <= 0L || (maxRaw &&& (PageSize64 - 1L)) <> 0L || (int64 baseGpa &&& (PageSize64 - 1L)) <> 0L then
        Err InvalidArg
    else
        let root = kvaOfPaddr nptRoot
        let rev = createRootRevocation ()
        let mapPages (gpa: int64<guestpa>) (region: MemRegionCap) : HvCapResult<unit> =
            match MemRegionCap.guestPhysFrames region with
            | MemResult.Err e -> Err (mapMemError e)
            | MemResult.Ok frames ->
                let mutable i = 0
                let mutable ok = true
                while i < frames.Length && ok do
                    let g = int64 gpa + int64 i * PageSize64
                    let rc =
                        if region.Rights.Write then hvNptMap4K vendor root g frames.[i]
                        else hvNptMap4KRo vendor root g frames.[i]
                    if rc <> 1 then ok <- false
                    else i <- i + 1
                if ok then Ok ()
                else
                    let mutable j = 0
                    while j < i do
                        hvNptUnmap4K vendor root (int64 gpa + int64 j * PageSize64) |> ignore
                        j <- j + 1
                    Err BackingError
        let unmapPages (gpa: int64<guestpa>) (len: int64<bytes>) : unit =
            let count = int (int64 len / PageSize64)
            let mutable i = 0
            while i < count do
                hvNptUnmap4K vendor root (int64 gpa + int64 i * PageSize64) |> ignore
                i <- i + 1
        let win : ShmWindowCap = {
            BarSlot = barSlot
            BaseGpa = baseGpa
            MaxBytes = maxBytes
            RevNode = rev
            Mappings = ResizeArray<ShmMappingEntry>()
            MapRegionPages = mapPages
            UnmapRegionPages = unmapPages
        }
        match registerRevocationHook rev (fun () -> shmUnmapAllEntries win) with
        | MemResult.Err e -> Err (mapMemError e)
        | MemResult.Ok () -> Ok win
#endif

// ============================================================================
// Non-Special VmSpec & PciDeviceFactory (zero ambient host lookups)
// ============================================================================

type PciDeviceKind =
    | VirtioRng of EntropyCap
    | VirtioBalloon
    | VirtioMem
    | VirtioConsole
    | VirtioBlock
    | VirtioNet
    | VirtioGpu
    | VirtioInput of int
    | VirtioSound
    | VirtioVsock of uint64
    | VirtioFs of string
    | VirtioPmem of MemRegionCap
    | VirtioMedia of string
    | CustomPciDevice of string

type PciDeviceFactory = {
    Name: string
    Kind: PciDeviceKind
    NeedsShmBar: bool
    ShmBarBytes: int64<bytes>
    Instantiate: PciSlotCap -> HvCapResult<unit>
}

type VmSpec = {
    VmId: int
    VcpuCount: int
    Budget: MemBudgetCap
    UseVirtioPci: bool
    Devices: PciDeviceFactory list
}
