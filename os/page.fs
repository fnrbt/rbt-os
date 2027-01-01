[<AutoOpen>]
module Page

open PageScalar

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
// files call.

// The ordinary allocator tracks only 1 MiB .. 4 GiB (one free bit per
// 4 KiB page), preserving the physical address limit of 32-bit DMA users.
// A separate above-4-GiB pool supplies 2 MiB chunks exclusively for guest RAM.
let maxPages = 1048576 - 256
let pageSize = 4096
let pageSizeL = 4096L
let pageBasePhys = 0x100000L          // physical address of page index 0
let pageAllocMinPhys = 0x1000000L
let pageStackReserveBytes = 0x2000000L
let pagePtSpanL = 0x200000L
let pagePdSpanL = 0x40000000L
let pagePdptSpanL = pagePdSpanL * 512L
// Persistent boot log window (see the end of this file); the bitmap avoids it.
let logPersistPhys = 0x0F000000L     // 240 MiB
let logPersistSlotSize = 2 * 1024 * 1024
let logPersistRecords = 32768
let private logSlotBytes = logPersistSlotSize + logPersistRecords * 32
let logPersistPages = 1 + 2 * (logSlotBytes / 4096) + 16

// A PagePool is a kernel allocation authority, not a process message. Its
// metadata is outside any GC heap. All mutable fields are under its own lock.
[<Struct>]
type PagePool = private PagePool of KPtr

let private poolMapBytes slots = ((slots + 63) / 64) * 8<bytes>
let private poolHeaderBytes = 72<bytes>
let private poolFreeMap state = kAdd state poolHeaderBytes
let private poolSlots state = kRd32 state 16<bytes>
let private poolAllocMap state = kAdd (poolFreeMap state) (poolMapBytes (poolSlots state))
let private poolGuestMap state = kAdd (poolAllocMap state) (poolMapBytes (poolSlots state))
let private poolFree state = kRd32 state 20<bytes>
let private poolSetFree state n = kWr32 state 20<bytes> n
// All free frames are in [floor, ceiling). A return reopens both searches.
let private poolFloor state = kRd32 state 24<bytes>
let private poolSetFloor state i = kWr32 state 24<bytes> i
let private poolCeiling state = kRd32 state 40<bytes>
let private poolSetCeiling state i = kWr32 state 40<bytes> i
// A bulk allocation can leave a short or unaligned tail above it. Reuse
// its search result for subsequent requests with the same alignment and
// at least that size (notably consecutive low guest RAM chunks).
let private poolBulkLimit state count align =
    if kRd32 state 44<bytes> = align && kRd32 state 48<bytes> <= count then kRd32 state 52<bytes>
    else poolCeiling state
let private poolSetBulkLimit state count align index =
    kWr32 state 44<bytes> align
    kWr32 state 48<bytes> count
    kWr32 state 52<bytes> index
// A failed unaligned search bounds the largest free run until the next
// return. Repeated oversized requests must not rescan fragmented RAM.
let private poolMiss state = kRd32 state 28<bytes>
let private poolSetMiss state n = kWr32 state 28<bytes> n
// Free frames promised to process heaps that have not faulted them in yet.
// Every other allocation must leave them; see "process heap windows".
let private poolPromised state = kRd32 state 56<bytes>
let private poolSetPromised state n = kWr32 state 56<bytes> n
let private poolBase state = kRd64 state 8<bytes>
let private poolHeader (PagePool state) = state
// IRQ-safe spinlock: disables local IRQs before taking the pool spinlock and
// saves the prior IF bit at state+60 (unused 4-byte slot between poolPromised
// at +56 and pageHeapState at +64) so #PF rtHeapFault or an ISR cannot deadlock.
[<NoPreempt>]
let private poolLock (state: KPtr) =
    let irqWas = irqSaveDisable ()
    spinLockK state
    kWr32 state 60<bytes> (if irqWas then 1 else 0)
[<NoPreempt>]
let private poolUnlock (state: KPtr) =
    let irqWas = kRd32 state 60<bytes> <> 0
    spinUnlockK state
    irqRestore irqWas

// Initial kernel wiring retains this reference for privileged legacy callers.
let mutable private kernelPool = PagePool kptrNull
let pagePoolStore (slot: KPtr) (PagePool state) = kWrPtr slot 0<bytes> state
let pagePoolLoad (slot: KPtr) = PagePool (kRdPtr slot 0<bytes>)

// Range writes and the forward search are in page_scalar.fs.
let private bitmapBit idx = 1L <<< (idx &&& 63)
let private bitmapHas map idx =
    kRd64 map (bitmapWord idx) &&& bitmapBit idx <> 0L

// Last matching bit in [start, finish), or start - 1.
let private bitmapLast map start finish value =
    let mutable i = finish - 1
    let mutable found = false
    while i >= start && not found do
        let word = kRd64 map (bitmapWord i)
        let bits = (if value then word else ~~~word) &&& lowBits ((i &&& 63) + 1)
        if bits = 0L then
            i <- (i &&& ~~~63) - 1
        else
            i <- i &&& ~~~63
            let mutable b = bits
            if b &&& ~~~0xFFFFFFFFL <> 0L then i <- i + 32; b <- b >>> 32
            if b &&& 0xFFFF0000L <> 0L then i <- i + 16; b <- b >>> 16
            if b &&& 0xFF00L <> 0L then i <- i + 8; b <- b >>> 8
            if b &&& 0xF0L <> 0L then i <- i + 4; b <- b >>> 4
            if b &&& 0xCL <> 0L then i <- i + 2; b <- b >>> 2
            if b &&& 2L <> 0L then i <- i + 1
            found <- true
    max i (start - 1)

// Also used for the scheduler's per-CPU residency bitmap.
let internal bitmapNextSet map start finish = bitmapFind map start finish true

let pageAlignDown (addr: int64) =
    (addr / pageSizeL) * pageSizeL

let pageAlignUp (addr: int64) =
    ((addr + pageSizeL - 1L) / pageSizeL) * pageSizeL

let private pageReserveLocked state startIdx endIdx =
    let map = poolFreeMap state
    let stop = min endIdx (poolSlots state)
    let mutable removed = 0
    let mutable i = bitmapFind map (max 0 startIdx) stop true
    while i < stop do
        let finish = bitmapFind map i stop false
        bitmapWriteRange map i finish false
        removed <- removed + finish - i
        i <- bitmapFind map finish stop true
    poolSetFree state (poolFree state - removed)
    removed

let pageReserveIdxRange (startIdx: int) (endIdx: int) =
    let state = poolHeader kernelPool
    poolLock state
    let removed = pageReserveLocked state startIdx endIdx
    poolUnlock state
    removed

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

// Place allocator metadata in conventional RAM, outside the BSP stack and log.
let private pageMetadataPick (mapCount: int) (rsp: int64) (need: int64) : int64 =
    let limit = pageBasePhys + int64 maxPages * pageSizeL
    let sLo = rsp - pageStackReserveBytes
    let sHi = rsp + pageStackReserveBytes
    let lLo = logPersistPhys
    let lHi = logPersistPhys + int64 logPersistPages * pageSizeL
    let mutable found = 0L
    let mutable di = 0
    while di < mapCount && found = 0L do
        if bootMemDescType di = 7 then
            let phys = int64 (bootMemDescPhys di)
            let endPhys = pageAlignDown (phys + bootMemDescPages di * pageSizeL)
            let mutable a = if phys < pageAllocMinPhys then pageAllocMinPhys else pageAlignUp phys
            a <- pageSkipWindow a need sLo sHi
            a <- pageSkipWindow a need lLo lHi
            a <- pageSkipWindow a need sLo sHi
            if logEarly <> kptrNull then
                let early = int64 (paddrOfKva logEarly)
                a <- pageSkipWindow a need early (early + 65536L)
                a <- pageSkipWindow a need sLo sHi
                a <- pageSkipWindow a need lLo lHi
                a <- pageSkipWindow a need sLo sHi
            if a + need <= endPhys && a + need <= limit then found <- a
        di <- di + 1
    found

// RtBoot returns zero descriptors for a missing map. A zero stride is also unusable.
let pageMapCount () =
    if bootMemDescBytes () = 0<bytes> then 0 else bootMemDescCount ()

// There is no allocator (or runtime scratch arena) at UART bring-up. Use
// exactly the allocator's UEFI/stack exclusions for the early journal too.
let logEarlyInit () =
    logStartTicks <- int64 (cycles ())
    logEarly <- kvaOfPaddr (paddrOf (pageMetadataPick (pageMapCount ()) (int64 (ArchHw.readSp ())) 65536L))

// Initialize the allocator from the boot runtime's UEFI memory map.
// Only EfiConventionalMemory descriptors are added. The UEFI stub allocates
// the GC heap and memory-map buffer as LoaderData, so those ranges stay owned.
let private pageInitLow () =
    let descriptors = pageMapCount ()
    let rsp = int64 (ArchHw.readSp ())
    // Two maps distinguish free pages, live allocations and unavailable frames.
    // One additional bit per 2 MiB records low guest chunks separately.
    let bytes = int (poolHeaderBytes + 2 * poolMapBytes maxPages + poolMapBytes 2048)
    let need = pageAlignUp (int64 bytes)
    let physical = pageMetadataPick descriptors rsp need
    if physical = 0L then kernelPanic "[PAGE] no conventional RAM for allocator metadata"
    let state = kvaOfPaddr (paddrOf physical)
    kZero state (int need * 1<bytes>)
    kWr64 state 8<bytes> pageBasePhys
    kWr32 state 16<bytes> maxPages
    let map = poolFreeMap state
    let mutable count = 0
    for di = 0 to descriptors - 1 do
        if bootMemDescType di = 7 then
            let phys = int64 (bootMemDescPhys di)
            let start = pageIdxClamp (max pageAllocMinPhys (pageAlignUp phys))
            let finish = pageIdxClamp (phys + bootMemDescPages di * pageSizeL)
            let mutable i = bitmapFind map start finish false
            while i < finish do
                let stop = bitmapFind map i finish true
                bitmapWriteRange map i stop true
                count <- count + stop - i
                i <- bitmapFind map stop finish false
    poolSetFree state count
    poolSetCeiling state maxPages
    pageReserveLocked state (pageIdxClamp (rsp - pageStackReserveBytes)) (pageIdxClamp (pageAlignUp (rsp + pageStackReserveBytes))) |> ignore
    pageReserveLocked state (pageIdxClamp physical) (pageIdxClamp (physical + need)) |> ignore
    if logEarly <> kptrNull then
        let early = int64 (paddrOfKva logEarly)
        pageReserveLocked state (pageIdxClamp early) (pageIdxClamp (early + 65536L)) |> ignore
    pageReserveLocked state (pageIdxClamp logPersistPhys) (pageIdxClamp (logPersistPhys + int64 logPersistPages * pageSizeL)) |> ignore
    kernelPool <- PagePool state

// VM CPU-table publication also uses this kernel lock; do not allocate under it.
let pageLockTake () = poolLock (poolHeader kernelPool)
let pageLockDrop () = poolUnlock (poolHeader kernelPool)

/// Frames an allocation may take: free ones not promised to a process heap.
let pagePoolFreeCount (PagePool state) = poolFree state - poolPromised state
let pageFreeCount () = pagePoolFreeCount kernelPool

// Pack stacks, small buffers and long-lived page tables from the low end.
// Allocate large windows (at least one 2 MiB span) from the high end, so a
// small survivor between two windows cannot split their combined free run.
// Both searches cover the entire pool: there is no fixed partition.
let private pagePoolFindRun state count align =
    let map = poolFreeMap state
    let phys = int (poolBase state / pageSizeL)
    let low = poolFloor state
    let high = poolCeiling state
    let mutable found = -1
    if count < 512 then
        let first = bitmapFind map low high true
        let mutable i = first
        while i <= high - count && found < 0 do
            let start = if align = 1 then i else ((i + phys + align - 1) / align) * align - phys
            if start > high - count then i <- high
            else
                let busy = bitmapFind map (if start = i then i + 1 else start) (start + count) false
                if busy = start + count then found <- start
                else i <- bitmapFind map (busy + 1) high true
        poolSetFloor state (if found = first then first + count else first)
    else
        let limit = poolBulkLimit state count align
        let last = bitmapLast map low limit true
        let mutable i = last
        while i >= low + count - 1 && found < 0 do
            let candidate = i + 1 - count
            let start = if align = 1 then candidate else ((candidate + phys) / align) * align - phys
            if start < low then i <- low - 1
            else
                let busy = bitmapLast map start (if start = candidate then i else start + count) false
                if busy < start then found <- start
                else i <- bitmapLast map low busy true
        if limit = high then
            poolSetCeiling state (if found >= 0 && found + count = last + 1 then found else last + 1)
        if found >= 0 then poolSetBulkLimit state count align found
    found

type private PageUse = KernelPages | GuestChunk

let private pagePoolTakeLocked state count align useFor =
    let miss = poolMiss state
    let i =
        if count > poolFree state - poolPromised state || (miss <> 0 && count >= miss) then -1
        else
            let run = pagePoolFindRun state count align
            if run < 0 && align = 1 then poolSetMiss state count
            run
    if i < 0 then paddrOf 0L
    else
        let finish = i + count
        let phys = poolBase state + int64 i * pageSizeL
        bitmapWriteRange (poolFreeMap state) i finish false
        if useFor = GuestChunk then
            let chunk = int (phys / pagePtSpanL)
            bitmapWriteRange (poolGuestMap state) chunk (chunk + 1) true
        else bitmapWriteRange (poolAllocMap state) i finish true
        poolSetFree state (poolFree state - count)
        paddrOf phys

let private pagePoolTake (PagePool state) count align useFor =
    if count <= 0 || align <= 0 || align > maxPages then paddrOf 0L
    else
        poolLock state
        let result = pagePoolTakeLocked state count align useFor
        poolUnlock state
        result

/// Physically aligned, contiguous kernel pages. Zero on invalid size or exhaustion.
let pagePoolAllocK (pool: PagePool) (count: int<pages>) (alignment: int<pages>) : KPtr =
    kvaOfPaddr (pagePoolTake pool (int count) (int alignment) KernelPages)

let private poolIndex state (p: PAddr) =
    let off = int64 p - poolBase state
    if off < 0L || off % pageSizeL <> 0L || off / pageSizeL >= int64 (poolSlots state) then -1
    else int (off / pageSizeL)

let private poolReturn state start count =
    bitmapWriteRange (poolFreeMap state) start (start + count) true
    if start < poolFloor state then poolSetFloor state start
    if start + count > poolCeiling state then poolSetCeiling state (start + count)
    // A return strictly below the last bulk run cannot bridge its first page.
    if start + count > kRd32 state 52<bytes> then kWr32 state 44<bytes> 0
    poolSetMiss state 0
    poolSetFree state (poolFree state + count)

/// Atomically return a range of live pages. If any frame is unavailable or
/// the range is unaligned, reject the entire release without changing the pool.
let pagePoolFreeK (PagePool state) (k: KPtr) (count: int<pages>) =
    let n = int count
    let start = poolIndex state (paddrOfKva k)
    if start < 0 || n <= 0 || n > poolSlots state - start then false
    else
        poolLock state
        let finish = start + n
        let map = poolAllocMap state
        let live = bitmapFind map start finish false = finish
        if live then
            bitmapWriteRange map start finish false
            poolReturn state start n
        poolUnlock state
        live

/// One 4 KiB page (paddrOf 0L when out of memory).
let pageAllocP () : PAddr = pagePoolTake kernelPool 1 1 KernelPages
/// `count` physically contiguous pages (paddrOf 0L when none).
let pageAllocContiguousP (count: int) : PAddr = pagePoolTake kernelPool count 1 KernelPages
let pageAllocAlignedP (count: int) (alignment: int) : PAddr = pagePoolTake kernelPool count alignment KernelPages
let pageAllocK () : KPtr = kvaOfPaddr (pageAllocP ())
let pageAllocContiguousK (count: int) : KPtr = kvaOfPaddr (pageAllocContiguousP count)
let pageAllocAlignedK (count: int) (alignment: int) : KPtr = kvaOfPaddr (pageAllocAlignedP count alignment)
let pageFreeContiguousK (k: KPtr) (count: int<pages>) = pagePoolFreeK kernelPool k count |> ignore
/// Whether the allocator took the page back.
let internal pageTryFreeK (k: KPtr) : bool = pagePoolFreeK kernelPool k 1<pages>
let pageFreeK (k: KPtr) = pageTryFreeK k |> ignore
let pageFreeP (p: PAddr) = pageFreeK (kvaOfPaddr p)


// UEFI may leave its page tables read-only (with CR0.WP = 1 that faults even
// at ring 0). Edits to them go between pageWpOff/pageWpRestore, or through
// withWpCleared. Interrupts are not touched: keep the window short.
let cr0WpBit = 0x10000L

let pageWpOff () : int64 =
    if ArchHw.isArm64 then 0L
    else
        let cr0 = ArchHw.readCr0Reg ()
        if cr0 &&& cr0WpBit <> 0L then ArchHw.writeCr0Reg (cr0 &&& ~~~cr0WpBit)
        cr0

let pageWpRestore (oldCr0: int64) =
    if not ArchHw.isArm64 && oldCr0 &&& cr0WpBit <> 0L then ArchHw.writeCr0Reg oldCr0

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
        kptrOf (e &&& 0x000FFFFFFFFFF000L)
    elif e <> 0L then kptrNull
    else
        let page = pageAllocK ()
        if int64 page = 0L then kptrNull
        else
            kZero page (pageSize * 1<bytes>)
            kWr64 entry 0<bytes> (int64 page ||| 0x3L)
            page

// Boot-detected PCID / INVPCID capability flags (set once on BSP before AP startup).
let mutable private pcidFeatureEnabled = false
let mutable private invpcidFeatureEnabled = false
let pcidEnabled () : bool = pcidFeatureEnabled
let invpcidEnabled () : bool = invpcidFeatureEnabled

