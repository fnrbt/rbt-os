module NtPrivate

open Units
open Page
open NtStatus

let arenaBase : UserVa = umUserWindowBase + 0x100000L<userva>
let arenaPages = 64
let arenaSize = arenaPages * pageBytes
let private pageStride = int64 pageBytes * 1L<userva>

let memCommit = 0x1000
let memReserve = 0x2000
let pageReadOnly = 0x02
let pageReadWrite = 0x04

let conflictingAddresses = -1073741800<status> // STATUS_CONFLICTING_ADDRESSES
let notCommitted = -1073741779<status> // STATUS_NOT_COMMITTED
let invalidPageProtection = -1073741755<status> // STATUS_INVALID_PAGE_PROTECTION
let freeVmNotAtBase = -1073741665<status> // STATUS_FREE_VM_NOT_AT_BASE
let memoryNotAllocated = -1073741664<status> // STATUS_MEMORY_NOT_ALLOCATED

// Immutable after publication. Zero is reserved/unbacked; nonzero is a
// validated read-only or writable protection, always NX.
type private AccessMap = byte[]

type Arena = private {
    Base: UserVa
    Owners: int[] // Zero means free; otherwise the reservation's first index + 1.
    mutable Access: AccessMap
    mutable Revision: int64
}

type Plan = private {
    Arena: Arena
    Revision: int64
    First: int
    Count: int
    OwnerAfter: int // Negative means the reservation is unchanged.
    Before: AccessMap
    After: AccessMap
}

[<Struct>]
type PageChange = { Address: UserVa; Before: int; After: int }

let private createArena baseVa count : Arena =
    { Base = baseVa; Owners = Array.zeroCreate count; Access = Array.zeroCreate count; Revision = 0L }

let newArena () = createArena arenaBase arenaPages

// Keep the desktop arena below NLS at +14 MiB; display pages start at +32 MiB.
// Kernel32 reserves 65535 movable handle slots but commits them a page at a time.
let desktopArena () = createArena (umUserWindowBase + 0x400000L<userva>) 2048
let capacity (arena: Arena) = arena.Owners.Length * pageBytes

let private protectionStatus (protection: int) : int<status> =
    // This arena is for data; there is no executable authority to request.
    if protection = pageReadOnly || protection = pageReadWrite then success
    elif protection = 0x10 || protection = 0x20 then accessDenied
    else invalidPageProtection // Reject W+X, no-access, write-copy and modifiers.

let private protectionAt (access: AccessMap) index = int access.[index]

let private withProtection (previous: AccessMap) first count protection missingOnly =
    let mutable after = previous
    let mutable copied = false
    for i = first to first + count - 1 do
        let old = protectionAt previous i
        if old <> protection && (not missingOnly || old = 0) then
            if not copied then
                after <- Array.copy previous
                copied <- true
            after.[i] <- byte protection
    after

let private pageAddress (arena: Arena) (index: int) : UserVa = arena.Base + int64 index * pageStride

let private failure (status: int<status>) : struct (int<status> * Plan option) = struct (status, None)

let private planned (arena: Arena) (first: int) (count: int) (ownerAfter: int) (after: AccessMap)
                   : struct (int<status> * Plan option) =
    let plan = {
        Arena = arena
        Revision = arena.Revision
        First = first
        Count = count
        OwnerAfter = ownerAfter
        Before = arena.Access
        After = after
    }
    struct (success, Some plan)

// Fixed reservations take a page-aligned base. Commit/protect cover all pages
// touched by the supplied bytes. Reject before narrowing or adding arbitrary VAs.
let private range (arena: Arena) (address: UserVa) (size: int<bytes>) (aligned: bool) : struct (int * int) =
    if address < arena.Base || address >= pageAddress arena arena.Owners.Length || size <= 0<bytes> then struct (-1, 0)
    else
        let offset = int (address - arena.Base) * 1<bytes>
        if size > capacity arena - offset || (aligned && offset % pageBytes <> 0<bytes>) then struct (-1, 0)
        else
            let first = offset / pageBytes
            let last = (offset + size - 1<bytes>) / pageBytes
            struct (first, last - first + 1)

let private oneReservation (arena: Arena) (first: int) (count: int) : bool =
    // A nonzero owner appears only along the single contiguous reservation.
    let owner = arena.Owners.[first]
    owner <> 0 && arena.Owners.[first + count - 1] = owner

let private firstFit (arena: Arena) (count: int) : int =
    let mutable i = 0
    let mutable run = 0
    while i < arena.Owners.Length && run < count do
        if arena.Owners.[i] = 0 then run <- run + 1 else run <- 0
        i <- i + 1
    if run = count then i - count else -1

