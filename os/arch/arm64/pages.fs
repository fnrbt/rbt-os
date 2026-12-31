module ArmPages

// Physical 4 KiB page allocator for arm64 boot and the kernel after it.
//
// Phases, in order; a call made in the wrong phase fails and changes nothing:
//   1. reset, then addBank for all enabled RAM.
//   2. exclude for every reservation: kernel image, boot stack, device tree,
//      firmware reservations and the state page itself. The first successful
//      exclude ends phase 1, since a later bank could bring reserved pages back.
//   3. takePage hands out permanent pages (page tables). Ends phases 1 and 2.
//   4. freeze starts allocPages/releasePages.
//
// `state` is a dedicated, page-aligned 4 KiB page. Only that page is written until
// freeze, which also writes bitmaps into unused pages of the runs. The runs from
// runBase/runEnd do not change from phase 3 on; they include permanent pages and
// bitmaps, so mapping them maps everything the allocator touches.
//
// The table holds 84 disjoint runs. A bank or exclusion that needs more returns
// false and leaves the table as it was; boot must not continue after that.
//
// Page contents are undefined: nothing is cleared for the caller. The caller
// serializes all calls and does the cache maintenance for turning the MMU on.
//
// Freestanding subset: scalars, while/if and direct calls only. No heap, globals
// or runtime support.

[<Literal>]
let private PageSize = 4096UL
[<Literal>]
let private OffsetMask = 0xFFFUL
[<Literal>]
let private PageMask = 0xFFFFFFFFFFFFF000UL
[<Literal>]
let private AllOnes = 0xFFFFFFFFFFFFFFFFUL
/// End of the 39-bit physical address space.
[<Literal>]
let private Limit = 0x8000000000UL

// State header: byte offsets.
[<Literal>]
let private Phase = 0UL
[<Literal>]
let private Count = 8UL
[<Literal>]
let private FreeTotal = 16UL

// Phase values.
[<Literal>]
let private Adding = 0UL
[<Literal>]
let private Excluding = 1UL
[<Literal>]
let private Taking = 2UL
[<Literal>]
let private Frozen = 3UL

// Run table: 64 + 84 * 48 = 4096 bytes.
[<Literal>]
let private TableStart = 64UL
[<Literal>]
let private RunSize = 48UL
[<Literal>]
let private MaxRuns = 84UL

// Run fields: byte offsets. Only Base and End are set before phase 3.
[<Literal>]
let private Base = 0UL
[<Literal>]
let private End = 8UL
/// Next permanent page; once frozen, the address of the bitmap.
[<Literal>]
let private Next = 16UL
/// First page served by allocPages. Payload is [First, End); empty if equal.
[<Literal>]
let private First = 24UL
/// Every payload page with an index below this is allocated.
[<Literal>]
let private Hint = 32UL
[<Literal>]
let private Free = 40UL

// ---- state access -------------------------------------------------------------

let private rd (addr: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 addr))) 0<bytes>)

let private wr (addr: uint64) (value: uint64) : unit =
    Addr.kWr64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 addr))) 0<bytes> (int64 value)

let private runAt (state: uint64) (index: uint64) : uint64 =
    state + TableStart + index * RunSize

let private lower (a: uint64) (b: uint64) : uint64 = if a < b then a else b

// ---- run table ------------------------------------------------------------------
// Runs are sorted and nonempty, with at least one page between neighbours.

let private setBounds (run: uint64) (first: uint64) (stop: uint64) : unit =
    wr (run + Base) first
    wr (run + End) stop

/// The caller has checked that there is room.
let private insertRun (state: uint64) (index: uint64) (first: uint64) (stop: uint64) : unit =
    let count = rd (state + Count)
    let mutable i = count
    while i > index do
        let from = runAt state (i - 1UL)
        setBounds (runAt state i) (rd (from + Base)) (rd (from + End))
        i <- i - 1UL
    setBounds (runAt state index) first stop
    wr (state + Count) (count + 1UL)

/// Remove the runs with indices in [index, stop).
let private removeRuns (state: uint64) (index: uint64) (stop: uint64) : unit =
    if stop > index then
        let count = rd (state + Count)
        let mutable i = stop
        while i < count do
            let from = runAt state i
            setBounds (runAt state (index + i - stop)) (rd (from + Base)) (rd (from + End))
            i <- i + 1UL
        wr (state + Count) (count - (stop - index))

