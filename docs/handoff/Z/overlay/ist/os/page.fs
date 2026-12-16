[<AutoOpen>]
module Page

// ============================================================================
// Page allocator — bitmap for 4KB pages above 1MB
// ============================================================================
//
// int32 port (track RB8): everything here is standard F# int32 semantics.
// `int` holds page indices, counts and byte sizes below 2 GiB; physical
// addresses are PAddr, raw kernel memory KPtr (os/addr.fs), other 64-bit
// quantities (CR0/CR3 images, page-table entries, spans) int64. The typed API
// (pageAllocP/K, pageAllocContiguousP/K, pageFreeP/K, pageTableEnsureK,
// pageMapIdentity4kP, pageMapIdentityRangeP, logTailStartK) is what ported
// files call. The int-typed originals marked `int32-port: retype when users
// move` stay for unported callers; they are retired before the S5 flip.

// Each bit tracks one page: 1 = free, 0 = used. Covers 1 MiB .. 4 GiB
// (128 KiB of bitmap): real firmware may leave little free RAM in the low
// 256 MiB, and keeping every page below 4 GiB keeps 32-bit DMA address fields
// (and the drivers' `addr &&& 0xFFFFFFFF` low/high splits) valid. RAM above
// 4 GiB is unused.
let maxPages = 1048576 - 256
let bitmapBytes = 131072
let pageSize = 4096
let pageSizeL = 4096L
let pageBasePhys = 0x100000L          // physical address of page index 0
let pageAllocMinPhys = 0x1000000L
let pageStackReserveBytes = 0x2000000L
let pagePtSpanL = 0x200000L
let pagePdSpanL = 0x40000000L
let pagePdptSpanL = pagePdSpanL * 512L
// int32-port: retype when users move (pagePtSpan, pagePdSpan, pagePdptSpan; gpu_intel.fs)
let pagePtSpan = 0x200000
let pagePdSpan = 0x40000000
let pagePdptSpan = pagePdSpan * 512
// Persistent boot log window (see the end of this file); the bitmap avoids it.
let logPersistPhys = 0x0F000000L     // 240 MiB
let logPersistPages = 9

// The bitmap is shared by every proc and CPU, so it is raw memory, not an F#
// array (RC.md 9.3: under rbt a heap array belongs to one heap). pageInit
// carves its 32 pages (128 KiB, 64 pages per int64 word) out of the UEFI map
// before the allocator exists and withdraws them from it.
let mutable pageBitmapBase = kptrNull

let bitmapSet (idx: int) =
    let off = (idx >>> 6) * 8
    kWr64 pageBitmapBase (off * 1<bytes>) (kRd64 pageBitmapBase (off * 1<bytes>) ||| (1L <<< (idx &&& 63)))

let bitmapClear (idx: int) =
    let off = (idx >>> 6) * 8
    kWr64 pageBitmapBase (off * 1<bytes>) (kRd64 pageBitmapBase (off * 1<bytes>) &&& ~~~(1L <<< (idx &&& 63)))

let bitmapTest (idx: int) =
    int ((kRd64 pageBitmapBase (((idx >>> 6) * 8) * 1<bytes>) >>> (idx &&& 63)) &&& 1L)

let mutable totalPages = 0
let mutable freePages = 0
let mutable nextFreeHint = 0

let pageAlignDown (addr: int64) =
    (addr / pageSizeL) * pageSizeL

let pageAlignUp (addr: int64) =
    ((addr + pageSizeL - 1L) / pageSizeL) * pageSizeL

/// Page index of a physical address, or -1 outside the tracked range.
let pageIdxOfPaddr (p: PAddr) : int =
    let off = int64 p - pageBasePhys
    if off < 0L || off >= int64 maxPages * pageSizeL then -1
    else int (off / pageSizeL)

let paddrOfPageIdx (idx: int) : PAddr = paddrOf (pageBasePhys + int64 idx * pageSizeL)

let pageReserveIdxRange (startIdx: int) (endIdx: int) =
    let mutable i = startIdx
    while i < endIdx && i < maxPages do
        if i >= 0 && bitmapTest i = 1 then
            bitmapClear i
            freePages <- freePages - 1
        i <- i + 1

let pageResetHint () =
    nextFreeHint <- 0
    while nextFreeHint < maxPages && bitmapTest nextFreeHint = 0 do
        nextFreeHint <- nextFreeHint + 1
    if nextFreeHint >= maxPages then nextFreeHint <- 0