let private planReservation (arena: Arena) (address: UserVa) (size: int<bytes>) (protection: int)
                            : struct (int<status> * Plan option) =
    let choose = address = 0L<userva>
    let struct (requested, count) = range arena (if choose then arena.Base else address) size true
    if requested < 0 then failure invalidParameter
    else
        let first = if choose then firstFit arena count else requested
        if first < 0 then failure noResources
        else
            let finish = first + count
            let mutable i = if choose then finish else first
            while i < finish && arena.Owners.[i] = 0 do i <- i + 1
            if i <> finish then failure conflictingAddresses
            else
                let after =
                    if protection = 0 then arena.Access
                    else withProtection arena.Access first count protection false
                planned arena first count (first + 1) after

// MEM_RESERVE has no backing; MEM_RESERVE|MEM_COMMIT plans both atomically.
// MEM_COMMIT alone only backs missing pages inside one existing reservation;
// already committed pages retain both contents and protection.
let planAllocate (arena: Arena) (address: UserVa) (size: int<bytes>) (allocationType: int) (protection: int)
                 : struct (int<status> * Plan option) =
    let code = protectionStatus protection
    if code <> success then failure code
    elif allocationType = memReserve then planReservation arena address size 0
    elif allocationType = (memReserve ||| memCommit) then planReservation arena address size protection
    elif allocationType <> memCommit then failure invalidParameter
    else
        let struct (first, count) = range arena address size false
        if first < 0 then failure invalidParameter
        elif not (oneReservation arena first count) then failure conflictingAddresses
        else
            planned arena first count -1 (withProtection arena.Access first count protection true)

let planProtect (arena: Arena) (address: UserVa) (size: int<bytes>) (protection: int)
                : struct (int<status> * Plan option) =
    let code = protectionStatus protection
    let struct (first, count) = range arena address size false
    if code <> success then failure code
    elif first < 0 then failure invalidParameter
    elif not (oneReservation arena first count) then failure conflictingAddresses
    else
        let mutable i = first
        while i < first + count && arena.Access.[i] <> 0uy do i <- i + 1
        if i < first + count then failure notCommitted
        else planned arena first count -1 (withProtection arena.Access first count protection false)

// MEM_RELEASE requires the original reservation base and a zero input size.
// Reserved-but-uncommitted pages are released without any mapping changes.
let planRelease (arena: Arena) (address: UserVa) (size: int<bytes>) : struct (int<status> * Plan option) =
    let struct (first, _) = range arena address pageBytes true
    if size <> 0<bytes> || first < 0 then failure invalidParameter
    elif arena.Owners.[first] = 0 then failure memoryNotAllocated
    elif arena.Owners.[first] <> first + 1 then failure freeVmNotAtBase
    else
        let mutable finish = first + 1
        while finish < arena.Owners.Length && arena.Owners.[finish] = first + 1 do finish <- finish + 1
        let count = finish - first
        planned arena first count 0 (withProtection arena.Access first count 0 false)

let planBase (plan: Plan) : UserVa = pageAddress plan.Arena plan.First
let needsMapping (plan: Plan) = plan.OwnerAfter <= 0 || plan.After.[plan.First] <> 0uy
let planSize (plan: Plan) : int<bytes> = plan.Count * pageBytes
let planPages (plan: Plan) : int = plan.Count
let planOldProtection (plan: Plan) : int = protectionAt plan.Before plan.First

// For offsets [0, planPages). 0 = no backing. Unchanged pages need no PTE edit;
// 0 -> protection allocates zeroed backing, protection -> 0 unmaps/frees it.
// Between two nonzero values change protection without replacing the frame.
let planPage (plan: Plan) (offset: int) : PageChange =
    let index = plan.First + offset
    { Address = pageAddress plan.Arena index; Before = protectionAt plan.Before index; After = protectionAt plan.After index }

let canApply (arena: Arena) (plan: Plan) : bool =
    Addr.kptrOfObj arena = Addr.kptrOfObj plan.Arena && arena.Revision = plan.Revision

// The host serializes planning, mapper work and apply against its inactive
// guest root. Apply only after all mapper edits succeed, or discard the plan
// and roll back partial edits. Stale, replayed and cross-arena plans cannot
// update the arena. The plan's immutable snapshots remain valid for inspection.
let apply (arena: Arena) (plan: Plan) : bool =
    if not (canApply arena plan) then false
    else
        if plan.OwnerAfter >= 0 then
            for i = plan.First to plan.First + plan.Count - 1 do
                arena.Owners.[i] <- plan.OwnerAfter
        arena.Access <- plan.After
        arena.Revision <- arena.Revision + 1L
        true