/// Index of the first run whose end is at or above `addr`; the run count if none.
let private firstEnding (state: uint64) (addr: uint64) : uint64 =
    let count = rd (state + Count)
    let mutable i = 0UL
    while i < count && rd (runAt state i + End) < addr do
        i <- i + 1UL
    i

/// Add the page range [first, stop), merging every run it overlaps or touches.
let private mergeRange (state: uint64) (first: uint64) (stop: uint64) : bool =
    let count = rd (state + Count)
    let index = firstEnding state first
    let mutable after = index
    while after < count && rd (runAt state after + Base) <= stop do
        after <- after + 1UL
    if after = index then
        if count >= MaxRuns then false
        else
            insertRun state index first stop
            true
    else
        let run = runAt state index
        let lastEnd = rd (runAt state (after - 1UL) + End)
        setBounds run (lower first (rd (run + Base))) (if lastEnd > stop then lastEnd else stop)
        removeRuns state (index + 1UL) after
        true

/// Remove the page range [first, stop) from all runs.
let private carveRange (state: uint64) (first: uint64) (stop: uint64) : bool =
    let count = rd (state + Count)
    // Runs before `index` end at or below `first`.
    let mutable index = firstEnding state (first + 1UL)
    let run = runAt state index
    if index < count && rd (run + Base) < first && rd (run + End) > stop then
        // The range is strictly inside one run: split it.
        if count >= MaxRuns then false
        else
            insertRun state (index + 1UL) stop (rd (run + End))
            wr (run + End) first
            true
    else
        if index < count && rd (run + Base) < first then
            wr (run + End) first
            index <- index + 1UL
        let mutable after = index
        while after < count && rd (runAt state after + End) <= stop do
            after <- after + 1UL
        if after < count && rd (runAt state after + Base) < stop then
            wr (runAt state after + Base) stop
        removeRuns state index after
        true

/// End phases 1 and 2.
let private startTaking (state: uint64) : unit =
    if rd (state + Phase) < Taking then
        let count = rd (state + Count)
        let mutable i = 0UL
        while i < count do
            let run = runAt state i
            wr (run + Next) (rd (run + Base))
            i <- i + 1UL
        wr (state + Phase) Taking

// ---- bitmaps --------------------------------------------------------------------
// One bit per payload page, set while the page is allocated. Unused bits of the
// last word stay set, so a search never runs past the payload.
//
// PageScalar checks and updates page ranges with int indices. RAM ends at Limit, so
// a run has at most 2^27 pages: an index or range end checked against its run fits.

let private wordAt (bitmap: uint64) (page: uint64) : uint64 =
    bitmap + ((page >>> 6) <<< 3)

/// Number of pages from `page` on, at most `left`, that share its bitmap word.
let private inWord (page: uint64) (left: uint64) : uint64 =
    lower (64UL - (page &&& 63UL)) left

/// Mask of the `n` bits (1 to 64, within one word) starting at `page`.
let private maskOf (page: uint64) (n: uint64) : uint64 =
    (AllOnes >>> int (64UL - n)) <<< int (page &&& 63UL)

/// Index of the first `count` consecutive free pages at or after `from`; AllOnes
/// if there are none.
let private findFree (bitmap: uint64) (pages: uint64) (from: uint64) (count: uint64) : uint64 =
    // [start, page) is free. The loop condition keeps `page` below `pages`.
    let mutable start = from
    let mutable page = from
    while start <= pages && count <= pages - start && page - start < count do
        let bit = page &&& 63UL
        let rest = rd (wordAt bitmap page) >>> int bit
        if rest = 0UL then page <- page + (64UL - bit)
        elif rest = (AllOnes >>> int bit) then
            page <- page + (64UL - bit)
            start <- page
        else
            page <- page + 1UL
            if (rest &&& 1UL) <> 0UL then start <- page
    if start <= pages && count <= pages - start then start else AllOnes

