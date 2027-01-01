module NtSparse

// Sparse private VADs for one NT engine child, in [0x8100000000, 0x8300000000).
// Reservation and commitment are run metadata plus a charge. Page tables and
// zeroed frames appear only when a committed page is faulted in. The child
// root owns every table and frame; an application root only borrows PDPT entries.

#if HOST_TEST
// In-memory physical pages for scripts/test_nt_sparse.fsx. Only the kernel
// primitives are replaced; every walk below runs unchanged against them.
module HostPages =
    [<Measure>] type bytes
    [<Measure>] type paddr
    [<Measure>] type kva
    type PAddr = int64<paddr>
    type KPtr = int64<kva>

    let kptrNull : KPtr = 0L<kva>
    let umPageAddressMask = 0x000FFFFFFFFFF000L
    let umNx = 1L <<< 63
    let umLoan = 0x200L

    let frames = System.Collections.Generic.Dictionary<int64, byte[]>()
    let mutable nextFrame = 0x100000L
    let mutable allocationsLeft = System.Int32.MaxValue

    // os/page.fs owns the window and its activation.
    let pageSparseBase = 0x8100000000L
    let pageSparseLimit = 0xC100000000L
    let mutable sparseEnabled = true
    let pageSparsePdpt (i: int) : bool = sparseEnabled && i >= 4 && i < 260

    let paddrOf (raw: int64) : PAddr = raw * 1L<paddr>
    let kvaOfPaddr (p: PAddr) : KPtr = int64 p * 1L<kva>
    let paddrOfKva (k: KPtr) : PAddr = int64 k * 1L<paddr>
    let cpuIndex () = 0
    let hwReadMsr (_: int) = 0x800L
    let kernelPanic (message: string) : unit = failwith message

    // A missing key is an access to a frame that is not live.
    let kRd64 (k: KPtr) (off: int<bytes>) : int64 =
        let address = int64 k + int64 (int off)
        System.BitConverter.ToInt64 (frames.[address &&& ~~~4095L], int (address &&& 4095L))
    let kWr64 (k: KPtr) (off: int<bytes>) (value: int64) : unit =
        let address = int64 k + int64 (int off)
        System.BitConverter.GetBytes(value).CopyTo (frames.[address &&& ~~~4095L], int (address &&& 4095L))

    // Recycled memory is dirty until it is cleared.
    let umTryNewPage () : KPtr =
        if allocationsLeft <= 0 then kptrNull
        else
            allocationsLeft <- allocationsLeft - 1
            let page = nextFrame
            nextFrame <- nextFrame + 4096L
            frames.[page] <- Array.create 4096 0xA5uy
            let k : KPtr = page * 1L<kva>
            for i = 0 to 511 do kWr64 k (i * 8<bytes>) 0L
            k
    let pageFreeK (k: KPtr) : unit =
        if not (frames.Remove (int64 k)) then failwith "free of a page that is not live"

open HostPages
#else
open Units
open Addr
open Base
open Page
open Hw
open Rt
open UmSection

let private readBar i bar = pciRd32 (pciEntBdf i) ((0x10 + bar * 4) * 1<regoff>)

// False if an assigned 64-bit memory BAR can reach the window, or if the PCI
// table is incomplete. Only reads the header registers of enumerated functions.
// A 32-bit BAR cannot reach that high.
let private barsClear () =
    let mutable clear = (pciTabFull = 0)
    let mutable i = 0
    while clear && i < pciCount () do
        let kind = pciHdrOf i
        let bars = if kind = 0 then 6 elif kind = 1 then 2 else 0
        let mutable bar = 0
        while clear && bar + 1 < bars do
            let low = readBar i bar
            // Memory space, 64-bit type: the next register is the high half.
            if low &&& 7 = 4 then
                let address = (u32ToI64 (readBar i (bar + 1)) <<< 32) ||| u32ToI64 (low &&& ~~~0xF)
                clear <- not (pageSparseBarConflict address)
                bar <- bar + 2
            else bar <- bar + 1
        i <- i + 1
    clear