// Shared by mapping updates and CPU enrollment; installed before AP heap copies.
let mutable private pageGuardState = kptrNull
let mutable pageGuardTablePages = 0

/// Flush ALL TLB entries on the calling CPU across all PCIDs (0..4095) including globals.
/// Uses INVPCID type 2 when available, else toggles CR4.PGE (bit 7) via XOR when PCIDE=1
/// (guaranteed 0->1->0 or 1->0->1 transition per Intel SDM Vol 3A §4.10.4.1), else CR3 reload.
let pageTlbFlushAll () =
    if ArchHw.isArm64 then
        ArchHw.tlbFlushAllLow ()
    elif invpcidFeatureEnabled then
        cpuInvpcid 2 0 0L
    elif pcidFeatureEnabled then
        let enabled = irqSaveDisable ()
        let cr4 = ArchHw.readCr4Reg ()
        ArchHw.writeCr4Reg (cr4 ^^^ (1L <<< 7))
        ArchHw.writeCr4Reg cr4
        irqRestore enabled
    else
        ArchHw.writeRoot (ArchHw.readRoot ())

let private pageGuardCheckCpu () =
    if not ArchHw.isArm64 then
        let hasPcide = ArchHw.readCr4Reg () &&& (1L <<< 17) <> 0L
        if hasPcide <> pcidFeatureEnabled then
            kernelPanic "[PAGE] CPU CR4.PCIDE mismatch with boot policy"

let private pageGuardFlushLocal () =
    if ArchHw.isArm64 then
        ArchHw.tlbFlushAllLow ()
    else
        let enabled = irqSaveDisable ()
        if invpcidFeatureEnabled then
            cpuInvpcid 2 0 0L
        else
            let cr4 = ArchHw.readCr4Reg ()
            // XOR bit 7 guarantees a PGE transition whether PGE started 0 or 1,
            // flushing all PCIDs and global entries even when CR4.PCIDE=1.
            ArchHw.writeCr4Reg (cr4 ^^^ (1L <<< 7))
            ArchHw.writeCr4Reg cr4
            if not pcidFeatureEnabled then ArchHw.writeRoot (ArchHw.readRoot ())
        irqRestore enabled

[<NoPreempt>]
let private pageGuardLock (state: KPtr) =
    spinDepthDelta 1L
    while kXchg64 state 0<bytes> 1L <> 0L do cpuRelax ()

[<NoPreempt>]
let private pageGuardUnlock (state: KPtr) =
    kXchg64 state 0<bytes> 0L |> ignore
    spinDepthDelta -1L

let private pageGuardApicId () = ArchHw.hwCpuId ()

let private pageGuardIcrWait () =
    if not ArchHw.isArm64 then
        let mutable spins = 0
        while regRd32 lapicMmio 0x300<regoff> &&& 0x1000 <> 0 && spins < 50000000 do
            cpuRelax ()
            spins <- spins + 1
        if spins = 50000000 then kernelPanic "[PAGE] guard IPI delivery timeout"

// Send the currently staged shootdown request in `state` (+64..+104) to all
// online remote CPUs and wait synchronously for every acknowledgement.
// Caller holds pageGuardLock state and has interrupts enabled.
let private pageGuardSendRemoteIpis (state: KPtr) =
    if not ArchHw.isArm64 then
        let self = pageGuardApicId ()
        let mutable id = 0
        while id < 256 do
            if id <> self && kRd8 state ((256 + id) * 1<bytes>) <> 0 then
                let target = kRd64 state 8<bytes> + 1L
                // An IRQ can send a scheduler wake on this same local ICR.
                // Serialize the register pair, never the remote acknowledgement.
                let enabled = irqSaveDisable ()
                pageGuardIcrWait ()
                regWr32 lapicMmio 0x310<regoff> (id <<< 24)
                regWr32 lapicMmio 0x300<regoff> (kRd32 state 16<bytes>)
                irqRestore enabled
                let mutable spins = 0
                while kRd64 state 8<bytes> < target && spins < 50000000 do
                    cpuRelax ()
                    spins <- spins + 1
                if kRd64 state 8<bytes> < target then kernelPanic "[PAGE] guard IPI acknowledgement timeout"
            id <- id + 1

let private pageGuardShootdown (state: KPtr) =
    // Mode 0: full all-PCID + global invalidation on local and all remote CPUs.
    kWr32 state 64<bytes> 0
    kWr64 state 72<bytes> 0L
    kWr64 state 80<bytes> 0L
    kWr64 state 88<bytes> 0L
    kWr64 state 96<bytes> (if invpcidFeatureEnabled then 1L else 0L)
    kWr64 state 104<bytes> (if pcidFeatureEnabled then 1L else 0L)
    pageGuardFlushLocal ()
    pageGuardSendRemoteIpis state

// The state is null only on the BSP before SMP initialization.
let private pageMappingLock () =
    let state = pageGuardState
    if state <> kptrNull then
        let enabled = irqSaveDisable ()
        irqRestore enabled
        if not enabled then kernelPanic "[PAGE] mapping update requires interrupts"
        pageGuardLock state
    state

let private pageMappingUnlock (state: KPtr) =
    if state = kptrNull then pageGuardFlushLocal ()
    else
        pageGuardShootdown state
        pageGuardUnlock state

// Use the kernel root even when the caller runs under a private user CR3.
let private pageMappingRoot () =
    let state = pageGuardState
    let cr3 = if state = kptrNull then ArchHw.readRoot () else kRd64 state 32<bytes>
    kptrOf (cr3 &&& 0x000FFFFFFFFFF000L)

// Caller holds the mapping lock and has disabled CR0.WP.
let private pageMapIdentity4kLocked (a: PAddr) : int =
    if ArchHw.isArm64 then ArchHw.mapIdentity4kArch a false
    else
    let phys = pageAlignDown (int64 a)
    let pml4 = pageMappingRoot ()
    let pml4i = int ((phys / pagePdptSpanL) &&& 0x1FFL)
    let pdpti = int ((phys / pagePdSpanL) &&& 0x1FFL)
    let pdi = int ((phys / pagePtSpanL) &&& 0x1FFL)
    let pti = int ((phys / pageSizeL) &&& 0x1FFL)

    let pdpt = pageTableEnsureK (kAdd pml4 ((pml4i * 8) * 1<bytes>))
    if int64 pdpt = 0L then 0
    else
    let pdpte = kRd64 pdpt ((pdpti * 8) * 1<bytes>)
    if pdpte &&& 0x81L = 0x81L then
        if (pdpte &&& 0x000FFFFFC0000000L) = (phys &&& 0x000FFFFFC0000000L) then 1 else 0
    else
    let pd = pageTableEnsureK (kAdd pdpt ((pdpti * 8) * 1<bytes>))
    if int64 pd = 0L then 0
    else
    let pde = kRd64 pd ((pdi * 8) * 1<bytes>)
    if pde &&& 0x81L = 0x81L then
        if (pde &&& 0x000FFFFFFFE00000L) = (phys &&& 0x000FFFFFFFE00000L) then 1 else 0
    else
    let pt = pageTableEnsureK (kAdd pd ((pdi * 8) * 1<bytes>))
    if int64 pt = 0L then 0
    else
        let off = (pti * 8) * 1<bytes>
        let entry = kRd64 pt off
        if entry &&& 1L <> 0L then
            if entry &&& 0x000FFFFFFFFFF000L = phys then 1 else 0
        elif entry <> 0L then 0 // Includes saved, non-present stack guards.
        else
            kWr64 pt off (phys ||| 0x13L)
            1

// Caller holds the mapping lock and has disabled CR0.WP.
// Write-back variant for shared-RAM BARs (e.g. ivshmem): upgrades matching
// uncached 4 KiB leaf PTEs by clearing PCD/PWT.
let private pageMapIdentity4kWbLocked (a: PAddr) : int =
    if ArchHw.isArm64 then ArchHw.mapIdentity4kArch a true
    else
    let phys = pageAlignDown (int64 a)
    let pml4 = pageMappingRoot ()
    let pml4i = int ((phys / pagePdptSpanL) &&& 0x1FFL)
    let pdpti = int ((phys / pagePdSpanL) &&& 0x1FFL)
    let pdi = int ((phys / pagePtSpanL) &&& 0x1FFL)
    let pti = int ((phys / pageSizeL) &&& 0x1FFL)

    let pdpt = pageTableEnsureK (kAdd pml4 ((pml4i * 8) * 1<bytes>))
    if int64 pdpt = 0L then 0
    else
    let pdpte = kRd64 pdpt ((pdpti * 8) * 1<bytes>)
    if pdpte &&& 0x81L = 0x81L then
        if (pdpte &&& 0x000FFFFFC0000000L) = (phys &&& 0x000FFFFFC0000000L) then 1 else 0
    else
    let pd = pageTableEnsureK (kAdd pdpt ((pdpti * 8) * 1<bytes>))
    if int64 pd = 0L then 0
    else
    let pde = kRd64 pd ((pdi * 8) * 1<bytes>)
    if pde &&& 0x81L = 0x81L then
        if (pde &&& 0x000FFFFFFFE00000L) = (phys &&& 0x000FFFFFFFE00000L) then 1 else 0
    else
    let pt = pageTableEnsureK (kAdd pd ((pdi * 8) * 1<bytes>))
    if int64 pt = 0L then 0
    else
        let off = (pti * 8) * 1<bytes>
        let entry = kRd64 pt off
        if entry &&& 1L <> 0L then
            if entry &&& 0x000FFFFFFFFFF000L = phys then
                kWr64 pt off ((entry &&& ~~~0x18L) ||| 0x03L)
                1
            else 0
        elif entry <> 0L then 0
        else
            kWr64 pt off (phys ||| 0x03L)
            1

// This window belongs to private user address spaces, not the kernel root.
[<Measure>] type userva
type UserVa = int64<userva>
let umUserWindowBase : UserVa = 0x8000000000L<userva>

// Sparse NT address space: PDPT entries 4..259 (256 GiB) of the same PML4 slot.
// Supports Chromium/Edge PartitionAlloc GigaCage 32 GiB aligned reservations + V8 cages.
let pageSparseBase = 0x8100000000L
let pageSparseLimit = 0xC100000000L
// Low-VA private user windows in PML4[0]:
//   - Sub-4 GiB VAD window: [0x81000000, 0xC0000000) (PDPT[2] PDE[8..511]),
//     leaving [0x00000000, 0x80FFFFFF] (2 GiB RAM + low PCI32 MMIO) strictly supervisor-only.
//   - Fixed-base Win64 EXE window: [0x140000000, 0x180000000) (PDPT[5], 1 GiB;
//     runtime admission uses the first 2 MiB [0x140000000, 0x140200000)).
let pageLowBase = 0x81000000L
let pageLowLimit = 0xC0000000L
let pageLowFirstPde = 8
let pageLowPdeCount = 504
let pageFixedExeBase = 0x140000000L
let pageFixedExeLimit = 0x180000000L
let pageFixedExeMapLimit = 0x140200000L
let mutable private pageLowEnabled = false
let mutable private pageLowAllowed = false
let mutable private pageFixedExeEnabled = false
let mutable private pageFixedExeAllowed = false
let pageLowActive () : bool = pageLowEnabled
let pageFixedExeActive () : bool = pageFixedExeEnabled
let pageLowWindowActive () : bool = pageLowEnabled || pageFixedExeEnabled
let pageLowPde (i: int) : bool = pageLowEnabled && i >= pageLowFirstPde && i < pageLowFirstPde + pageLowPdeCount
let pageFixedExePdpt (i: int) : bool = pageFixedExeEnabled && i = 5
let pageFixedExeContains (va: int64) : bool =
    pageFixedExeEnabled && va >= pageFixedExeBase && va < pageFixedExeMapLimit
// Off unless the boot profile calls pageEnableSparse / pageEnableLow. `Allowed`
// is set by pageInit when firmware leaves the window alone, and cleared for good
// by the first supervisor mapping in it or by a refused activation.
let mutable private pageSparseEnabled = false
let mutable private pageSparseAllowed = false

/// True for a PML4[1] PDPT index owned by private sparse mappings. Always false
/// while the window is inactive: supervisor entries are then shared as usual.
let pageSparsePdpt (i: int) : bool = pageSparseEnabled && i >= 4 && i < 260

let private pageRangeOverlap (lo: int64) (hi: int64) (start: int64) (finish: int64) =
    start < hi && finish > lo

let private pageSparseOverlap (start: int64) (finish: int64) =
    pageRangeOverlap pageSparseBase pageSparseLimit start finish

let private pageLowOverlap (start: int64) (finish: int64) =
    pageRangeOverlap pageLowBase pageLowLimit start finish

let private pageFixedExeOverlap (start: int64) (finish: int64) =
    pageRangeOverlap pageFixedExeBase pageFixedExeLimit start finish

/// Can a memory BAR at this base reach the sparse window? A BAR is a power of
/// two in size and aligned to it, so its lowest set address bit bounds the size
/// without probing the device. Below the window only 0x8000000000 can reach it.
/// Zero is unassigned. The low four bits (BAR flags) are ignored.
let pageSparseBarConflict (baseAddress: int64) : bool =
    let a = baseAddress &&& ~~~0xFL
    a > 0L && a < pageSparseLimit && pageSparseOverlap a (a + (a &&& (0L - a)))

/// Can a 32-bit memory BAR at `baseAddress` (bounded above by `nextBar` if > 0)
/// reach the sub-4 GiB low-VA window [pageLowBase, pageLowLimit)?
let pageLowBarConflictBounded (baseAddress: int64) (nextBar: int64) : bool =
    let a = baseAddress &&& ~~~0xFL
    if a <= 0L || a >= pageLowLimit then false
    else
        let natural = a + (a &&& (0L - a))
        let finish = if nextBar > a && nextBar < natural then nextBar else natural
        pageLowOverlap a finish

let pageLowBarConflict (baseAddress: int64) : bool =
    pageLowBarConflictBounded baseAddress 0L

/// Can a memory BAR at this base reach the fixed-base EXE window [0x140000000, 0x180000000)?
let pageFixedExeBarConflict (baseAddress: int64) : bool =
    let a = baseAddress &&& ~~~0xFL
    a > 0L && a < pageFixedExeLimit && pageFixedExeOverlap a (a + (a &&& (0L - a)))

/// BSP only, after PCI enumeration and before any private root or other CPU
/// exists. `barsClear`: no memory BAR satisfies pageSparseBarConflict. The first
/// call is final: it activates the window, or leaves it to supervisor mappings
/// if barsClear is false, firmware needs the range or something was mapped there.
let pageEnableSparse (barsClear: bool) : unit =
    if not pageSparseEnabled then
        if ArchHw.isArm64 || (barsClear && pageSparseAllowed) then pageSparseEnabled <- true
        else pageSparseAllowed <- false

let pageEnableLow (lowBarsClear: bool) (fixedBarsClear: bool) : unit =
    if not pageLowEnabled then
        if lowBarsClear && pageLowAllowed then pageLowEnabled <- true
        else pageLowAllowed <- false
    if not pageFixedExeEnabled then
        if fixedBarsClear && pageFixedExeAllowed then pageFixedExeEnabled <- true
        else pageFixedExeAllowed <- false

// Only conventional RAM may lie in the window: the kernel never uses RAM that
// high. Any other type may be firmware, runtime or MMIO state still in use.
// Page counts are compared, not end addresses, so a huge count cannot wrap.
let private pageDescConflict (lo: int64) (hi: int64) (allowRam: bool) (di: int) =
    let phys = int64 (bootMemDescPhys di)
    let pages = bootMemDescPages di
    (not allowRam || bootMemDescType di <> 7) && pages <> 0L && phys >= 0L && phys < hi &&
    (phys >= lo || pages < 0L || pages > (lo - phys) / pageSizeL)

let private pageSparseConflict (di: int) =
    pageDescConflict pageSparseBase pageSparseLimit true di

let private pageLowConflict (di: int) =
    pageDescConflict pageLowBase pageLowLimit false di

let private pageFixedExeConflict (di: int) =
    pageDescConflict pageFixedExeBase pageFixedExeLimit false di

// The boot framebuffer is in use from the first instruction, and firmware need
// not describe it in the memory map.
let private pageGopConflict (lo: int64) (hi: int64) =
    let fb = int64 (bootGopFb ())
    let bytes = max 1L (int64 (bootGopStride ()) * int64 (bootGopH ()))
    fb > 0L && fb < hi && (fb >= lo || bytes > lo - fb)

let private pageSparseGopConflict () = pageGopConflict pageSparseBase pageSparseLimit
let private pageLowGopConflict () = pageGopConflict pageLowBase pageLowLimit
let private pageFixedExeGopConflict () = pageGopConflict pageFixedExeBase pageFixedExeLimit

// acpiInit has already installed the ECAM window, which firmware need not
// describe in the memory map either. The base is that of bus 0, each bus takes
// 1 MiB and the last bus is inclusive. The end is computed only for a base
// below the limit, so it cannot wrap.
let private pageEcamConflict (lo: int64) (hi: int64) =
    let ecam = int64 (paddrOfKva (int64 (pciEcamBase ()) * 1L<kva>))
    pciHasEcam () && ecam > 0L && ecam < hi &&
    pageRangeOverlap lo hi ecam (ecam + ((int64 pciEcamBusEnd + 1L) <<< 20))

let private pageSparseEcamConflict () = pageEcamConflict pageSparseBase pageSparseLimit
let private pageLowEcamConflict () = pageEcamConflict pageLowBase pageLowLimit
let private pageFixedExeEcamConflict () = pageEcamConflict pageFixedExeBase pageFixedExeLimit

let private pageMappingUserWindow (start: int64) (finish: int64) =
    (start < int64 umUserWindowBase + pagePdSpanL && finish > int64 umUserWindowBase) ||
    (pageSparseEnabled && pageSparseOverlap start finish) ||
    (pageLowEnabled && pageLowOverlap start finish) ||
    (pageFixedExeEnabled && pageFixedExeOverlap start finish)