// Page index of a byte address rounded down, minus the 1 MiB base, clamped
// to [0, maxPages] (computed in int64 so a high address cannot wrap).
let pageIdxClamp (addr: int64) : int =
    let idx = addr / pageSizeL - 256L
    if idx < 0L then 0
    elif idx > int64 maxPages then maxPages
    else int idx

// First address >= a whose [a, a+len) misses [lo, hi) (page-aligned).
let pageSkipWindow (a: int64) (len: int64) (lo: int64) (hi: int64) =
    if a < hi && a + len > lo then pageAlignUp hi else a

// Where the bitmap goes: the first EfiConventionalMemory stretch at or above
// pageAllocMinPhys (below 4 GiB) with room for it outside the boot-stack
// reserve window and the persistent-log window. 0 if there is none.
let pageBitmapPick (mapBase: KPtr) (mapCount: int) (descSize: int) (rsp: int64) : int64 =
    let need = int64 bitmapBytes
    let limit = pageBasePhys + int64 maxPages * pageSizeL
    let sLo = rsp - pageStackReserveBytes
    let sHi = rsp + pageStackReserveBytes
    let lLo = logPersistPhys
    let lHi = logPersistPhys + int64 logPersistPages * pageSizeL
    let mutable found = 0L
    let mutable di = 0
    while di < mapCount && found = 0L do
        let desc = kAdd mapBase ((di * descSize) * 1<bytes>)
        if kRd32 desc 0<bytes> = 7 then
            let phys = kRd64 desc 8<bytes>
            let endPhys = pageAlignDown (phys + kRd64 desc 24<bytes> * pageSizeL)
            let mutable a = if phys < pageAllocMinPhys then pageAllocMinPhys else pageAlignUp phys
            a <- pageSkipWindow a need sLo sHi
            a <- pageSkipWindow a need lLo lHi
            a <- pageSkipWindow a need sLo sHi
            if a + need <= endPhys && a + need <= limit then found <- a
        di <- di + 1
    found

// Initialize page allocator from the UEFI memory map handed off in context.
// Only EfiConventionalMemory descriptors are added. The UEFI stub allocates
// the GC heap and memory-map buffer as LoaderData, so those ranges stay owned.
let pageInit () =
    totalPages <- 0
    freePages <- 0
    nextFreeHint <- maxPages

    let mapBase = kptrOf (int64 (ctxRead64 ctxMemoryMapBase))
    let mapCount = int (int64 (ctxRead64 ctxMemoryMapCount))
    let descSize = int (int64 (ctxRead64 ctxMemoryMapDescSize))
    let rsp = int64 (cpuReadRsp ())
    let noMap = int64 mapBase = 0L || mapCount = 0 || descSize = 0
    let picked = if noMap then 0L else pageBitmapPick mapBase mapCount descSize rsp
    // No usable map (early bring-up fallback) or no room: the fallback's first page.
    let bitmapPhys = if picked = 0L then pageAllocMinPhys else picked
    pageBitmapBase <- kvaOfPaddr (paddrOf bitmapPhys)
    kZero pageBitmapBase (bitmapBytes * 1<bytes>)

    if noMap then
        // Last-resort fallback for early bring-up if firmware handoff failed.
        let startPage = int ((pageAllocMinPhys - pageBasePhys) / pageSizeL)
        let endPage = 32768
        let mutable i = startPage
        while i < endPage do
            bitmapSet i
            totalPages <- totalPages + 1
            freePages <- freePages + 1
            i <- i + 1
        nextFreeHint <- startPage
    else
        let limit = pageBasePhys + int64 maxPages * pageSizeL
        let mutable di = 0
        while di < mapCount do
            let desc = kAdd mapBase ((di * descSize) * 1<bytes>)
            let typ = kRd32 desc 0<bytes>
            if typ = 7 then  // EfiConventionalMemory
                let phys = kRd64 desc 8<bytes>
                let pages = kRd64 desc 24<bytes>
                let startPhys =
                    if phys < pageAllocMinPhys then pageAllocMinPhys
                    else pageAlignUp phys
                let endPhys = pageAlignDown (phys + pages * pageSizeL)
                let mutable p = startPhys
                while p + pageSizeL <= endPhys && p < limit do
                    let idx = pageIdxOfPaddr (paddrOf p)
                    if idx >= 0 && bitmapTest idx = 0 then
                        bitmapSet idx
                        totalPages <- totalPages + 1
                        freePages <- freePages + 1
                        if idx < nextFreeHint then nextFreeHint <- idx
                    p <- p + pageSizeL
            di <- di + 1

        if nextFreeHint = maxPages then nextFreeHint <- 0

    let startIdx = pageIdxClamp (rsp - pageStackReserveBytes)
    let endIdx = pageIdxClamp (rsp + pageStackReserveBytes + pageSizeL - 1L)
    pageReserveIdxRange startIdx endIdx
    let bIdx = pageIdxOfPaddr (paddrOf bitmapPhys)
    pageReserveIdxRange bIdx (bIdx + bitmapBytes / pageSize)
    pageResetHint ()