/// Ask for the window: once, on the BSP, after pciEnumInit and before any
/// private root exists. If it is refused, every reservation is a conflict.
let enable () : unit = pageEnableSparse (barsClear ())
#endif

let private windowPages = 0x4000000
// PML4[1] holds the 256 GiB window in PDPT entries 4..259.
let private firstIndex = 4
let private lastIndex = 259
let private pageMask = 0x3ffffff

// Bounds host heap use: two buffers of three words per run for each child.
let private maxRuns = 8192

// A committed NOACCESS frame stays in its leaf, nonpresent, with this
// software bit. The generic page-table walkers skip it, so it is freed here.
let private hiddenLeaf = 0x400L

let private reserved = 0
let private readWrite = 1
let private readOnly = 2
let private noAccess = 3
let private readExec = 4
let private readWriteExec = 5

let private success = 0
let private invalid = 1
let private conflict = 2
let private quota = 3
let private uncommitted = 4
let private denied = 5

/// Commit charge shared by every child of one engine.
type Budget = private { Limit: int; mutable Used: int }

// Runs are sorted and disjoint: first page, end page, tag. A tag is the VAD's
// first page with the state above it, so equal adjacent tags are exactly the
// runs that may be joined without crossing a VAD.
type Space = private {
    Tables: KPtr
    Charge: Budget
    mutable Live: bool
    mutable Pending: int // Start page of an open transaction, or -1.
    mutable Count: int
    mutable Runs: int[]
    mutable Spare: int[]
}

let budget (maxPages: int) : Budget = { Limit = max 0 maxPages; Used = 0 }

/// Pages currently charged, whether or not they have been faulted in.
let charged (counter: Budget) : int = counter.Used

let create (tables: KPtr) (counter: Budget) : Space =
    { Tables = tables; Charge = counter; Live = tables <> kptrNull; Pending = -1
      Count = 0; Runs = Array.zeroCreate<int> 0; Spare = Array.zeroCreate<int> 0 }

let contains (va: int64) : bool = va >= pageSparseBase && va < pageSparseLimit

let cancel (space: Space) : unit = space.Pending <- -1

// ---- page tables -----------------------------------------------------------

let private entryAt index = index * 8<bytes>
let private tableOf (entry: int64) : KPtr = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))

// A present, writable, user table owned by this root: not large, not borrowed.
let private owned (entry: int64) = entry &&& (0x87L ||| umLoan) = 7L

let private windowTable (root: KPtr) : KPtr =
    let entry = if root = kptrNull then 0L else kRd64 root 8<bytes>
    if owned entry then tableOf entry else kptrNull

// Can this root hold private tables at a PDPT index? os/page.fs decides who
// owns the index. Firmware may still map it in the kernel root, which is
// harmless: those entries are not copied into private roots.
let private available index entry = pageSparsePdpt index && (entry = 0L || owned entry)

let private tableConflict (space: Space) first finish =
    let table = windowTable space.Tables
    if table = kptrNull then true
    else
        let mutable found = false
        for index = firstIndex + (first >>> 18) to firstIndex + ((finish - 1) >>> 18) do
            if not (available index (kRd64 table (entryAt index))) then found <- true
        found

let private leafBits state =
    if state = readWrite then umNx ||| 7L
    elif state = readOnly then umNx ||| 5L
    elif state = readExec then 5L
    elif state = readWriteExec then 7L
    else hiddenLeaf

