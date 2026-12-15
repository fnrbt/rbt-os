[<AutoOpen>]
module Page

// ============================================================================
// Page allocator — bitmap for 4KB pages above 1MB
// ============================================================================

// We use a managed array as our bitmap. Each byte tracks 8 pages.
// 1 = free, 0 = used. Covers 1 MiB .. 4 GiB (128 KiB of bitmap): real
// firmware may leave little free RAM in the low 256 MiB, and keeping every
// page below 4 GiB keeps 32-bit DMA address fields (and the drivers'
// `addr &&& 0xFFFFFFFF` low/high splits) valid. RAM above 4 GiB is unused.
let maxPages = 1048576 - 256
let bitmapBytes = 131072
let pageSize = 4096
let pageAllocMinPhys = 0x1000000
let pageStackReserveBytes = 0x2000000
let pagePtSpan = 0x200000
let pagePdSpan = 0x40000000
let pagePdptSpan = pagePdSpan * 512
let pageBitmap : int[] = Array.zeroCreate (bitmapBytes / 8)  // 1024 ints = 8192 bytes via ptrRead8/ptrWrite8

let bitmapAddr () = objAddr pageBitmap + 16  // skip array header

let bitmapSet (idx: int) =
    let byteOff = idx / 8
    let bitOff = idx - (idx / 8) * 8
    let addr = bitmapAddr () + byteOff
    let old = ptrRead8 addr
    ptrWrite8 addr (old ||| (1 <<< bitOff))

let bitmapClear (idx: int) =
    let byteOff = idx / 8
    let bitOff = idx - (idx / 8) * 8
    let addr = bitmapAddr () + byteOff
    let old = ptrRead8 addr
    ptrWrite8 addr (old &&& ~~~(1 <<< bitOff))

let bitmapTest (idx: int) =
    let byteOff = idx / 8
    let bitOff = idx - (idx / 8) * 8
    let b = ptrRead8 (bitmapAddr () + byteOff)
    (b >>> bitOff) &&& 1

let mutable totalPages = 0
let mutable freePages = 0
let mutable nextFreeHint = 0

let pageAlignDown (addr: int) =
    (addr / pageSize) * pageSize

let pageAlignUp (addr: int) =
    ((addr + pageSize - 1) / pageSize) * pageSize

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

// Initialize page allocator from the UEFI memory map handed off in context.
// Only EfiConventionalMemory descriptors are added. The UEFI stub allocates
// the GC heap and memory-map buffer as LoaderData, so those ranges stay owned.
let pageInit () =
    totalPages <- 0
    freePages <- 0
    nextFreeHint <- maxPages

    let mapBase = ctxRead64 ctxMemoryMapBase
    let mapCount = ctxRead64 ctxMemoryMapCount
    let descSize = ctxRead64 ctxMemoryMapDescSize

    if mapBase = 0 || mapCount = 0 || descSize = 0 then
        // Last-resort fallback for early bring-up if firmware handoff failed.
        let startPage = (pageAllocMinPhys - 0x100000) / pageSize
        let endPage = 32768
        let mutable i = startPage
        while i < endPage do
            bitmapSet i
            totalPages <- totalPages + 1
            freePages <- freePages + 1
            i <- i + 1
        nextFreeHint <- startPage
    else
        let mutable di = 0
        while di < mapCount do
            let desc = mapBase + di * descSize
            let typ = ptrRead32 desc
            if typ = 7 then  // EfiConventionalMemory
                let phys = ptrRead64 (desc + 8)
                let pages = ptrRead64 (desc + 24)
                let startPhys =
                    if phys < pageAllocMinPhys then pageAllocMinPhys
                    else pageAlignUp phys
                let endPhys = pageAlignDown (phys + pages * pageSize)
                let mutable p = startPhys
                while p + pageSize <= endPhys && p < 0x100000 + maxPages * pageSize do
                    let idx = (p - 0x100000) / pageSize
                    if idx >= 0 && idx < maxPages && bitmapTest idx = 0 then
                        bitmapSet idx
                        totalPages <- totalPages + 1
                        freePages <- freePages + 1
                        if idx < nextFreeHint then nextFreeHint <- idx
                    p <- p + pageSize
            di <- di + 1

        if nextFreeHint = maxPages then nextFreeHint <- 0

    let rsp = cpuReadRsp ()
    let stackStart = rsp - pageStackReserveBytes
    let stackEnd = rsp + pageStackReserveBytes
    let mutable startIdx = (stackStart / pageSize) - 256
    let mutable endIdx = ((stackEnd + pageSize - 1) / pageSize) - 256
    if startIdx < 0 then startIdx <- 0
    if endIdx < 0 then endIdx <- 0
    if startIdx > maxPages then startIdx <- maxPages
    if endIdx > maxPages then endIdx <- maxPages
    pageReserveIdxRange startIdx endIdx
    pageResetHint ()