// Kernel virtual region for process heaps (24 TiB, PML4 entries 48 and 49).
// No identity mapping may enter it.
let pageHeapBase = 0x180000000000L
let private pageHeapSlots = 256
let private pageHeapSlotSpan = 0x100000000L
let private pageHeapEnd = pageHeapBase + int64 pageHeapSlots * pageHeapSlotSpan
// Kernel virtual region for Pure-PIC dynamic .rbo instances (PML4 entry 50):
// 256 slots x 16 MiB = 4 GiB, sharing physical .text (R-X) and .rodata (R--)
// across DynHeaps while mapping private .got (RW- -> R-- RELRO) at base+GotOff.
let pageDynCodeBase = 0x190000000000L
let private pageDynCodeSlots = 256
let private pageDynCodeSlotSpan = 0x1000000L
let private pageDynCodeEnd = pageDynCodeBase + int64 pageDynCodeSlots * pageDynCodeSlotSpan
// Free-slot bitmap for pageDynCodeBase (256 slots = 4 x 64-bit words in raw memory),
// pre-allocated on BSP in pageHeapInit so all CPUs and processes share the same table.
let mutable private pageDynSlotMap = kptrNull
// Every supervisor mapping change (identity, WC, stack guard) asks here first.
// One that is let into the inactive sparse window keeps it inactive for good,
// even if the change then fails: the caller may use a firmware mapping instead.
let private pageMappingRefused (start: int64) (finish: int64) =
    let refused =
        pageMappingUserWindow start finish
        || (start < pageHeapEnd && finish > pageHeapBase)
        || (start < pageDynCodeEnd && finish > pageDynCodeBase)
    if not ArchHw.isArm64 && not refused then
        if pageSparseOverlap start finish then pageSparseAllowed <- false
        if pageLowOverlap start finish then pageLowAllowed <- false
        if pageFixedExeOverlap start finish then pageFixedExeAllowed <- false
    refused

// High allocation metadata lives below 4 GiB; count and first free index
// are shared kernel memory, as are the bitmap words that follow them. Cap
// the pool at the private user window so all chunks use the low PML4 slot.
let private pageHighBase = 0x100000000L
let private pageHighState () = kRdPtr (poolHeader kernelPool) 32<bytes>
let private pageHighSlots state = kRd32 state 8<bytes>
let private pageHighFreeMap state = kAdd state 16<bytes>
let private pageHighAllocMap state = kAdd (pageHighFreeMap state) (poolMapBytes (pageHighSlots state))

let private pageHighRelease state idx =
    bitmapWriteRange (pageHighFreeMap state) idx (idx + 1) true
    kWr32 state 0<bytes> (kRd32 state 0<bytes> + 1)
    if idx < kRd32 state 4<bytes> then kWr32 state 4<bytes> idx

/// Available 2 MiB guest RAM chunks in the high pool, separate from ordinary pages.
let pageGuestHighFree () =
    let state = pageHighState ()
    if state = kptrNull then 0 else kRd32 state 0<bytes>

/// Allocate one 2 MiB-aligned RAM chunk, preferring high memory.
let pageAllocGuestRamP () : PAddr =
    let state = pageHighState ()
    let mutable found = -1
    if state <> kptrNull then
        pageLockTake ()
        if kRd32 state 0<bytes> > 0 then
            let map = pageHighFreeMap state
            let idx = bitmapFind map (kRd32 state 4<bytes>) (pageHighSlots state) true
            bitmapWriteRange map idx (idx + 1) false
            bitmapWriteRange (pageHighAllocMap state) idx (idx + 1) true
            kWr32 state 0<bytes> (kRd32 state 0<bytes> - 1)
            kWr32 state 4<bytes> (idx + 1)
            found <- idx
        pageLockDrop ()
    if found < 0 then pagePoolTake kernelPool 512 512 GuestChunk
    else paddrOf (pageHighBase + int64 found * pagePtSpanL)

/// Return a live guest chunk, leaving ordinary pages and holes untouched.
let pageFreeGuestRamP (p: PAddr) =
    let phys = int64 p
    if phys >= pageBasePhys && phys % pagePtSpanL = 0L then
        let low = poolHeader kernelPool
        poolLock low
        if phys < pageHighBase then
            let chunk = int (phys / pagePtSpanL)
            let map = poolGuestMap low
            if bitmapHas map chunk then
                bitmapWriteRange map chunk (chunk + 1) false
                poolReturn low (poolIndex low p) 512
        else
            let state = pageHighState ()
            let i = (phys - pageHighBase) / pagePtSpanL
            if state <> kptrNull && i < int64 (pageHighSlots state) then
                let idx = int i
                let map = pageHighAllocMap state
                if bitmapHas map idx then
                    bitmapWriteRange map idx (idx + 1) false
                    pageHighRelease state idx
        poolUnlock low

// BSP only, before private roots or other CPUs exist. Do not replace a
// firmware mapping; accept it only if it already covers the requested RAM
// with writable, normally cached identity mappings.
let private pageMapGuestRam2M (phys: int64) =
    let pml4 = pageMappingRoot ()
    let pdpt = pageTableEnsureK pml4
    if pdpt = kptrNull || kRd64 pml4 0<bytes> &&& 2L = 0L then false
    else
        let dp = kAdd pdpt (int (phys / pagePdSpanL) * 8<bytes>)
        let d = kRd64 dp 0<bytes>
        if d &&& 0x81L = 0x81L then
            d &&& 0x101AL = 2L && (d &&& 0x000FFFFFC0000000L) = (phys &&& 0x000FFFFFC0000000L)
        else
            let pd = pageTableEnsureK dp
            if pd = kptrNull || kRd64 dp 0<bytes> &&& 2L = 0L then false
            else
                let ep = kAdd pd (int ((phys / pagePtSpanL) &&& 511L) * 8<bytes>)
                let e = kRd64 ep 0<bytes>
                if e = 0L then
                    kWr64 ep 0<bytes> (phys ||| 0x83L)
                    true
                elif e &&& 0x81L = 0x81L then
                    e &&& 0x101AL = 2L && e &&& 0x000FFFFFFFE00000L = phys
                elif e &&& 3L <> 3L then false
                else
                    let pt = kvaOfPaddr (paddrOf (e &&& 0x000FFFFFFFFFF000L))
                    let mutable i = 0
                    let mutable ok = true
                    while i < 512 && ok do
                        let pte = kRd64 pt (i * 8<bytes>)
                        ok <- pte &&& 0x9BL = 3L && pte &&& 0x000FFFFFFFFFF000L = phys + int64 i * pageSizeL
                        i <- i + 1
                    ok

let pageInit () =
    pageInitLow ()
    let descriptors = pageMapCount ()
    let mutable top = pageHighBase
    let mutable sparse = descriptors > 0 && not (pageSparseGopConflict ()) && not (pageSparseEcamConflict ())
    let mutable low = descriptors > 0 && not (pageLowGopConflict ()) && not (pageLowEcamConflict ())
    let mutable fixedExe = descriptors > 0 && not (pageFixedExeGopConflict ()) && not (pageFixedExeEcamConflict ())
    let mutable i = 0
    while i < descriptors do
        if bootMemDescType i = 7 then
            let finish = min (int64 umUserWindowBase) (int64 (bootMemDescPhys i) + bootMemDescPages i * pageSizeL)
            top <- max top finish
        if pageSparseConflict i then sparse <- false
        if pageLowConflict i then low <- false
        if pageFixedExeConflict i then fixedExe <- false
        i <- i + 1
    // Records the firmware, framebuffer and ECAM veto only; the windows stay inactive.
    pageSparseEnabled <- false
    pageSparseAllowed <- if ArchHw.isArm64 then true else sparse
    pageLowEnabled <- false
    pageLowAllowed <- if ArchHw.isArm64 then false else low
    pageFixedExeEnabled <- false
    pageFixedExeAllowed <- if ArchHw.isArm64 then false else fixedExe
    let count = if ArchHw.isArm64 then 0 else int ((top - pageHighBase) / pagePtSpanL)
    if count > 0 then
        let pages = (int (16<bytes> + 2 * poolMapBytes count) + pageSize - 1) / pageSize
        let state = pageAllocContiguousK pages
        if state <> kptrNull then
            kZero state ((pages * pageSize) * 1<bytes>)
            kWr32 state 4<bytes> count
            kWr32 state 8<bytes> count
            let rsp = int64 (ArchHw.readSp ())
            let wp = pageWpOff ()
            i <- 0
            while i < descriptors do
                if bootMemDescType i = 7 then
                    let start = max pageHighBase (int64 (bootMemDescPhys i))
                    let finish = min top (int64 (bootMemDescPhys i) + bootMemDescPages i * pageSizeL)
                    let mutable phys = ((start + pagePtSpanL - 1L) / pagePtSpanL) * pagePtSpanL
                    while phys + pagePtSpanL <= finish do
                        if (phys + pagePtSpanL <= rsp - pageStackReserveBytes || phys >= rsp + pageStackReserveBytes) &&
                           pageMapGuestRam2M phys then
                            let idx = int ((phys - pageHighBase) / pagePtSpanL)
                            if not (bitmapHas (pageHighFreeMap state) idx) then pageHighRelease state idx
                        phys <- phys + pagePtSpanL
                i <- i + 1
            pageWpRestore wp
            // Only new mappings on the BSP; IRQ/guard stubs are not installed yet.
            pageTlbFlushAll ()
            if kRd32 state 0<bytes> > 0 then kWrPtr (poolHeader kernelPool) 32<bytes> state
            else pagePoolFreeK kernelPool state (pages * 1<pages>) |> ignore
    kernelPool

/// Monotonic epoch bumped whenever kernel supervisor page mappings may have changed.
let mutable pageKernelMapEpoch : int64 = 1L

/// Identity-map one page without replacing existing mappings or guards.
let pageMapIdentity4kP (a: PAddr) : int =
    let start = pageAlignDown (int64 a)
    if pageMappingRefused start (start + pageSizeL) then 0
    else
        let state = pageMappingLock ()
        let wp = pageWpOff ()
        let ok = pageMapIdentity4kLocked a
        if ok = 1 then pageKernelMapEpoch <- pageKernelMapEpoch + 1L
        pageWpRestore wp
        pageMappingUnlock state
        ok

/// Identity-map [p, p+bytes) (1 = mapped, 0 = out of page-table memory).
let pageMapIdentityRangeP (p: PAddr) (bytes: int) : int =
    let start = pageAlignDown (int64 p)
    let finish = pageAlignUp (int64 p + int64 bytes)
    let mutable a = start
    let mutable ok = if pageMappingRefused start finish then 0 else 1
    let state = pageMappingLock ()
    let wp = pageWpOff ()
    while a < finish && ok = 1 do
        ok <- pageMapIdentity4kLocked (paddrOf a)
        a <- a + pageSizeL
    if a > start then pageKernelMapEpoch <- pageKernelMapEpoch + 1L
    pageWpRestore wp
    pageMappingUnlock state
    ok

/// Identity-map [p, p+bytes) write-back for shared-RAM BARs (upgrading any matching 4 KiB UC leaves).
let pageMapIdentityRangeWbP (p: PAddr) (bytes: int) : int =
    let start = pageAlignDown (int64 p)
    let finish = pageAlignUp (int64 p + int64 bytes)
    let mutable a = start
    let mutable ok = if pageMappingRefused start finish then 0 else 1
    let state = pageMappingLock ()
    let wp = pageWpOff ()
    while a < finish && ok = 1 do
        ok <- pageMapIdentity4kWbLocked (paddrOf a)
        a <- a + pageSizeL
    if a > start then pageKernelMapEpoch <- pageKernelMapEpoch + 1L
    pageWpRestore wp
    pageMappingUnlock state
    ok


// ============================================================================
// Process heap windows
// ============================================================================
// A window is a virtual reservation in its own 4 GiB slot (heap references
// are 32-bit offsets). Page 0 of the slot and everything past the window are
// never mapped, so both ends are guarded. Frames are single 4 KiB pages,
// zeroed and mapped by the kernel's #PF handler on first access.
//
// Every slot owns its four PDPT entries, and only one CPU at a time runs on
// (or builds) a heap. Committing a page therefore needs no mapping lock and no
// shootdown. Removing one does: clear P, shoot down, and only then free.
//
// `promised` frames are set aside when the window is reserved: a heap can
// always commit that many, whatever else is allocated. Past that a commit
// competes for ordinary free frames.
//
// State: two PDPT pages, then +8192 leaf NX bit, +8200 next slot to try, and
// from +8256 one record per slot: +0 pages (0 = free), +4 frames held
// (leaves and tables), +8 frames promised in total.
let private pageHeapStatePages = 4
let private pageHeapState (state: KPtr) = kRdPtr state 64<bytes>
let private pageHeapRecord (heaps: KPtr) slot = kAdd heaps ((8256 + slot * 16) * 1<bytes>)
let private pageHeapPages record = kRd32 record 0<bytes>
let private pageHeapHeld record = kRd32 record 4<bytes>
let private pageHeapPromise record = kRd32 record 8<bytes>
let private pageHeapAddressMask = 0x000FFFFFFFFFF000L

/// BSP only, before any private address space copies the kernel's root.
let pageHeapInit (pool: PagePool) =
    let (PagePool state) = pool
    let heaps = pagePoolAllocK pool (pageHeapStatePages * 1<pages>) 1<pages>
    if heaps = kptrNull then kernelPanic "[PAGE] no heap window state"
    kZero heaps (pageHeapStatePages * pageSize * 1<bytes>)
    if not ArchHw.isArm64 then
        // EFER.NXE. APs copy the BSP's EFER, and bit 63 is reserved without it.
        if hwReadMsr 0xC0000080 &&& 0x800L <> 0L then kWr64 heaps 8192<bytes> (1L <<< 63)
        let pml4 = pageMappingRoot ()
        let wp = pageWpOff ()
        // Firmware may identity-map all 48 bits; there is no RAM at 24 TiB.
        for i in 0 .. 1 do
            let index = int (pageHeapBase >>> 39) + i
            kWr64 pml4 (index * 8<bytes>) (int64 (paddrOfKva heaps) + int64 i * pageSizeL ||| 3L)
        // Likewise replace any firmware huge-page identity mapping at PML4[50]
        // (pageDynCodeBase) with a fresh zeroed PDPT and shared slot bitmap before
        // APs or private address spaces copy the kernel PML4 root.
        let dynPdpt = pagePoolAllocK pool 1<pages> 1<pages>
        if dynPdpt = kptrNull then kernelPanic "[PAGE] no dyn code PDPT"
        kZero dynPdpt (pageSize * 1<bytes>)
        kWr64 pml4 (int (pageDynCodeBase >>> 39) * 8<bytes>) (int64 (paddrOfKva dynPdpt) ||| 3L)
        let dynSlotMap = pagePoolAllocK pool 1<pages> 1<pages>
        if dynSlotMap = kptrNull then kernelPanic "[PAGE] no dyn slot map"
        kZero dynSlotMap (pageSize * 1<bytes>)
        pageDynSlotMap <- dynSlotMap
        pageWpRestore wp
        pageTlbFlushAll ()
        pageKernelMapEpoch <- pageKernelMapEpoch + 1L
    kWrPtr state 64<bytes> heaps

// Pool lock held. A promise not yet used is withheld from other allocations.
let private pageHeapAccount state record held promise =
    let owed = max 0 (promise - held)
    let before = max 0 (pageHeapPromise record - pageHeapHeld record)
    poolSetPromised state (poolPromised state + owed - before)
    kWr32 record 4<bytes> held
    kWr32 record 8<bytes> promise

let private pageHeapTake state record : KPtr =
    poolLock state
    let held = pageHeapHeld record
    let promise = pageHeapPromise record
    // Drawing on the promise first makes one withheld frame available.
    pageHeapAccount state record (held + 1) promise
    // A single frame needs no run search (which can throw, and so allocate).
    let ceiling = poolCeiling state
    let i =
        if poolFree state <= poolPromised state then ceiling
        else bitmapFind (poolFreeMap state) (poolFloor state) ceiling true
    if i < ceiling then
        bitmapWriteRange (poolFreeMap state) i (i + 1) false
        bitmapWriteRange (poolAllocMap state) i (i + 1) true
        poolSetFloor state (i + 1)
        poolSetFree state (poolFree state - 1)
    else pageHeapAccount state record held promise
    poolUnlock state
    if i = ceiling then kptrNull
    else
        let frame = kvaOfPaddr (paddrOf (poolBase state + int64 i * pageSizeL))
        kZero frame (pageSize * 1<bytes>)
        frame

let private pageHeapGive state record (entry: int64) =
    let i = poolIndex state (paddrOf (entry &&& pageHeapAddressMask))
    poolLock state
    if i < 0 || not (bitmapHas (poolAllocMap state) i) then kernelPanic "[PAGE] heap frame not live"
    bitmapWriteRange (poolAllocMap state) i (i + 1) false
    poolReturn state i 1
    pageHeapAccount state record (pageHeapHeld record - 1) (pageHeapPromise record)
    poolUnlock state

// Frames to promise for `leaves` pages, with every table the window can need.
let private pageHeapPromiseFor pages leaves =
    min pages leaves + pages / 512 + 1 + pages / 262144 + 1

/// Frames a heap window of `count` pages can ever hold: every page and every
/// page table. `count` must be in 1 .. maxPages, so the sum cannot overflow.
let internal pageHeapWindowCost (count: int<pages>) : int = pageHeapPromiseFor (int count) (int count)