// Apply a state to every frame already present in [first, finish). `reserved`
// frees them. Absent tables are skipped whole. The caller has stopped every
// user of this root, and the next user entry reloads CR3. An emptied page
// table can be returned, but a page directory cannot: an application PDPT
// may still name it until its next alias.
let private visit (space: Space) first finish state prune =
    let table = windowTable space.Tables
    let mutable page = if table = kptrNull then finish else first
    while page < finish do
        let upper = kRd64 table (entryAt (firstIndex + (page >>> 18)))
        if not (owned upper) then page <- min finish (((page >>> 18) + 1) <<< 18)
        else
            let directory = tableOf upper
            let at = entryAt ((page >>> 9) &&& 511)
            let lower = kRd64 directory at
            let next = min finish (((page >>> 9) + 1) <<< 9)
            if owned lower then
                let leaves = tableOf lower
                let low = page &&& 511
                let high = low + next - page
                let mutable kept = false
                for i = 0 to 511 do
                    let leaf = kRd64 leaves (entryAt i)
                    if leaf <> 0L then
                        if i < low || i >= high then kept <- true
                        else
                            if leaf &&& umLoan <> 0L then kernelPanic "NT sparse leaf changed"
                            if state = reserved then
                                kWr64 leaves (entryAt i) 0L
                                pcidFlushSpaceVa space.Tables (pageSparseBase + int64 ((page &&& ~~~511) + i) * 4096L)
                                pageFreeK (tableOf leaf)
                            else kWr64 leaves (entryAt i) ((leaf &&& umPageAddressMask) ||| leafBits state)
                if prune && not kept then
                    kWr64 directory at 0L
                    pageFreeK leaves
            page <- next
    if table <> kptrNull && state <> reserved && finish > first then
        pcidFlushSpaceRange space.Tables (pageSparseBase + int64 first * 4096L) (finish - first)

// Allocate everything first, so a failure leaves no partial table behind.
let private populate (space: Space) page state =
    let index = firstIndex + (page >>> 18)
    let table = windowTable space.Tables
    let upper = if table = kptrNull then 0L else kRd64 table (entryAt index)
    if table = kptrNull || not (available index upper) then conflict
    else
        let oldDirectory = if upper = 0L then kptrNull else tableOf upper
        let at = entryAt ((page >>> 9) &&& 511)
        let lower = if oldDirectory = kptrNull then 0L else kRd64 oldDirectory at
        if lower <> 0L && not (owned lower) then conflict
        else
            let oldLeaves = if lower = 0L then kptrNull else tableOf lower
            let slot = entryAt (page &&& 511)
            let leaf = if oldLeaves = kptrNull then 0L else kRd64 oldLeaves slot
            if leaf &&& 1L <> 0L then success
            elif leaf <> 0L then conflict
            else
                let frame = umTryNewPage ()
                let leaves = if oldLeaves = kptrNull then umTryNewPage () else oldLeaves
                let directory = if oldDirectory = kptrNull then umTryNewPage () else oldDirectory
                if frame = kptrNull || leaves = kptrNull || directory = kptrNull then
                    if frame <> kptrNull then pageFreeK frame
                    if oldLeaves = kptrNull && leaves <> kptrNull then pageFreeK leaves
                    if oldDirectory = kptrNull && directory <> kptrNull then pageFreeK directory
                    quota
                else
                    kWr64 leaves slot (int64 (paddrOfKva frame) ||| leafBits state)
                    if oldLeaves = kptrNull then kWr64 directory at (int64 (paddrOfKva leaves) ||| 7L)
                    if oldDirectory = kptrNull then
                        kWr64 table (entryAt index) (int64 (paddrOfKva directory) ||| 7L)
                    success

/// Lend the child's directories to a stopped application root, or withdraw
/// them. Supervisor and application-owned entries are never replaced, and an
/// inactive window is left alone.
let alias (child: KPtr) (app: KPtr) (live: bool) : unit =
    let target = windowTable app
    if target <> kptrNull then
        let source = if live then windowTable child else kptrNull
        for index = firstIndex to lastIndex do
            if pageSparsePdpt index then
                let at = entryAt index
                let old = kRd64 target at
                if old = 0L || old &&& (umLoan ||| 5L) = (umLoan ||| 5L) then
                    let entry = if source = kptrNull then 0L else kRd64 source at
                    let wanted = if owned entry then entry ||| umLoan else 0L
                    if old <> wanted then kWr64 target at wanted

// ---- run metadata ----------------------------------------------------------