let pageAlloc () =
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
            0x100000 + found * pageSize
        else 0
    spinUnlock pageAllocLock
    result

let pageAllocContiguous (count: int) =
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
            0x100000 + start * pageSize
        else 0
    spinUnlock pageAllocLock
    result

let pageFree (addr: int) =
    spinLock pageAllocLock
    if addr >= 0x100000 then
        let idx = (addr - 0x100000) / pageSize
        if idx >= 0 && idx < maxPages then
            if bitmapTest idx = 0 then
                bitmapSet idx
                freePages <- freePages + 1
    spinUnlock pageAllocLock

// UEFI may leave its page tables read-only (with CR0.WP = 1 that faults even
// at ring 0). Edits to them go between pageWpOff/pageWpRestore, or through
// withWpCleared. Interrupts are not touched: keep the window short.
let cr0WpBit = 1 <<< 16

let pageWpOff () =
    let cr0 = cpuReadCr0 ()
    if cr0 &&& cr0WpBit <> 0 then cpuWriteCr0 (cr0 &&& ~~~cr0WpBit)
    cr0

let pageWpRestore (oldCr0: int) =
    if oldCr0 &&& cr0WpBit <> 0 then cpuWriteCr0 oldCr0

let withWpCleared (f: unit -> unit) =
    let old = pageWpOff ()
    f ()
    pageWpRestore old

// Add 4KB identity mappings to the current CR3. This is intentionally small:
// it is enough for PCI MMIO BAR experiments before a full VM system exists.
let pageTableEnsure (entryAddr: int) =
    let entry = ptrRead64 entryAddr
    if entry &&& 1 = 1 then
        entry &&& ~~~0xFFF
    else
        let page = pageAlloc ()
        if page = 0 then 0
        else
            memzero page pageSize
            ptrWrite64 entryAddr (page ||| 0x3)
            page

let pageMapIdentity4k (addr: int) =
    let phys = pageAlignDown addr
    let pml4 = cpuReadCr3 () &&& ~~~0xFFF
    let pml4i = (phys / pagePdptSpan) &&& 0x1FF
    let pdpti = (phys / pagePdSpan) &&& 0x1FF
    let pdi = (phys / pagePtSpan) &&& 0x1FF
    let pti = (phys / pageSize) &&& 0x1FF

    let pdpt = pageTableEnsure (pml4 + pml4i * 8)
    if pdpt = 0 then 0
    else
    let pdpte = ptrRead64 (pdpt + pdpti * 8)
    if pdpte &&& 0x80 <> 0 then 1
    else
    let pd = pageTableEnsure (pdpt + pdpti * 8)
    if pd = 0 then 0
    else
    let pde = ptrRead64 (pd + pdi * 8)
    if pde &&& 0x80 <> 0 then 1
    else
    let pt = pageTableEnsure (pd + pdi * 8)
    if pt = 0 then 0
    else
        // Present | writable | cache-disable. Identity VA == PA.
        ptrWrite64 (pt + pti * 8) (phys ||| 0x13)
        1

let pageMapIdentityRange (baseAddr: int) (bytes: int) =
    let start = pageAlignDown baseAddr
    let finish = pageAlignUp (baseAddr + bytes)
    let mutable p = start
    let mutable ok = 1
    let wp = pageWpOff ()
    while p < finish && ok = 1 do
        ok <- pageMapIdentity4k p
        p <- p + pageSize
    pageWpRestore wp
    if ok = 1 then
        cpuWriteCr3 (cpuReadCr3 ())
    ok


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
let logPersistBase = 0x0F000000      // 240 MiB
let logPersistPages = 9
let logPersistSlotSize = 16384
let logPersistMagic = (0x4C4F4752 <<< 32) ||| 0x494E4731   // "LOGRING1"
let mutable logPersistOn = 0
let mutable logPrevSlot = -1         // slot holding the previous boot's log
let mutable logPrevPos = 0
let mutable logBootCount = 0