/// Reserve `count` pages of address space; `guaranteed` of them can always be
/// committed. Null when no slot is free or the promise cannot be kept.
let pageHeapReserve (PagePool state) (count: int<pages>) (guaranteed: int<pages>) : KPtr =
    let heaps = pageHeapState state
    let pages = int count
    if heaps = kptrNull || pages <= 0 || pages > maxPages || int guaranteed < 0 then kptrNull
    elif ArchHw.isArm64 then
        // Direct contiguous identity-mapped physical backing on ARM64 (zero #PF faults).
        // Store { base (8B), pages (4B) } in heaps[0..4095] (256 slots x 16 bytes).
        let mem = pagePoolAllocK (PagePool state) count 1<pages>
        if mem = kptrNull then kptrNull
        else
            kZero mem (pages * pageSize * 1<bytes>)
            poolLock state
            let mutable slot = 0
            while slot < pageHeapSlots && kRd64 heaps ((slot * 16) * 1<bytes>) <> 0L do
                slot <- slot + 1
            if slot < pageHeapSlots then
                kWr64 heaps ((slot * 16) * 1<bytes>) (int64 mem)
                kWr32 heaps ((slot * 16 + 8) * 1<bytes>) pages
            poolUnlock state
            if slot < pageHeapSlots then mem
            else
                pagePoolFreeK (PagePool state) mem count |> ignore
                kptrNull
    else
        let promise = pageHeapPromiseFor pages (int guaranteed)
        poolLock state
        let mutable slot = kRd32 heaps 8200<bytes>
        let mutable left = pageHeapSlots
        while left > 0 && pageHeapPages (pageHeapRecord heaps slot) <> 0 do
            slot <- (slot + 1) &&& (pageHeapSlots - 1)
            left <- left - 1
        let ok = left > 0 && promise <= poolFree state - poolPromised state
        if ok then
            let record = pageHeapRecord heaps slot
            kWr32 record 0<bytes> pages
            pageHeapAccount state record 0 promise
            kWr32 heaps 8200<bytes> ((slot + 1) &&& (pageHeapSlots - 1))
        poolUnlock state
        if ok then kptrOf (pageHeapBase + int64 slot * pageHeapSlotSpan + pageSizeL) else kptrNull

let private pageHeapInRegion (va: int64) = va >= pageHeapBase && va < pageHeapEnd
let private pageHeapSlotOf (va: int64) = int ((va - pageHeapBase) >>> 32)
let private pageHeapPageOf (va: int64) = int ((va &&& 0xFFFFFFFFL) >>> 12)

// The record of a live window, given its first page; null for anything else.
let private pageHeapWindow state (window: KPtr) =
    let heaps = pageHeapState state
    let va = int64 window
    if heaps = kptrNull || not (pageHeapInRegion va) || va &&& 0xFFFFFFFFL <> pageSizeL then kptrNull
    else
        let record = pageHeapRecord heaps (pageHeapSlotOf va)
        if pageHeapPages record = 0 then kptrNull else record

/// Frames the window holds now, including its page tables.
let pageHeapCommitted (PagePool state) (window: KPtr) =
    if ArchHw.isArm64 then
        let heaps = pageHeapState state
        let va = int64 window
        if heaps = kptrNull || va = 0L then 0
        else
            let mutable slot = 0
            let mutable found = 0
            while slot < pageHeapSlots && found = 0 do
                if kRd64 heaps ((slot * 16) * 1<bytes>) = va then
                    found <- kRd32 heaps ((slot * 16 + 8) * 1<bytes>)
                slot <- slot + 1
            found
    else
        let record = pageHeapWindow state window
        if record = kptrNull then 0 else pageHeapHeld record

/// Change how many pages are guaranteed. False, changing nothing, if the free
/// frames cannot cover an increase.
let pageHeapGuarantee (PagePool state) (window: KPtr) (guaranteed: int<pages>) : bool =
    if ArchHw.isArm64 then window <> kptrNull && int guaranteed >= 0
    else
    let record = pageHeapWindow state window
    if record = kptrNull || int guaranteed < 0 then false
    else
        poolLock state
        let held = pageHeapHeld record
        let promise = pageHeapPromiseFor (pageHeapPages record) (int guaranteed)
        let growth = max 0 (promise - held) - max 0 (pageHeapPromise record - held)
        let ok = growth <= poolFree state - poolPromised state
        if ok then pageHeapAccount state record held promise
        poolUnlock state
        ok

let private pageHeapTable state record (entry: KPtr) create =
    let e = kRd64 entry 0<bytes>
    if e <> 0L then kvaOfPaddr (paddrOf (e &&& pageHeapAddressMask))
    elif not create then kptrNull
    else
        let table = pageHeapTake state record
        if table <> kptrNull then kWr64 entry 0<bytes> (int64 (paddrOfKva table) ||| 3L)
        table

// The leaf entry of a page in the region; null without a table to hold it.
let private pageHeapLeaf state record (va: int64) create =
    let e3 = kAdd (pageHeapState state) (int ((va - pageHeapBase) >>> 30) * 8<bytes>)
    let pd = pageHeapTable state record e3 create
    if pd = kptrNull then kptrNull
    else
        let pt = pageHeapTable state record (kAdd pd (int ((va >>> 21) &&& 511L) * 8<bytes>)) create
        if pt = kptrNull then kptrNull
        else kAdd pt (int ((va >>> 12) &&& 511L) * 8<bytes>)

// 1 = mapped, 0 = being removed, -1 = no memory.
let private pageHeapCommit state record (va: int64) =
    let leaf = pageHeapLeaf state record va true
    if leaf = kptrNull then -1
    else
        let e = kRd64 leaf 0<bytes>
        if e &&& 1L <> 0L then 1
        elif e <> 0L then 0
        else
            let frame = pageHeapTake state record
            if frame = kptrNull then -1
            else
                kWr64 leaf 0<bytes> (int64 (paddrOfKva frame) ||| 3L ||| kRd64 (pageHeapState state) 8192<bytes>)
                1

/// Back the page at a faulting kernel address. 1 = retry the access, 0 = not
/// inside a heap window (a guard page, a stale pointer), -1 = out of memory.
/// Runs in the #PF handler: no heap allocation, here or under the pool lock.
/// `slot` is where pagePoolStore put the pool: loading a PagePool would allocate.
let pageHeapFault (slot: KPtr) (va: int64) : int =
    let state = kRdPtr slot 0<bytes>
    let heaps = pageHeapState state
    if heaps = kptrNull || not (pageHeapInRegion va) then 0
    else
        let record = pageHeapRecord heaps (pageHeapSlotOf va)
        let page = pageHeapPageOf va
        if page = 0 || page > pageHeapPages record then 0
        else
            let result = pageHeapCommit state record va
            // Allocation and copying move upwards: map the rest of the aligned
            // 32 KiB too. Only the first page is required to succeed.
            let last = min (pageHeapPages record) (page ||| 7)
            let mutable next = page + 1
            while result = 1 && next <= last do
                if pageHeapCommit state record (va + int64 (next - page) * pageSizeL) = 1 then next <- next + 1
                else next <- last + 1
            result

// Visit leaves [first, first + count). 0: count mapped pages; 1: clear P but
// keep the frame in the entry; 2: free the frames of entries cleared by 1.
let private pageHeapSweep state record (first: int64) count action =
    let mutable n = 0
    let mutable i = 0
    while i < count do
        let va = first + int64 i * pageSizeL
        let leaf = pageHeapLeaf state record va false
        if leaf = kptrNull then i <- i + 512 - int ((va >>> 12) &&& 511L)
        else
            let e = kRd64 leaf 0<bytes>
            if e <> 0L && (e &&& 1L = 0L) = (action = 2) then
                n <- n + 1
                if action = 1 then kWr64 leaf 0<bytes> (e &&& ~~~1L)
                elif action = 2 then
                    kWr64 leaf 0<bytes> 0L
                    pageHeapGive state record e
            i <- i + 1
    n

/// Return the frames behind unused heap pages; the range stays reserved and
/// reads as zero when next touched. Does nothing for `slack` pages or fewer
/// (a shootdown interrupts every CPU), outside a window, or with interrupts
/// off. The result is the number of pages freed. The owning process only.
let pageHeapDecommit (PagePool state) (first: KPtr) (count: int<pages>) (slack: int<pages>) : int =
    if ArchHw.isArm64 then 0
    else
    let heaps = pageHeapState state
    let va = int64 first
    if heaps = kptrNull || not (pageHeapInRegion va) || va &&& 4095L <> 0L || int count <= 0 then 0
    else
        let record = pageHeapRecord heaps (pageHeapSlotOf va)
        let page = pageHeapPageOf va
        let n = int count
        let enabled = irqSaveDisable ()
        irqRestore enabled
        if page = 0 || page > pageHeapPages record || n > pageHeapPages record - page + 1 ||
           not enabled || pageHeapSweep state record va n 0 <= int slack then 0
        else
            pageHeapSweep state record va n 1 |> ignore
            pageMappingUnlock (pageMappingLock ())
            pageHeapSweep state record va n 2

/// Free every frame and table of a window and its address range. False for
/// an address that is not a live window. Nothing may run on the heap.
let pageHeapRelease (PagePool state) (window: KPtr) : bool =
    if ArchHw.isArm64 then
        let heaps = pageHeapState state
        let va = int64 window
        if heaps = kptrNull || va = 0L then false
        else
            poolLock state
            let mutable slot = 0
            let mutable pages = 0
            while slot < pageHeapSlots && pages = 0 do
                if kRd64 heaps ((slot * 16) * 1<bytes>) = va then
                    pages <- kRd32 heaps ((slot * 16 + 8) * 1<bytes>)
                    kWr64 heaps ((slot * 16) * 1<bytes>) 0L
                    kWr32 heaps ((slot * 16 + 8) * 1<bytes>) 0
                slot <- slot + 1
            poolUnlock state
            if pages > 0 then pagePoolFreeK (PagePool state) window (pages * 1<pages>)
            else false
    else
    let record = pageHeapWindow state window
    if record = kptrNull then false
    else
        let entries = kAdd (pageHeapState state) (pageHeapSlotOf (int64 window) * 32<bytes>)
        let mutable mapped = false
        for i in 0 .. 3 do
            let e = kRd64 entries (i * 8<bytes>)
            if e <> 0L then
                mapped <- true
                kWr64 entries (i * 8<bytes>) (e &&& ~~~1L)
        if mapped then pageMappingUnlock (pageMappingLock ())
        for i in 0 .. 3 do
            let e3 = kRd64 entries (i * 8<bytes>)
            if e3 <> 0L then
                let pd = kvaOfPaddr (paddrOf (e3 &&& pageHeapAddressMask))
                for j in 0 .. 511 do
                    let e2 = kRd64 pd (j * 8<bytes>)
                    if e2 <> 0L then
                        let pt = kvaOfPaddr (paddrOf (e2 &&& pageHeapAddressMask))
                        for k in 0 .. 511 do
                            let e1 = kRd64 pt (k * 8<bytes>)
                            if e1 <> 0L then pageHeapGive state record e1
                        pageHeapGive state record e2
                kWr64 entries (i * 8<bytes>) 0L
                pageHeapGive state record e3
        if pageHeapHeld record <> 0 then kernelPanic "[PAGE] heap window accounting"
        poolLock state
        pageHeapAccount state record 0 0
        kWr32 record 0<bytes> 0
        poolUnlock state
        true


// ============================================================================
// Persistent boot log (survives warm resets)
// ============================================================================
// Two byte rings with separate 32-byte record indexes. Firmware can erase
// this RAM on any reset; it is not an on-disk journal. Reject a torn cursor
// or a mismatched layout rather than following stale offsets. No persistent
// data contains machine pointers.
let logPersistBase = kvaOfPaddr (paddrOf logPersistPhys)
let private logPersistMagic = 0x5242544C4F470003L
let mutable logPersistOn = 0
let mutable logPrevSlot = -1
let mutable logPrevPos = 0L
let mutable logPrevCount = 0L
let mutable logPrevRate = 0L
let mutable logBootCount = 0
let mutable logCrashBase = kptrNull

/// UEFI memory type of the descriptor holding the whole page at `a` (-1: none).
let pageUefiTypeAt (a: PAddr) =
    let addr = int64 a
    let mapCount = pageMapCount ()
    let mutable typ = -1
    let mutable di = 0
    while di < mapCount do
        let phys = int64 (bootMemDescPhys di)
        let bytes = bootMemDescPages di * pageSizeL
        if addr >= phys && addr + pageSizeL <= phys + bytes then typ <- bootMemDescType di
        di <- di + 1
    typ

let logPersistUsable () =
    // The firmware stack can itself be described as conventional memory.
    let rsp = int64 (ArchHw.readSp ())
    let finish = logPersistPhys + int64 logPersistPages * pageSizeL
    let mutable ok = finish <= rsp - pageStackReserveBytes || logPersistPhys >= rsp + pageStackReserveBytes
    let mutable p = logPersistPhys
    let n = pageMapCount ()
    while p < finish && ok do
        let mutable i = 0
        let mutable next = p
        while i < n && next = p do
            let first = int64 (bootMemDescPhys i)
            let last = first + bootMemDescPages i * pageSizeL
            if first <= p && p < last && bootMemDescType i = 7 then next <- last
            i <- i + 1
        ok <- next > p
        p <- next
    ok

let logSlotAddr slot = kAdd logPersistBase ((4096 + slot * logSlotBytes) * 1<bytes>)
let private logCursor slot = kAdd logPersistBase ((64 + slot * 64) * 1<bytes>)
let private headerCheck boot slot = logPersistMagic ^^^ (int64 boot <<< 1) ^^^ int64 slot

let private logRecover (h: KPtr) =
    let boot = kRd32 h 8<bytes>
    let slot = kRd32 h 12<bytes>
    if kRd64 h 0<bytes> = logPersistMagic && boot > 0 && boot < 2147483647 &&
       (slot = 0 || slot = 1) && kRd64 h 16<bytes> = headerCheck boot slot then
        logBootCount <- boot + 1
        let c = logCursor slot
        let pos = kRd64 c 0<bytes>
        let count = kRd64 c 8<bytes>
        let rate = kRd64 c 24<bytes>
        if count > 0L && pos >= count && pos < 0x4000000000000000L &&
           kRd64 c 16<bytes> = logCursorCheck pos count && rate > 0L && rate < 1000000L then
            logPrevSlot <- slot
            logPrevPos <- pos
            logPrevCount <- count
            logPrevRate <- rate
        1 - slot
    else
        kWr64 logCrashBase 0<bytes> 0L
        0

let logPersistInit () =
    logBootCount <- 1
    if logPersistUsable () then
        let h = logPersistBase
        logCrashBase <- logSlotAddr 2
        let slot = logRecover h
        kWr64 h 0<bytes> 0L
        logRingBase <- logSlotAddr slot
        logRingPosSlot <- logCursor slot
        kZero logRingPosSlot 32<bytes>
        kWr32 h 8<bytes> logBootCount
        kWr32 h 12<bytes> slot
        kWr64 h 16<bytes> (headerCheck logBootCount slot)
        kWr64 h 0<bytes> logPersistMagic
        logPersistOn <- 1
    else
        // No usable reserved window: keep the same live capacity when
        // possible. A fragmented system can still use a small live journal.
        logRingBase <- pageAllocContiguousK (logSlotBytes / 4096)
    if logRingBase <> kptrNull then
        logRingSize <- logPersistSlotSize
        logRecordCount <- logPersistRecords
    else
        logRingBase <- kScratch 98304<bytes>
        logRecordCount <- 1024
    if logRingBase <> kptrNull then
        logRecordBase <- kAdd logRingBase (logRingSize * 1<bytes>)
        logAdoptEarly ()
    if logCrashBase = kptrNull then
        logCrashBase <- pageAllocContiguousK 16
        if logCrashBase <> kptrNull then kWr64 logCrashBase 0<bytes> 0L

// Start offset (absolute position) of the last `lines` lines ending at pos.
let logTailStartK (rb: KPtr) (size: int) (pos: int64) (lines: int) =
    let lowest = max 0L (pos - int64 size)
    let mutable k = pos - 1L
    let mutable seen = 0
    while k > lowest && seen <= lines do
        if kRd8 rb ((int k &&& (size - 1)) * 1<bytes>) = 10 then seen <- seen + 1
        k <- k - 1L
    if seen > lines then k + 2L else lowest

let logPrintPrevious (lines: int) =
    if logPrevSlot >= 0 && logPrevPos > 0L then
        let rb = logSlotAddr logPrevSlot
        let start = logTailStartK rb logPersistSlotSize logPrevPos lines
        putS "[LOG] ---- previous boot (#"
        putd (logBootCount - 1)
        putS "), last lines ----\n"
        let mutable k = start
        while k < logPrevPos do
            let c = kRd8 rb ((int k &&& (logPersistSlotSize - 1)) * 1<bytes>)
            if c <> 13 then putc c
            k <- k + 1L
        putS "[LOG] ---- end of previous boot ----\n"


// PAT entry four is installed on the BSP before APs copy IA32_PAT.
let mutable pageWcPatReady = false
let pageInitPatWc () =
    if not ArchHw.isArm64 && cpuLeaf1Edx () &&& (1 <<< 16) <> 0 then
        let old = hwReadMsr 0x277
        let value = (old &&& ~~~(0xFFL <<< 32)) ||| (1L <<< 32)
        if old <> value then
            let cr0 = ArchHw.readCr0Reg ()
            ArchHw.writeCr0Reg ((cr0 ||| (1L <<< 30)) &&& ~~~(1L <<< 29))
            ArchHw.wbinvd ()
            hwWriteMsr 0x277 value
            pageTlbFlushAll ()
            ArchHw.wbinvd ()
            ArchHw.writeCr0Reg cr0
        pageWcPatReady <- (hwReadMsr 0x277 >>> 32) &&& 0xFFL = 1L

// Split existing large pages while preserving their physical addresses and flags.
let private pageSplit1G (entry: KPtr) (pd: KPtr) =
    let e = kRd64 entry 0<bytes>
    let baseAddr = e &&& 0x000FFFFFC0000000L
    let flags = e &&& 0x8000000000001FFFL
    let mutable i = 0
    while i < 512 do
        kWr64 pd ((i * 8) * 1<bytes>) (baseAddr + int64 i * 0x200000L ||| flags)
        i <- i + 1
    kWr64 entry 0<bytes> (int64 (paddrOfKva pd) ||| (e &&& 7L))