/// One 4 KiB page (paddrOf 0L when out of memory).
let pageAllocP () : PAddr =
    spinLock pageAllocLock
    let mutable i = nextFreeHint
    let mutable found = -1
    while i < maxPages && found = -1 do
        if bitmapTest i = 1 then found <- i
        i <- i + 1
    // Wrap around if nothing found after hint
    if found = -1 then
        i <- 0
        while i < nextFreeHint && found = -1 do
            if bitmapTest i = 1 then found <- i
            i <- i + 1
    let result =
        if found >= 0 then
            bitmapClear found
            freePages <- freePages - 1
            nextFreeHint <- found + 1
            if nextFreeHint >= maxPages then nextFreeHint <- 0
            paddrOfPageIdx found
        else paddrOf 0L
    spinUnlock pageAllocLock
    result

/// `count` physically contiguous pages (paddrOf 0L when none).
let pageAllocContiguousP (count: int) : PAddr =
    spinLock pageAllocLock
    let mutable start = -1
    let mutable run = 0
    let mutable i = nextFreeHint
    while i < maxPages && run < count do
        if bitmapTest i = 1 then
            if run = 0 then start <- i
            run <- run + 1
        else
            run <- 0
            start <- -1
        i <- i + 1
    // Wrap around if nothing found
    if run < count then
        run <- 0
        start <- -1
        i <- 0
        while i < nextFreeHint && run < count do
            if bitmapTest i = 1 then
                if run = 0 then start <- i
                run <- run + 1
            else
                run <- 0
                start <- -1
            i <- i + 1
    let result =
        if run >= count then
            let mutable j = start
            while j < start + count do
                bitmapClear j
                j <- j + 1
            freePages <- freePages - count
            nextFreeHint <- start + count
            if nextFreeHint >= maxPages then nextFreeHint <- 0
            paddrOfPageIdx start
        else paddrOf 0L
    spinUnlock pageAllocLock
    result

let pageFreeP (p: PAddr) =
    spinLock pageAllocLock
    let idx = pageIdxOfPaddr p
    if idx >= 0 then
        if bitmapTest idx = 0 then
            bitmapSet idx
            freePages <- freePages + 1
    spinUnlock pageAllocLock

/// One identity-mapped 4 KiB page (kptrNull when out of memory).
let pageAllocK () : KPtr = kvaOfPaddr (pageAllocP ())
/// `count` physically contiguous identity-mapped pages (kptrNull when none).
let pageAllocContiguousK (count: int) : KPtr = kvaOfPaddr (pageAllocContiguousP count)
let pageFreeK (k: KPtr) = pageFreeP (paddrOfKva k)

// int32-port: retype when users move (pageAlloc, pageAllocContiguous, pageFree)
let pageAlloc () : int = int (int64 (pageAllocP ()))
let pageAllocContiguous (count: int) : int = int (int64 (pageAllocContiguousP count))
let pageFree (addr: int) = pageFreeP (paddrOf (int64 addr))

// UEFI may leave its page tables read-only (with CR0.WP = 1 that faults even
// at ring 0). Edits to them go between pageWpOff/pageWpRestore, or through
// withWpCleared. Interrupts are not touched: keep the window short.
let cr0WpBit = 0x10000L

let pageWpOff () : int64 =
    let cr0 = int64 (cpuReadCr0 ())
    if cr0 &&& cr0WpBit <> 0L then cpuWriteCr0 (rawWord (cr0 &&& ~~~cr0WpBit))
    cr0

let pageWpRestore (oldCr0: int64) =
    if oldCr0 &&& cr0WpBit <> 0L then cpuWriteCr0 (rawWord oldCr0)

let withWpCleared (f: unit -> unit) =
    let old = pageWpOff ()
    f ()
    pageWpRestore old