let private runFirst (space: Space) i = space.Runs.[3 * i]
let private runEnd (space: Space) i = space.Runs.[3 * i + 1]
let private runOwner (space: Space) i = space.Runs.[3 * i + 2] &&& pageMask
let private runState (space: Space) i = space.Runs.[3 * i + 2] >>> 26

// First run ending after `page`; it contains the page unless it starts later.
let private seek (space: Space) page =
    let mutable lo = 0
    let mutable hi = space.Count
    while lo < hi do
        let mid = (lo + hi) / 2
        if runEnd space mid <= page then lo <- mid + 1 else hi <- mid
    lo

// Committed pages in the range, or -1 unless one VAD covers all of it.
let private committedIn (space: Space) first finish =
    let mutable i = seek space first
    if i = space.Count || runFirst space i > first then -1
    else
        let owner = runOwner space i
        let mutable total = 0
        let mutable at = first
        while at < finish && i < space.Count && runFirst space i <= at && runOwner space i = owner do
            let stop = min finish (runEnd space i)
            if runState space i <> reserved then total <- total + stop - at
            at <- stop
            i <- i + 1
        if at = finish then total else -1

let private emit (runs: int[]) count first finish tag =
    if first >= finish || tag < 0 then count
    elif count > 0 && runs.[3 * count - 2] = first && runs.[3 * count - 1] = tag then
        runs.[3 * count - 2] <- finish
        count
    else
        runs.[3 * count] <- first
        runs.[3 * count + 1] <- finish
        runs.[3 * count + 2] <- tag
        count + 1

type private Edit = Insert | Assign | Remove

let private edited edit tag state =
    match edit with
    | Remove -> -1
    | _ -> (tag &&& pageMask) ||| (state <<< 26)

// Build the edited list in the spare buffer without touching the live one.
// Returns its length, or -1 when it would exceed the metadata bound.
let private plan (space: Space) first finish edit state =
    // One edit adds at most two runs.
    let needed = space.Count + 2
    if space.Spare.Length < 3 * needed then
        space.Spare <- Array.zeroCreate<int> (3 * min (maxRuns + 2) (max 16 (2 * needed)))
    let runs = space.Spare
    let mutable count = 0
    let mutable inserted = edit <> Insert
    for i = 0 to space.Count - 1 do
        let a = runFirst space i
        let b = runEnd space i
        let tag = space.Runs.[3 * i + 2]
        if not inserted && a >= finish then
            count <- emit runs count first finish (first ||| (state <<< 26))
            inserted <- true
        count <- emit runs count a (min b first) tag
        count <- emit runs count (max a first) (min b finish) (edited edit tag state)
        count <- emit runs count (max a finish) b tag
    if not inserted then count <- emit runs count first finish (first ||| (state <<< 26))
    if count > maxRuns then -1 else count

let private publish (space: Space) count =
    let previous = space.Runs
    space.Runs <- space.Spare
    space.Spare <- previous
    space.Count <- count

// ---- operations ------------------------------------------------------------

let private charge (space: Space) pages =
    space.Charge.Used <- space.Charge.Used + pages

let private fits (space: Space) pages = pages <= space.Charge.Limit - space.Charge.Used

let private reserve (space: Space) first finish state =
    let i = seek space first
    let fresh = if state = reserved then 0 else finish - first
    if hwReadMsr 0xC0000080 &&& 0x800L = 0L then denied
    elif (i < space.Count && runFirst space i < finish) || tableConflict space first finish then conflict
    elif not (fits space fresh) then quota
    else
        let count = plan space first finish Insert state
        if count < 0 then quota
        else
            charge space fresh
            publish space count
            success

// As VirtualAlloc: every page gets the protection. Pages that are already
// committed keep their contents and are not charged again.
let private commit (space: Space) first finish state =
    let present = committedIn space first finish
    let fresh = finish - first - present
    if present < 0 then conflict
    elif not (fits space fresh) then quota
    else
        let count = plan space first finish Assign state
        if count < 0 then quota
        else
            if present > 0 then visit space first finish state false
            charge space fresh
            publish space count
            success