let private pageSplit2M (entry: KPtr) (pt: KPtr) =
    let e = kRd64 entry 0<bytes>
    let baseAddr = e &&& 0x000FFFFFFFE00000L
    let flags = (e &&& 0x8000000000000F7FL) ||| (if e &&& 0x1000L <> 0L then 0x80L else 0L)
    let mutable i = 0
    while i < 512 do
        kWr64 pt ((i * 8) * 1<bytes>) (baseAddr + int64 i * pageSizeL ||| flags)
        i <- i + 1
    kWr64 entry 0<bytes> (int64 (paddrOfKva pt) ||| (e &&& 7L))

let pageWcSplit1G (entry: KPtr) =
    let pd = pageAllocK ()
    if pd = kptrNull then false
    else
        pageSplit1G entry pd
        true

let pageWcSplit2M (entry: KPtr) =
    let pt = pageAllocK ()
    if pt = kptrNull then false
    else
        pageSplit2M entry pt
        true

// State layout: +0 lock, +8 ISR acknowledgements, +16 vector, +24 online
// count, +32 kernel CR3 (physical base), +64..+111 PCID shootdown request
// block (reqMode/reqPcid/reqVa/reqCount/reqInvpcid/reqPcide), +256..511 one
// byte per xAPIC ID (online flag), +512..767 one byte per xAPIC ID
// (cpuIndex + 1, 0 = unregistered).
/// Install on the BSP after stubsInit and LAPIC setup, before any guard or AP heap copy.
let pageGuardShootdownInit (vector: int<vector>) =
    if pageGuardState <> kptrNull then kernelPanic "[PAGE] guard shootdown already initialized"
    pageGuardCheckCpu ()
    let state = pageAllocK ()
    if state = kptrNull then kernelPanic "[PAGE] no guard shootdown state"
    kZero state 4096<bytes>
    kWr32 state 16<bytes> (int vector)
    kWr32 state 24<bytes> 1
    kWr64 state 32<bytes> (ArchHw.readRoot () &&& 0x000FFFFFFFFFF000L)
    kWr64 state 96<bytes> (if invpcidFeatureEnabled then 1L else 0L)
    kWr64 state 104<bytes> (if pcidFeatureEnabled then 1L else 0L)
    let self = pageGuardApicId ()
    kWr8 state ((256 + self) * 1<bytes>) 1
    kWr8 state ((512 + self) * 1<bytes>) 1
    isrGuardTlbStub vector state
    pageGuardState <- state

/// Record the logical CPU index (0..63) for the calling CPU's xAPIC ID so
/// targeted per-AddressSpace TLB shootdowns can address active CPUs by bitmask.
let pageGuardRegisterCpu (cpu: int) =
    let state = pageGuardState
    if state <> kptrNull && cpu >= 0 && cpu < 64 then
        let self = pageGuardApicId ()
        kWr8 state ((512 + self) * 1<bytes>) (cpu + 1)

/// Synchronous cross-core user TLB shootdown targeting remote CPUs in `targetCpuMask`
/// (bit `c` = logical CPU index `c`; `-1L` targets all online remote CPUs).
/// Always flushes the local TLB. When no remote CPU bit is set, returns 0 without
/// taking the global shootdown lock or issuing any IPI. Returns remote ack count.
let pageTlbShootdownMask (targetCpuMask: int64) : int =
    pageTlbFlushAll ()
    let state = pageGuardState
    if ArchHw.isArm64 || state = kptrNull || targetCpuMask = 0L then 0
    else
        let self = pageGuardApicId ()
        let selfCpu = kRd8 state ((512 + self) * 1<bytes>) - 1
        let remoteMask =
            if targetCpuMask = -1L then -1L
            elif selfCpu >= 0 && selfCpu < 64 then targetCpuMask &&& ~~~(1L <<< selfCpu)
            else targetCpuMask
        if remoteMask = 0L then 0
        else
            let enabled = irqSaveDisable ()
            irqRestore enabled
            if not enabled then kernelPanic "[PAGE] TLB shootdown requires interrupts"
            pageGuardLock state
            kWr32 state 64<bytes> 0
            kWr64 state 96<bytes> (if invpcidFeatureEnabled then 1L else 0L)
            kWr64 state 104<bytes> (if pcidFeatureEnabled then 1L else 0L)
            let mutable acked = 0
            let mutable id = 0
            while id < 256 do
                if id <> self && kRd8 state ((256 + id) * 1<bytes>) <> 0 then
                    let cpuIdx = kRd8 state ((512 + id) * 1<bytes>) - 1
                    let hit =
                        remoteMask = -1L
                        || (cpuIdx >= 0 && cpuIdx < 64 && (remoteMask &&& (1L <<< cpuIdx)) <> 0L)
                    if hit then
                        let target = kRd64 state 8<bytes> + 1L
                        let irqWas = irqSaveDisable ()
                        pageGuardIcrWait ()
                        regWr32 lapicMmio 0x310<regoff> (id <<< 24)
                        regWr32 lapicMmio 0x300<regoff> (kRd32 state 16<bytes>)
                        irqRestore irqWas
                        let mutable spins = 0
                        while kRd64 state 8<bytes> < target && spins < 50000000 do
                            cpuRelax ()
                            spins <- spins + 1
                        if kRd64 state 8<bytes> < target then
                            kernelPanic "[PAGE] user TLB shootdown IPI timeout"
                        acked <- acked + 1
                id <- id + 1
            pageGuardUnlock state
            acked

/// APs enroll only after loading the shared IDT, setting up xAPIC and enabling interrupts.
let pageGuardCpuOnline () =
    let state = pageGuardState
    if state = kptrNull then kernelPanic "[PAGE] guard shootdown not initialized"
    pageGuardCheckCpu ()
    let enabled = irqSaveDisable ()
    irqRestore enabled
    if not enabled then kernelPanic "[PAGE] guard CPU enrollment requires interrupts"
    pageGuardLock state
    pageGuardFlushLocal ()
    let off = (256 + pageGuardApicId ()) * 1<bytes>
    if kRd8 state off <> 0 then kernelPanic "[PAGE] duplicate guard CPU"
    kWr8 state off 1
    kWr32 state 24<bytes> (kRd32 state 24<bytes> + 1)
    pageGuardUnlock state

/// Remove the calling CPU from the active TLB shootdown set before parking with IF=0
/// (e.g. S3 suspend boundary) so remote shootdowns never spin waiting for a halted CPU.
/// Must be called with interrupts enabled so in-flight shootdowns can still complete.
let pageGuardCpuOffline () =
    let state = pageGuardState
    if state <> kptrNull then
        pageGuardLock state
        let off = (256 + pageGuardApicId ()) * 1<bytes>
        if kRd8 state off <> 0 then
            kWr8 state off 0
            let cnt = kRd32 state 24<bytes>
            if cnt > 0 then kWr32 state 24<bytes> (cnt - 1)
        pageGuardUnlock state

let private pageGuardTable pool = pagePoolAllocK pool 1<pages> 1<pages>

// Split only an existing identity mapping. The guard retains the exact original
// leaf entry with P=0, so reclaim restores all original permissions and PAT bits.
let private pageGuardLeaf (pool: PagePool) (p: PAddr) (restore: bool) : KPtr =
    let a = int64 p
    if a &&& 4095L <> 0L then kernelPanic "[PAGE] unaligned guard"
    if pageMappingRefused a (a + pageSizeL) then kernelPanic "[PAGE] guard in user window"
    let pml4 = pageMappingRoot ()
    let e4 = kAdd pml4 (int ((a >>> 39) &&& 511L) * 8<bytes>)
    let v4 = kRd64 e4 0<bytes>
    if v4 &&& 1L = 0L then kernelPanic "[PAGE] guard missing PML4"
    let pdpt = kptrOf (v4 &&& 0x000FFFFFFFFFF000L)
    let e3 = kAdd pdpt (int ((a >>> 30) &&& 511L) * 8<bytes>)
    let v3 = kRd64 e3 0<bytes>
    if v3 &&& 1L = 0L then kernelPanic "[PAGE] guard missing PDPT"
    let large = v3 &&& 0x80L <> 0L
    let mutable pd = kptrOf (v3 &&& 0x000FFFFFFFFFF000L)
    let mutable pt = kptrNull
    if large then
        if restore || (v3 &&& 0x000FFFFFC0000000L) <> (a &&& 0x000FFFFFC0000000L) then kernelPanic "[PAGE] invalid guard PDPT"
        // Do not alter the mapping if there is no memory for both splits.
        pd <- pageGuardTable pool
        if pd <> kptrNull then
            pt <- pageGuardTable pool
            if pt = kptrNull then
                pagePoolFreeK pool pd 1<pages> |> ignore
                pd <- kptrNull
            else
                pageSplit1G e3 pd
                pageGuardTablePages <- pageGuardTablePages + 1
    if pd = kptrNull then kptrNull
    else
        let e2 = kAdd pd (int ((a >>> 21) &&& 511L) * 8<bytes>)
        let v2 = kRd64 e2 0<bytes>
        if v2 &&& 1L = 0L then kernelPanic "[PAGE] guard missing PD"
        if v2 &&& 0x80L <> 0L then
            if restore || (v2 &&& 0x000FFFFFFFE00000L) <> (a &&& 0x000FFFFFFFE00000L) then kernelPanic "[PAGE] invalid guard PD"
            if pt = kptrNull then pt <- pageGuardTable pool
            if pt <> kptrNull then
                pageSplit2M e2 pt
                pageGuardTablePages <- pageGuardTablePages + 1
        else pt <- kptrOf (v2 &&& 0x000FFFFFFFFFF000L)
        if pt = kptrNull then kptrNull
        else kAdd pt (int ((a >>> 12) &&& 511L) * 8<bytes>)

let private pageGuardChange pool (p: PAddr) (restore: bool) =
    if ArchHw.isArm64 then true
    else
    pageGuardCheckCpu ()
    let state = pageMappingLock ()
    let wp = pageWpOff ()
    let leaf = pageGuardLeaf pool p restore
    if leaf <> kptrNull then
        let entry = kRd64 leaf 0<bytes>
        if entry &&& 0x000FFFFFFFFFF000L <> int64 p ||
           (if restore then entry &&& 1L <> 0L else entry &&& 1L = 0L) then
            kernelPanic "[PAGE] invalid guard mapping"
        kWr64 leaf 0<bytes> (if restore then entry ||| 1L else entry &&& ~~~1L)
    pageWpRestore wp
    if leaf <> kptrNull then pageMappingUnlock state
    elif state <> kptrNull then pageGuardUnlock state // Nothing changed: no shootdown.
    leaf <> kptrNull

/// Only for a page exclusively owned by an allocated stack.
let pageTryStackGuard pool (p: PAddr) = pageGuardChange pool p false
let pageStackGuard (p: PAddr) =
    if not (pageTryStackGuard kernelPool p) then kernelPanic "[PAGE] no guard table memory"
/// Restore the saved mapping before returning the guard frame to the allocator.
let pageStackUnguard (p: PAddr) =
    if not (pageGuardChange (PagePool kptrNull) p true) then kernelPanic "[PAGE] missing guard leaf"

let private pageWcMapPage (phys: int64) =
    let pml4 = pageMappingRoot ()
    let pml4e = kAdd pml4 (int ((phys >>> 39) &&& 511L) * 8<bytes>)
    let pdpt = pageTableEnsureK pml4e
    if int64 pdpt = 0L then false
    else
        let pdpte = kAdd pdpt (int ((phys >>> 30) &&& 511L) * 8<bytes>)
        let pde0 = kRd64 pdpte 0<bytes>
        if pde0 &&& 0x81L = 0x81L &&
           ((pde0 &&& 0x000FFFFFC0000000L) <> (phys &&& 0x000FFFFFC0000000L) ||
            not (pageWcSplit1G pdpte)) then false
        else
            let pd = pageTableEnsureK pdpte
            if int64 pd = 0L then false
            else
                let pde = kAdd pd (int ((phys >>> 21) &&& 511L) * 8<bytes>)
                let e = kRd64 pde 0<bytes>
                if e &&& 0x81L = 0x81L &&
                   ((e &&& 0x000FFFFFFFE00000L) <> (phys &&& 0x000FFFFFFFE00000L) ||
                    not (pageWcSplit2M pde)) then false
                else
                    let pt = pageTableEnsureK pde
                    if int64 pt = 0L then false
                    else
                        let pte = kAdd pt (int ((phys >>> 12) &&& 511L) * 8<bytes>)
                        let old = kRd64 pte 0<bytes>
                        if (old &&& 1L = 0L && old <> 0L) ||
                           (old &&& 1L <> 0L && old &&& 0x000FFFFFFFFFF000L <> phys) then false
                        else
                            let entry =
                                if old &&& 1L = 0L then phys ||| 0x83L
                                else (old &&& ~~~0x98L) ||| 0x80L
                            kWr64 pte 0<bytes> entry
                            true

// Never replace an existing PT: it may contain guards or distinct attributes.
// Return 2 when the caller must walk its 4 KiB leaves instead.
let private pageWcMapLarge (phys: int64) =
    let pml4 = pageMappingRoot ()
    let pdpt = pageTableEnsureK (kAdd pml4 (int ((phys >>> 39) &&& 511L) * 8<bytes>))
    if pdpt = kptrNull then 0
    else
        let e3 = kAdd pdpt (int ((phys >>> 30) &&& 511L) * 8<bytes>)
        let v3 = kRd64 e3 0<bytes>
        if v3 &&& 0x81L = 0x81L &&
           ((v3 &&& 0x000FFFFFC0000000L) <> (phys &&& 0x000FFFFFC0000000L) ||
            not (pageWcSplit1G e3)) then 0
        else
            let pd = pageTableEnsureK e3
            if pd = kptrNull then 0
            else
                let e2 = kAdd pd (int ((phys >>> 21) &&& 511L) * 8<bytes>)
                let old = kRd64 e2 0<bytes>
                if old = 0L then
                    kWr64 e2 0<bytes> (phys ||| 0x1083L)
                    1
                elif old &&& 1L = 0L then 0
                elif old &&& 0x80L = 0L then 2
                elif old &&& 0x000FFFFFFFE00000L <> phys then 0
                else
                    kWr64 e2 0<bytes> ((old &&& ~~~0x1018L) ||| 0x1000L)
                    1

// Walk the *installed* supervisor identity mapping, including firmware huge
// pages. PAT lives at bit 12 on a huge leaf and bit 7 on a 4 KiB leaf.
// -1 = absent, not writable or aliased; -2 = mixed page cache types.
let private pageIdentityPatLocked (start: int64) (finish: int64) =
    let pat = if not ArchHw.isArm64 && cpuLeaf1Edx () &&& (1 <<< 16) <> 0 then hwReadMsr 0x277 else 0x00070406L
    let root = pageMappingRoot ()
    let mutable a = start
    let mutable cache = -1
    let mutable ok = true
    while ok && a < finish do
        let mutable table = root
        let mutable shift = 39
        let mutable leaf = false
        while ok && not leaf do
            let entry = kRd64 table (int ((a >>> shift) &&& 511L) * 8<bytes>)
            if entry &&& 3L <> 3L then ok <- false
            elif shift = 12 || (shift < 39 && entry &&& 128L <> 0L) then
                let span = 1L <<< shift
                let mask = 0x000FFFFFFFFFF000L &&& ~~~(span - 1L)
                ok <- (entry &&& mask) = (a &&& mask)
                let bit = if shift = 12 then 128L else 4096L
                let idx = int ((entry >>> 3) &&& 3L) + (if entry &&& bit <> 0L then 4 else 0)
                let kind = int ((pat >>> (idx * 8)) &&& 255L)
                if cache = -1 then cache <- kind
                elif kind <> cache then cache <- -2
                a <- (a &&& ~~~(span - 1L)) + span
                leaf <- true
            else
                table <- kptrOf (entry &&& 0x000FFFFFFFFFF000L)
                shift <- shift - 9
    if ok then cache else -1

let pageIdentityPat (addr: KPtr) (size: int64<bytes>) =
    let state = pageMappingLock ()
    let result = pageIdentityPatLocked (int64 addr) (int64 addr + int64 size)
    if state <> kptrNull then pageGuardUnlock state
    result

let pageMapWcEarly (baseAddr: PAddr) (size: int64<bytes>) : KPtr =
    if not pageWcPatReady || int64 baseAddr <= 0L || int64 size <= 0L ||
       int64 size > 0x800000000000L - int64 baseAddr then kptrNull
    else
        let start = int64 baseAddr &&& ~~~0xFFFL
        let finish = (int64 baseAddr + int64 size + 4095L) &&& ~~~0xFFFL
        let state = pageMappingLock ()
        let wp = pageWpOff ()
        let mutable a = start
        let mutable ok = not (pageMappingRefused start finish)
        while a < finish && ok do
            if a &&& 0x1FFFFFL = 0L && finish - a >= 0x200000L then
                let result = pageWcMapLarge a
                if result = 0 then ok <- false
                elif result = 1 then a <- a + 0x200000L
                else
                    let stop = a + 0x200000L
                    while a < stop && ok do
                        ok <- pageWcMapPage a
                        a <- a + 4096L
            else
                ok <- pageWcMapPage a
                a <- a + 4096L
        // A failed suffix may still have split or changed earlier leaves.
        if a > start then pageKernelMapEpoch <- pageKernelMapEpoch + 1L
        if ok then ok <- pageIdentityPatLocked start finish = 1
        pageWpRestore wp
        pageMappingUnlock state
        if ok then kvaOfPaddr baseAddr else kptrNull

// ---- Hardware PTE sealing & Pure-PIC shared .text/.rodata mapping (dyn_rbo) ----

let private pageNxBit () : int64 =
    if ArchHw.isArm64 then 0L
    elif (hwReadMsr 0xC0000080 &&& 0x800L) <> 0L then 1L <<< 63 else 0L