let pageUefiTypeAt (addr: int) =
    let mapBase = ctxRead64 ctxMemoryMapBase
    let mapCount = ctxRead64 ctxMemoryMapCount
    let descSize = ctxRead64 ctxMemoryMapDescSize
    let mutable typ = -1
    let mutable di = 0
    if mapBase <> 0 && descSize <> 0 then
        while di < mapCount do
            let desc = mapBase + di * descSize
            let phys = ptrRead64 (desc + 8)
            let bytes = ptrRead64 (desc + 24) * 4096
            if addr >= phys && addr + 4096 <= phys + bytes then typ <- ptrRead32 desc
            di <- di + 1
    typ

let logPersistUsable () =
    let mutable ok = 1
    let mutable i = 0
    while i < logPersistPages do
        if pageUefiTypeAt (logPersistBase + i * 4096) <> 7 then ok <- 0
        i <- i + 1
    ok

let logSlotAddr (slot: int) = logPersistBase + 4096 + slot * logPersistSlotSize

// Move the live ring (bytes so far) into the new slot and keep writing there
let logPersistAdopt (slot: int) =
    let dst = logSlotAddr slot
    let oldBase = objAddr logRingStatic + 16
    let n = if logRingPos < logRingSize then logRingPos else logRingSize
    let mutable k = logRingPos - n
    while k < logRingPos do
        ptrWrite8 (dst + (k &&& (logPersistSlotSize - 1))) (ptrRead8 (oldBase + (k &&& (logRingSize - 1))))
        k <- k + 1
    ptrWrite64 (logPersistBase + 24 + slot * 8) logRingPos
    logRingBase <- dst
    logRingSize <- logPersistSlotSize
    logRingPosSlot <- logPersistBase + 24 + slot * 8

let logPersistInit () =
    if logPersistUsable () = 1 then
        let startIdx = (logPersistBase - 0x100000) / pageSize
        pageReserveIdxRange startIdx (startIdx + logPersistPages)
        pageResetHint ()
        let h = logPersistBase
        let valid = if ptrRead64 h = logPersistMagic then 1 else 0
        let cur = ptrRead64 (h + 16) &&& 1
        if valid = 1 then
            logPrevSlot <- cur
            logPrevPos <- ptrRead64 (h + 24 + cur * 8)
            logBootCount <- ptrRead64 (h + 8) + 1
        else
            logBootCount <- 1
        let slot = if valid = 1 then 1 - cur else 0
        ptrWrite64 (h + 8) logBootCount
        ptrWrite64 (h + 16) slot
        logPersistAdopt slot
        ptrWrite64 h logPersistMagic
        logPersistOn <- 1

// Start offset (absolute position) of the last `lines` lines ending at pos
let logTailStart (rb: int) (size: int) (pos: int) (lines: int) =
    let lowest = if pos > size then pos - size else 0
    let mutable k = pos - 1
    let mutable seen = 0
    while k > lowest && seen <= lines do
        if ptrRead8 (rb + (k &&& (size - 1))) = 10 then seen <- seen + 1
        k <- k - 1
    if seen > lines then k + 2 else lowest

// Print the previous boot's last lines (e.g. the panic that caused a reset)
let logPrintPrevious (lines: int) =
    if logPrevSlot >= 0 && logPrevPos > 0 then
        let rb = logSlotAddr logPrevSlot
        let start = logTailStart rb logPersistSlotSize logPrevPos lines
        putS "[LOG] ---- previous boot (#"
        putd (logBootCount - 1)
        putS "), last lines ----\n"
        let mutable k = start
        while k < logPrevPos do
            let c = ptrRead8 (rb + (k &&& (logPersistSlotSize - 1)))
            if c <> 13 then putc c
            k <- k + 1
        putS "[LOG] ---- end of previous boot ----\n"