// Add 4KB identity mappings to the current CR3. This is intentionally small:
// it is enough for PCI MMIO BAR experiments before a full VM system exists.
/// The table an entry points to, allocating a zeroed one if the entry is not
/// present (kptrNull when out of memory).
let pageTableEnsureK (entry: KPtr) : KPtr =
    let e = kRd64 entry 0<bytes>
    if e &&& 1L = 1L then
        kptrOf (e &&& ~~~0xFFFL)
    else
        let page = pageAllocK ()
        if int64 page = 0L then kptrNull
        else
            kZero page (pageSize * 1<bytes>)
            kWr64 entry 0<bytes> (int64 page ||| 0x3L)
            page

// ---- mapping attributes (RC.29) ----
// A map call never returns a mapping with other attributes than requested: a present PTE is rewritten, a
// large page with other caching is split first. Rewriting a present mapping leaves stale TLB entries on
// other CPUs; once APs are up (pageNoteSmpUp) that needs an all-CPU TLB shootdown, which is data plus layer
// code (vector, ack counter; track Z: lyrPageShootdown below), never a registered closure.
let lyrPageCacheBits = 0x18L                      // PWT | PCD (PAT index bits 0-1; PAT bit 2 is left at 0)
let mutable lyrPageSmpUp = false
let mutable lyrPageChangedPresent = false
/// Called once before the first AP starts: from then on attribute changes need a TLB shootdown.
let pageNoteSmpUp () = lyrPageSmpUp <- true
/// Flush this CPU's whole TLB, global entries included (UEFI may leave CR4.PGE on and G set in its tables).
let lyrPageFlushLocal () =
    let cr4 = int64 (cpuReadCr4 ())
    if cr4 &&& 0x80L <> 0L then
        cpuWriteCr4 (rawWord (cr4 &&& ~~~0x80L))
        cpuWriteCr4 (rawWord cr4)
    else cpuWriteCr3 (rawWord (int64 (cpuReadCr3 ())))
let lyrPageNoNx (e: int64) : int64 = e &&& 0x7FFFFFFFFFFFFFFFL
let lyrPageNx (e: int64) : int64 = e &&& ~~~0x7FFFFFFFFFFFFFFFL
/// Split the large page at `entry` (span = 1 GiB or 2 MiB) into a table of 512 entries carrying the same
/// attributes; 1 = split, 0 = out of page-table memory.
let lyrPageSplit (entry: KPtr) (span: int64) : int =
    let e = kRd64 entry 0<bytes>
    let t = pageAllocK ()
    if int64 t = 0L then 0
    else
        let phys = ((lyrPageNoNx e) / span * span) &&& 0x000FFFFFFFFFFFFFL
        // 1 GiB -> 2 MiB entries keep PS and the large-page PAT bit (12); 2 MiB -> 4K entries move PAT to bit 7.
        let low =
            if span = pagePdSpanL then (e &&& 0x1FFFL) ||| lyrPageNx e
            else
                let pat = if e &&& 0x1000L <> 0L then 0x80L else 0L
                ((e &&& 0xFFFL) &&& ~~~0x80L) ||| pat ||| lyrPageNx e
        let sub = span / 512L
        let mutable i = 0
        while i < 512 do
            kWr64 t ((i * 8) * 1<bytes>) ((phys + int64 i * sub) ||| low)
            i <- i + 1
        kWr64 entry 0<bytes> (int64 t ||| (e &&& 0x7L))
        1                                 // same translations and attributes: no other CPU's TLB goes stale