// Locate (and split huge pages if needed on identity addresses) the 4 KiB leaf PTE
// for kernel virtual address `va`. Caller holds pageMappingLock + CR0.WP cleared.
let private pageFindOrSplitLeafLocked (va: int64) : KPtr =
    let root = pageMappingRoot ()
    let e4 = kAdd root (int ((va >>> 39) &&& 511L) * 8<bytes>)
    let v4 = kRd64 e4 0<bytes>
    if (v4 &&& 1L) = 0L then kptrNull
    else
        let pdpt = kptrOf (v4 &&& 0x000FFFFFFFFFF000L)
        let e3 = kAdd pdpt (int ((va >>> 30) &&& 511L) * 8<bytes>)
        let v3 = kRd64 e3 0<bytes>
        if (v3 &&& 1L) = 0L then kptrNull
        elif (v3 &&& 0x80L) <> 0L && not (pageWcSplit1G e3) then kptrNull
        else
            let pd = kptrOf (kRd64 e3 0<bytes> &&& 0x000FFFFFFFFFF000L)
            let e2 = kAdd pd (int ((va >>> 21) &&& 511L) * 8<bytes>)
            let v2 = kRd64 e2 0<bytes>
            if (v2 &&& 1L) = 0L then kptrNull
            elif (v2 &&& 0x80L) <> 0L && not (pageWcSplit2M e2) then kptrNull
            else
                let pt = kptrOf (kRd64 e2 0<bytes> &&& 0x000FFFFFFFFFF000L)
                kAdd pt (int ((va >>> 12) &&& 511L) * 8<bytes>)

// Map a single 4 KiB kernel virtual page `va` -> `pa` with exact PTE `flags`
// (supervisor-only, U=0). Caller holds pageMappingLock + CR0.WP cleared.
let private pageMapKernel4kLocked (va: int64) (pa: int64) (flags: int64) : bool =
    let root = pageMappingRoot ()
    let pdpt = pageTableEnsureK (kAdd root (int ((va >>> 39) &&& 511L) * 8<bytes>))
    if pdpt = kptrNull then false
    else
        let e3 = kAdd pdpt (int ((va >>> 30) &&& 511L) * 8<bytes>)
        if (kRd64 e3 0<bytes> &&& 0x81L) = 0x81L then false
        else
            let pd = pageTableEnsureK e3
            if pd = kptrNull then false
            else
                let e2 = kAdd pd (int ((va >>> 21) &&& 511L) * 8<bytes>)
                if (kRd64 e2 0<bytes> &&& 0x81L) = 0x81L then false
                else
                    let pt = pageTableEnsureK e2
                    if pt = kptrNull then false
                    else
                        kWr64 pt (int ((va >>> 12) &&& 511L) * 8<bytes>) ((pa &&& 0x000FFFFFFFFFF000L) ||| flags)
                        true

/// Map a Pure-PIC v4 `.rbo` instance into a fresh kernel virtual slot in `pageDynCodeBase`:
///   - `[va, va + roOff)`              -> shared `textRoPhys` (`R-X`: P=1, RW=0, NX=0)
///   - `[va + roOff, va + gotOff)`     -> shared `textRoPhys + roOff` (`R--`: P=1, RW=0, NX=1)
///   - `[va + gotOff, va + gotOff + gotBytes)` -> private `gotPhys` (`RW-`: P=1, RW=1, NX=1)
/// Zero `.text`/`.rodata` copying across DynHeaps; issues cross-core TLB shootdown.
let pageDynMapPicInstance (textRoPhys: PAddr) (roOff: int) (gotOff: int) (gotPhys: PAddr) (gotBytes: int) : KPtr =
    let totalBytes = gotOff + gotBytes
    if int64 textRoPhys <= 0L || (int64 textRoPhys &&& 4095L) <> 0L ||
       roOff <= 0 || (roOff &&& 4095) <> 0 || gotOff < roOff || (gotOff &&& 4095) <> 0 ||
       gotBytes < 0 || (gotBytes &&& 4095) <> 0 ||
       (gotBytes > 0 && (int64 gotPhys <= 0L || (int64 gotPhys &&& 4095L) <> 0L)) ||
       int64 totalBytes > pageDynCodeSlotSpan then kptrNull
    else
        let nx = pageNxBit ()
        let state = pageMappingLock ()
        let wp = pageWpOff ()
        if pageDynSlotMap = kptrNull then
            let m = pageAllocK ()
            if m <> kptrNull then
                kZero m 4096<bytes>
                pageDynSlotMap <- m
        let mutable slotIdx = -1
        if pageDynSlotMap <> kptrNull then
            let mutable i = 0
            while i < pageDynCodeSlots && slotIdx < 0 do
                if not (bitmapHas pageDynSlotMap i) then slotIdx <- i
                i <- i + 1
        let mutable ok = slotIdx >= 0
        let baseVa = if ok then pageDynCodeBase + int64 slotIdx * pageDynCodeSlotSpan else 0L
        let mutable mapped = 0
        if ok then
            bitmapWriteRange pageDynSlotMap slotIdx (slotIdx + 1) true
            let rxFlags = 1L           // P=1, RW=0, U=0, NX=0 (R-X)
            let roFlags = 1L ||| nx    // P=1, RW=0, U=0, NX=1 (R--)
            let rwFlags = 3L ||| nx    // P=1, RW=1, U=0, NX=1 (RW-)
            let mutable off = 0
            while ok && off < roOff do
                ok <- pageMapKernel4kLocked (baseVa + int64 off) (int64 textRoPhys + int64 off) rxFlags
                if ok then mapped <- mapped + 4096
                off <- off + 4096
            while ok && off < gotOff do
                ok <- pageMapKernel4kLocked (baseVa + int64 off) (int64 textRoPhys + int64 off) roFlags
                if ok then mapped <- mapped + 4096
                off <- off + 4096
            let mutable gOff = 0
            while ok && gOff < gotBytes do
                ok <- pageMapKernel4kLocked (baseVa + int64 gotOff + int64 gOff) (int64 gotPhys + int64 gOff) rwFlags
                if ok then mapped <- mapped + 4096
                gOff <- gOff + 4096
            if not ok then
                let mutable u = 0
                while u < mapped do
                    let leaf = pageFindOrSplitLeafLocked (baseVa + int64 u)
                    if leaf <> kptrNull then kWr64 leaf 0<bytes> 0L
                    u <- u + 4096
                bitmapWriteRange pageDynSlotMap slotIdx (slotIdx + 1) false
            else
                pageKernelMapEpoch <- pageKernelMapEpoch + 1L
        pageWpRestore wp
        pageMappingUnlock state
        if ok then kptrOf baseVa else kptrNull

/// Hardware PTE sealing for `.text` (`R-X`), `.rodata` (`R--`), or `.got` (`R--` RELRO):
/// clears RW (bit 1), sets NX when `not executable` (clears NX when `executable`),
/// and issues a synchronous cross-core TLB shootdown.
let pageDynSealRange (va: KPtr) (bytes: int) (executable: bool) : bool =
    let a = int64 va
    if a <= 0L || (a &&& 4095L) <> 0L || bytes <= 0 || (bytes &&& 4095) <> 0 then false
    else
        let nx = pageNxBit ()
        let state = pageMappingLock ()
        let wp = pageWpOff ()
        let mutable ok = true
        let mutable off = 0
        while ok && off < bytes do
            let leaf = pageFindOrSplitLeafLocked (a + int64 off)
            if leaf = kptrNull then ok <- false
            else
                let old = kRd64 leaf 0<bytes>
                if (old &&& 1L) = 0L then ok <- false
                else
                    let ro = old &&& ~~~2L // clear RW -> strictly read-only
                    let updated = if executable then ro &&& ~~~(1L <<< 63) else ro ||| nx
                    kWr64 leaf 0<bytes> updated
            off <- off + 4096
        if ok then pageKernelMapEpoch <- pageKernelMapEpoch + 1L
        pageWpRestore wp
        pageMappingUnlock state
        ok

/// Restore identity-mapped pages to `RW-` (`P | RW | NX`) before returning them to
/// the page allocator (so future `kZero` allocations never fault on a read-only frame).
let pageRestoreIdentityRwRange (baseAddr: PAddr) (bytes: int) : unit =
    let a = int64 baseAddr
    if a > 0L && (a &&& 4095L) = 0L && bytes > 0 && (bytes &&& 4095) = 0 then
        let nx = pageNxBit ()
        let state = pageMappingLock ()
        let wp = pageWpOff ()
        let mutable off = 0
        while off < bytes do
            let leaf = pageFindOrSplitLeafLocked (a + int64 off)
            if leaf <> kptrNull then
                let old = kRd64 leaf 0<bytes>
                if (old &&& 1L) <> 0L then
                    kWr64 leaf 0<bytes> ((old ||| 2L) ||| nx)
            off <- off + 4096
        pageKernelMapEpoch <- pageKernelMapEpoch + 1L
        pageWpRestore wp
        pageMappingUnlock state

/// Unmap a `pageDynCodeBase` Pure-PIC virtual slot and shoot down remote TLBs
/// BEFORE the caller frees the instance's private `.got` physical frames.
let pageDynUnmapSlot (va: KPtr) (totalBytes: int) : unit =
    let a = int64 va
    if a >= pageDynCodeBase && a < pageDynCodeEnd && ((a - pageDynCodeBase) % pageDynCodeSlotSpan) = 0L && totalBytes > 0 then
        let slotIdx = int ((a - pageDynCodeBase) / pageDynCodeSlotSpan)
        let state = pageMappingLock ()
        let wp = pageWpOff ()
        let mutable off = 0
        while off < totalBytes do
            let leaf = pageFindOrSplitLeafLocked (a + int64 off)
            if leaf <> kptrNull then kWr64 leaf 0<bytes> 0L
            off <- off + 4096
        if pageDynSlotMap <> kptrNull && slotIdx >= 0 && slotIdx < pageDynCodeSlots then
            bitmapWriteRange pageDynSlotMap slotIdx (slotIdx + 1) false
        pageKernelMapEpoch <- pageKernelMapEpoch + 1L
        pageWpRestore wp
        pageMappingUnlock state

// ============================================================================
// x86-64 CR4.PCIDE (12-bit PCID) + INVPCID Address-Space Tagging
// ============================================================================
// Raw non-moving shared pages (allocated on BSP before AP heap copies so every
// CPU and every kernel process heap sees the exact same PCID tables):
//
// pcidState (1 page, 4096 bytes):
//   +0   spinlock (IRQ-safe)     +8   pcidEnabled (0/1)     +16 invpcidEnabled (0/1)
//   +24  globalGen (starts 1)    +32  nextPcid (1..4095)    +40 rolloverCount
//   +48  allocCount              +56  freeCount             +64 flushSingleCount
//   +72  flushVaCount            +80  flushAllCount         +88 slotsPtr (4096 * 16B)
//   +96  hashPtr (8192 * 16B)    +104 hashUsedCount
//   +256..+511   apicToCpu[256] (byte: cpuIdx + 1, 0 = unregistered)
//   +1024..+3071 per-CPU slots[64] (32 bytes each):
//                  +0 cpuGen, +8 activePcid (0 = kernel, 1..4095 = Ring-3), +16 cr4Pcide
//
// pcidSlots (16 pages = 65536 bytes): 4096 entries x 16 bytes:
//   +0 rootPhys (0 = free), +8 gen (generation when assigned)
//
// pcidHash (32 pages = 131072 bytes): 8192 entries x 16 bytes:
//   +0 key rootPhys (0 = empty, -1 = tombstone), +8 pcid (1..4095)

let private pcidMaxCpus = 64
let private pcidMin = 1
let private pcidMax = 4095
let private pcidHashCap = 8192
let private pcidHashMask = pcidHashCap - 1
let private pcidHashTombstone = -1L
let private pcidNoFlushBit = 1L <<< 63
let private pcidVaFlushThreshold = 32

let mutable private pcidState = kptrNull

let private pcidCpuSlot (st: KPtr) (cpu: int) : KPtr =
    kAdd st ((1024 + cpu * 32) * 1<bytes>)

let private pcidCurrentCpu (st: KPtr) : int =
    let idx = kRd8 st ((256 + pageGuardApicId ()) * 1<bytes>) - 1
    if idx >= 0 && idx < pcidMaxCpus then idx else 0

let private pcidLock (st: KPtr) : bool =
    let irqWas = irqSaveDisable ()
    while kXchg64 st 0<bytes> 1L <> 0L do cpuRelax ()
    irqWas

let private pcidUnlock (st: KPtr) (irqWas: bool) : unit =
    kXchg64 st 0<bytes> 0L |> ignore
    irqRestore irqWas

let private pcidHashIdx (rootPhys: int64) : int =
    let h = ((rootPhys >>> 12) * 0x9E3779B97F4A7C15L) >>> 51
    int (h &&& int64 pcidHashMask)

let private pcidHashFindLocked (st: KPtr) (rootPhys: int64) : int =
    let tbl = kRdPtr st 96<bytes>
    let mutable idx = pcidHashIdx rootPhys
    let mutable probed = 0
    let mutable found = 0
    while probed < pcidHashCap && found = 0 do
        let e = kAdd tbl ((idx * 16) * 1<bytes>)
        let k = kRd64 e 0<bytes>
        if k = 0L then probed <- pcidHashCap
        elif k = rootPhys then found <- int (kRd64 e 8<bytes>)
        else
            idx <- (idx + 1) &&& pcidHashMask
            probed <- probed + 1
    found

let private pcidHashInsertLocked (st: KPtr) (rootPhys: int64) (pcid: int) : unit =
    let tbl = kRdPtr st 96<bytes>
    let mutable idx = pcidHashIdx rootPhys
    let mutable firstTomb = -1
    let mutable doneIns = false
    let mutable probed = 0
    while probed < pcidHashCap && not doneIns do
        let e = kAdd tbl ((idx * 16) * 1<bytes>)
        let k = kRd64 e 0<bytes>
        if k = 0L then
            let dstIdx = if firstTomb >= 0 then firstTomb else idx
            let d = kAdd tbl ((dstIdx * 16) * 1<bytes>)
            kWr64 d 0<bytes> rootPhys
            kWr64 d 8<bytes> (int64 pcid)
            if firstTomb < 0 then kWr64 st 104<bytes> (kRd64 st 104<bytes> + 1L)
            doneIns <- true
        elif k = rootPhys then
            kWr64 e 8<bytes> (int64 pcid)
            doneIns <- true
        elif k = pcidHashTombstone && firstTomb < 0 then
            firstTomb <- idx
            idx <- (idx + 1) &&& pcidHashMask
            probed <- probed + 1
        else
            idx <- (idx + 1) &&& pcidHashMask
            probed <- probed + 1

let private pcidHashRemoveLocked (st: KPtr) (rootPhys: int64) : int =
    let tbl = kRdPtr st 96<bytes>
    let mutable idx = pcidHashIdx rootPhys
    let mutable probed = 0
    let mutable removed = 0
    while probed < pcidHashCap && removed = 0 do
        let e = kAdd tbl ((idx * 16) * 1<bytes>)
        let k = kRd64 e 0<bytes>
        if k = 0L then probed <- pcidHashCap
        elif k = rootPhys then
            removed <- int (kRd64 e 8<bytes>)
            kWr64 e 0<bytes> pcidHashTombstone
            kWr64 e 8<bytes> 0L
        else
            idx <- (idx + 1) &&& pcidHashMask
            probed <- probed + 1
    removed

let private pcidHashRebuildLocked (st: KPtr) (curGen: int64) : unit =
    let slots = kRdPtr st 88<bytes>
    let tbl = kRdPtr st 96<bytes>
    kZero tbl (pcidHashCap * 16 * 1<bytes>)
    kWr64 st 104<bytes> 0L
    for p = pcidMin to pcidMax do
        let s = kAdd slots ((p * 16) * 1<bytes>)
        let r = kRd64 s 0<bytes>
        let g = kRd64 s 8<bytes>
        if r <> 0L && g = curGen then
            pcidHashInsertLocked st r p

let private pcidIsActiveOnAnyCpuLocked (st: KPtr) (pcid: int) : bool =
    let p64 = int64 pcid
    let mutable c = 0
    let mutable hit = false
    while c < pcidMaxCpus && not hit do
        if kRd64 (pcidCpuSlot st c) 8<bytes> = p64 then hit <- true
        c <- c + 1
    hit

/// Local single-context flush for `pcid` (`1..4095`) using INVPCID type 1 when
/// supported, else CR3 reload without bit 63 (NOFLUSH=0) if `rootPhys <> 0`,
/// else CR4.PGE toggle. Safe with interrupts disabled.
let private pcidFlushLocalSingle (pcid: int) (rootPhys: int64) : unit =
    if ArchHw.isArm64 then
        ArchHw.tlbFlushAllLow ()
    elif invpcidFeatureEnabled then
        cpuInvpcid 1 pcid 0L
    elif pcidFeatureEnabled then
        let irqWas = irqSaveDisable ()
        if rootPhys <> 0L then
            let oldCr3 = ArchHw.readRoot ()
            ArchHw.writeRoot ((rootPhys &&& 0x000FFFFFFFFFF000L) ||| int64 (pcid &&& 0xFFF))
            ArchHw.writeRoot (oldCr3 ||| pcidNoFlushBit)
        else
            let cr4 = ArchHw.readCr4Reg ()
            ArchHw.writeCr4Reg (cr4 ^^^ (1L <<< 7))
            ArchHw.writeCr4Reg cr4
        irqRestore irqWas
    else
        ArchHw.writeRoot (ArchHw.readRoot ())

/// Local VA-range flush for `pcid` (`1..4095`) and `pageCount` pages starting at `startVa`.
let private pcidFlushLocalRange (pcid: int) (rootPhys: int64) (startVa: int64) (pageCount: int) : unit =
    if invpcidFeatureEnabled then
        if pageCount > 0 && pageCount <= pcidVaFlushThreshold then
            let mutable va = startVa &&& ~~~4095L
            let mutable n = pageCount
            while n > 0 do
                cpuInvpcid 0 pcid va
                va <- va + 4096L
                n <- n - 1
        else
            cpuInvpcid 1 pcid 0L
    else
        pcidFlushLocalSingle pcid rootPhys

