[<AutoOpen>]
module Page

// ============================================================================
// Page allocator — bitmap for 4KB pages above 1MB
// ============================================================================

// We use a managed array as our bitmap. Each byte tracks 8 pages.
// 1 = free, 0 = used. 8192 bytes = 65536 pages = 256MB max.
let maxPages = 65536
let bitmapBytes = 8192
let pageSize = 4096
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

// Initialize page allocator: mark all pages as free above 10MB (skip GC heap)
// GC heap uses 2MB-10MB (set up by UEFI stub in BootImage.fs).
// Skip first 2304 pages (10MB) for kernel/UEFI/GC heap, mark pages free up to 128MB.
let pageInit () =
    let startPage = 2304  // 10MB (above GC heap)
    let endPage = 32768   // 128MB
    let mutable i = startPage
    while i < endPage do
        bitmapSet i
        totalPages <- totalPages + 1
        freePages <- freePages + 1
        i <- i + 1
    nextFreeHint <- startPage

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