/// Identity-map the page holding `a` with PTE flags `flags` (1 = mapped, 0 = out of page-table memory).
let lyrPageMap4k (a: PAddr) (flags: int64) : int =
    let phys = pageAlignDown (int64 a)
    let pml4 = kptrOf (int64 (cpuReadCr3 ()) &&& ~~~0xFFFL)
    let pml4i = int ((phys / pagePdptSpanL) &&& 0x1FFL)
    let pdpti = int ((phys / pagePdSpanL) &&& 0x1FFL)
    let pdi = int ((phys / pagePtSpanL) &&& 0x1FFL)
    let pti = int ((phys / pageSizeL) &&& 0x1FFL)
    let want = flags &&& lyrPageCacheBits

    let pdpt = pageTableEnsureK (kAdd pml4 ((pml4i * 8) * 1<bytes>))
    if int64 pdpt = 0L then 0
    else
    let pdpteK = kAdd pdpt ((pdpti * 8) * 1<bytes>)
    let pdpte = kRd64 pdpteK 0<bytes>
    if pdpte &&& 0x81L = 0x81L && (pdpte &&& (lyrPageCacheBits ||| 0x1000L)) = want then 1
    elif pdpte &&& 0x81L = 0x81L && lyrPageSplit pdpteK pagePdSpanL = 0 then 0
    else
    let pd = pageTableEnsureK pdpteK
    if int64 pd = 0L then 0
    else
    let pdeK = kAdd pd ((pdi * 8) * 1<bytes>)
    let pde = kRd64 pdeK 0<bytes>
    if pde &&& 0x81L = 0x81L && (pde &&& (lyrPageCacheBits ||| 0x1000L)) = want then 1
    elif pde &&& 0x81L = 0x81L && lyrPageSplit pdeK pagePtSpanL = 0 then 0
    else
    let pt = pageTableEnsureK pdeK
    if int64 pt = 0L then 0
    else
        let old = kRd64 pt ((pti * 8) * 1<bytes>)
        let nw = phys ||| flags
        if old &&& 1L = 1L && old <> nw then lyrPageChangedPresent <- true
        kWr64 pt ((pti * 8) * 1<bytes>) nw
        1

// ---- all-CPU TLB shootdown (track Z) ----
// Data plus layer code, no registered closure (any proc may map; the user's rule: no proc calls
// another's closures). ap.fs registers, before the first SIPI: an IDT vector whose ISR (stubs.fs
// isrTlbFlushStub) flushes that CPU's whole TLB (PGE toggle + CR3 reload) and increments the ack
// counter, the counter block, and the CPU count (1 until the APs have checked in; then all of them).
// Ack block (raw, one page from ap.fs): +0 ack counter (ISRs: lock inc), +8 shootdown lock.
// The lock is spun with interrupts as the caller has them (normally on), so a CPU waiting for it
// still acks the holder's IPI; a CPU spinning with interrupts off cannot ack, and after 100 ms the
// sender panics naming how many CPUs are missing.
let mutable lyrPageTlbVector = 0<vector>
let mutable lyrPageTlbAck : KPtr = kptrNull
let mutable lyrPageTlbCpus = 1
/// Register the shootdown: vector (its ISR installed), ack block, online CPUs (including this one).
let pageSetTlbShootdown (v: int<vector>) (ack: KPtr) (cpus: int) =
    lyrPageTlbVector <- v
    lyrPageTlbAck <- ack
    lyrPageTlbCpus <- cpus
let rec lyrPageTlbLock (ack: KPtr) =
    if kXchg64 ack 8<bytes> 1L <> 0L then
        cpuRelax ()
        lyrPageTlbLock ack
/// Spin until the counter reaches `target` (0 = all acked) or the deadline passes (missing acks).
let rec lyrPageTlbWait (ack: KPtr) (target: int64) (dl: Deadline) : int64 =
    let missing = target - kRd64 ack 0<bytes>
    if missing <= 0L then 0L
    elif deadlinePassed dl then missing
    else
        cpuRelax ()
        lyrPageTlbWait ack target dl
/// Make every other online CPU flush its TLB; returns once all have acked (this CPU already flushed).
let lyrPageShootdown () =
    let ack = lyrPageTlbAck
    if ack = kptrNull then
        kernelPanic "[PAGE] a present mapping changed attributes with APs up and no TLB shootdown registered"
    elif lyrPageTlbCpus > 1 then
        lyrPageTlbLock ack
        let target = kRd64 ack 0<bytes> + int64 (lyrPageTlbCpus - 1)
        let sent = lapicIpiOthers lyrPageTlbVector
        let missing = if sent then lyrPageTlbWait ack target (deadlineInMs 100L<ms>) else int64 (lyrPageTlbCpus - 1)
        kWr64 ack 8<bytes> 0L
        if missing > 0L then
            putS "[PAGE] TLB shootdown: "
            putd (int missing)
            putS " of "
            putd (lyrPageTlbCpus - 1)
            putS " CPUs did not ack within 100 ms (interrupts off?)\n"
            kernelPanic "[PAGE] TLB shootdown not acked"