/// Put a bitmap in the first unused pages of a run and serve the rest. Returns
/// the number of pages served: zero for a run with fewer than two pages left,
/// which has no room for both.
let private openRun (run: uint64) : uint64 =
    let bitmap = rd (run + Next)
    let stop = rd (run + End)
    let left = (stop - bitmap) / PageSize
    if left < 2UL then
        wr (run + First) stop
        wr (run + Hint) 0UL
        wr (run + Free) 0UL
        0UL
    else
        // A bitmap page covers 32768 payload pages: round left / 32769 up.
        let bitmapPages = (left + 32768UL) / 32769UL
        let pages = left - bitmapPages
        let mutable page = 0UL
        while page < pages do
            let n = inWord page (pages - page)
            wr (wordAt bitmap page) (AllOnes ^^^ maskOf page n)
            page <- page + n
        wr (run + First) (bitmap + bitmapPages * PageSize)
        wr (run + Hint) 0UL
        wr (run + Free) pages
        pages

// ---- public API: setup ------------------------------------------------------------

/// Start over with no runs. `state` must be a page-aligned, writable 4 KiB page.
let reset (state: uint64) : unit =
    wr (state + Phase) Adding
    wr (state + Count) 0UL
    wr (state + FreeTotal) 0UL

/// Add RAM, in any order; overlaps and neighbours are merged. Only whole pages
/// count, and never page 0; a bank without any is accepted and adds nothing.
/// False if it is empty, wraps, reaches past 39 bits or does not fit the table.
let addBank (state: uint64) (first: uint64) (size: uint64) : bool =
    if rd (state + Phase) <> Adding then false
    elif size = 0UL || size > Limit || first > Limit - size then false
    else
        let mutable start = (first + OffsetMask) &&& PageMask
        if start = 0UL then start <- PageSize
        let stop = (first + size) &&& PageMask
        start >= stop || mergeRange state start stop

/// Remove every page touched by the range, which need not lie in any bank. The
/// range may end at the last 64-bit address. False if it is empty, wraps or does
/// not fit the table.
let exclude (state: uint64) (first: uint64) (size: uint64) : bool =
    if rd (state + Phase) > Excluding then false
    elif size = 0UL || first > AllOnes - (size - 1UL) then false
    else
        let last = lower (first + (size - 1UL)) (Limit - 1UL)
        let ok = first >= Limit || carveRange state (first &&& PageMask) ((last ||| OffsetMask) + 1UL)
        if ok then wr (state + Phase) Excluding
        ok

/// Number of usable runs, sorted by address.
let runCount (state: uint64) : uint64 = rd (state + Count)

/// First address of a run; 0UL if there is no such run.
let runBase (state: uint64) (index: uint64) : uint64 =
    if index < rd (state + Count) then rd (runAt state index + Base) else 0UL

/// Address just past a run; 0UL if there is no such run.
let runEnd (state: uint64) (index: uint64) : uint64 =
    if index < rd (state + Count) then rd (runAt state index + End) else 0UL

/// One page that is never released; 0UL if none is left or already frozen.
let takePage (state: uint64) : uint64 =
    if rd (state + Phase) = Frozen then 0UL
    else
        startTaking state
        let count = rd (state + Count)
        let mutable i = 0UL
        let mutable found = 0UL
        while found = 0UL && i < count do
            let run = runAt state i
            let page = rd (run + Next)
            if page < rd (run + End) then
                wr (run + Next) (page + PageSize)
                found <- page
            i <- i + 1UL
        found

/// Switch to allocPages/releasePages and return the number of free pages. The
/// unused part of every run must be writable now. Later calls change nothing.
let freeze (state: uint64) : uint64 =
    if rd (state + Phase) <> Frozen then
        startTaking state
        let count = rd (state + Count)
        let mutable i = 0UL
        let mutable total = 0UL
        while i < count do
            total <- total + openRun (runAt state i)
            i <- i + 1UL
        wr (state + FreeTotal) total
        wr (state + Phase) Frozen
    rd (state + FreeTotal)

// ---- public API: allocation ---------------------------------------------------------

/// Free pages in all runs together; 0UL before freeze.
let freePages (state: uint64) : uint64 = rd (state + FreeTotal)