/// Local all-PCID flush (used after S3 resume or when a CPU's generation lags).
let pcidFlushLocalAll () : unit =
    pageGuardFlushLocal ()
    let st = pcidState
    if st <> kptrNull then
        let cpu = pcidCurrentCpu st
        kWr64 (pcidCpuSlot st cpu) 0<bytes> (kRd64 st 24<bytes>)

// Issue a PCID-aware SMP TLB shootdown across local + all online remote CPUs.
// mode: 0 = all+global, 1 = INVPCID single, 2 = INVPCID VA range, 3 = CR3 NOFLUSH=0 single.
let private pcidShootdown (mode: int) (pcid: int) (vaOrRoot: int64) (pageCount: int) : unit =
    let gs = pageGuardState
    if gs = kptrNull || kRd32 gs 24<bytes> <= 1 then
        match mode with
        | 0 -> pageGuardFlushLocal ()
        | 1 -> pcidFlushLocalSingle pcid 0L
        | 2 -> pcidFlushLocalRange pcid 0L vaOrRoot pageCount
        | 3 -> pcidFlushLocalSingle pcid vaOrRoot
        | _ -> pageGuardFlushLocal ()
    else
        let enabled = irqSaveDisable ()
        irqRestore enabled
        if not enabled then
            // Defensive: if called with IF=0 (only uniprocessor/early paths), flush local.
            match mode with
            | 0 -> pageGuardFlushLocal ()
            | 1 -> pcidFlushLocalSingle pcid 0L
            | 2 -> pcidFlushLocalRange pcid 0L vaOrRoot pageCount
            | 3 -> pcidFlushLocalSingle pcid vaOrRoot
            | _ -> pageGuardFlushLocal ()
        else
            pageGuardLock gs
            kWr32 gs 64<bytes> mode
            kWr64 gs 72<bytes> (int64 (pcid &&& 0xFFF))
            kWr64 gs 80<bytes> vaOrRoot
            kWr64 gs 88<bytes> (int64 pageCount)
            kWr64 gs 96<bytes> (if invpcidFeatureEnabled then 1L else 0L)
            kWr64 gs 104<bytes> (if pcidFeatureEnabled then 1L else 0L)
            match mode with
            | 0 -> pageGuardFlushLocal ()
            | 1 -> pcidFlushLocalSingle pcid 0L
            | 2 -> pcidFlushLocalRange pcid 0L vaOrRoot pageCount
            | 3 -> pcidFlushLocalSingle pcid vaOrRoot
            | _ -> pageGuardFlushLocal ()
            pageGuardSendRemoteIpis gs
            pageGuardUnlock gs

// Detect PCID/INVPCID on the calling CPU via CPUID.
let private pcidProbeCurrentCpu () : struct (bool * bool) =
    let probe = cpuIdOpen ()
    let leaf0 = cpuIdQuery probe 0u 0u
    let leaf1 = cpuIdQuery probe 1u 0u
    let hasPcid = (leaf1.Ecx &&& (1u <<< 17)) <> 0u
    let hasInvpcid =
        if leaf0.Eax >= 7u then
            let leaf7 = cpuIdQuery probe 7u 0u
            (leaf7.Ebx &&& (1u <<< 10)) <> 0u
        else false
    cpuIdClose probe
    struct (hasPcid, hasInvpcid)

/// Enable CR4.PCIDE on the calling CPU when PCID is active for this boot.
/// Clears CR3[11:0] to 0 before setting CR4.PCIDE (Intel SDM Vol 3A §4.10.1),
/// and registers `(apicId -> cpu)` in `pcidState`.
let pcidEnableOnCurrentCpu (cpu: int) : unit =
    let st = pcidState
    if st <> kptrNull && cpu >= 0 && cpu < pcidMaxCpus then
        let apicId = pageGuardApicId ()
        kWr8 st ((256 + apicId) * 1<bytes>) (cpu + 1)
        let slot = pcidCpuSlot st cpu
        if pcidFeatureEnabled && not ArchHw.isArm64 then
            let struct (hasPcid, _) = pcidProbeCurrentCpu ()
            if not hasPcid then kernelPanic "[PCID] AP lacks PCID feature enabled on BSP"
            let irqWas = irqSaveDisable ()
            let cr3 = ArchHw.readRoot ()
            if cr3 &&& 0xFFFL <> 0L then
                ArchHw.writeRoot (cr3 &&& 0x000FFFFFFFFFF000L)
            let cr4 = ArchHw.readCr4Reg ()
            if cr4 &&& (1L <<< 17) = 0L then
                ArchHw.writeCr4Reg (cr4 ||| (1L <<< 17))
            irqRestore irqWas
            kWr64 slot 16<bytes> 1L
        else
            kWr64 slot 16<bytes> 0L
        kWr64 slot 0<bytes> (kRd64 st 24<bytes>)
        kWr64 slot 8<bytes> 0L

/// Initialize PCID/INVPCID runtime detection and allocator on the BSP.
/// Must be called after `stubsInit` + LAPIC init, before `usermodeInit`,
/// `pageGuardShootdownInit`, and AP bring-up.
let pcidInit () : unit =
    if pcidState = kptrNull then
        let struct (hasPcid, hasInvpcid) = pcidProbeCurrentCpu ()
        let st = pageAllocK ()
        let slots = pageAllocContiguousK 16
        let hash = pageAllocContiguousK 32
        if st = kptrNull || slots = kptrNull || hash = kptrNull then
            kernelPanic "[PCID] allocator memory allocation failed"
        kZero st pageBytes
        kZero slots (16 * pageBytes)
        kZero hash (32 * pageBytes)
        pcidFeatureEnabled <- hasPcid
        invpcidFeatureEnabled <- hasPcid && hasInvpcid
        kWr64 st 8<bytes> (if pcidFeatureEnabled then 1L else 0L)
        kWr64 st 16<bytes> (if invpcidFeatureEnabled then 1L else 0L)
        kWr64 st 24<bytes> 1L    // globalGen = 1
        kWr64 st 32<bytes> 1L    // nextPcid = 1 (0 reserved for kernel/idle)
        kWrPtr st 88<bytes> slots
        kWrPtr st 96<bytes> hash
        pcidState <- st
        pcidEnableOnCurrentCpu 0

/// Look up the currently assigned 12-bit PCID (1..4095) for `rootPhys`, or 0 if none.
let pcidLookup (rootPhys: PAddr) : int =
    let st = pcidState
    let root = int64 rootPhys &&& 0x000FFFFFFFFFF000L
    if st = kptrNull || not pcidFeatureEnabled || root = 0L then 0
    else
        let irqWas = pcidLock st
        let p = pcidHashFindLocked st root
        let res =
            if p >= pcidMin && p <= pcidMax then
                let s = kAdd (kRdPtr st 88<bytes>) ((p * 16) * 1<bytes>)
                if kRd64 s 0<bytes> = root && kRd64 s 8<bytes> = kRd64 st 24<bytes> then p else 0
            else 0
        pcidUnlock st irqWas
        res

/// Allocate or retrieve the 12-bit PCID (1..4095) for `rootPhys` in the current
/// generation. On 12-bit rollover (>4095 spaces), increments `globalGen`, retains
/// any in-flight CPU active PCIDs in the new generation so running CPUs never alias,
/// and issues a synchronous all-CPU PCID flush before reusing any PCID!
let pcidAllocOrGet (rootPhys: PAddr) (allowIpiRollover: bool) : int =
    let st = pcidState
    let root = int64 rootPhys &&& 0x000FFFFFFFFFF000L
    if st = kptrNull || not pcidFeatureEnabled || root = 0L then 0
    else
        let irqWas = pcidLock st
        let mutable curGen = kRd64 st 24<bytes>
        let slots = kRdPtr st 88<bytes>
        let existing = pcidHashFindLocked st root
        let mutable result = 0
        if existing >= pcidMin && existing <= pcidMax then
            let s = kAdd slots ((existing * 16) * 1<bytes>)
            if kRd64 s 0<bytes> = root && kRd64 s 8<bytes> = curGen then
                result <- existing
        let mutable needGlobalFlush = false
        if result = 0 then
            let mutable cand = int (kRd64 st 32<bytes>)
            // Advance past any PCID currently pinned in-flight on an active CPU.
            while cand <= pcidMax && kRd64 (kAdd slots ((cand * 16) * 1<bytes>)) 8<bytes> = curGen &&
                  kRd64 (kAdd slots ((cand * 16) * 1<bytes>)) 0<bytes> <> 0L do
                cand <- cand + 1
            if cand > pcidMax then
                if not allowIpiRollover then
                    // Rare IF=0 race: caller falls back to NOFLUSH=0 without deadlocking.
                    result <- 0
                else
                    // Generation rollover: advance globalGen, preserve only in-flight active
                    // CPU PCIDs in the new generation, clear all others, rebuild hash cleanly.
                    curGen <- curGen + 1L
                    kWr64 st 24<bytes> curGen
                    kWr64 st 40<bytes> (kRd64 st 40<bytes> + 1L)
                    for p = pcidMin to pcidMax do
                        let s = kAdd slots ((p * 16) * 1<bytes>)
                        if kRd64 s 0<bytes> <> 0L && pcidIsActiveOnAnyCpuLocked st p then
                            kWr64 s 8<bytes> curGen
                        else
                            kWr64 s 0<bytes> 0L
                            kWr64 s 8<bytes> 0L
                    pcidHashRebuildLocked st curGen
                    cand <- pcidMin
                    while cand <= pcidMax && kRd64 (kAdd slots ((cand * 16) * 1<bytes>)) 0<bytes> <> 0L do
                        cand <- cand + 1
                    needGlobalFlush <- true
            if result = 0 && cand >= pcidMin && cand <= pcidMax then
                if kRd64 st 104<bytes> >= 6144L then
                    pcidHashRebuildLocked st curGen
                let s = kAdd slots ((cand * 16) * 1<bytes>)
                kWr64 s 0<bytes> root
                kWr64 s 8<bytes> curGen
                pcidHashInsertLocked st root cand
                kWr64 st 32<bytes> (int64 (cand + 1))
                kWr64 st 48<bytes> (kRd64 st 48<bytes> + 1L)
                result <- cand
        pcidUnlock st irqWas
        if needGlobalFlush then
            // Flush ALL PCIDs across ALL CPUs before returning the reused PCID!
            kWr64 st 80<bytes> (kRd64 st 80<bytes> + 1L)
            pcidShootdown 0 0 0L 0
            // Synchronize every CPU's observed generation after synchronous shootdown.
            for c = 0 to pcidMaxCpus - 1 do
                kWr64 (pcidCpuSlot st c) 0<bytes> curGen
        result

/// Release a space's PCID and flush it from all CPUs BEFORE freeing its PML4 root.
let pcidFreeSpace (rootPhys: PAddr) : unit =
    let st = pcidState
    let root = int64 rootPhys &&& 0x000FFFFFFFFFF000L
    if st <> kptrNull && pcidFeatureEnabled && root <> 0L then
        let irqWas = pcidLock st
        // Remove any page-table alias registrations referencing this dying root.
        let aliasBase = kAdd st 3072<bytes>
        for i = 0 to 63 do
            let e = kAdd aliasBase ((i * 16) * 1<bytes>)
            let p = kRd64 e 0<bytes>
            let a = kRd64 e 8<bytes>
            if p = root || a = root then
                kWr64 e 0<bytes> 0L
                kWr64 e 8<bytes> 0L
        let pcid = pcidHashRemoveLocked st root
        if pcid >= pcidMin && pcid <= pcidMax then
            let s = kAdd (kRdPtr st 88<bytes>) ((pcid * 16) * 1<bytes>)
            if kRd64 s 0<bytes> = root then
                kWr64 s 0<bytes> 0L
                kWr64 s 8<bytes> 0L
                kWr64 st 56<bytes> (kRd64 st 56<bytes> + 1L)
        pcidUnlock st irqWas
        if pcid >= pcidMin && pcid <= pcidMax then
            kWr64 st 64<bytes> (kRd64 st 64<bytes> + 1L)
            if invpcidFeatureEnabled then
                pcidShootdown 1 pcid 0L 0
            else
                // Root is about to be freed: use mode 0 (CR4.PGE toggle) so no CPU
                // loads a dying PML4 into CR3.
                pcidShootdown 0 0 0L 0

/// Register `aliasRoot` as borrowing page-table subtrees from `parentRoot` so
/// any PCID TLB flush on `parentRoot` automatically flushes `aliasRoot` too.
let pcidRegisterAlias (parentRoot: KPtr) (aliasRoot: KPtr) : unit =
    let st = pcidState
    if st <> kptrNull && pcidFeatureEnabled && parentRoot <> kptrNull && aliasRoot <> kptrNull then
        let parent = int64 (paddrOfKva parentRoot) &&& 0x000FFFFFFFFFF000L
        let alias = int64 (paddrOfKva aliasRoot) &&& 0x000FFFFFFFFFF000L
        if parent <> 0L && alias <> 0L && parent <> alias then
            let irqWas = pcidLock st
            let aliasBase = kAdd st 3072<bytes>
            let mutable freeSlot = -1
            let mutable found = false
            for i = 0 to 63 do
                let e = kAdd aliasBase ((i * 16) * 1<bytes>)
                let p = kRd64 e 0<bytes>
                let a = kRd64 e 8<bytes>
                if p = parent && a = alias then found <- true
                elif p = 0L && a = 0L && freeSlot < 0 then freeSlot <- i
            if not found && freeSlot >= 0 then
                let e = kAdd aliasBase ((freeSlot * 16) * 1<bytes>)
                kWr64 e 0<bytes> parent
                kWr64 e 8<bytes> alias
            pcidUnlock st irqWas

/// Unregister any alias entries where `aliasRoot` is the borrower.
let pcidUnregisterAlias (aliasRoot: KPtr) : unit =
    let st = pcidState
    if st <> kptrNull && pcidFeatureEnabled && aliasRoot <> kptrNull then
        let alias = int64 (paddrOfKva aliasRoot) &&& 0x000FFFFFFFFFF000L
        if alias <> 0L then
            let irqWas = pcidLock st
            let aliasBase = kAdd st 3072<bytes>
            for i = 0 to 63 do
                let e = kAdd aliasBase ((i * 16) * 1<bytes>)
                if kRd64 e 8<bytes> = alias then
                    kWr64 e 0<bytes> 0L
                    kWr64 e 8<bytes> 0L
            pcidUnlock st irqWas

let private pcidFlushPhysDirect (rootPhys: int64) (startVa: int64) (pageCount: int) : unit =
    let pcid = pcidLookup (paddrOf rootPhys)
    if pcid >= pcidMin && pcid <= pcidMax then
        let st = pcidState
        if invpcidFeatureEnabled then
            if pageCount <= pcidVaFlushThreshold then
                kWr64 st 72<bytes> (kRd64 st 72<bytes> + int64 pageCount)
                pcidShootdown 2 pcid (startVa &&& ~~~4095L) pageCount
            else
                kWr64 st 64<bytes> (kRd64 st 64<bytes> + 1L)
                pcidShootdown 1 pcid 0L 0
        else
            kWr64 st 64<bytes> (kRd64 st 64<bytes> + 1L)
            pcidShootdown 3 pcid (rootPhys &&& 0x000FFFFFFFFFF000L) 0

/// Invalidate a range of user VAs in `root`'s PCID (and any aliased borrower
/// roots up to 2 levels deep) across all CPUs (used on munmap / mprotect / PTE
/// tear-down). Uses INVPCID type 0 (<=32 pages) or type 1 (>32 pages) when
/// INVPCID is supported, else safe CR3 reload with NOFLUSH=0 + SMP shootdown.
let pcidFlushSpaceRange (root: KPtr) (startVa: int64) (pageCount: int) : unit =
    if root <> kptrNull && pageCount > 0 then
        let rootPhys = int64 (paddrOfKva root) &&& 0x000FFFFFFFFFF000L
        if not pcidFeatureEnabled then
            // Without PCID, remote CPUs still need a TLB shootdown if SMP > 1.
            let gs = pageGuardState
            if gs <> kptrNull && kRd32 gs 24<bytes> > 1 then
                pcidShootdown 0 0 0L 0
            else
                ArchHw.tlbFlushAllLow ()
        else
            pcidFlushPhysDirect rootPhys startVa pageCount
            let st = pcidState
            if st <> kptrNull then
                // Collect direct aliases (parent = rootPhys) and grandchildren (e.g.
                // execRoot -> EngineSpace -> AppRoot) without holding pcidLock across IPIs.
                let targets = Array.zeroCreate<int64> 32
                let mutable count = 0
                let irqWas = pcidLock st
                let aliasBase = kAdd st 3072<bytes>
                for i = 0 to 63 do
                    let e = kAdd aliasBase ((i * 16) * 1<bytes>)
                    if kRd64 e 0<bytes> = rootPhys then
                        let a = kRd64 e 8<bytes>
                        if a <> 0L && count < 32 then
                            targets.[count] <- a
                            count <- count + 1
                let directCount = count
                for d = 0 to directCount - 1 do
                    let mid = targets.[d]
                    for i = 0 to 63 do
                        let e = kAdd aliasBase ((i * 16) * 1<bytes>)
                        if kRd64 e 0<bytes> = mid then
                            let a = kRd64 e 8<bytes>
                            if a <> 0L && count < 32 then
                                targets.[count] <- a
                                count <- count + 1
                pcidUnlock st irqWas
                for i = 0 to count - 1 do
                    pcidFlushPhysDirect targets.[i] startVa pageCount

/// Invalidate a single user VA in `root`'s PCID across all CPUs.
let pcidFlushSpaceVa (root: KPtr) (va: int64) : unit =
    pcidFlushSpaceRange root va 1

/// Invalidate the entire user PCID context for `root` across all CPUs.
let pcidFlushSpace (root: KPtr) : unit =
    pcidFlushSpaceRange root 0L (pcidVaFlushThreshold + 1)