/// Identity-map [p, p+bytes) with PTE flags (1 = mapped, 0 = out of page-table memory); flushes the TLB.
let lyrPageMapRange (p: PAddr) (bytes: int) (flags: int64) : int =
    lyrPageChangedPresent <- false
    let start = pageAlignDown (int64 p)
    let finish = pageAlignUp (int64 p + int64 bytes)
    let mutable a = start
    let mutable ok = 1
    let wp = pageWpOff ()
    while a < finish && ok = 1 do
        ok <- lyrPageMap4k (paddrOf a) flags
        a <- a + pageSizeL
    pageWpRestore wp
    lyrPageFlushLocal ()                            // also after a partial map
    if lyrPageChangedPresent && lyrPageSmpUp then lyrPageShootdown ()
    lyrPageChangedPresent <- false
    ok

/// The table under a present, non-large entry; a present large page is split first (same attributes).
/// kptrNull when the entry is not present or the split ran out of memory.
let lyrPageTableUnder (entry: KPtr) (span: int64) : KPtr =
    let e = kRd64 entry 0<bytes>
    if e &&& 1L = 0L then kptrNull
    elif e &&& 0x80L <> 0L && lyrPageSplit entry span = 0 then kptrNull
    else kptrOf ((lyrPageNoNx (kRd64 entry 0<bytes>)) &&& 0x000FFFFFFFFFF000L)

/// Remove the identity mapping of the page holding `a` (nothing to do when it is not mapped).
let lyrPageUnmap4k (a: PAddr) =
    let phys = pageAlignDown (int64 a)
    let pml4 = kptrOf (int64 (cpuReadCr3 ()) &&& ~~~0xFFFL)
    let pml4i = int ((phys / pagePdptSpanL) &&& 0x1FFL)
    let pdpti = int ((phys / pagePdSpanL) &&& 0x1FFL)
    let pdi = int ((phys / pagePtSpanL) &&& 0x1FFL)
    let pti = int ((phys / pageSizeL) &&& 0x1FFL)
    let pml4e = kRd64 pml4 ((pml4i * 8) * 1<bytes>)
    if pml4e &&& 1L = 1L then
        let pdpt = kptrOf ((lyrPageNoNx pml4e) &&& 0x000FFFFFFFFFF000L)
        let pd = lyrPageTableUnder (kAdd pdpt ((pdpti * 8) * 1<bytes>)) pagePdSpanL
        if int64 pd <> 0L then
            let pt = lyrPageTableUnder (kAdd pd ((pdi * 8) * 1<bytes>)) pagePtSpanL
            if int64 pt <> 0L then
                if kRd64 pt ((pti * 8) * 1<bytes>) &&& 1L = 1L then
                    kWr64 pt ((pti * 8) * 1<bytes>) 0L
                    lyrPageChangedPresent <- true

/// 1 when the page holding `a` is mapped (a 4K PTE or a large page), else 0. Never allocates or splits.
let lyrPageIsMapped (a: PAddr) : int =
    let phys = pageAlignDown (int64 a)
    let pml4 = kptrOf (int64 (cpuReadCr3 ()) &&& ~~~0xFFFL)
    let pml4e = kRd64 pml4 ((int ((phys / pagePdptSpanL) &&& 0x1FFL) * 8) * 1<bytes>)
    if pml4e &&& 1L = 0L then 0
    else
    let pdpte = kRd64 (kptrOf ((lyrPageNoNx pml4e) &&& 0x000FFFFFFFFFF000L)) ((int ((phys / pagePdSpanL) &&& 0x1FFL) * 8) * 1<bytes>)
    if pdpte &&& 1L = 0L then 0
    elif pdpte &&& 0x80L <> 0L then 1
    else
    let pde = kRd64 (kptrOf ((lyrPageNoNx pdpte) &&& 0x000FFFFFFFFFF000L)) ((int ((phys / pagePtSpanL) &&& 0x1FFL) * 8) * 1<bytes>)
    if pde &&& 1L = 0L then 0
    elif pde &&& 0x80L <> 0L then 1
    else
    let pte = kRd64 (kptrOf ((lyrPageNoNx pde) &&& 0x000FFFFFFFFFF000L)) ((int ((phys / pageSizeL) &&& 0x1FFL) * 8) * 1<bytes>)
    int (pte &&& 1L)

/// 1 when any page of [p, p+bytes) is mapped. Never allocates or splits. (RC.29)
let pageAnyMappedP (p: PAddr) (bytes: int) : int =
    let finish = pageAlignUp (int64 p + int64 bytes)
    let mutable a = pageAlignDown (int64 p)
    let mutable hit = 0
    while a < finish && hit = 0 do
        hit <- lyrPageIsMapped (paddrOf a)
        a <- a + pageSizeL
    hit