let private protect (space: Space) first finish state =
    let present = committedIn space first finish
    if present < 0 then conflict
    elif present <> finish - first then uncommitted
    else
        let count = plan space first finish Assign state
        if count < 0 then quota
        else
            visit space first finish state false
            publish space count
            success

let private discard (space: Space) first finish edit =
    let present = committedIn space first finish
    if present < 0 then conflict
    else
        let count = plan space first finish edit reserved
        if count < 0 then quota
        else
            if present > 0 then visit space first finish reserved true
            charge space (-present)
            publish space count
            success

let private release (space: Space) first finish =
    let head = seek space first
    let next = seek space finish
    if head = space.Count || runFirst space head <> first || runOwner space head <> first ||
       (next < space.Count && runOwner space next = first) then conflict
    else discard space first finish Remove

let private faultIn (space: Space) page =
    let i = seek space page
    if i = space.Count || runFirst space i > page then conflict
    else
        let state = runState space i
        if state = reserved then uncommitted
        elif state = noAccess then denied
        else populate space page state

let private query (space: Space) page =
    let i = seek space page
    if i = space.Count || runFirst space i > page then conflict
    else
        let run = min (runEnd space i - page) 0x200000
        0x10000000 ||| (runState space i <<< 21) ||| (run - 1)

/// One protocol word from the engine or its fault path. A well-formed fault is
/// answered at any time and leaves an open transaction as it was, whatever the
/// answer. Any other word closes it; a valid second word also performs it.
let call (space: Space) (word: int) : int =
    let op = word >>> 24
    let payload = word &&& 0xffffff
    let usable = word >= 0 && space.Live && cpuIndex () = 0
    let isFault = usable && (op = 0x25 || (op >= 0x29 && op <= 0x2b))
    let start = space.Pending
    if not isFault then space.Pending <- -1
    if not usable then invalid
    elif isFault then
        let bank = if op = 0x25 then 0 else op - 0x28
        faultIn space ((bank <<< 24) ||| payload)
    elif start >= 0 then
        let coarse = (payload &&& 0x800000) <> 0
        let state = ((payload >>> 21) &&& 3) + 1
        let count = if coarse then ((payload &&& 0x1fffff) + 1) <<< 4 else (payload &&& 0x1fffff) + 1
        let finish = start + count
        if state > readExec || finish > windowPages then invalid
        else
            match op with
            | 0x21 -> reserve space start finish reserved
            | 0x22 -> commit space start finish state
            | 0x23 -> discard space start finish Assign
            | 0x24 -> release space start finish
            | 0x26 -> protect space start finish state
            | 0x28 -> reserve space start finish state
            | 0x2c -> commit space start finish readWriteExec
            | 0x2d -> protect space start finish readWriteExec
            | 0x2e -> reserve space start finish readWriteExec
            | _ -> invalid
    else
        match op with
        | 0x20 ->
            space.Pending <- payload
            success
        | 0x2c | 0x2d | 0x2e ->
            space.Pending <- ((op - 0x2b) <<< 24) ||| payload
            success
        | 0x27 -> query space payload
        | 0x2f | 0x30 | 0x31 -> query space (((op - 0x2e) <<< 24) ||| payload)
        | _ -> invalid

/// Call once, after withdrawing aliases and before the root's tables are
/// released. Frees only hidden NOACCESS frames, which neither the ownership
/// count nor the release walk includes. All tables and visible frames stay
/// for that walk, so its total matches a count taken before or after this.
let retire (space: Space) : unit =
    if space.Live then
        let mutable held = 0
        for i = 0 to space.Count - 1 do
            let state = runState space i
            if state <> reserved then held <- held + runEnd space i - runFirst space i
            if state = noAccess then visit space (runFirst space i) (runEnd space i) reserved false
        charge space (-held)
        space.Live <- false
        space.Pending <- -1
        space.Count <- 0
        space.Runs <- Array.zeroCreate<int> 0
        space.Spare <- Array.zeroCreate<int> 0