// State page supervisor offsets (unused range 1280..1343 = 0x500..0x53F):
let private stateCr3NoFlushOff = 1280<bytes>   // 0x500 in gate.Ring3State: 1<<63 when PCIDE=1
let private stateFpuTidOff     = 1288<bytes>   // 0x508 in targetState: nonzero thread FPU ID
let private stateFpuDirtyOff   = 1296<bytes>   // 0x510 in targetState: -1 or owning CPU index
let private stateFpuSavedOff   = 1304<bytes>   // 0x518 in targetState: 1 = FXSAVE valid
let private stateFpuLazyOff    = 1320<bytes>   // 0x528 in gate.Ring3State: 1 = lazy FPU active

/// Prepare `gateState` CR3 (+160) and kernel NOFLUSH mask (+1280) with IF=0
/// right before `ring3Dispatch`. Sets `activePcid` for the calling CPU.
let private pcidPrepareGateCr3 (gateState: KPtr) : unit =
    let st = pcidState
    let rawRoot = kRd64 gateState 160<bytes> &&& 0x000FFFFFFFFFF000L
    if st = kptrNull || not pcidFeatureEnabled || rawRoot = 0L then
        kWr64 gateState 160<bytes> rawRoot
        kWr64 gateState stateCr3NoFlushOff 0L
    else
        let cpu = pcidCurrentCpu st
        let slot = pcidCpuSlot st cpu
        let pcid = pcidAllocOrGet (paddrOf rawRoot) false
        if pcid >= pcidMin && pcid <= pcidMax then
            let curGen = kRd64 st 24<bytes>
            if kRd64 slot 0<bytes> <> curGen then
                pageGuardFlushLocal ()
                kWr64 slot 0<bytes> curGen
            kWr64 slot 8<bytes> (int64 pcid)
            // Bit 63 (NOFLUSH=1) eliminates the TLB flush on BOTH user entry and kernel exit!
            kWr64 gateState 160<bytes> (rawRoot ||| int64 pcid ||| pcidNoFlushBit)
            kWr64 gateState stateCr3NoFlushOff pcidNoFlushBit
        else
            // Fallback if IF=0 rollover race prevented allocation: flush on load (NOFLUSH=0).
            kWr64 slot 8<bytes> 0L
            kWr64 gateState 160<bytes> rawRoot
            kWr64 gateState stateCr3NoFlushOff pcidNoFlushBit

let private pcidExitLocal () : unit =
    let st = pcidState
    if st <> kptrNull && pcidFeatureEnabled then
        let cpu = pcidCurrentCpu st
        kWr64 (pcidCpuSlot st cpu) 8<bytes> 0L

// ============================================================================
// Lazy FPU/SSE Save-Restore (CR0.TS + #NM Vector 7 + SMP Ownership)
// ============================================================================
// Raw non-moving shared pages (3 contiguous pages = 12 KiB):
//   +0   ipiLock (8B)           +8   ipiAck (8B)             +16 ipiVector (4B)
//   +24  reqTargetTid (8B)      +32  fpuLazyEnabled (8B)     +40 nextFpuTid (8B)
//   +48  hostSaveBase (8B)      +56  tidAllocLock (8B)
//   +256..+511  apicToCpu[256]  (byte: cpuIdx + 1, 0 = unregistered)
//   +4096..+12287 per-CPU slots[64] (128 bytes each):
//     +0  ownerThreadId    +8  ownerSaveBuf     +16 ownerStatePtr
//     +24 activeThreadId   +32 activeSaveBuf    +40 activeStatePtr
//     +48 hostSaveBuf      +56 hostDirty        +64 nmRing3Count
//     +72 nmRing0Count     +80 ipiFlushCount    +88 cpuIndexVal
//     +96 apicId           +104 online

let mutable private fpuState = kptrNull

let private fpuCpuSlot (st: KPtr) (cpu: int) : KPtr =
    kAdd st ((4096 + cpu * 128) * 1<bytes>)

let private fpuCurrentCpu (st: KPtr) : int =
    let idx = kRd8 st ((256 + pageGuardApicId ()) * 1<bytes>) - 1
    if idx >= 0 && idx < pcidMaxCpus then idx else 0

let private fpuInitHostFx (buf: KPtr) : unit =
    kZero buf 512<bytes>
    kWr16 buf 0<bytes> 0x037F
    kWr32 buf 24<bytes> 0x1F80

let private fpuEnsureThreadId (targetState: KPtr) : int64 =
    let st = fpuState
    if st = kptrNull || targetState = kptrNull then 0L
    else
        let existing = kRd64 targetState stateFpuTidOff
        if existing <> 0L then existing
        else
            let irqWas = irqSaveDisable ()
            while kXchg64 st 56<bytes> 1L <> 0L do cpuRelax ()
            let mutable tid = kRd64 targetState stateFpuTidOff
            if tid = 0L then
                tid <- kRd64 st 40<bytes> + 1L
                kWr64 st 40<bytes> tid
                kWr64 targetState stateFpuDirtyOff -1L
                kWr64 targetState stateFpuSavedOff 1L
                kWr64 targetState stateFpuTidOff tid
            kXchg64 st 56<bytes> 0L |> ignore
            irqRestore irqWas
            tid

// Send synchronous SMP FPU-Flush IPI to logical CPU `targetCpu` for `targetTid` (0 = any).
// Must be called with interrupts enabled so mutually-waiting CPUs never deadlock.
let private fpuSendRemoteFlushIpi (st: KPtr) (targetCpu: int) (targetTid: int64) : unit =
    if not ArchHw.isArm64 && targetCpu >= 0 && targetCpu < pcidMaxCpus then
        let slot = fpuCpuSlot st targetCpu
        if kRd64 slot 104<bytes> <> 0L then
            let targetApic = int (kRd64 slot 96<bytes>)
            let selfApic = pageGuardApicId ()
            if targetApic <> selfApic then
                let enabled = irqSaveDisable ()
                irqRestore enabled
                if not enabled then kernelPanic "[FPU] remote FPU flush IPI requires interrupts"
                while kXchg64 st 0<bytes> 1L <> 0L do cpuRelax ()
                kWr64 st 24<bytes> targetTid
                let ackTarget = kRd64 st 8<bytes> + 1L
                let irqWas = irqSaveDisable ()
                pageGuardIcrWait ()
                regWr32 lapicMmio 0x310<regoff> (targetApic <<< 24)
                regWr32 lapicMmio 0x300<regoff> (kRd32 st 16<bytes>)
                irqRestore irqWas
                let mutable spins = 0
                while kRd64 st 8<bytes> < ackTarget && spins < 50000000 do
                    cpuRelax ()
                    spins <- spins + 1
                kXchg64 st 0<bytes> 0L |> ignore
                if spins = 50000000 then kernelPanic "[FPU] remote FPU flush IPI timeout"

/// Register the calling CPU's xAPIC ID and host FXSAVE buffer in `fpuState`.
let fpuRegisterCpu (cpu: int) : unit =
    let st = fpuState
    if st <> kptrNull && cpu >= 0 && cpu < pcidMaxCpus then
        let apicId = pageGuardApicId ()
        let slot = fpuCpuSlot st cpu
        let hostBuf = kRdPtr slot 48<bytes>
        let irqWas = irqSaveDisable ()
        cpuClts ()
        fpuInitHostFx hostBuf
        cpuFxsave hostBuf
        kWr64 slot 0<bytes> 0L
        kWr64 slot 8<bytes> 0L
        kWr64 slot 16<bytes> 0L
        kWr64 slot 24<bytes> 0L
        kWr64 slot 32<bytes> 0L
        kWr64 slot 40<bytes> 0L
        kWr64 slot 56<bytes> 0L
        kWr64 slot 88<bytes> (int64 cpu)
        kWr64 slot 96<bytes> (int64 apicId)
        kWr64 slot 104<bytes> 1L
        kWr8 st ((256 + apicId) * 1<bytes>) (cpu + 1)
        irqRestore irqWas

/// Initialize lazy FPU/SSE ownership (`CR0.TS` + `#NM` vector 7 + SMP flush IPI) on BSP.
/// Must be called after `stubsInit` + LAPIC setup and BEFORE `usermodeInit` / AP bring-up.
let fpuLazyInit (flushIpiVector: int<vector>) : unit =
    if fpuState = kptrNull then
        let st = pageAllocContiguousK 3
        let hostBufs = pageAllocContiguousK 8
        if st = kptrNull || hostBufs = kptrNull then
            kernelPanic "[FPU] lazy FPU state allocation failed"
        kZero st (3 * pageBytes)
        kZero hostBufs (8 * pageBytes)
        kWr32 st 16<bytes> (int flushIpiVector)
        kWr64 st 32<bytes> 1L
        kWr64 st 40<bytes> 0L
        kWrPtr st 48<bytes> hostBufs
        for c = 0 to pcidMaxCpus - 1 do
            let slot = fpuCpuSlot st c
            let hostBuf = kAdd hostBufs ((c * 512) * 1<bytes>)
            fpuInitHostFx hostBuf
            kWrPtr slot 48<bytes> hostBuf
            kWr64 slot 88<bytes> (int64 c)
        fpuState <- st
        fpuRegisterCpu 0
        isrNmStub st
        isrFpuFlushIpiStub flushIpiVector st

/// Flush any live user FPU owned by the calling CPU to its save buffer and
/// restore kernel FPU with CR0.TS=0 (required before S3 suspend / CPU park).
let fpuFlushCurrentCpu () : unit =
    let st = fpuState
    if st <> kptrNull then
        let irqWas = irqSaveDisable ()
        let cpu = fpuCurrentCpu st
        let slot = fpuCpuSlot st cpu
        cpuClts ()
        let ownerTid = kRd64 slot 0<bytes>
        if ownerTid <> 0L then
            let saveBuf = kRdPtr slot 8<bytes>
            let statePtr = kRdPtr slot 16<bytes>
            if saveBuf <> kptrNull then cpuFxsave saveBuf
            if statePtr <> kptrNull then
                kWr64 statePtr stateFpuDirtyOff -1L
                kWr64 statePtr stateFpuSavedOff 1L
            kWr64 slot 0<bytes> 0L
            kWr64 slot 8<bytes> 0L
            kWr64 slot 16<bytes> 0L
            let hostBuf = kRdPtr slot 48<bytes>
            if hostBuf <> kptrNull then cpuFxrstor hostBuf
        irqRestore irqWas

/// Ensure `targetState`'s FPU is NOT live on any remote CPU before entering Ring 3
/// on the current CPU. Must be called with interrupts enabled (before `irqSaveDisable`).
let fpuMigrateIfNeeded (targetState: KPtr) : unit =
    let st = fpuState
    if st <> kptrNull && targetState <> kptrNull then
        let tid = fpuEnsureThreadId targetState
        let dirtyCpu = int (kRd64 targetState stateFpuDirtyOff)
        if dirtyCpu >= 0 && dirtyCpu < pcidMaxCpus then
            let selfCpu = fpuCurrentCpu st
            if dirtyCpu <> selfCpu then
                fpuSendRemoteFlushIpi st dirtyCpu tid

/// Flush `targetState`'s live FPU state (whether on the local CPU or a remote CPU)
/// into `targetState + 176..687` so callers reading FXSAVE memory see up-to-date state.
let fpuSyncToMemory (targetState: KPtr) : unit =
    let st = fpuState
    if st <> kptrNull && targetState <> kptrNull then
        let tid = kRd64 targetState stateFpuTidOff
        if tid <> 0L then
            let dirtyCpu = int (kRd64 targetState stateFpuDirtyOff)
            if dirtyCpu >= 0 && dirtyCpu < pcidMaxCpus then
                let selfCpu = fpuCurrentCpu st
                if dirtyCpu = selfCpu then
                    let irqWas = irqSaveDisable ()
                    let slot = fpuCpuSlot st selfCpu
                    if kRd64 slot 0<bytes> = tid then
                        cpuClts ()
                        let saveBuf = kRdPtr slot 8<bytes>
                        if saveBuf <> kptrNull then cpuFxsave saveBuf
                        kWr64 targetState stateFpuDirtyOff -1L
                        kWr64 targetState stateFpuSavedOff 1L
                        kWr64 slot 0<bytes> 0L
                        kWr64 slot 8<bytes> 0L
                        kWr64 slot 16<bytes> 0L
                        let hostBuf = kRdPtr slot 48<bytes>
                        if hostBuf <> kptrNull then cpuFxrstor hostBuf
                    irqRestore irqWas
                else
                    fpuSendRemoteFlushIpi st dirtyCpu tid

/// Drop any CPU's FPU ownership of `targetState` WITHOUT overwriting `targetState + 176..687`
/// (called after kernel overwrites `targetState + 176..687` via `umInitState`/`appLoad`/signal).
let fpuDropOwner (targetState: KPtr) : unit =
    let st = fpuState
    if st <> kptrNull && targetState <> kptrNull then
        let tid = kRd64 targetState stateFpuTidOff
        if tid <> 0L then
            let dirtyCpu = int (kRd64 targetState stateFpuDirtyOff)
            if dirtyCpu >= 0 && dirtyCpu < pcidMaxCpus then
                let selfCpu = fpuCurrentCpu st
                if dirtyCpu = selfCpu then
                    let irqWas = irqSaveDisable ()
                    let slot = fpuCpuSlot st selfCpu
                    if kRd64 slot 0<bytes> = tid then
                        cpuClts ()
                        kWr64 slot 0<bytes> 0L
                        kWr64 slot 8<bytes> 0L
                        kWr64 slot 16<bytes> 0L
                        let hostBuf = kRdPtr slot 48<bytes>
                        if hostBuf <> kptrNull then cpuFxrstor hostBuf
                    kWr64 targetState stateFpuDirtyOff -1L
                    irqRestore irqWas
                else
                    // Remote CPU: flush first so remote CPU clears ownerThreadId safely,
                    // then reset dirtyCpu=-1 (caller writes new FXSAVE after this call).
                    fpuSendRemoteFlushIpi st dirtyCpu tid
                    kWr64 targetState stateFpuDirtyOff -1L

/// Release all FPU ownership references to `targetState` BEFORE freeing the state page
/// (guarantees zero stale `ownerSaveBuf`/`ownerStatePtr` UAF on any CPU!).
let fpuReleaseThread (targetState: KPtr) : unit =
    if targetState <> kptrNull then
        fpuDropOwner targetState
        kWr64 targetState stateFpuTidOff 0L
        kWr64 targetState stateFpuDirtyOff -1L
        kWr64 targetState stateFpuSavedOff 0L

// ---- Unified Ring-3 Dispatch Glue (PCID + Lazy FPU) ------------------------

/// Called with interrupts ENABLED before `irqSaveDisable ()` around `ring3Dispatch`:
/// 1) Pre-allocates the 12-bit PCID for `targetState`'s PML4 (allows SMP rollover IPI).
/// 2) Migrates `targetState`'s FPU from any remote CPU via SMP FPU-flush IPI.
let ring3BeforeDispatch (targetState: KPtr) : unit =
    if targetState <> kptrNull then
        if pcidFeatureEnabled then
            let rootPhys = paddrOf (kRd64 targetState 160<bytes> &&& 0x000FFFFFFFFFF000L)
            if int64 rootPhys <> 0L then pcidAllocOrGet rootPhys true |> ignore
        fpuMigrateIfNeeded targetState

/// Called with interrupts DISABLED immediately before `ring3Dispatch gate`:
/// Copies ONLY the 176-byte GPR/IRET/CR3 frame (skipping the 512-byte FXSAVE copy),
/// attaches PCID + NOFLUSH bit 63 to CR3, and configures CR0.TS lazily.
let ring3EnterPrepared (gate: Ring3Gate) (targetState: KPtr) : unit =
    kCopy gate.Ring3State targetState 176<bytes>
    if ArchHw.isArm64 then
        // Publish targetState pointer so ARM64 x86_64 DBT accesses live FXSAVE64 (XMM0..15 / MXCSR) directly.
        kWrPtr gate.Ring3State 1200<bytes> targetState
    pcidPrepareGateCr3 gate.Ring3State
    let st = fpuState
    if st <> kptrNull && targetState <> kptrNull then
        let tid = fpuEnsureThreadId targetState
        let cpu = fpuCurrentCpu st
        let slot = fpuCpuSlot st cpu
        kWr64 slot 24<bytes> tid
        kWrPtr slot 32<bytes> (kAdd targetState 176<bytes>)
        kWrPtr slot 40<bytes> targetState
        kWr64 gate.Ring3State stateFpuLazyOff 1L
        if kRd64 slot 0<bytes> = tid then
            // Same user thread STILL owns hardware FPU on this CPU: CLTS -> zero #NM, zero FXRSTOR!
            cpuClts ()
        else
            // Different owner (kernel or another user thread): set CR0.TS=1 -> lazy #NM only on FPU use!
            cpuSetCr0Ts ()
    else
        kWr64 gate.Ring3State stateFpuLazyOff 0L

/// Called with interrupts DISABLED immediately after `ring3Dispatch gate`:
/// Clears active Ring-3 PCID/FPU tracking, restores CR0.TS=0 if kernel still owns FPU,
/// and copies ONLY the 160-byte GPR/IRET frame back (preserving clean physical CR3 at +160).
let ring3AfterDispatch (gate: Ring3Gate) (targetState: KPtr) : unit =
    let st = fpuState
    if st <> kptrNull then
        let cpu = fpuCurrentCpu st
        let slot = fpuCpuSlot st cpu
        kWr64 slot 24<bytes> 0L
        kWr64 slot 32<bytes> 0L
        kWr64 slot 40<bytes> 0L
        if kRd64 slot 0<bytes> = 0L then
            // Kernel still owns hardware FPU (user never touched FPU): clear TS so kernel never #NMs.
            cpuClts ()
        else
            // User thread still owns hardware FPU on this CPU: arm CR0.TS=1 so any
            // Ring-0 kernel SSE/XMM instruction triggers #NM and safely FXSAVEs user state first.
            cpuSetCr0Ts ()
    pcidExitLocal ()
    kCopy targetState gate.Ring3State 160<bytes>