/// Remove the identity mapping of [p, p+bytes): PTEs cleared, this CPU flushed; with APs up every other
/// CPU too (lyrPageShootdown), like a changed mapping. (RC.29; shootdown: track Z)
let pageUnmapRangeP (p: PAddr) (bytes: int) =
    lyrPageChangedPresent <- false
    let finish = pageAlignUp (int64 p + int64 bytes)
    let mutable a = pageAlignDown (int64 p)
    let wp = pageWpOff ()
    while a < finish do
        lyrPageUnmap4k (paddrOf a)
        a <- a + pageSizeL
    pageWpRestore wp
    lyrPageFlushLocal ()
    if lyrPageChangedPresent && lyrPageSmpUp then lyrPageShootdown ()
    lyrPageChangedPresent <- false

/// Make the one page at p a stack guard: its PTE is cleared so an overflow into it faults. bytes must be
/// exactly one page (anything else panics). With APs up every other CPU is flushed too (lyrPageShootdown,
/// the same path as pageUnmapRangeP), so an overflow into the guard faults on every CPU at once. The guard
/// frame stays allocated until rtProcReap remaps it (pageMapIdentityRangeWbP) before freeing.
/// (RC.29, main 2026-12-16; RB3.6 proc stacks; shootdown: track Z)
let pageGuardP (p: PAddr) (bytes: int) =
    if bytes <> int pageSizeL || int64 p &&& (pageSizeL - 1L) <> 0L then
        kernelPanic "[PAGE] pageGuardP takes exactly one aligned page"
    lyrPageChangedPresent <- false
    let wp = pageWpOff ()
    lyrPageUnmap4k p
    pageWpRestore wp
    lyrPageFlushLocal ()
    if lyrPageChangedPresent && lyrPageSmpUp then lyrPageShootdown ()
    lyrPageChangedPresent <- false

/// Identity-map [p, p+bytes) uncached, for device registers (1 = mapped, 0 = out of page-table memory).
let pageMapIdentityRangeP (p: PAddr) (bytes: int) : int = lyrPageMapRange p bytes 0x13L
/// Identity-map the page holding `a` uncached (device registers): present | writable | cache-disable.
let pageMapIdentity4kP (a: PAddr) : int = lyrPageMapRange a 1 0x13L
/// Identity-map [p, p+bytes) write-back cacheable, for RAM a device shares with the host or CPU (ivshmem,
/// a coherent aperture). Never for device registers. (RC.29)
let pageMapIdentityRangeWbP (p: PAddr) (bytes: int) : int = lyrPageMapRange p bytes 0x3L

// int32-port: retype when users move (pageTableEnsure, pageMapIdentity4k, pageMapIdentityRange)
let pageTableEnsure (entryAddr: int) : int = int (int64 (pageTableEnsureK (kptrOf (int64 entryAddr))))
let pageMapIdentity4k (addr: int) : int = pageMapIdentity4kP (paddrOf (int64 addr))
let pageMapIdentityRange (baseAddr: int) (bytes: int) : int = pageMapIdentityRangeP (paddrOf (int64 baseAddr)) bytes


// ============================================================================
// Persistent boot log (survives warm resets)
// ============================================================================
// A fixed physical region (firmware doesn't clear RAM on a warm reset) holds
// two 16 KiB log slots used alternately, so the previous boot's log stays
// intact for the whole of this boot. Used only if every page of it is
// EfiConventionalMemory in this boot's UEFI map; it is then withdrawn from
// the page allocator.
//   +0 magic  +8 boot count  +16 current slot  +24 pos[0]  +32 pos[1]
//   +4096 slot 0, +4096+16384 slot 1
// (logPersistPhys and logPersistPages are defined with the bitmap, above.)
let logPersistBase = kvaOfPaddr (paddrOf logPersistPhys)
let logPersistSlotSize = 16384
let logPersistMagic = 0x4C4F4752494E4731L   // "LOGRING1"
let mutable logPersistOn = 0
let mutable logPrevSlot = -1         // slot holding the previous boot's log
let mutable logPrevPos = 0
let mutable logBootCount = 0