/// Address of `count` contiguous pages, lowest fit first; 0UL if count is zero,
/// no run has room or the allocator is not frozen.
let allocPages (state: uint64) (count: uint64) : uint64 =
    if rd (state + Phase) <> Frozen || count = 0UL then 0UL
    else
        let runs = rd (state + Count)
        let mutable i = 0UL
        let mutable found = 0UL
        while found = 0UL && i < runs do
            let run = runAt state i
            let free = rd (run + Free)
            if count <= free then
                let bitmap = rd (run + Next)
                let first = rd (run + First)
                let hint = rd (run + Hint)
                let page = findFree bitmap ((rd (run + End) - first) / PageSize) hint count
                if page <> AllOnes then
                    let map = Addr.kvaOfPaddr (Addr.paddrOf (int64 bitmap))
                    PageScalar.bitmapWriteRange map (int page) (int (page + count)) true
                    // A single page is the lowest free one, so none is free below it.
                    if count = 1UL || page = hint then wr (run + Hint) (page + count)
                    wr (run + Free) (free - count)
                    wr (state + FreeTotal) (rd (state + FreeTotal) - count)
                    found <- first + page * PageSize
            i <- i + 1UL
        found

/// The run containing the entire allocated range, or zero. Used before scrubbing as
/// well as before release: a missing page must not be overwritten on a failed reap.
let private allocatedRun (state: uint64) (address: uint64) (count: uint64) : uint64 =
    if rd (state + Phase) <> Frozen then 0UL
    elif count = 0UL || address = 0UL || (address &&& OffsetMask) <> 0UL then 0UL
    else
        let index = firstEnding state (address + 1UL)
        if index >= rd (state + Count) then 0UL
        else
            let run = runAt state index
            let first = rd (run + First)
            if address < first || count > (rd (run + End) - address) / PageSize then 0UL
            else
                let map = Addr.kvaOfPaddr (Addr.paddrOf (int64 (rd (run + Next))))
                let page = (address - first) / PageSize
                let finish = int (page + count)
                if PageScalar.bitmapFind map (int page) finish false = finish then run else 0UL

/// Allocation status only: the caller must separately establish ownership.
let allocatedPages (state: uint64) (address: uint64) (count: uint64) : bool =
    allocatedRun state address count <> 0UL

/// Release `count` pages from `address`. Allocation sizes are not recorded, so any
/// range of allocated pages in one run is accepted, including part of an
/// allocation. False, with nothing released, if any page in it is not allocated.
let releasePages (state: uint64) (address: uint64) (count: uint64) : bool =
    let run = allocatedRun state address count
    if run = 0UL then false
    else
        let map = Addr.kvaOfPaddr (Addr.paddrOf (int64 (rd (run + Next))))
        let page = (address - rd (run + First)) / PageSize
        PageScalar.bitmapWriteRange map (int page) (int (page + count)) false
        if page < rd (run + Hint) then wr (run + Hint) page
        wr (run + Free) (rd (run + Free) + count)
        wr (state + FreeTotal) (rd (state + FreeTotal) + count)
        true

/// Export all currently free runs as 48-byte EFI_MEMORY_DESCRIPTOR entries (Type=7)
/// into `outBuf` (up to `maxDescs` entries). Returns descriptor count.
let exportEfiMemmap (state: uint64) (outBuf: uint64) (maxDescs: uint64) : uint64 =
    if rd (state + Phase) <> Frozen || outBuf = 0UL || maxDescs = 0UL then 0UL
    else
        let runs = rd (state + Count)
        let mutable written = 0UL
        let mutable i = 0UL
        while i < runs && written < maxDescs do
            let run = runAt state i
            let free = rd (run + Free)
            if free > 0UL then
                let bitmap = rd (run + Next)
                let first = rd (run + First)
                let total = int ((rd (run + End) - first) / PageSize)
                let map = Addr.kvaOfPaddr (Addr.paddrOf (int64 bitmap))
                let mutable pos = PageScalar.bitmapFind map 0 total false
                while pos < total && written < maxDescs do
                    let stop = PageScalar.bitmapFind map pos total true
                    let count = uint64 (stop - pos)
                    if count > 0UL then
                        let phys = first + uint64 pos * PageSize
                        let d = outBuf + written * 48UL
                        wr d 7UL                    // Type = EfiConventionalMemory (7), Pad = 0
                        wr (d + 8UL) phys           // PhysicalStart
                        wr (d + 16UL) phys          // VirtualStart
                        wr (d + 24UL) count         // NumberOfPages
                        wr (d + 32UL) 0xFUL         // Attribute = WB
                        wr (d + 40UL) 0UL
                        written <- written + 1UL
                    pos <- PageScalar.bitmapFind map stop total false
            i <- i + 1UL
        written