/// UEFI memory type of the descriptor holding the whole page at `a` (-1: none).
let pageUefiTypeAt (a: PAddr) =
    let addr = int64 a
    let mapBase = kptrOf (int64 (ctxRead64 ctxMemoryMapBase))
    let mapCount = int (int64 (ctxRead64 ctxMemoryMapCount))
    let descSize = int (int64 (ctxRead64 ctxMemoryMapDescSize))
    let mutable typ = -1
    let mutable di = 0
    if int64 mapBase <> 0L && descSize <> 0 then
        while di < mapCount do
            let desc = kAdd mapBase ((di * descSize) * 1<bytes>)
            let phys = kRd64 desc 8<bytes>
            let bytes = kRd64 desc 24<bytes> * 4096L
            if addr >= phys && addr + 4096L <= phys + bytes then typ <- kRd32 desc 0<bytes>
            di <- di + 1
    typ

let logPersistUsable () =
    let mutable ok = 1
    let mutable i = 0
    while i < logPersistPages do
        if pageUefiTypeAt (paddrOf (logPersistPhys + int64 (i * 4096))) <> 7 then ok <- 0
        i <- i + 1
    ok

let logSlotAddr (slot: int) : KPtr = kAdd logPersistBase ((4096 + slot * logPersistSlotSize) * 1<bytes>)

// Move the live ring (bytes so far) into the new slot and keep writing there
let logPersistAdopt (slot: int) =
    let dst = logSlotAddr slot
    // The live ring: base.fs's static ring (set on the first logged byte; if
    // nothing was logged yet, n = 0 and it is not read).
    let oldBase = kptrOf (int64 logRingBase)
    let n = if logRingPos < logRingSize then logRingPos else logRingSize
    let mutable k = logRingPos - n
    while k < logRingPos do
        kWr8 dst ((k &&& (logPersistSlotSize - 1)) * 1<bytes>) (kRd8 oldBase ((k &&& (logRingSize - 1)) * 1<bytes>))
        k <- k + 1
    kWr64 logPersistBase ((24 + slot * 8) * 1<bytes>) (int64 logRingPos)
    // int32-port: retype with base.fs (logRingBase, logRingPosSlot are raw addresses)
    logRingBase <- int (int64 dst)
    logRingSize <- logPersistSlotSize
    logRingPosSlot <- int (int64 (kAdd logPersistBase ((24 + slot * 8) * 1<bytes>)))

let logPersistInit () =
    if logPersistUsable () = 1 then
        let startIdx = pageIdxOfPaddr (paddrOf logPersistPhys)
        pageReserveIdxRange startIdx (startIdx + logPersistPages)
        pageResetHint ()
        let h = logPersistBase
        let valid = if kRd64 h 0<bytes> = logPersistMagic then 1 else 0
        let cur = int (kRd64 h 16<bytes> &&& 1L)
        if valid = 1 then
            logPrevSlot <- cur
            logPrevPos <- int (kRd64 h ((24 + cur * 8) * 1<bytes>))
            logBootCount <- int (kRd64 h 8<bytes>) + 1
        else
            logBootCount <- 1
        let slot = if valid = 1 then 1 - cur else 0
        kWr64 h 8<bytes> (int64 logBootCount)
        kWr64 h 16<bytes> (int64 slot)
        logPersistAdopt slot
        kWr64 h 0<bytes> logPersistMagic
        logPersistOn <- 1

// Start offset (absolute position) of the last `lines` lines ending at pos
let logTailStartK (rb: KPtr) (size: int) (pos: int) (lines: int) =
    let lowest = if pos > size then pos - size else 0
    let mutable k = pos - 1
    let mutable seen = 0
    while k > lowest && seen <= lines do
        if kRd8 rb ((k &&& (size - 1)) * 1<bytes>) = 10 then seen <- seen + 1
        k <- k - 1
    if seen > lines then k + 2 else lowest

// int32-port: retype when users move (logTailStart; ap.fs passes base.fs's logRingBase)
let logTailStart (rb: int) (size: int) (pos: int) (lines: int) =
    logTailStartK (kptrOf (int64 rb)) size pos lines

// Print the previous boot's last lines (e.g. the panic that caused a reset)
let logPrintPrevious (lines: int) =
    if logPrevSlot >= 0 && logPrevPos > 0 then
        let rb = logSlotAddr logPrevSlot
        let start = logTailStartK rb logPersistSlotSize logPrevPos lines
        putS "[LOG] ---- previous boot (#"
        putd (logBootCount - 1)
        putS "), last lines ----\n"
        let mutable k = start
        while k < logPrevPos do
            let c = kRd8 rb ((k &&& (logPersistSlotSize - 1)) * 1<bytes>)
            if c <> 13 then putc c
            k <- k + 1
        putS "[LOG] ---- end of previous boot ----\n"
