// fsc bare-metal kernel
// Runs as a UEFI application on x86-64. All hardware access via compiler intrinsics.
// No C, no assembly — pure F# compiled to native code.

// ============================================================================
// Context offsets (must match RtContext.CtxOff)
// ============================================================================

[<Literal>]
let ctxAllocPtr = 0
[<Literal>]
let ctxAllocEnd = 8
[<Literal>]
let ctxYoungFromBase = 16
[<Literal>]
let ctxYoungToBase = 24
[<Literal>]
let ctxYoungSize = 32
[<Literal>]
let ctxGcTrampoline = 72
[<Literal>]
let ctxTypeDescTable = 80
[<Literal>]
let ctxTypeDescCount = 88
[<Literal>]
let ctxStackMapTable = 96
[<Literal>]
let ctxStackMapCount = 104
[<Literal>]
let ctxFuncTableBase = 112
[<Literal>]
let ctxFuncTableCount = 120
[<Literal>]
let ctxBuiltinTableBase = 144
[<Literal>]
let ctxBuiltinTableCount = 152
[<Literal>]
let ctxFuncGcInfoBase = 176
[<Literal>]
let ctxFuncGcInfoCount = 184
[<Literal>]
let ctxCodeBaseAddr = 192
[<Literal>]
let ctxCleanerTableBase = 200
[<Literal>]
let ctxCleanerTableCount = 208
[<Literal>]
let ctxCleanerTableCap = 216

// ============================================================================
// Utility
// ============================================================================

let memzero (addr: int) (bytes: int) =
    let mutable i = 0
    while i < bytes do
        ptrWrite64 (addr + i) 0
        i <- i + 8

// ============================================================================
// Spinlock primitives (defined early so pageAlloc can use them)
// ============================================================================

// Lock addresses are 0 until perCpuInit() sets them.
// spinLock/spinUnlock are no-ops when lockAddr = 0 (before SMP init).
let mutable pageAllocLock = 0
let mutable schedLock = 0

let spinLock (lockAddr: int) =
    if lockAddr <> 0 then
        let mutable old = 1
        while old <> 0 do
            old <- cpuXchg64 lockAddr 1
            if old <> 0 then cpuPause ()

let spinUnlock (lockAddr: int) =
    if lockAddr <> 0 then
        ptrWrite64 lockAddr 0
        cpuMfence ()

// ============================================================================
// UART serial driver (COM1 at 0x3F8)
// ============================================================================

let com1 = 0x3F8

let uartInit () =
    // Disable interrupts
    portOut8 (com1 + 1) 0x00
    // Enable DLAB (set baud rate divisor)
    portOut8 (com1 + 3) 0x80
    // Set divisor = 1 (115200 baud): low byte, high byte
    portOut8 com1 0x01
    portOut8 (com1 + 1) 0x00
    // 8 bits, no parity, one stop bit (8N1), disable DLAB
    portOut8 (com1 + 3) 0x03
    // Enable FIFO, clear, 14-byte threshold
    portOut8 (com1 + 2) 0xC7
    // Set RTS/DSR
    portOut8 (com1 + 4) 0x03

let serialWait () =
    let mutable ready = 0
    while ready = 0 do
        ready <- portIn8 (com1 + 5) &&& 0x20

let putc (c: int) =
    serialWait ()
    portOut8 com1 c

let puts (arr: int[]) =
    let mutable i = 0
    while i < Array.length arr do
        let c = arr.[i]
        if c = 10 then putc 13  // \n -> \r\n
        putc c
        i <- i + 1

let putS (str: string) =
    let s = objAddr str
    let hdr = ptrRead64 s
    let byteLen = (hdr >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < byteLen do
        let c = ptrRead8 (s + 16 + i)
        if c = 10 then putc 13
        putc c
        i <- i + 1

// Decimal output (non-allocating, uses stack buffer)
let putd (v: int) =
    if v < 0 then
        putc 45  // '-'
        let mutable n = 0 - v
        let buf = Array.zeroCreate 20
        let mutable len = 0
        while n > 0 do
            buf.[len] <- 48 + (n - (n / 10) * 10)
            n <- n / 10
            len <- len + 1
        if len = 0 then putc 48
        else
            let mutable j = len - 1
            while j >= 0 do
                putc buf.[j]
                j <- j - 1
    else if v = 0 then putc 48
    else
        let buf = Array.zeroCreate 20
        let mutable n = v
        let mutable len = 0
        while n > 0 do
            buf.[len] <- 48 + (n - (n / 10) * 10)
            n <- n / 10
            len <- len + 1
        let mutable j = len - 1
        while j >= 0 do
            putc buf.[j]
            j <- j - 1

// Hex output
let putx (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc 48  // '0'
    putc 120 // 'x'
    let mutable i = 60
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx32 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc 48
    putc 120
    let mutable i = 28
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx16 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    let mutable i = 12
    while i >= 0 do
        putc hex.[(v >>> i) &&& 0xF]
        i <- i - 4

let putx8 (v: int) =
    let hex = [| 48; 49; 50; 51; 52; 53; 54; 55; 56; 57; 97; 98; 99; 100; 101; 102 |]
    putc hex.[(v >>> 4) &&& 0xF]
    putc hex.[v &&& 0xF]

let nl () = putc 13; putc 10

// Helper to avoid the printfn-no-args bug
let ioWait () =
    portIn8 0x80 |> ignore

// ============================================================================
// PIC — 8259 Programmable Interrupt Controller
// ============================================================================

let picDisable () =
    // Remap first (so spurious IRQs don't hit exception vectors)
    portOut8 0x20 0x11; ioWait ()
    portOut8 0xA0 0x11; ioWait ()
    portOut8 0x21 32;   ioWait ()
    portOut8 0xA1 40;   ioWait ()
    portOut8 0x21 0x04; ioWait ()
    portOut8 0xA1 0x02; ioWait ()
    portOut8 0x21 0x01; ioWait ()
    portOut8 0xA1 0x01; ioWait ()
    // Mask ALL IRQs on both PICs
    portOut8 0x21 0xFF
    portOut8 0xA1 0xFF

// ============================================================================
// PCI configuration space access
// ============================================================================

let pciAddr (bus: int) (dev: int) (func: int) (offset: int) =
    (1 <<< 31) ||| (bus <<< 16) ||| (dev <<< 11) ||| (func <<< 8) ||| (offset &&& 0xFC)

let pciRead32 (bus: int) (dev: int) (func: int) (offset: int) =
    portOut32 0xCF8 (pciAddr bus dev func offset)
    portIn32 0xCFC

let pciWrite32 (bus: int) (dev: int) (func: int) (offset: int) (value: int) =
    portOut32 0xCF8 (pciAddr bus dev func offset)
    portOut32 0xCFC value

let pciRead8 (bus: int) (dev: int) (func: int) (offset: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 3) * 8
    (dword >>> shift) &&& 0xFF

let pciRead16 (bus: int) (dev: int) (func: int) (offset: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 2) * 8
    (dword >>> shift) &&& 0xFFFF

let pciWrite16 (bus: int) (dev: int) (func: int) (offset: int) (value: int) =
    let dword = pciRead32 bus dev func (offset &&& 0xFC)
    let shift = (offset &&& 2) * 8
    let mask = ~~~(0xFFFF <<< shift)
    let newDword = (dword &&& mask) ||| ((value &&& 0xFFFF) <<< shift)
    pciWrite32 bus dev func (offset &&& 0xFC) newDword

let pciEnableBusMaster (bus: int) (dev: int) (func: int) =
    let cmd = pciRead32 bus dev func 0x04
    pciWrite32 bus dev func 0x04 (cmd ||| (1 <<< 2))

// Walk PCI capability list, return config-space offset of capId, or 0 if not found
let pciFindCap (bus: int) (dev: int) (func: int) (capId: int) =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then 0
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable found = 0
        let mutable safety = 48
        while ptr <> 0 && found = 0 && safety > 0 do
            let id = pciRead8 bus dev func ptr
            if id = capId then found <- ptr
            else
                ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        found

// ============================================================================
// MSI-X support
// ============================================================================

let mutable msixLastTableBase = 0
let mutable msixLastTableSize = 0

// Enable MSI-X on a PCI device. Sets msixLastTableBase/Size.
// Leaves function mask SET — call msixUnmask after configuring entries.
let msixEnable (bus: int) (dev: int) (func: int) (capOff: int) =
    let msgCtrl = pciRead16 bus dev func (capOff + 2)
    msixLastTableSize <- (msgCtrl &&& 0x7FF) + 1
    let tableOffBir = pciRead32 bus dev func (capOff + 4)
    let bir = tableOffBir &&& 7
    let tableOff = tableOffBir &&& ~~~7
    let barOff = 0x10 + bir * 4
    let barVal = pciRead32 bus dev func barOff &&& ~~~0xF
    msixLastTableBase <- barVal + tableOff
    // Enable MSI-X (bit 15) + function mask (bit 14)
    pciWrite16 bus dev func (capOff + 2) (msgCtrl ||| 0xC000)

// MSI-X table entry layout (16 bytes)
[<Struct>]
type MsixEntry = {
    mutable msgAddrLo: int
    mutable msgAddrHi: int
    mutable msgData: int
    mutable vectorCtrl: int
}

// Configure one MSI-X table entry: target LAPIC, given vector, unmasked
let msixSetEntry (tableBase: int) (index: int) (vector: int) =
    let mutable e = structAt<MsixEntry> (tableBase + index * 16)
    e.msgAddrLo <- 0xFEE <<< 20  // 0xFEE00000
    e.msgAddrHi <- 0
    e.msgData <- vector
    e.vectorCtrl <- 0  // unmasked

// Clear function mask to start delivering interrupts
let msixUnmask (bus: int) (dev: int) (func: int) (capOff: int) =
    let msgCtrl = pciRead16 bus dev func (capOff + 2)
    pciWrite16 bus dev func (capOff + 2) ((msgCtrl ||| 0x8000) &&& ~~~0x4000)

// Scan PCI bus 0 and print all devices
let pciScan () =
    let mutable dev = 0
    while dev < 32 do
        let mutable func = 0
        let mutable skipRest = 0
        while func < 8 && skipRest = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid <> 0xFFFF then
                putS "  "
                putx16 vid; putc 58; putx16 did  // vid:did
                let classCode = pciRead32 0 dev func 0x08
                let baseClass = (classCode >>> 24) &&& 0xFF
                let subClass = (classCode >>> 16) &&& 0xFF
                putS " cl="
                putx8 baseClass; putc 46; putx8 subClass  // class.subclass
                putS " dev="
                putd dev; putc 46; putd func
                let bar0 = pciRead32 0 dev func 0x10 &&& ~~~3
                if bar0 <> 0 then
                    putS " bar0="
                    putx32 bar0
                nl ()
                // Check multi-function
                if func = 0 then
                    let hdr = pciRead32 0 dev 0 0x0C
                    if (hdr >>> 16) &&& 0x80 = 0 then skipRest <- 1
            else
                if func = 0 then skipRest <- 1
            func <- func + 1
        dev <- dev + 1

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

// ============================================================================
// Virtio-blk PCI discovery + initialization
// ============================================================================

// Virtio PCI vendor ID = 0x1AF4, block device ID = 0x1001
let mutable vblkBar0 = 0
let mutable vblkBus = 0
let mutable vblkDev = 0
let mutable vblkFunc = 0
let mutable vblkFound = 0

let virtioBlkFind () =
    let mutable dev = 0
    while dev < 32 && vblkFound = 0 do
        let mutable func = 0
        while func < 8 && vblkFound = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid = 0x1AF4 && did = 0x1001 then
                vblkBar0 <- pciRead32 0 dev func 0x10 &&& ~~~3
                vblkBus <- 0
                vblkDev <- dev
                vblkFunc <- func
                vblkFound <- 1
            func <- func + 1
        dev <- dev + 1

// Virtqueue layout for a single queue (queue 0, size 128)
// We allocate contiguous pages for descriptors + avail + used rings.
let mutable vqDescBase = 0     // descriptor table base address
let mutable vqAvailBase = 0    // available ring base
let mutable vqUsedBase = 0     // used ring base
let mutable vqSize = 0         // queue size
let mutable vqFreeHead = 0     // head of free descriptor list
let mutable vqAvailIdx = 0     // next available ring index
let mutable vqLastUsed = 0     // last processed used ring index

// Descriptor: 16 bytes each: addr(8) + len(4) + flags(2) + next(2)
// Available ring: flags(2) + idx(2) + ring[size](2 each) + used_event(2)
// Used ring: flags(2) + idx(2) + ring[size](elem=id(4)+len(4)) + avail_event(2)

let virtioBlkInitQueue () =
    let nb = vblkBar0
    // Select queue 0
    portOut16 (nb + 0x0E) 0
    vqSize <- portIn16 (nb + 0x0C) &&& 0xFFFF
    if vqSize = 0 then ()
    else
        // Allocate aligned memory for virtqueue
        // Desc table: 16 * size, Avail ring: 6 + 2*size, Used ring: 6 + 8*size
        let descBytes = 16 * vqSize
        let availBytes = 6 + 2 * vqSize
        let usedBytes = 6 + 8 * vqSize
        let totalBytes = descBytes + availBytes + usedBytes + 4096  // extra padding
        let pages = (totalBytes + 4095) / 4096
        let mem = pageAllocContiguous pages
        if mem <> 0 then
            // Zero the memory
            let mutable off = 0
            while off < pages * 4096 do
                ptrWrite64 (mem + off) 0
                off <- off + 8

            vqDescBase <- mem
            vqAvailBase <- mem + descBytes
            vqUsedBase <- vqAvailBase + availBytes
            // Align used ring to 4096
            vqUsedBase <- (vqUsedBase + 4095) &&& ~~~4095

            // Initialize free list: each descriptor's next points to i+1
            let mutable i = 0
            while i < vqSize - 1 do
                // next field at offset 14 in each 16-byte descriptor
                ptrWrite16 (vqDescBase + i * 16 + 14) (i + 1)
                i <- i + 1
            ptrWrite16 (vqDescBase + (vqSize - 1) * 16 + 14) 0xFFFF  // end of list
            vqFreeHead <- 0
            vqAvailIdx <- 0
            vqLastUsed <- 0

            // Tell device the queue address (page-aligned PFN)
            portOut32 (nb + 0x08) (mem / 4096)

// ============================================================================
// Virtio-blk I/O
// ============================================================================

// Virtio block request header: type(4) + reserved(4) + sector(8) = 16 bytes
// We need 3 descriptors chained: header → data → status

// Allocate a descriptor from free list
let vqAllocDesc () =
    if vqFreeHead = 0xFFFF then -1
    else
        let idx = vqFreeHead
        vqFreeHead <- ptrRead16 (vqDescBase + idx * 16 + 14) &&& 0xFFFF
        idx

// Free a descriptor back to free list
let vqFreeDesc (idx: int) =
    ptrWrite16 (vqDescBase + idx * 16 + 14) vqFreeHead
    vqFreeHead <- idx

// Submit a read request for one 512-byte sector
// Returns 1 on success, 0 on failure
let mutable blkReqBuf = 0   // 16 bytes for request header
let mutable blkStatusBuf = 0 // 1 byte for status

let virtioBlkRead (sector: int) (dataBuf: int) =
    if blkReqBuf = 0 then
        blkReqBuf <- pageAlloc ()
        blkStatusBuf <- blkReqBuf + 512  // reuse same page
    // Write request header: type=0 (read), reserved=0, sector
    ptrWrite32 blkReqBuf 0          // type = VIRTIO_BLK_T_IN (read)
    ptrWrite32 (blkReqBuf + 4) 0    // reserved
    ptrWrite64 (blkReqBuf + 8) sector  // sector number

    // Write status byte = 0xFF (will be overwritten by device)
    ptrWrite8 blkStatusBuf 0xFF

    // Allocate 3 descriptors
    let d0 = vqAllocDesc ()
    let d1 = vqAllocDesc ()
    let d2 = vqAllocDesc ()
    if d0 < 0 || d1 < 0 || d2 < 0 then 0
    else
        // Descriptor 0: request header (device-readable)
        ptrWrite64 (vqDescBase + d0 * 16) blkReqBuf      // addr
        ptrWrite32 (vqDescBase + d0 * 16 + 8) 16          // len
        ptrWrite16 (vqDescBase + d0 * 16 + 12) 1          // flags: NEXT
        ptrWrite16 (vqDescBase + d0 * 16 + 14) d1         // next

        // Descriptor 1: data buffer (device-writable)
        ptrWrite64 (vqDescBase + d1 * 16) dataBuf          // addr
        ptrWrite32 (vqDescBase + d1 * 16 + 8) 512          // len
        ptrWrite16 (vqDescBase + d1 * 16 + 12) 3           // flags: NEXT | WRITE
        ptrWrite16 (vqDescBase + d1 * 16 + 14) d2          // next

        // Descriptor 2: status byte (device-writable)
        ptrWrite64 (vqDescBase + d2 * 16) blkStatusBuf     // addr
        ptrWrite32 (vqDescBase + d2 * 16 + 8) 1            // len
        ptrWrite16 (vqDescBase + d2 * 16 + 12) 2           // flags: WRITE (no NEXT)
        ptrWrite16 (vqDescBase + d2 * 16 + 14) 0           // next (unused)

        // Add to available ring
        let availRingOff = 4 + (vqAvailIdx &&& (vqSize - 1)) * 2
        ptrWrite16 (vqAvailBase + availRingOff) d0
        cpuMfence ()
        vqAvailIdx <- vqAvailIdx + 1
        ptrWrite16 (vqAvailBase + 2) vqAvailIdx  // update avail idx
        cpuMfence ()

        // Notify device (queue 0)
        portOut16 (vblkBar0 + 0x10) 0

        // Poll for completion
        let mutable done_ = 0
        let mutable timeout = 1000000
        while done_ = 0 && timeout > 0 do
            cpuMfence ()
            let usedIdx = ptrRead16 (vqUsedBase + 2) &&& 0xFFFF
            if usedIdx <> vqLastUsed then
                done_ <- 1
            else
                timeout <- timeout - 1
                cpuPause ()

        if done_ = 1 then
            vqLastUsed <- vqLastUsed + 1
            // Free descriptors
            vqFreeDesc d2
            vqFreeDesc d1
            vqFreeDesc d0
            // Check status
            let status = ptrRead8 blkStatusBuf
            if status = 0 then 1 else 0
        else
            vqFreeDesc d2
            vqFreeDesc d1
            vqFreeDesc d0
            0


// ============================================================================
// Generalized virtqueue (multi-queue support)
// ============================================================================

// Per-queue context stored in raw memory, 64 bytes each:
// [+0]  descBase(i64) [+8]  availBase(i64) [+16] usedBase(i64)
// [+24] size(i64) [+32] freeHead(i64) [+40] availIdx(i64) [+48] lastUsed(i64)
let vqCtxStride = 64
let mutable vqCtxBase = 0

let vqCtxGet (qi: int) (field: int) = ptrRead64 (vqCtxBase + qi * vqCtxStride + field)
let vqCtxSet (qi: int) (field: int) (v: int) = ptrWrite64 (vqCtxBase + qi * vqCtxStride + field) v

let vqfDescBase = 0
let vqfAvailBase = 8
let vqfUsedBase = 16
let vqfSize = 24
let vqfFreeHead = 32
let vqfAvailIdx = 40
let vqfLastUsed = 48

// Initialize a virtqueue for a device. Returns queue size or 0.
let vqInitQueue (qi: int) (bar0: int) (queueIdx: int) =
    portOut16 (bar0 + 0x0E) queueIdx
    let size = portIn16 (bar0 + 0x0C) &&& 0xFFFF
    if size = 0 then 0
    else
        vqCtxSet qi vqfSize size
        let descBytes = 16 * size
        let availBytes = 6 + 2 * size
        let usedBytes = 6 + 8 * size
        let totalBytes = descBytes + availBytes + usedBytes + 4096
        let pages = (totalBytes + 4095) / 4096
        let mem = pageAllocContiguous pages
        if mem = 0 then 0
        else
            memzero mem (pages * 4096)
            vqCtxSet qi vqfDescBase mem
            vqCtxSet qi vqfAvailBase (mem + descBytes)
            let usedBase = ((mem + descBytes + availBytes) + 4095) &&& ~~~4095
            vqCtxSet qi vqfUsedBase usedBase
            // Init free list: each descriptor next points to i+1
            let mutable i = 0
            while i < size - 1 do
                ptrWrite16 (mem + i * 16 + 14) (i + 1)
                i <- i + 1
            ptrWrite16 (mem + (size - 1) * 16 + 14) 0xFFFF
            vqCtxSet qi vqfFreeHead 0
            vqCtxSet qi vqfAvailIdx 0
            vqCtxSet qi vqfLastUsed 0
            // Tell device the queue PFN
            portOut32 (bar0 + 0x08) (mem / 4096)
            size

let vqAllocDescQ (qi: int) =
    let freeHead = vqCtxGet qi vqfFreeHead
    if freeHead = 0xFFFF then -1
    else
        let descBase = vqCtxGet qi vqfDescBase
        let next = ptrRead16 (descBase + freeHead * 16 + 14) &&& 0xFFFF
        vqCtxSet qi vqfFreeHead next
        freeHead

let vqFreeDescQ (qi: int) (idx: int) =
    let descBase = vqCtxGet qi vqfDescBase
    let freeHead = vqCtxGet qi vqfFreeHead
    ptrWrite16 (descBase + idx * 16 + 14) freeHead
    vqCtxSet qi vqfFreeHead idx

let vqSetDesc (qi: int) (idx: int) (addr: int) (len: int) (flags: int) =
    let descBase = vqCtxGet qi vqfDescBase
    let d = descBase + idx * 16
    ptrWrite64 d addr
    ptrWrite32 (d + 8) len
    ptrWrite16 (d + 12) flags
    ptrWrite16 (d + 14) 0  // next (no chaining)

let vqSetDescChain (qi: int) (idx: int) (addr: int) (len: int) (flags: int) (next: int) =
    let descBase = vqCtxGet qi vqfDescBase
    let d = descBase + idx * 16
    ptrWrite64 d addr
    ptrWrite32 (d + 8) len
    ptrWrite16 (d + 12) (flags ||| 1)  // NEXT flag
    ptrWrite16 (d + 14) next

let vqPushAvail (qi: int) (descIdx: int) =
    let availBase = vqCtxGet qi vqfAvailBase
    let size = vqCtxGet qi vqfSize
    let idx = vqCtxGet qi vqfAvailIdx
    let ringOff = 4 + (idx &&& (size - 1)) * 2
    ptrWrite16 (availBase + ringOff) descIdx
    cpuMfence ()
    let newIdx = idx + 1
    vqCtxSet qi vqfAvailIdx newIdx
    ptrWrite16 (availBase + 2) newIdx
    cpuMfence ()

// Last polled used ring entry length (set by vqPollUsed)
let mutable vqLastUsedLen = 0

// Poll used ring. Returns descriptor index or -1. Sets vqLastUsedLen.
let vqPollUsed (qi: int) =
    let usedBase = vqCtxGet qi vqfUsedBase
    let lastUsed = vqCtxGet qi vqfLastUsed
    cpuMfence ()
    let usedIdx = ptrRead16 (usedBase + 2) &&& 0xFFFF
    if usedIdx = (lastUsed &&& 0xFFFF) then -1
    else
        let size = vqCtxGet qi vqfSize
        let ringOff = 4 + (lastUsed &&& (size - 1)) * 8
        let descIdx = ptrRead32 (usedBase + ringOff)
        vqLastUsedLen <- ptrRead32 (usedBase + ringOff + 4)
        vqCtxSet qi vqfLastUsed (lastUsed + 1)
        descIdx

// ============================================================================
// BGA (Bochs Graphics Adapter) framebuffer
// ============================================================================

let mutable bgaFbAddr = 0
let mutable bgaFbWidth = 0
let mutable bgaFbHeight = 0
let mutable bgaFound = 0

let bgaWriteReg (index: int) (value: int) =
    portOut16 0x01CE index
    portOut16 0x01CF value

let bgaSetMode (fb: int) (w: int) (h: int) =
    bgaWriteReg 0x04 0x00    // disable
    bgaWriteReg 0x01 w       // xres
    bgaWriteReg 0x02 h       // yres
    bgaWriteReg 0x03 32      // bpp
    bgaWriteReg 0x04 0x41    // enable + LFB + no clear
    bgaFbAddr <- fb
    bgaFbWidth <- w
    bgaFbHeight <- h

let bgaFind () =
    let mutable dev = 0
    while dev < 32 && bgaFound = 0 do
        let mutable func = 0
        while func < 8 && bgaFound = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid = 0x1234 && did = 0x1111 then
                let bar0raw = pciRead32 0 dev func 0x10
                bgaFbAddr <- bar0raw &&& ~~~0xF
                bgaFound <- 1
            func <- func + 1
        dev <- dev + 1

let bgaDrawTestBars () =
    if bgaFbAddr = 0 then ()
    else
    let w = bgaFbWidth
    let h = bgaFbHeight
    let barW = w / 8
    let colors = [| 0x00FF0000; 0x0000FF00; 0x000000FF; 0x00FFFF00;
                    0x0000FFFF; 0x00FF00FF; 0x00FFFFFF; 0x00808080 |]
    let mutable y = 0
    while y < h do
        let mutable x = 0
        while x < w do
            let barIdx = x / barW
            let ci = if barIdx < 8 then barIdx else 7
            ptrWrite32 (bgaFbAddr + (y * w + x) * 4) colors.[ci]
            x <- x + 1
        y <- y + 1

// ============================================================================
// Modern virtio PCI transport (for modern-only devices)
// ============================================================================

let virtioPciFindCfg (bus: int) (dev: int) (func: int) (cfgType: int) =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then 0
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable result = 0
        let mutable safety = 48
        while ptr <> 0 && result = 0 && safety > 0 do
            let capId = pciRead8 bus dev func ptr
            if capId = 0x09 then
                let ct = pciRead8 bus dev func (ptr + 3)
                if ct = cfgType then
                    let barIdx = pciRead8 bus dev func (ptr + 4)
                    let offset = pciRead32 bus dev func (ptr + 8)
                    let barReg = 0x10 + barIdx * 4
                    let barVal = pciRead32 bus dev func barReg
                    let barBase =
                        if barVal &&& 1 = 0 then
                            let typ = (barVal >>> 1) &&& 3
                            if typ = 2 then
                                let lo = barVal &&& ~~~0xF
                                let hi = pciRead32 bus dev func (barReg + 4)
                                lo ||| (hi <<< 32)
                            else
                                barVal &&& ~~~0xF
                        else
                            barVal &&& ~~~3
                    result <- barBase + offset
            ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        result

let virtioNotifyMul (bus: int) (dev: int) (func: int) =
    let status = pciRead16 bus dev func 0x06
    if status &&& 0x10 = 0 then 0
    else
        let mutable ptr = pciRead8 bus dev func 0x34 &&& 0xFC
        let mutable result = 0
        let mutable safety = 48
        while ptr <> 0 && result = 0 && safety > 0 do
            let capId = pciRead8 bus dev func ptr
            if capId = 0x09 then
                let ct = pciRead8 bus dev func (ptr + 3)
                if ct = 2 then
                    result <- pciRead32 bus dev func (ptr + 16)
            ptr <- pciRead8 bus dev func (ptr + 1) &&& 0xFC
            safety <- safety - 1
        result

// Virtio modern PCI common configuration structure
[<Struct>]
type VirtioCommonCfg = {
    mutable deviceFeatureSelect: int    // offset 0, 4 bytes
    mutable deviceFeature: int          // offset 4
    mutable driverFeatureSelect: int    // offset 8
    mutable driverFeature: int          // offset 12
    mutable msixConfig: int16           // offset 16
    mutable numQueues: int16            // offset 18
    mutable deviceStatus: byte          // offset 20
    mutable configGeneration: byte      // offset 21
    mutable queueSelect: int16          // offset 22
    mutable queueSize: int16            // offset 24
    mutable queueMsixVector: int16      // offset 26
    mutable queueEnable: int16          // offset 28
    mutable queueNotifyOff: int16       // offset 30
    mutable queueDescLo: int            // offset 32
    mutable queueDescHi: int            // offset 36
    mutable queueDriverLo: int          // offset 40
    mutable queueDriverHi: int          // offset 44
    mutable queueDeviceLo: int          // offset 48
    mutable queueDeviceHi: int          // offset 52
}

let virtioModernInit (commonBase: int) =
    let mutable cfg = structAt<VirtioCommonCfg> commonBase
    cfg.deviceStatus <- 0uy             // reset
    cfg.deviceStatus <- 1uy             // ACKNOWLEDGE
    cfg.deviceStatus <- 3uy             // DRIVER
    cfg.deviceFeatureSelect <- 0
    let _ = cfg.deviceFeature
    cfg.driverFeatureSelect <- 0
    cfg.driverFeature <- 0
    cfg.deviceStatus <- 11uy            // FEATURES_OK
    let st = cfg.deviceStatus
    if st &&& 8uy = 0uy then ()
    cfg.deviceStatus <- 15uy            // DRIVER_OK

let vqInitQueueModern (qi: int) (commonBase: int) (queueIdx: int) =
    let mutable cfg = structAt<VirtioCommonCfg> commonBase
    cfg.queueSelect <- int16 queueIdx
    let size = int cfg.queueSize &&& 0xFFFF
    if size = 0 then 0
    else
        vqCtxSet qi vqfSize size
        let descBytes = 16 * size
        let availBytes = 6 + 2 * size
        let usedBytes = 6 + 8 * size
        let totalBytes = descBytes + availBytes + usedBytes + 4096
        let pages = (totalBytes + 4095) / 4096
        let mem = pageAllocContiguous pages
        if mem = 0 then 0
        else
            memzero mem (pages * 4096)
            vqCtxSet qi vqfDescBase mem
            vqCtxSet qi vqfAvailBase (mem + descBytes)
            let usedBase = ((mem + descBytes + availBytes) + 4095) &&& ~~~4095
            vqCtxSet qi vqfUsedBase usedBase
            let mutable i = 0
            while i < size - 1 do
                ptrWrite16 (mem + i * 16 + 14) (i + 1)
                i <- i + 1
            ptrWrite16 (mem + (size - 1) * 16 + 14) 0xFFFF
            vqCtxSet qi vqfFreeHead 0
            vqCtxSet qi vqfAvailIdx 0
            vqCtxSet qi vqfLastUsed 0
            cfg.queueDescLo <- mem
            cfg.queueDescHi <- 0
            cfg.queueDriverLo <- mem + descBytes
            cfg.queueDriverHi <- 0
            cfg.queueDeviceLo <- usedBase
            cfg.queueDeviceHi <- 0
            cfg.queueEnable <- 1s
            size

let vqNotifyModern (commonBase: int) (notifyBase: int) (notifyMul: int) (queueIdx: int) =
    let mutable cfg = structAt<VirtioCommonCfg> commonBase
    cfg.queueSelect <- int16 queueIdx
    let notifyOff = int cfg.queueNotifyOff &&& 0xFFFF
    ptrWrite16 (notifyBase + notifyOff * notifyMul) queueIdx

// ============================================================================
// Virtio-GPU driver
// ============================================================================

let mutable vgpuCommon = 0
let mutable vgpuNotify = 0
let mutable vgpuNotifyMul = 0
let mutable vgpuQI = 4
let mutable vgpuCmdBuf = 0
let mutable vgpuFbAddr = 0
let mutable vgpuFbW = 0
let mutable vgpuFbH = 0
let mutable vgpuFound = 0
let mutable vgpuBus = 0
let mutable vgpuDev = 0
let mutable vgpuFunc = 0

let vgpuFind () =
    let mutable dev = 0
    while dev < 32 && vgpuFound = 0 do
        let mutable func = 0
        while func < 8 && vgpuFound = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid = 0x1AF4 && did = 0x1050 then
                vgpuBus <- 0
                vgpuDev <- dev
                vgpuFunc <- func
                vgpuFound <- 1
            func <- func + 1
        dev <- dev + 1

let vgpuWriteHdr (buf: int) (cmdType: int) =
    ptrWrite32 buf cmdType
    ptrWrite32 (buf + 4) 0
    ptrWrite64 (buf + 8) 0
    ptrWrite32 (buf + 16) 0
    ptrWrite32 (buf + 20) 0

let vgpuCmd (reqLen: int) (respLen: int) =
    let qi = vgpuQI
    let reqAddr = vgpuCmdBuf
    let respAddr = vgpuCmdBuf + 512
    let mutable zi = 0
    while zi < respLen do
        ptrWrite8 (respAddr + zi) 0
        zi <- zi + 1
    let d0 = vqAllocDescQ qi
    let d1 = vqAllocDescQ qi
    if d0 < 0 || d1 < 0 then 0
    else
        vqSetDescChain qi d0 reqAddr reqLen 0 d1
        vqSetDesc qi d1 respAddr respLen 2
        vqPushAvail qi d0
        vqNotifyModern vgpuCommon vgpuNotify vgpuNotifyMul 0
        let mutable done_ = 0
        let mutable timeout = 1000000
        while done_ = 0 && timeout > 0 do
            let ud = vqPollUsed qi
            if ud >= 0 then done_ <- 1
            else
                timeout <- timeout - 1
                cpuPause ()
        vqFreeDescQ qi d1
        vqFreeDescQ qi d0
        if done_ = 1 then ptrRead32 respAddr
        else 0

let vgpuInit () =
    if vgpuFound = 0 then ()
    else
    pciEnableBusMaster vgpuBus vgpuDev vgpuFunc
    vgpuCommon <- virtioPciFindCfg vgpuBus vgpuDev vgpuFunc 1
    vgpuNotify <- virtioPciFindCfg vgpuBus vgpuDev vgpuFunc 2
    vgpuNotifyMul <- virtioNotifyMul vgpuBus vgpuDev vgpuFunc
    if vgpuCommon = 0 || vgpuNotify = 0 then
        putS "[GPU] No caps\n"
    else

    putS "[GPU] common="
    putx32 vgpuCommon
    putS " notify="
    putx32 vgpuNotify
    putS " mul="
    putd vgpuNotifyMul
    nl ()

    virtioModernInit vgpuCommon
    let qSize = vqInitQueueModern vgpuQI vgpuCommon 0
    putS "[GPU] Q="
    putd qSize
    nl ()

    vgpuCmdBuf <- pageAlloc ()
    if vgpuCmdBuf = 0 then ()
    else
    memzero vgpuCmdBuf 4096

    // GET_DISPLAY_INFO
    vgpuWriteHdr vgpuCmdBuf 0x0100
    let r1 = vgpuCmd 24 408
    let resp = vgpuCmdBuf + 512
    let dispW = ptrRead32 (resp + 24 + 8)
    let dispH = ptrRead32 (resp + 24 + 12)
    let dispEn = ptrRead32 (resp + 24 + 16)
    if dispW = 0 || dispH = 0 then
        vgpuFbW <- 1024
        vgpuFbH <- 768
    else
        vgpuFbW <- dispW
        vgpuFbH <- dispH
    putS "[GPU] Disp "
    putd vgpuFbW; putc 120; putd vgpuFbH
    putS " en="
    putd dispEn; nl ()

    // RESOURCE_CREATE_2D
    let cmd2 = vgpuCmdBuf
    vgpuWriteHdr cmd2 0x0101
    ptrWrite32 (cmd2 + 24) 1       // resource_id
    ptrWrite32 (cmd2 + 28) 1       // format B8G8R8A8_UNORM
    ptrWrite32 (cmd2 + 32) vgpuFbW
    ptrWrite32 (cmd2 + 36) vgpuFbH
    let r2 = vgpuCmd 40 24
    putS "[GPU] Cr2D="
    putx32 r2; nl ()

    // Allocate framebuffer
    let fbBytes = vgpuFbW * vgpuFbH * 4
    let fbPages = (fbBytes + 4095) / 4096
    vgpuFbAddr <- pageAllocContiguous fbPages
    if vgpuFbAddr = 0 then ()
    else
    memzero vgpuFbAddr (fbPages * 4096)

    // RESOURCE_ATTACH_BACKING
    let cmd3 = vgpuCmdBuf
    vgpuWriteHdr cmd3 0x0106
    ptrWrite32 (cmd3 + 24) 1           // resource_id
    ptrWrite32 (cmd3 + 28) 1           // nr_entries
    ptrWrite64 (cmd3 + 32) vgpuFbAddr
    ptrWrite32 (cmd3 + 40) fbBytes
    ptrWrite32 (cmd3 + 44) 0
    let r3 = vgpuCmd 48 24
    putS "[GPU] Att="
    putx32 r3; nl ()

    // SET_SCANOUT
    let cmd4 = vgpuCmdBuf
    vgpuWriteHdr cmd4 0x0103
    ptrWrite32 (cmd4 + 24) 0           // rect.x
    ptrWrite32 (cmd4 + 28) 0           // rect.y
    ptrWrite32 (cmd4 + 32) vgpuFbW
    ptrWrite32 (cmd4 + 36) vgpuFbH
    ptrWrite32 (cmd4 + 40) 0           // scanout_id
    ptrWrite32 (cmd4 + 44) 1           // resource_id
    let r4 = vgpuCmd 48 24
    putS "[GPU] Scan="
    putx32 r4; nl ()

    // Draw test bars
    let w = vgpuFbW
    let h = vgpuFbH
    let barW = w / 8
    let colors = [| 0x00FF0000; 0x0000FF00; 0x000000FF; 0x00FFFF00;
                    0x0000FFFF; 0x00FF00FF; 0x00FFFFFF; 0x00808080 |]
    let mutable y = 0
    while y < h do
        let mutable x = 0
        while x < w do
            let barIdx = x / barW
            let ci = if barIdx < 8 then barIdx else 7
            ptrWrite32 (vgpuFbAddr + (y * w + x) * 4) colors.[ci]
            x <- x + 1
        y <- y + 1

    // TRANSFER_TO_HOST_2D
    let cmd6 = vgpuCmdBuf
    vgpuWriteHdr cmd6 0x0105
    ptrWrite32 (cmd6 + 24) 0
    ptrWrite32 (cmd6 + 28) 0
    ptrWrite32 (cmd6 + 32) vgpuFbW
    ptrWrite32 (cmd6 + 36) vgpuFbH
    ptrWrite64 (cmd6 + 40) 0           // offset
    ptrWrite32 (cmd6 + 48) 1           // resource_id
    ptrWrite32 (cmd6 + 52) 0
    let r6 = vgpuCmd 56 24
    putS "[GPU] Xfr="
    putx32 r6; nl ()

    // RESOURCE_FLUSH
    let cmd7 = vgpuCmdBuf
    vgpuWriteHdr cmd7 0x0104
    ptrWrite32 (cmd7 + 24) 0
    ptrWrite32 (cmd7 + 28) 0
    ptrWrite32 (cmd7 + 32) vgpuFbW
    ptrWrite32 (cmd7 + 36) vgpuFbH
    ptrWrite32 (cmd7 + 40) 1           // resource_id
    ptrWrite32 (cmd7 + 44) 0
    let r7 = vgpuCmd 48 24
    putS "[GPU] Fls="
    putx32 r7; nl ()

// ============================================================================
// Virtio-SCSI driver
// ============================================================================

let mutable vscsiBar0 = 0
let mutable vscsiBus = 0
let mutable vscsiDev = 0
let mutable vscsiFunc = 0
let mutable vscsiFound = 0
let mutable vscsiQI = 3       // virtqueue index for request queue (in vqCtx)

let virtioScsiFind () =
    let mutable dev = 0
    while dev < 32 && vscsiFound = 0 do
        let mutable func = 0
        while func < 8 && vscsiFound = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid = 0x1AF4 && did = 0x1004 then
                vscsiBar0 <- pciRead32 0 dev func 0x10 &&& ~~~3
                vscsiBus <- 0
                vscsiDev <- dev
                vscsiFunc <- func
                vscsiFound <- 1
            func <- func + 1
        dev <- dev + 1

// Request/response buffers (allocated once from pageAlloc)
let mutable vscsiReqBuf = 0   // 51-byte request header
let mutable vscsiRespBuf = 0  // 108-byte response header

let virtioScsiInit () =
    if vscsiFound = 0 then ()
    else
    let bar0 = vscsiBar0
    pciEnableBusMaster vscsiBus vscsiDev vscsiFunc

    // Reset → ACKNOWLEDGE → DRIVER
    portOut8 (bar0 + 0x12) 0
    portOut8 (bar0 + 0x12) 1
    portOut8 (bar0 + 0x12) 3

    // Feature negotiation: accept none
    let _ = portIn32 (bar0 + 0x00)
    portOut32 (bar0 + 0x04) 0

    // Init request queue (device queue 2 — skip controlq=0, eventq=1)
    let qSize = vqInitQueue vscsiQI bar0 2

    // DRIVER_OK
    portOut8 (bar0 + 0x12) 7

    // Allocate request/response buffers
    let buf = pageAlloc ()
    if buf <> 0 then
        memzero buf 4096
        vscsiReqBuf <- buf           // 0..50: request header (51 bytes)
        vscsiRespBuf <- buf + 256    // 256..363: response header (108 bytes)

    putS "[SCSI] Q="
    putd qSize
    nl ()

// Write the 51-byte virtio-scsi request header with a CDB
// lun: target 0, LUN 0. cdb is written by caller at vscsiReqBuf+19.
let vscsiSetupReqHdr () =
    let r = vscsiReqBuf
    // LUN: {0x01, 0x00, 0x40, 0x00, 0, 0, 0, 0}
    ptrWrite8 r 0x01
    ptrWrite8 (r + 1) 0x00
    ptrWrite8 (r + 2) 0x40
    ptrWrite8 (r + 3) 0x00
    ptrWrite32 (r + 4) 0    // lun[4..7] = 0
    ptrWrite64 (r + 8) 0    // tag = 0
    ptrWrite8 (r + 16) 0    // task_attr = SIMPLE
    ptrWrite8 (r + 17) 0    // prio
    ptrWrite8 (r + 18) 0    // crn
    // cdb[0..31] at r+19 — zeroed, caller fills in

// Submit a SCSI command with optional data-in buffer.
// Returns: 1 on success (response=OK, status=GOOD), 0 on failure.
let vscsiSubmit (dataAddr: int) (dataLen: int) =
    // Zero response buffer
    let mutable zi = 0
    while zi < 108 do
        ptrWrite8 (vscsiRespBuf + zi) 0
        zi <- zi + 1

    let qi = vscsiQI
    let bar0 = vscsiBar0
    if dataLen > 0 then
        // 3-descriptor chain: req(read) → resp(write) → data(write)
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        let d2 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 || d2 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1     // readable, NEXT
            vqSetDescChain qi d1 vscsiRespBuf 108 2 d2   // writable, NEXT
            vqSetDesc qi d2 dataAddr dataLen 2            // writable, no NEXT

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2  // notify queue 2

            // Poll for completion
            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d2
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)    // response code
                let status = ptrRead8 (vscsiRespBuf + 10)  // SCSI status
                if resp = 0 && status = 0 then 1 else 0
            else 0
    else
        // 2-descriptor chain: req(read) → resp(write)
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1   // readable, NEXT
            vqSetDesc qi d1 vscsiRespBuf 108 2          // writable

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2

            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)
                let status = ptrRead8 (vscsiRespBuf + 10)
                if resp = 0 && status = 0 then 1 else 0
            else 0

// Submit a SCSI command with data-out buffer (host → device).
// Descriptor order: req(readable,NEXT) → data(readable,NEXT) → resp(writable)
// Virtio requires all readable descriptors before writable ones.
let vscsiSubmitOut (dataAddr: int) (dataLen: int) =
    let mutable zi = 0
    while zi < 108 do
        ptrWrite8 (vscsiRespBuf + zi) 0
        zi <- zi + 1

    let qi = vscsiQI
    let bar0 = vscsiBar0
    if dataLen > 0 then
        // 3-descriptor chain: req(readable,NEXT→d1)  d1: data(readable,NEXT→d2)  d2: resp(writable)
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        let d2 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 || d2 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1     // readable, NEXT
            vqSetDescChain qi d1 dataAddr dataLen 0 d2    // readable, NEXT
            vqSetDesc qi d2 vscsiRespBuf 108 2            // writable, no NEXT

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2  // notify queue 2

            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d2
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)
                let status = ptrRead8 (vscsiRespBuf + 10)
                if resp = 0 && status = 0 then 1 else 0
            else 0
    else
        // No data — same as vscsiSubmit no-data path
        let d0 = vqAllocDescQ qi
        let d1 = vqAllocDescQ qi
        if d0 < 0 || d1 < 0 then 0
        else
            vqSetDescChain qi d0 vscsiReqBuf 51 0 d1
            vqSetDesc qi d1 vscsiRespBuf 108 2

            vqPushAvail qi d0
            portOut16 (bar0 + 0x10) 2

            let mutable done_ = 0
            let mutable timeout = 1000000
            while done_ = 0 && timeout > 0 do
                let ud = vqPollUsed qi
                if ud >= 0 then done_ <- 1
                else
                    timeout <- timeout - 1
                    cpuPause ()
            vqFreeDescQ qi d1
            vqFreeDescQ qi d0
            if done_ = 1 then
                let resp = ptrRead8 (vscsiRespBuf + 11)
                let status = ptrRead8 (vscsiRespBuf + 10)
                if resp = 0 && status = 0 then 1 else 0
            else 0

// TEST UNIT READY (opcode 0x00, 6-byte CDB)
let scsiTestUnitReady () =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    // Zero 32 bytes of CDB
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x00  // opcode
    vscsiSubmit 0 0

// READ CAPACITY(10) (opcode 0x25, 10-byte CDB, 8-byte data-in)
// Returns block count in *countOut, block size in *bsOut (via direct ptr writes)
let mutable scsiCapBlocks = 0
let mutable scsiCapBlockSz = 0

let scsiReadCapacity (dataBuf: int) =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x25  // opcode
    let rc = vscsiSubmit dataBuf 8
    if rc = 1 then
        // Parse big-endian response: last LBA (4 bytes) + block size (4 bytes)
        let lastLba = (ptrRead8 dataBuf <<< 24) ||| (ptrRead8 (dataBuf + 1) <<< 16) ||| (ptrRead8 (dataBuf + 2) <<< 8) ||| ptrRead8 (dataBuf + 3)
        let bs = (ptrRead8 (dataBuf + 4) <<< 24) ||| (ptrRead8 (dataBuf + 5) <<< 16) ||| (ptrRead8 (dataBuf + 6) <<< 8) ||| ptrRead8 (dataBuf + 7)
        scsiCapBlocks <- lastLba + 1
        scsiCapBlockSz <- bs
        1
    else 0

// READ(10) (opcode 0x28) — read one sector
let scsiRead (lba: int) (dataBuf: int) (blockSize: int) =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x28                          // opcode
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF) // LBA big-endian
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0                       // transfer length high = 0
    ptrWrite8 (cdb + 8) 1                       // transfer length low = 1 block
    vscsiSubmit dataBuf blockSize

// WRITE(10) (opcode 0x2A) — write one sector
let scsiWrite (lba: int) (dataBuf: int) (blockSize: int) =
    vscsiSetupReqHdr ()
    let cdb = vscsiReqBuf + 19
    let mutable i = 0
    while i < 32 do
        ptrWrite8 (cdb + i) 0
        i <- i + 1
    ptrWrite8 cdb 0x2A                          // opcode
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF) // LBA big-endian
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0                       // transfer length high = 0
    ptrWrite8 (cdb + 8) 1                       // transfer length low = 1 block
    vscsiSubmitOut dataBuf blockSize

// ============================================================================
// Ring buffer (physical memory, lock-free SPSC)
// ============================================================================

let ringCreate (cap: int) =
    let pages = ((16 + cap * 4) + 4095) / 4096
    let addr = pageAllocContiguous pages
    if addr <> 0 then
        ptrWrite32 addr 0
        ptrWrite32 (addr + 4) 0
        ptrWrite32 (addr + 8) cap
        ptrWrite32 (addr + 12) 0
        let mutable off = 0
        while off < cap * 4 do
            ptrWrite32 (addr + 16 + off) 0
            off <- off + 4
    addr

let ringTryWrite (rb: int) (value: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    let cap = ptrRead32 (rb + 8)
    let mask = cap - 1
    let nextHead = (head + 1) &&& mask
    if nextHead = tail then 0
    else
        ptrWrite32 (rb + 16 + head * 4) value
        ptrWrite32 rb nextHead
        1

let ringTryRead (rb: int) =
    let head = ptrRead32 rb
    let tail = ptrRead32 (rb + 4)
    if head = tail then -1
    else
        let cap = ptrRead32 (rb + 8)
        let mask = cap - 1
        let value = ptrRead32 (rb + 16 + tail * 4)
        ptrWrite32 (rb + 4) ((tail + 1) &&& mask)
        value

// ============================================================================
// Ref-counted message buffers (slab allocator)
// ============================================================================
// Layout: [refcount:i32][size:i32][payload...]
// Small messages (<= 256 bytes total) use arena + free lists.
// Large messages get dedicated page(s).

let mutable msgArenaBase = 0
let mutable msgArenaOff = 0
let mutable msgArenaEnd = 0
let mutable msgAllocLock = 0  // SMP lock for msgAlloc/msgRelease (0 = no-op before init)

// Free lists for small allocations, indexed by (totalSize / 8 - 1).
// 32 entries covers sizes 8..256 bytes in 8-byte steps.
let msgFreeLists : int[] = Array.zeroCreate 128

let msgAlign8 (n: int) = (n + 7) &&& ~~~7

let msgAlloc (payloadSize: int) : int =
    spinLock msgAllocLock
    let totalSize = msgAlign8 (8 + payloadSize)
    let result =
        if totalSize <= 1024 then
            let idx = totalSize / 8 - 1
            let head = msgFreeLists.[idx]
            if head <> 0 then
                msgFreeLists.[idx] <- ptrRead32 head
                ptrWrite32 head 1
                ptrWrite32 (head + 4) payloadSize
                head
            else
                if msgArenaOff + totalSize > msgArenaEnd then
                    let page = pageAlloc ()
                    if page = 0 then 0
                    else
                        msgArenaBase <- page
                        msgArenaOff <- page
                        msgArenaEnd <- page + 4096
                        let addr = msgArenaOff
                        msgArenaOff <- addr + totalSize
                        ptrWrite32 addr 1
                        ptrWrite32 (addr + 4) payloadSize
                        addr
                else
                    let addr = msgArenaOff
                    msgArenaOff <- addr + totalSize
                    ptrWrite32 addr 1
                    ptrWrite32 (addr + 4) payloadSize
                    addr
        else
            let pages = (totalSize + 4095) / 4096
            let addr = pageAllocContiguous pages
            if addr <> 0 then
                ptrWrite32 addr 1
                ptrWrite32 (addr + 4) payloadSize
            addr
    spinUnlock msgAllocLock
    result

let msgPayload (msg: int) = msg + 8
let msgSize (msg: int) = ptrRead32 (msg + 4)
let msgRefCount (msg: int) = ptrRead32 msg

let msgAddRef (msg: int) =
    spinLock msgAllocLock
    ptrWrite32 msg (ptrRead32 msg + 1)
    spinUnlock msgAllocLock

let msgRelease (msg: int) =
    spinLock msgAllocLock
    let rc = ptrRead32 msg - 1
    if rc <= 0 then
        let totalSize = msgAlign8 (8 + ptrRead32 (msg + 4))
        if totalSize <= 1024 then
            let idx = totalSize / 8 - 1
            ptrWrite32 msg msgFreeLists.[idx]
            msgFreeLists.[idx] <- msg
    else
        ptrWrite32 msg rc
    spinUnlock msgAllocLock

let msgWriteI32 (msg: int) (off: int) (v: int) =
    ptrWrite32 (msg + 8 + off) v

let msgReadI32 (msg: int) (off: int) =
    ptrRead32 (msg + 8 + off)

let msgWriteI64 (msg: int) (off: int) (v: int) =
    ptrWrite64 (msg + 8 + off) v

let msgReadI64 (msg: int) (off: int) =
    ptrRead64 (msg + 8 + off)

// ============================================================================
// CML event type (uses raw memory ring buffers)
// ============================================================================

type Event =
    | Recv of int              // receive from ring buffer (raw address)
    | Send of int * int        // send value to ring buffer (raw address, value)
    | Always of int            // always succeeds with value
    | Never                    // never succeeds
    | Choose of Event * Event  // try first, fallback to second
    | Wrap of Event * (int -> int)  // transform result with function
    | WaitFlag of int          // check+clear a flag word at addr; [addr+4]=waiter state addr

let NOT_READY = -1

let rec trySync (evt: Event) : int =
    match evt with
    | Always v -> v
    | Never -> NOT_READY
    | Recv rb ->
        ringTryRead rb
    | Send(rb, v) ->
        if ringTryWrite rb v = 1 then v
        else NOT_READY
    | Choose(a, b) ->
        let r = trySync a
        if r <> NOT_READY then r
        else trySync b
    | Wrap(inner, f) ->
        let r = trySync inner
        if r <> NOT_READY then f r
        else NOT_READY
    | WaitFlag addr ->
        let v = ptrRead32 addr
        if v <> 0 then
            ptrWrite32 addr 0
            v
        else NOT_READY

// ============================================================================
// LAPIC Timer
// ============================================================================

let lapicBase = (0xFEE <<< 20)  // 0xFEE00000 — avoid sign extension of int literal
let lapicEoi        = lapicBase + 0xB0
let lapicSpurious   = lapicBase + 0xF0
let lapicLvtTimer   = lapicBase + 0x320
let lapicInitCount  = lapicBase + 0x380
let lapicCurrCount  = lapicBase + 0x390
let lapicDivConfig  = lapicBase + 0x3E0

let lapicInit () =
    // Enable LAPIC: set bit 8 + spurious vector 0xFF
    ptrWrite32 lapicSpurious (0x100 ||| 0xFF)
    // Divide config: divide by 1 (0x0B)
    ptrWrite32 lapicDivConfig 0x0B
    // LVT Timer: vector 48, one-shot mode, unmasked
    ptrWrite32 lapicLvtTimer 48

let lapicOneShot (count: int) =
    if count > 0 then
        ptrWrite32 lapicInitCount count

// ============================================================================
// IDT — Minimal interrupt descriptor table
// ============================================================================

let mutable idtPage = 0
let mutable isrStubPage = 0

// Write a single IDT entry (16 bytes): interrupt gate, DPL=0, present, code seg 0x08
let mutable currentCS = 0x38  // default to UEFI's typical CS; updated at boot

let idtSetEntry (vector: int) (handler: int) =
    let entry = idtPage + vector * 16
    let offsetLo = handler &&& 0xFFFF
    let offsetMid = (handler >>> 16) &&& 0xFFFF
    let offsetHi = (handler >>> 32) &&& 0xFFFFFFFF
    ptrWrite16 entry offsetLo               // offset 15:0
    ptrWrite16 (entry + 2) currentCS        // code segment selector
    ptrWrite8 (entry + 4) 0                 // IST = 0
    ptrWrite8 (entry + 5) 0x8E             // type_attr: present, DPL=0, interrupt gate (0x8E)
    ptrWrite16 (entry + 6) offsetMid        // offset 31:16
    ptrWrite32 (entry + 8) offsetHi         // offset 63:32
    ptrWrite32 (entry + 12) 0              // reserved

let idtInit () =
    idtPage <- pageAllocContiguous 1   // 256 entries * 16 bytes = 4096
    isrStubPage <- pageAllocContiguous 1
    if idtPage = 0 || isrStubPage = 0 then ()
    else
        // Zero IDT
        let mutable i = 0
        while i < 4096 do
            ptrWrite64 (idtPage + i) 0
            i <- i + 8

        // Write LAPIC timer ISR stub at isrStubPage (vector 48)
        // LAPIC EOI = write 0 to 0xFEE000B0
        // Use movabs rcx, imm64 for 64-bit address
        let stub = isrStubPage
        let eoiAddr = lapicBase + 0xB0
        // Write the imm64 bytes for EOI address first
        let b0 = eoiAddr &&& 0xFF
        let b1 = (eoiAddr >>> 8) &&& 0xFF
        let b2 = (eoiAddr >>> 16) &&& 0xFF
        let b3 = (eoiAddr >>> 24) &&& 0xFF
        // Stub: push rax; push rcx; movabs rcx,eoiAddr; xor eax,eax; mov [rcx],eax; pop rcx; pop rax; iretq
        let bytes = [| 0x50; 0x51;                         // push rax; push rcx
                       0x48; 0xB9; b0; b1; b2; b3; 0; 0; 0; 0;  // movabs rcx, eoiAddr
                       0x31; 0xC0;                         // xor eax, eax
                       0x89; 0x01;                         // mov [rcx], eax
                       0x59; 0x58;                         // pop rcx; pop rax
                       0x48; 0xCF |]                       // iretq
        let mutable bi = 0
        while bi < Array.length bytes do
            ptrWrite8 (stub + bi) bytes.[bi]
            bi <- bi + 1

        // Set IDT entry for vector 48
        idtSetEntry 48 stub

        // Build IDTR: [limit:16][base:64] = 10 bytes, must be in memory
        let idtr = isrStubPage + 256  // use space in stub page (after stub code)
        ptrWrite16 idtr 4095          // limit = 256*16 - 1
        ptrWrite64 (idtr + 2) idtPage // base
        cpuLidt idtr

// ============================================================================
// TSC Calibration
// ============================================================================

// Calibration: store scaled ratio (x256) for precision
let mutable tscPerLapicX256 = 0

let mutable calibTscElapsed = 0
let mutable calibLapicElapsed = 0

let calibrateTsc () =
    // Use a large countdown to get a precise ratio
    // Start LAPIC counting from 10M ticks
    let initCount = 10000000
    ptrWrite32 lapicInitCount initCount
    let tsc0 = cpuRdtsc ()
    // Busy-wait until LAPIC counts down to ~0 (or close to it)
    let target = 1000  // stop near the end
    let mutable curr = ptrRead32 lapicCurrCount
    while curr > target do
        cpuPause ()
        curr <- ptrRead32 lapicCurrCount
    let tsc1 = cpuRdtsc ()
    let lapicFinal = ptrRead32 lapicCurrCount
    calibTscElapsed <- tsc1 - tsc0
    calibLapicElapsed <- initCount - lapicFinal
    if calibLapicElapsed > 0 then
        // Store ratio * 256 to avoid integer truncation
        tscPerLapicX256 <- (calibTscElapsed * 256) / calibLapicElapsed
    // Stop LAPIC timer
    ptrWrite32 lapicInitCount 0

let tscToLapic (tscDelta: int) =
    if tscPerLapicX256 > 0 then (tscDelta * 256) / tscPerLapicX256
    else 1000000

// ============================================================================
// SMP: Per-CPU state
// ============================================================================

let maxCpus = 4
let perCpuEntrySize = 64  // bytes per CPU entry
// Per-CPU layout:
//  +0:  currentPid (8)
//  +8:  idleSaveRSP (8)
//  +16: idleSaveRBP (8)
//  +24: idleSaveRBX (8)
//  +32: idleCtxPtr (8)
//  +40: hasLock (4) + padding (4)
//  +48: lastSched (8)
//  +56: (reserved 8)

let mutable perCpuTable = 0

let getLapicId () =
    (ptrRead32 (lapicBase + 0x20)) >>> 24

let getMyPid () = ptrRead64 (perCpuTable + getLapicId () * perCpuEntrySize)
let setMyPid (pid: int) = ptrWrite64 (perCpuTable + getLapicId () * perCpuEntrySize) pid

let perCpuInit () =
    perCpuTable <- pageAllocContiguous 1
    if perCpuTable <> 0 then
        memzero perCpuTable 4096
    // Allocate lock page (separate cache lines)
    let lockPage = pageAllocContiguous 1
    if lockPage <> 0 then
        memzero lockPage 4096
        schedLock <- lockPage
        pageAllocLock <- lockPage + 64
        msgAllocLock <- lockPage + 128

// ============================================================================
// Process table
// ============================================================================

[<Literal>]
let PROC_FREE = 0
[<Literal>]
let PROC_READY = 1
[<Literal>]
let PROC_RUNNING = 2
[<Literal>]
let PROC_SLEEPING = 3
[<Literal>]
let PROC_DEAD = 4
[<Literal>]
let PROC_YIELDING = 5

let maxProcs = 16
let procEntrySize = 64  // bytes per process descriptor

// Offsets within a process descriptor
[<Literal>]
let procSaveRSP = 0
[<Literal>]
let procSaveRBP = 8
[<Literal>]
let procSaveRBX = 16
[<Literal>]
let procCtxPtr = 24
[<Literal>]
let procState = 32
[<Literal>]
let procWakeDeadline = 40
[<Literal>]
let procStackBase = 48
[<Literal>]
let procHeapFromBase = 56

let mutable procTable = 0
let mutable currentPid = 0

let procDesc (pid: int) = procTable + pid * procEntrySize

let procTableInit () =
    let pages = ((maxProcs * procEntrySize) + 4095) / 4096
    procTable <- pageAllocContiguous pages
    if procTable <> 0 then
        // Zero all entries
        let mutable i = 0
        while i < maxProcs * procEntrySize do
            ptrWrite64 (procTable + i) 0
            i <- i + 8
        // PID 0 = kernel/scheduler, mark as running
        ptrWrite64 (procDesc 0 + procState) PROC_RUNNING
        // Store the kernel's context pointer (R14) so processes can switch back
        ptrWrite64 (procDesc 0 + procCtxPtr) (ctxSelfAddr ())

// ============================================================================
// Process spawn
// ============================================================================

// Global used to pass closure pointer to new process
let mutable newProcessClosure = 0

// Called when a spawned process's closure returns.
// Marks itself dead and switches back to the scheduler.
// BSP: acquires schedLock, transfers to scheduler.
// AP: no lock needed (DEAD not schedulable, so no race).
let processExit () =
    let myPid = getMyPid ()
    let d = procDesc myPid
    let cpuId = getLapicId ()
    if cpuId = 0 then
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_DEAD
        let schedD = procDesc 0
        let schedCtx = ptrRead64 (schedD + procCtxPtr)
        currentPid <- 0
        setMyPid 0
        // schedLock transfers to scheduler (it will inherit the held lock)
        processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx
    else
        // AP: set DEAD (not schedulable, no race), no lock needed
        ptrWrite64 (d + procState) PROC_DEAD
        let save = perCpuTable + cpuId * perCpuEntrySize + 8
        let ctx = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
        setMyPid 0
        processSwitch (d + procSaveRSP) save ctx
    ()

// Find a free process slot
let procFindFree () =
    let mutable i = 1  // skip PID 0 (scheduler)
    let mutable found = -1
    while i < maxProcs && found = -1 do
        if ptrRead64 (procDesc i + procState) = PROC_FREE then
            found <- i
        i <- i + 1
    found

let spawn (f: unit -> unit) : int =
    let pid = procFindFree ()
    if pid = -1 then -1
    else
        let d = procDesc pid

        // Allocate per-process heap: from-space (64 pages = 256KB)
        let heapPages = 64
        let fromBase = pageAllocContiguous heapPages
        let toBase = pageAllocContiguous heapPages
        if fromBase = 0 || toBase = 0 then -1
        else

        // Allocate context (1 page)
        let ctx = pageAllocContiguous 1
        if ctx = 0 then -1
        else

        memzero ctx 4096

        // Copy global tables from kernel context
        let heapSize = heapPages * 4096
        ptrWrite64 (ctx + ctxAllocPtr) fromBase
        ptrWrite64 (ctx + ctxAllocEnd) (fromBase + heapSize)
        ptrWrite64 (ctx + ctxYoungFromBase) fromBase
        ptrWrite64 (ctx + ctxYoungToBase) toBase
        ptrWrite64 (ctx + ctxYoungSize) heapSize

        // Copy function/type/stackmap tables from kernel context
        // Copy shared tables from kernel context
        let copyCtxField off = ptrWrite64 (ctx + off) (ctxRead64 off)
        copyCtxField ctxTypeDescTable
        copyCtxField ctxTypeDescCount
        copyCtxField ctxStackMapTable
        copyCtxField ctxStackMapCount
        copyCtxField ctxFuncTableBase
        copyCtxField ctxFuncTableCount
        copyCtxField ctxBuiltinTableBase
        copyCtxField ctxBuiltinTableCount
        copyCtxField ctxFuncGcInfoBase
        copyCtxField ctxFuncGcInfoCount
        copyCtxField ctxCodeBaseAddr
        copyCtxField ctxGcTrampoline

        // Allocate cleaner table for this process (1 page)
        let cleanerPage = pageAllocContiguous 1
        if cleanerPage <> 0 then
            memzero cleanerPage 4096
            ptrWrite64 (ctx + ctxCleanerTableBase) cleanerPage
            ptrWrite64 (ctx + ctxCleanerTableCount) 0
            ptrWrite64 (ctx + ctxCleanerTableCap) 256

        // Allocate stack (64 pages = 256KB — env tuple extraction inflates frames)
        let stackPages = 64
        let stackBase = pageAllocContiguous stackPages
        if stackBase = 0 then -1
        else

        let stackTop = stackBase + stackPages * 4096

        // Create wrapper closure that calls f then exits
        let wrapper () =
            f ()
            processExit ()
        let closureAddr = objAddr wrapper

        // Write trampoline at stack base:
        //   mov rdi, rbx       — closure ptr from RBX to first arg (RDI)
        //   mov r11, [rdi+8]   — load func ptr from closure[1]
        //   push rbp; mov rbp, rsp — set up frame
        //   call r11            — call the wrapper closure
        //   hlt; jmp -2         — should never reach here
        let tramp = stackBase
        let trampBytes = [| 0x48; 0x89; 0xDF;              // mov rdi, rbx
                            0x4C; 0x8B; 0x5F; 0x08;        // mov r11, [rdi+8]
                            0x55;                           // push rbp
                            0x48; 0x89; 0xE5;               // mov rbp, rsp
                            0x41; 0xFF; 0xD3;               // call r11
                            0xF4;                           // hlt
                            0xEB; 0xFD |]                   // jmp -2
        let mutable ti = 0
        while ti < Array.length trampBytes do
            ptrWrite8 (tramp + ti) trampBytes.[ti]
            ti <- ti + 1

        // Stack layout matches processSwitch push order:
        // [top] resume/trampoline addr, [+8] R15=0, [+16] R13=0
        let newSP = stackTop - 24
        ptrWrite64 newSP tramp            // resume address (trampoline)
        ptrWrite64 (newSP + 8) 0          // R15 (popped at resume label)
        ptrWrite64 (newSP + 16) 0         // R13 (popped at resume label)

        // Save area: RSP, RBP, RBX
        ptrWrite64 (d + procSaveRSP) newSP
        ptrWrite64 (d + procSaveRBP) 0           // RBP = 0 (end of chain)
        ptrWrite64 (d + procSaveRBX) closureAddr  // RBX = closure ptr
        ptrWrite64 (d + procCtxPtr) ctx
        ptrWrite64 (d + procState) PROC_READY
        ptrWrite64 (d + procWakeDeadline) 0
        ptrWrite64 (d + procStackBase) stackBase
        ptrWrite64 (d + procHeapFromBase) fromBase

        pid

// ============================================================================
// Timer priority queue (min-heap, raw memory)
// ============================================================================

let timerMaxEntries = 64
let mutable timerCount = 0
let mutable timerDeadlinesBase = 0  // array of int64 deadlines
let mutable timerPidsBase = 0       // parallel array of int64 pids

let timerInit () =
    timerDeadlinesBase <- pageAllocContiguous 1
    timerPidsBase <- pageAllocContiguous 1
    if timerDeadlinesBase <> 0 then
        let mutable i = 0
        while i < timerMaxEntries * 8 do
            ptrWrite64 (timerDeadlinesBase + i) 0
            ptrWrite64 (timerPidsBase + i) 0
            i <- i + 8

let timerParent (i: int) = (i - 1) / 2
let timerLeft (i: int) = 2 * i + 1
let timerRight (i: int) = 2 * i + 2

let timerSwap (i: int) (j: int) =
    let di = ptrRead64 (timerDeadlinesBase + i * 8)
    let dj = ptrRead64 (timerDeadlinesBase + j * 8)
    let pi = ptrRead64 (timerPidsBase + i * 8)
    let pj = ptrRead64 (timerPidsBase + j * 8)
    ptrWrite64 (timerDeadlinesBase + i * 8) dj
    ptrWrite64 (timerDeadlinesBase + j * 8) di
    ptrWrite64 (timerPidsBase + i * 8) pj
    ptrWrite64 (timerPidsBase + j * 8) pi

let rec timerSiftUp (i: int) =
    if i > 0 then
        let p = timerParent i
        let di = ptrRead64 (timerDeadlinesBase + i * 8)
        let dp = ptrRead64 (timerDeadlinesBase + p * 8)
        if di < dp then
            timerSwap i p
            timerSiftUp p

let rec timerSiftDown (i: int) =
    let l = timerLeft i
    let r = timerRight i
    let mutable smallest = i
    if l < timerCount then
        if ptrRead64 (timerDeadlinesBase + l * 8) < ptrRead64 (timerDeadlinesBase + smallest * 8) then
            smallest <- l
    if r < timerCount then
        if ptrRead64 (timerDeadlinesBase + r * 8) < ptrRead64 (timerDeadlinesBase + smallest * 8) then
            smallest <- r
    if smallest <> i then
        timerSwap i smallest
        timerSiftDown smallest

let timerInsert (deadline: int) (pid: int) =
    if timerCount < timerMaxEntries then
        let idx = timerCount
        ptrWrite64 (timerDeadlinesBase + idx * 8) deadline
        ptrWrite64 (timerPidsBase + idx * 8) pid
        timerCount <- timerCount + 1
        timerSiftUp idx

let timerPeekDeadline () =
    if timerCount > 0 then ptrRead64 timerDeadlinesBase
    else 0

let timerPop () =
    if timerCount > 0 then
        let pid = ptrRead64 timerPidsBase
        timerCount <- timerCount - 1
        if timerCount > 0 then
            ptrWrite64 timerDeadlinesBase (ptrRead64 (timerDeadlinesBase + timerCount * 8))
            ptrWrite64 timerPidsBase (ptrRead64 (timerPidsBase + timerCount * 8))
            timerSiftDown 0
        pid
    else -1

// ============================================================================
// Scheduler
// ============================================================================

// Per-CPU last-scheduled PID for round-robin fairness
// Stored at perCpuTable + cpuId * perCpuEntrySize + 40
let getLastSched () =
    ptrRead64 (perCpuTable + getLapicId () * perCpuEntrySize + 48)
let setLastSched (pid: int) =
    ptrWrite64 (perCpuTable + getLapicId () * perCpuEntrySize + 48) pid

let findNextReady () =
    // Round-robin starting from last scheduled + 1
    let last = getLastSched ()
    let mutable i = 1
    let mutable found = -1
    while i < maxProcs && found = -1 do
        let pid = ((last + i) - ((last + i) / maxProcs) * maxProcs)
        let pid2 = if pid < 0 then pid + maxProcs else pid
        if pid2 > 0 then  // skip PID 0 (scheduler)
            if ptrRead64 (procDesc pid2 + procState) = PROC_READY then
                found <- pid2
        i <- i + 1
    if found > 0 then setLastSched found
    found

let checkTimers () =
    let now = cpuRdtsc ()
    let mutable cont = 1
    while cont = 1 do
        let deadline = timerPeekDeadline ()
        if deadline > 0 && deadline <= now then
            let pid = timerPop ()
            if pid >= 0 && pid < maxProcs then
                let st = ptrRead64 (procDesc pid + procState)
                if st = PROC_SLEEPING then
                    ptrWrite64 (procDesc pid + procState) PROC_READY
                    ptrWrite64 (procDesc pid + procWakeDeadline) 0
        else
            cont <- 0

let yield_ () =
    let myPid = getMyPid ()
    let d = procDesc myPid
    let cpuId = getLapicId ()
    if cpuId = 0 then
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_READY
        let schedD = procDesc 0
        currentPid <- 0
        setMyPid 0
        let schedCtx = ptrRead64 (schedD + procCtxPtr)
        // schedLock transfers to BSP scheduler
        processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx
    else
        // AP: set YIELDING (not schedulable until AP scheduler converts to READY)
        // No lock needed — YIELDING prevents other CPUs from dispatching
        ptrWrite64 (d + procState) PROC_YIELDING
        let save = perCpuTable + cpuId * perCpuEntrySize + 8
        let ctx = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
        setMyPid 0
        processSwitch (d + procSaveRSP) save ctx

// ============================================================================
// Channel wakeup (ring buffer + process wake)
// ============================================================================

// Ring buffer offset +12 stores waitPid (-1 = none)
let ringSetWaiter (rb: int) (pid: int) =
    ptrWrite32 (rb + 12) pid

let ringClearWaiter (rb: int) =
    ptrWrite32 (rb + 12) 0

let ringTryWriteWake (rb: int) (value: int) =
    let result = ringTryWrite rb value
    if result = 1 then
        let waiter = ptrRead32 (rb + 12)
        if waiter > 0 then
            putS "[WAKE] pid="
            putd waiter
            nl ()
            ptrWrite32 (rb + 12) 0
            ptrWrite64 (procDesc waiter + procState) PROC_READY
    result

// ============================================================================
// Blocking sync
// ============================================================================

// Register waiters on ring buffers in an event tree
let rec registerWaiters (evt: Event) (pid: int) =
    match evt with
    | Recv rb -> ringSetWaiter rb pid
    | Send(rb, _) -> ringSetWaiter rb pid
    | Choose(a, b) -> registerWaiters a pid; registerWaiters b pid
    | Wrap(inner, _) -> registerWaiters inner pid
    | Always _ -> ()
    | Never -> ()
    | WaitFlag addr ->
        // Store process state address at addr+4 for ISR to wake us
        ptrWrite32 (addr + 4) (procDesc pid + procState)

let rec clearWaiters (evt: Event) =
    match evt with
    | Recv rb -> ringClearWaiter rb
    | Send(rb, _) -> ringClearWaiter rb
    | Choose(a, b) -> clearWaiters a; clearWaiters b
    | Wrap(inner, _) -> clearWaiters inner
    | Always _ -> ()
    | Never -> ()
    | WaitFlag addr -> ptrWrite32 (addr + 4) 0

// Blocking sync: tries event, if not ready, sleeps until woken
// Uses double-check pattern for ISR safety (WaitFlag)
// BSP: acquires schedLock, transfers to scheduler.
// AP: acquires schedLock for state/waiter setup, releases before processSwitch.
let sync (evt: Event) (timeoutTsc: int) : int =
    let r = trySync evt
    if r <> NOT_READY then r
    else
        spinLock schedLock
        let myPid = getMyPid ()
        let d = procDesc myPid
        ptrWrite64 (d + procState) PROC_SLEEPING
        registerWaiters evt myPid
        // Double-check: event may have become ready between trySync and registerWaiters
        let r2 = trySync evt
        if r2 <> NOT_READY then
            clearWaiters evt
            ptrWrite64 (d + procState) PROC_RUNNING
            spinUnlock schedLock
            r2
        else
            if timeoutTsc > 0 then
                ptrWrite64 (d + procWakeDeadline) (cpuRdtsc () + timeoutTsc)
            let cpuId = getLapicId ()
            if cpuId = 0 then
                // BSP: schedLock transfers to scheduler
                let schedD = procDesc 0
                currentPid <- 0
                setMyPid 0
                processSwitch (d + procSaveRSP) (schedD + procSaveRSP) (ptrRead64 (schedD + procCtxPtr))
            else
                // AP: hold schedLock through processSwitch to prevent
                // dispatch before registers are saved. Transfer lock to
                // AP idle loop via per-CPU hasLock flag at offset 40.
                ptrWrite32 (perCpuTable + cpuId * perCpuEntrySize + 40) 1
                let save = perCpuTable + cpuId * perCpuEntrySize + 8
                let ctxVal = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
                setMyPid 0
                processSwitch (d + procSaveRSP) save ctxVal
            // Woken up — lock is NOT held
            let myPidW = getMyPid ()
            putS "[SYNC-W] pid="; putd myPidW; nl ()
            clearWaiters evt
            trySync evt

// ============================================================================
// Virtio-net MSI-X ISR stubs
// ============================================================================

// Notification page: [+0] RX flag(i32) [+4] RX waiter state addr(i32)
//                    [+8] TX flag(i32) [+12] TX waiter state addr(i32)
let mutable notifyPage = 0

// Write MSI-X ISR stubs for vectors 49 (RX) and 50 (TX) into isrStubPage
let msixIsrSetup (rxFlagAddr: int) =
    if isrStubPage = 0 then ()
    else
    // --- RX ISR stub at isrStubPage + 64 (vector 49) ---
    // push rax; push rcx; mov ecx,flagAddr; mov [rcx],1;
    // mov eax,[rcx+4]; test eax,eax; jz +6; mov [rax],1;
    // mov ecx,eoiAddr; xor eax,eax; mov [rcx],eax; pop rcx; pop rax; iretq
    let stub49 = isrStubPage + 64
    let eoiAddr = (0xFEE <<< 20) + 0xB0
    let fa0 = rxFlagAddr &&& 0xFF
    let fa1 = (rxFlagAddr >>> 8) &&& 0xFF
    let fa2 = (rxFlagAddr >>> 16) &&& 0xFF
    let fa3 = (rxFlagAddr >>> 24) &&& 0xFF
    let ea0 = eoiAddr &&& 0xFF
    let ea1 = (eoiAddr >>> 8) &&& 0xFF
    let ea2 = (eoiAddr >>> 16) &&& 0xFF
    let ea3 = (eoiAddr >>> 24) &&& 0xFF
    let rxBytes = [| 0x50; 0x51;                              // push rax; push rcx
                     0xB9; fa0; fa1; fa2; fa3;                // mov ecx, flagAddr
                     0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;     // mov dword [rcx], 1
                     0x8B; 0x41; 0x04;                        // mov eax, [rcx+4]
                     0x85; 0xC0;                              // test eax, eax
                     0x74; 0x06;                              // jz +6
                     0xC7; 0x00; 0x01; 0x00; 0x00; 0x00;     // mov dword [rax], 1 (PROC_READY)
                     0xB9; ea0; ea1; ea2; ea3;                // mov ecx, eoiAddr
                     0x31; 0xC0;                              // xor eax, eax
                     0x89; 0x01;                              // mov [rcx], eax
                     0x59; 0x58;                              // pop rcx; pop rax
                     0x48; 0xCF |]                            // iretq
    let mutable i = 0
    while i < Array.length rxBytes do
        ptrWrite8 (stub49 + i) rxBytes.[i]
        i <- i + 1
    idtSetEntry 49 stub49

    // --- TX ISR stub at isrStubPage + 128 (vector 50) ---
    // Just LAPIC EOI — no notification flag needed for TX completion
    let stub50 = isrStubPage + 128
    let txBytes = [| 0x50; 0x51;                              // push rax; push rcx
                     0xB9; ea0; ea1; ea2; ea3;                // mov ecx, eoiAddr
                     0x31; 0xC0;                              // xor eax, eax
                     0x89; 0x01;                              // mov [rcx], eax
                     0x59; 0x58;                              // pop rcx; pop rax
                     0x48; 0xCF |]                            // iretq
    let mutable j = 0
    while j < Array.length txBytes do
        ptrWrite8 (stub50 + j) txBytes.[j]
        j <- j + 1
    idtSetEntry 50 stub50

// ============================================================================
// Virtio-net PCI discovery + initialization
// ============================================================================

let mutable vnetBar0 = 0
let mutable vnetBus = 0
let mutable vnetDev = 0
let mutable vnetFunc = 0
let mutable vnetFound = 0
let mutable vnetRxQI = 1    // generalized VQ index for RX
let mutable vnetTxQI = 2    // generalized VQ index for TX
let mutable vnetMsixCap = 0
let mutable vnetMsixTableBase = 0
let mutable vnetRxFlag = 0  // address of RX notification flag slot

let virtioNetFind () =
    let mutable dev = 0
    while dev < 32 && vnetFound = 0 do
        let mutable func = 0
        while func < 8 && vnetFound = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            let did = (id >>> 16) &&& 0xFFFF
            if vid = 0x1AF4 && did = 0x1000 then
                vnetBar0 <- pciRead32 0 dev func 0x10 &&& ~~~3
                vnetBus <- 0
                vnetDev <- dev
                vnetFunc <- func
                vnetFound <- 1
            func <- func + 1
        dev <- dev + 1

let virtioNetInit () =
    if vnetFound = 0 then ()
    else
    let bar0 = vnetBar0
    pciEnableBusMaster vnetBus vnetDev vnetFunc

    // Reset → ACKNOWLEDGE → DRIVER
    portOut8 (bar0 + 0x12) 0
    portOut8 (bar0 + 0x12) 1
    portOut8 (bar0 + 0x12) 3

    // Feature negotiation: accept VIRTIO_NET_F_MAC (bit 5)
    let features = portIn32 (bar0 + 0x00)
    portOut32 (bar0 + 0x04) (features &&& 0x20)

    // MSI-X setup
    let msixCap = pciFindCap vnetBus vnetDev vnetFunc 0x11
    if msixCap <> 0 then
        vnetMsixCap <- msixCap
        msixEnable vnetBus vnetDev vnetFunc msixCap
        vnetMsixTableBase <- msixLastTableBase
        // Configure entries: 0=RX (vector 49), 1=TX (vector 50)
        msixSetEntry vnetMsixTableBase 0 49
        msixSetEntry vnetMsixTableBase 1 50
        // Config vector = 0xFFFF (no MSI-X for config changes)
        portOut16 (bar0 + 0x14) 0xFFFF

    // Init RX queue (device queue 0)
    let rxSize = vqInitQueue vnetRxQI bar0 0
    if msixCap <> 0 then
        portOut16 (bar0 + 0x0E) 0  // select queue 0
        portOut16 (bar0 + 0x16) 0  // MSI-X entry 0

    // Init TX queue (device queue 1)
    let txSize = vqInitQueue vnetTxQI bar0 1
    if msixCap <> 0 then
        portOut16 (bar0 + 0x0E) 1  // select queue 1
        portOut16 (bar0 + 0x16) 1  // MSI-X entry 1

    // Unmask MSI-X
    if msixCap <> 0 then
        msixUnmask vnetBus vnetDev vnetFunc msixCap
        putS "[NET] MSI-X enabled\n"

    // DRIVER_OK
    portOut8 (bar0 + 0x12) 7

    // Read MAC from device config
    // With MSI-X config space is at bar0+0x18, without at bar0+0x14
    let cfgOff = if msixCap <> 0 then 0x18 else 0x14
    putS "[NET] MAC="
    let mutable mi = 0
    while mi < 6 do
        let b = portIn8 (bar0 + cfgOff + mi)
        putx8 b
        if mi < 5 then putc 58  // ':'
        mi <- mi + 1
    nl ()

    putS "[NET] RXq="
    putd rxSize
    putS " TXq="
    putd txSize
    nl ()

// ============================================================================
// Virtio-net NIC driver process
// ============================================================================

let mutable rxDescMap = 0  // descIdx -> msg address mapping

let nicDriverProc (rxRing: int) (txReqRing: int) =
    rxDescMap <- pageAlloc ()
    if rxDescMap = 0 then ()
    else
    memzero rxDescMap 4096

    // Pre-populate RX queue with message buffers
    let mutable posted = 0
    let mutable i = 0
    while i < 16 do
        let msg = msgAlloc 1600
        if msg <> 0 then
            let di = vqAllocDescQ vnetRxQI
            if di >= 0 then
                vqSetDesc vnetRxQI di (msgPayload msg) 1600 2  // flags=WRITE
                vqPushAvail vnetRxQI di
                ptrWrite64 (rxDescMap + di * 8) msg
                posted <- posted + 1
        i <- i + 1

    // Notify device (RX queue = 0)
    portOut16 (vnetBar0 + 0x10) 0

    putS "[NET] RX posted "
    putd posted
    putS " bufs\n"

    // Main event loop
    let mutable nicRunning = 1
    while nicRunning = 1 do
        // Drain RX used ring
        let mutable ud = vqPollUsed vnetRxQI
        while ud >= 0 do
            let msg = ptrRead64 (rxDescMap + ud * 8)
            if msg <> 0 then
                // Store actual received length at payload[0..3]
                let rxLen = vqLastUsedLen
                ptrWrite32 (msg + 8) rxLen
                let _ = ringTryWriteWake rxRing msg
                ()
            vqFreeDescQ vnetRxQI ud
            // Post replacement buffer
            let newMsg = msgAlloc 1600
            if newMsg <> 0 then
                let di = vqAllocDescQ vnetRxQI
                if di >= 0 then
                    vqSetDesc vnetRxQI di (msgPayload newMsg) 1600 2
                    vqPushAvail vnetRxQI di
                    ptrWrite64 (rxDescMap + di * 8) newMsg
                    portOut16 (vnetBar0 + 0x10) 0
            ud <- vqPollUsed vnetRxQI

        // Process all pending TX requests
        let mutable txMsg = ringTryRead txReqRing
        while txMsg > 0 do
            // Msg layout: [pktLen:i32 at +0][virtio_net_hdr + frame at +4]
            let pktLen = msgReadI32 txMsg 0
            putS "[NIC] TX l="
            putd pktLen
            let di = vqAllocDescQ vnetTxQI
            if di >= 0 then
                vqSetDesc vnetTxQI di (msgPayload txMsg + 4) pktLen 0
                vqPushAvail vnetTxQI di
                portOut16 (vnetBar0 + 0x10) 1  // notify TX queue
                // Poll TX completion
                let mutable txDone = 0
                let mutable txTimeout = 100000
                while txDone = 0 && txTimeout > 0 do
                    let ud2 = vqPollUsed vnetTxQI
                    if ud2 >= 0 then
                        vqFreeDescQ vnetTxQI ud2
                        txDone <- 1
                    else
                        txTimeout <- txTimeout - 1
                        cpuPause ()
                if txDone = 1 then
                    putS " ok\n"
                else
                    putS " timeout\n"
            else
                putS " nodesc\n"
            msgRelease txMsg
            txMsg <- ringTryRead txReqRing

        // Block: register TX ring waiter manually + sync on WaitFlag for RX
        let pollTimeout = (5000000 / 256) * tscPerLapicX256
        ringSetWaiter txReqRing (getMyPid ())
        if vnetRxFlag <> 0 then
            let _ = sync (WaitFlag vnetRxFlag) pollTimeout
            ()
        else
            yield_ ()
        ringClearWaiter txReqRing

// ============================================================================
// Virtio-net test process (packet logger + ARP responder)
// ============================================================================

// Build and send an ICMP echo request to the given IP via the given gateway MAC
// gwMacAddr = pointer to 6-byte gateway MAC, dstIp = 4 bytes packed big-endian
let sendPing (txReqRing: int) (gwMacBase: int) =
    let ping = msgAlloc (4 + 10 + 14 + 20 + 8)
    if ping <> 0 then
        let pp = msgPayload ping
        let totalFrame = 14 + 20 + 8
        msgWriteI32 ping 0 (10 + totalFrame)
        // Zero virtio-net header
        let mutable pvi = 0
        while pvi < 10 do
            ptrWrite8 (pp + 4 + pvi) 0
            pvi <- pvi + 1
        let pe = pp + 4 + 10
        // Dst MAC = gateway MAC
        let mutable pmi = 0
        while pmi < 6 do
            ptrWrite8 (pe + pmi) (ptrRead8 (gwMacBase + pmi))
            pmi <- pmi + 1
        // Src MAC = our MAC
        let bar0 = vnetBar0
        let cfgOff = if vnetMsixCap <> 0 then 0x18 else 0x14
        let mutable smi = 0
        while smi < 6 do
            ptrWrite8 (pe + 6 + smi) (portIn8 (bar0 + cfgOff + smi))
            smi <- smi + 1
        // Ethertype = 0x0800 (IPv4)
        ptrWrite8 (pe + 12) 0x08; ptrWrite8 (pe + 13) 0x00
        // IPv4 header (20 bytes)
        let ip = pe + 14
        ptrWrite8 ip 0x45
        ptrWrite8 (ip + 1) 0
        ptrWrite8 (ip + 2) 0; ptrWrite8 (ip + 3) 28
        ptrWrite8 (ip + 4) 0; ptrWrite8 (ip + 5) 1
        ptrWrite8 (ip + 6) 0; ptrWrite8 (ip + 7) 0
        ptrWrite8 (ip + 8) 64
        ptrWrite8 (ip + 9) 1
        ptrWrite8 (ip + 10) 0; ptrWrite8 (ip + 11) 0
        // Src IP = 10.0.2.15
        ptrWrite8 (ip + 12) 10; ptrWrite8 (ip + 13) 0
        ptrWrite8 (ip + 14) 2; ptrWrite8 (ip + 15) 15
        // Dst IP = 10.0.2.2
        ptrWrite8 (ip + 16) 10; ptrWrite8 (ip + 17) 0
        ptrWrite8 (ip + 18) 2; ptrWrite8 (ip + 19) 2
        // IP checksum
        let mutable ipCk = 0
        let mutable ci = 0
        while ci < 20 do
            ipCk <- ipCk + ((ptrRead8 (ip + ci) <<< 8) ||| ptrRead8 (ip + ci + 1))
            ci <- ci + 2
        ipCk <- (ipCk &&& 0xFFFF) + (ipCk >>> 16)
        ipCk <- (ipCk &&& 0xFFFF) + (ipCk >>> 16)
        ipCk <- (~~~ipCk) &&& 0xFFFF
        ptrWrite8 (ip + 10) ((ipCk >>> 8) &&& 0xFF)
        ptrWrite8 (ip + 11) (ipCk &&& 0xFF)
        // ICMP echo request
        let icmp = ip + 20
        ptrWrite8 icmp 8
        ptrWrite8 (icmp + 1) 0
        ptrWrite8 (icmp + 2) 0; ptrWrite8 (icmp + 3) 0
        ptrWrite8 (icmp + 4) 0; ptrWrite8 (icmp + 5) 1
        ptrWrite8 (icmp + 6) 0; ptrWrite8 (icmp + 7) 1
        // ICMP checksum
        let mutable icmpCk = 0
        let mutable ici = 0
        while ici < 8 do
            icmpCk <- icmpCk + ((ptrRead8 (icmp + ici) <<< 8) ||| ptrRead8 (icmp + ici + 1))
            ici <- ici + 2
        icmpCk <- (icmpCk &&& 0xFFFF) + (icmpCk >>> 16)
        icmpCk <- (~~~icmpCk) &&& 0xFFFF
        ptrWrite8 (icmp + 2) ((icmpCk >>> 8) &&& 0xFF)
        ptrWrite8 (icmp + 3) (icmpCk &&& 0xFF)
        let _ = ringTryWriteWake txReqRing ping
        putS "[NET] PING\n"

let netTestProc (rxRing: int) (txReqRing: int) =
    putS "[NET] Test ready\n"

    // Send ARP request for gateway (10.0.2.2) to trigger SLIRP response
    let probe = msgAlloc (4 + 10 + 42)  // len prefix + virtio hdr + ARP frame
    if probe <> 0 then
        let rp = msgPayload probe
        msgWriteI32 probe 0 52  // pktLen = 10 (virtio hdr) + 42 (ARP frame)
        // Zero virtio-net header (10 bytes)
        let mutable vi = 0
        while vi < 10 do
            ptrWrite8 (rp + 4 + vi) 0
            vi <- vi + 1
        let eth = rp + 4 + 10
        // Dst MAC = broadcast FF:FF:FF:FF:FF:FF
        let mutable di = 0
        while di < 6 do
            ptrWrite8 (eth + di) 0xFF
            di <- di + 1
        // Src MAC = our MAC (read from device config)
        let bar0 = vnetBar0
        let cfgOff = if vnetMsixCap <> 0 then 0x18 else 0x14
        let mutable si = 0
        while si < 6 do
            ptrWrite8 (eth + 6 + si) (portIn8 (bar0 + cfgOff + si))
            si <- si + 1
        // Ethertype = 0x0806 (ARP)
        ptrWrite8 (eth + 12) 0x08; ptrWrite8 (eth + 13) 0x06
        // ARP: HTYPE=1 PTYPE=0x0800 HLEN=6 PLEN=4 OPER=1 (request)
        ptrWrite8 (eth + 14) 0x00; ptrWrite8 (eth + 15) 0x01
        ptrWrite8 (eth + 16) 0x08; ptrWrite8 (eth + 17) 0x00
        ptrWrite8 (eth + 18) 6; ptrWrite8 (eth + 19) 4
        ptrWrite8 (eth + 20) 0x00; ptrWrite8 (eth + 21) 0x01
        // Sender HA = our MAC
        let mutable smi = 0
        while smi < 6 do
            ptrWrite8 (eth + 22 + smi) (portIn8 (bar0 + cfgOff + smi))
            smi <- smi + 1
        // Sender PA = 10.0.2.15
        ptrWrite8 (eth + 28) 10; ptrWrite8 (eth + 29) 0
        ptrWrite8 (eth + 30) 2; ptrWrite8 (eth + 31) 15
        // Target HA = zeros
        let mutable ti = 0
        while ti < 6 do
            ptrWrite8 (eth + 32 + ti) 0
            ti <- ti + 1
        // Target PA = 10.0.2.2 (SLIRP gateway)
        ptrWrite8 (eth + 38) 10; ptrWrite8 (eth + 39) 0
        ptrWrite8 (eth + 40) 2; ptrWrite8 (eth + 41) 2
        let _ = ringTryWriteWake txReqRing probe
        putS "[NET] ARP probe\n"

    // Main event loop
    let mutable pktCount = 0
    let mutable testRunning = 1
    while testRunning = 1 do
        let pktMsg = sync (Recv rxRing) 0
        if pktMsg > 0 then
            let payload = msgPayload pktMsg
            let pktLen = ptrRead32 (pktMsg + 8)  // actual received length at payload[0..3]
            // Skip 10-byte virtio-net header to get ethernet frame
            let eth = payload + 10
            let ethertype = (ptrRead8 (eth + 12) <<< 8) ||| ptrRead8 (eth + 13)

            putS "[NET] RX#"
            putd pktCount
            putS " l="
            putd pktLen
            putS " et="
            putx16 ethertype
            nl ()

            // ARP (ethertype 0x0806)
            if ethertype = 0x0806 then
                let arpOp = (ptrRead8 (eth + 20) <<< 8) ||| ptrRead8 (eth + 21)
                if arpOp = 2 then  // ARP reply — log gateway MAC and send ping
                    putS "[NET] ARP gw\n"
                    // Gateway MAC is at eth+22 (sender hardware address in ARP reply)
                    sendPing txReqRing (eth + 22)
                else if arpOp = 1 then  // ARP request
                    // Build ARP reply
                    let reply = msgAlloc (4 + 10 + 42)  // len prefix + virtio hdr + ARP frame
                    if reply <> 0 then
                        let rp = msgPayload reply
                        // Packet length = 10 (virtio hdr) + 42 (eth+arp)
                        msgWriteI32 reply 0 52
                        // Zero virtio-net header (10 bytes)
                        let mutable vi = 0
                        while vi < 10 do
                            ptrWrite8 (rp + 4 + vi) 0
                            vi <- vi + 1
                        let reth = rp + 4 + 10  // reply ethernet start
                        // Dst MAC = sender's MAC (from ARP request at eth+22..27)
                        let mutable bi = 0
                        while bi < 6 do
                            ptrWrite8 (reth + bi) (ptrRead8 (eth + 22 + bi))       // dst
                            ptrWrite8 (reth + 6 + bi) (ptrRead8 (eth + 22 + bi))   // src = same for now
                            bi <- bi + 1
                        // Read our MAC from device config
                        let bar0 = vnetBar0
                        let cfgOff = if vnetMsixCap <> 0 then 0x18 else 0x14
                        let mutable mi = 0
                        while mi < 6 do
                            ptrWrite8 (reth + 6 + mi) (portIn8 (bar0 + cfgOff + mi))
                            mi <- mi + 1
                        // Ethertype = 0x0806
                        ptrWrite8 (reth + 12) 0x08
                        ptrWrite8 (reth + 13) 0x06
                        // ARP: HTYPE=1 PTYPE=0x0800 HLEN=6 PLEN=4
                        ptrWrite8 (reth + 14) 0x00; ptrWrite8 (reth + 15) 0x01
                        ptrWrite8 (reth + 16) 0x08; ptrWrite8 (reth + 17) 0x00
                        ptrWrite8 (reth + 18) 6; ptrWrite8 (reth + 19) 4
                        // Oper = 2 (reply)
                        ptrWrite8 (reth + 20) 0x00; ptrWrite8 (reth + 21) 0x02
                        // Sender HA = our MAC
                        let mutable si = 0
                        while si < 6 do
                            ptrWrite8 (reth + 22 + si) (portIn8 (bar0 + cfgOff + si))
                            si <- si + 1
                        // Sender PA = target PA from request (eth+38..41)
                        let mutable pi = 0
                        while pi < 4 do
                            ptrWrite8 (reth + 28 + pi) (ptrRead8 (eth + 38 + pi))
                            pi <- pi + 1
                        // Target HA = sender HA from request
                        let mutable ti = 0
                        while ti < 6 do
                            ptrWrite8 (reth + 32 + ti) (ptrRead8 (eth + 22 + ti))
                            ti <- ti + 1
                        // Target PA = sender PA from request (eth+28..31)
                        let mutable qi = 0
                        while qi < 4 do
                            ptrWrite8 (reth + 38 + qi) (ptrRead8 (eth + 28 + qi))
                            qi <- qi + 1
                        // Send ARP reply
                        let _ = ringTryWriteWake txReqRing reply
                        putS "[NET] ARP reply\n"

            // IPv4 ICMP (ethertype 0x0800, protocol 1)
            else if ethertype = 0x0800 then
                let ipProto = ptrRead8 (eth + 23)
                if ipProto = 1 then
                    let icmpType = ptrRead8 (eth + 34)
                    if icmpType = 8 then  // Echo request
                        // IP total length
                        let ipTotalLen = (ptrRead8 (eth + 16) <<< 8) ||| ptrRead8 (eth + 17)
                        let frameLen = 14 + ipTotalLen  // eth header + IP packet
                        let reply = msgAlloc (4 + 10 + frameLen)
                        if reply <> 0 then
                            let rp = msgPayload reply
                            msgWriteI32 reply 0 (10 + frameLen)
                            // Zero virtio-net header
                            let mutable vi = 0
                            while vi < 10 do
                                ptrWrite8 (rp + 4 + vi) 0
                                vi <- vi + 1
                            let reth = rp + 4 + 10
                            // Copy original frame
                            let mutable ci = 0
                            while ci < frameLen do
                                ptrWrite8 (reth + ci) (ptrRead8 (eth + ci))
                                ci <- ci + 1
                            // Swap MAC addresses
                            let mutable mi = 0
                            while mi < 6 do
                                let tmp = ptrRead8 (reth + mi)
                                ptrWrite8 (reth + mi) (ptrRead8 (reth + 6 + mi))
                                ptrWrite8 (reth + 6 + mi) tmp
                                mi <- mi + 1
                            // Swap IP addresses (at eth+26..29 and eth+30..33)
                            let mutable ii = 0
                            while ii < 4 do
                                let tmp = ptrRead8 (reth + 26 + ii)
                                ptrWrite8 (reth + 26 + ii) (ptrRead8 (reth + 30 + ii))
                                ptrWrite8 (reth + 30 + ii) tmp
                                ii <- ii + 1
                            // ICMP: type=0 (echo reply), code=0
                            ptrWrite8 (reth + 34) 0
                            ptrWrite8 (reth + 35) 0
                            // Fix ICMP checksum: old type was 8, new is 0
                            // Checksum adjustment: add 0x0800 to existing checksum
                            let oldCkHi = ptrRead8 (reth + 36)
                            let oldCkLo = ptrRead8 (reth + 37)
                            let oldCk = (oldCkHi <<< 8) ||| oldCkLo
                            let mutable newCk = oldCk + 0x0800
                            // Carry fold
                            if newCk > 0xFFFF then newCk <- (newCk &&& 0xFFFF) + 1
                            ptrWrite8 (reth + 36) ((newCk >>> 8) &&& 0xFF)
                            ptrWrite8 (reth + 37) (newCk &&& 0xFF)
                            // Send
                            let _ = ringTryWriteWake txReqRing reply
                            putS "[NET] ICMP reply\n"
                    else if icmpType = 0 then  // Echo reply (PONG)
                        putS "[NET] PONG\n"

            msgRelease pktMsg
        pktCount <- pktCount + 1

// ============================================================================
// xHCI USB 3.0 Host Controller + USB Keyboard / Mouse / Mass Storage
// ============================================================================

// --- Helpers ---
let memcpy (dst: int) (src: int) (len: int) =
    let mutable i = 0
    while i < len do
        ptrWrite8 (dst + i) (ptrRead8 (src + i))
        i <- i + 1

let pciReadBar64 (bus: int) (dev: int) (func: int) (barIdx: int) =
    let lo = pciRead32 bus dev func (0x10 + barIdx * 4)
    let hi = pciRead32 bus dev func (0x10 + (barIdx + 1) * 4)
    (lo &&& ~~~0xF) ||| (hi <<< 32)

// --- TRB type constants ---
let TRB_NORMAL = 1
let TRB_SETUP = 2
let TRB_DATA = 3
let TRB_STATUS = 4
let TRB_LINK = 6
let TRB_ENABLE_SLOT = 9
let TRB_ADDRESS_DEVICE = 11
let TRB_CONFIGURE_EP = 12
let TRB_NOOP_CMD = 23
let TRB_TRANSFER_EVENT = 32
let TRB_CMD_COMPLETION = 33
let TRB_PORT_STATUS_CHANGE = 34
let CC_SUCCESS = 1
let CC_SHORT_PACKET = 13
let XSPEED_FULL = 1
let XSPEED_LOW = 2
let XSPEED_HIGH = 3
let XSPEED_SUPER = 4
let EP_CONTROL = 4
let EP_BULK_OUT = 2
let EP_BULK_IN = 6
let EP_INTR_IN = 7
let USB_DESC_DEVICE = 1
let USB_DESC_CONFIG = 2
let USB_DESC_INTERFACE = 4
let USB_DESC_ENDPOINT = 5
let USB_CLASS_HID = 3
let USB_CLASS_MSC = 8
let HID_PROTO_KBD = 1
let HID_PROTO_MOUSE = 2
let CBW_SIG = 0x43425355
let CSW_SIG = 0x53425355
let CMD_RING_SIZE = 64
let EVT_RING_SIZE = 256
let TR_RING_SIZE = 64

// --- Struct types ---
[<Struct>]
type Trb = {
    mutable paramLo: int
    mutable paramHi: int
    mutable status: int
    mutable control: int
}

[<Struct>]
type ErstEntry = {
    mutable rsBaseLo: int
    mutable rsBaseHi: int
    mutable rsSize: int
    mutable rsvd: int
}

// xHCI Slot Context (32 bytes)
[<Struct>]
type XhciSlotCtx = {
    [<Bits 20>] mutable routeString: int
    [<Bits 4>]  mutable speed: int
    [<Bits 1>]  mutable rsvd0: int
    [<Bits 1>]  mutable mtt: int
    [<Bits 1>]  mutable hub: int
    [<Bits 5>]  mutable ctxEntries: int
    [<Bits 16>] mutable maxExitLatency: int
    [<Bits 8>]  mutable rootHubPort: int
    [<Bits 8>]  mutable numPorts: int
    mutable dw2: int
    mutable dw3: int
    mutable dw4: int
    mutable dw5: int
    mutable dw6: int
    mutable dw7: int
}

// xHCI Endpoint Context (32 bytes)
[<Struct>]
type XhciEpCtx = {
    [<Bits 3>]  mutable epState: int
    [<Bits 5>]  mutable rsvd0: int
    [<Bits 2>]  mutable mult: int
    [<Bits 5>]  mutable maxPStreams: int
    [<Bits 1>]  mutable rsvd1: int
    [<Bits 8>]  mutable interval: int
    [<Bits 8>]  mutable rsvd2: int
    [<Bits 1>]  mutable rsvd3: int
    [<Bits 2>]  mutable cErr: int
    [<Bits 3>]  mutable epType: int
    [<Bits 2>]  mutable rsvd4: int
    [<Bits 8>]  mutable maxBurstSize: int
    [<Bits 16>] mutable maxPacketSize: int
    mutable trDeqLo: int
    mutable trDeqHi: int
    [<Bits 16>] mutable avgTrbLen: int
    [<Bits 16>] mutable maxESITPayload: int
    mutable dw5: int
    mutable dw6: int
    mutable dw7: int
}

// xHCI Input Control Context (32 bytes)
[<Struct>]
type XhciInputCtrlCtx = {
    mutable dropFlags: int
    mutable addFlags: int
    mutable dw2: int
    mutable dw3: int
    mutable dw4: int
    mutable dw5: int
    mutable dw6: int
    mutable dw7: int
}

// xHCI Interrupter Register Set (32 bytes)
[<Struct>]
type XhciIntr = {
    mutable iman: int
    mutable imod: int
    mutable erstsz: int
    mutable rsvd: int
    mutable erstbaLo: int
    mutable erstbaHi: int
    mutable erdpLo: int
    mutable erdpHi: int
}

// --- xHCI global state ---
let mutable xhciFound = 0
let mutable xhciBus = 0
let mutable xhciDev = 0
let mutable xhciFunc = 0
let mutable xhciBar = 0

let mutable xhciOpBase = 0
let mutable xhciRtBase = 0
let mutable xhciDbBase = 0
let mutable xhciMaxSlots = 0
let mutable xhciMaxPorts = 0
let mutable xhciCtxSize = 32

// Command ring
let mutable xhciCmdRing = 0
let mutable xhciCmdIdx = 0
let mutable xhciCmdCycle = 1

// Event ring
let mutable xhciEvtRing = 0
let mutable xhciEvtIdx = 0
let mutable xhciEvtCycle = 1
let mutable xhciEvtErst = 0

// DCBAAP
let mutable xhciDcbaap = 0

// Per-slot context pages
let mutable xhciOutCtx = Array.zeroCreate<int> 128
let mutable xhciInCtx = Array.zeroCreate<int> 128

// Transfer rings: indexed by slot*32+dci
let mutable xhciTrBase = Array.zeroCreate<int> 4096
let mutable xhciTrIdx = Array.zeroCreate<int> 4096
let mutable xhciTrCycle = Array.zeroCreate<int> 4096

// Device info per slot
let mutable xhciSlotPort = Array.zeroCreate<int> 128
let mutable xhciSlotSpeed = Array.zeroCreate<int> 128

// Interrupt notification
let mutable xhciEvtFlag = 0

// Current event TRB (set by xhciPollEvent)
let mutable xEvtParamLo = 0
let mutable xEvtParamHi = 0
let mutable xEvtStatus = 0
let mutable xEvtControl = 0

// USB device tracking
let mutable usbKbdSlot = 0
let mutable usbKbdDci = 0
let mutable usbKbdBuf = 0
let mutable usbMouseSlot = 0
let mutable usbMouseDci = 0
let mutable usbMouseBuf = 0
let mutable usbMscSlot = 0
let mutable usbBlkReady = 0  // Set to 1 when USB-BLK enters event loop
let mutable jfsWrBuf = 0    // Shared write command buffer (set by JFS, read by USB-BLK)
let mutable usbMscDciIn = 0
let mutable usbMscDciOut = 0
let mutable usbMscBuf = 0
let mutable usbMscTag = 0

// --- PCI discovery ---
let xhciPciScan () =
    let mutable dev = 0
    while dev < 32 && xhciFound = 0 do
        let mutable func = 0
        while func < 8 && xhciFound = 0 do
            let id = pciRead32 0 dev func 0x00
            let vid = id &&& 0xFFFF
            if vid <> 0xFFFF then
                let classCode = pciRead32 0 dev func 0x08
                let baseClass = (classCode >>> 24) &&& 0xFF
                let subClass = (classCode >>> 16) &&& 0xFF
                let progIf = (classCode >>> 8) &&& 0xFF
                if baseClass = 0x0C && subClass = 0x03 && progIf = 0x30 then
                    xhciBar <- pciReadBar64 0 dev func 0
                    xhciBus <- 0
                    xhciDev <- dev
                    xhciFunc <- func
                    xhciFound <- 1
            func <- func + 1
        dev <- dev + 1

// --- TRB helpers ---
let trbType (ctrl: int) = (ctrl >>> 10) &&& 0x3F
let trbSlotId (ctrl: int) = (ctrl >>> 24) &&& 0xFF
let trbCompCode (st: int) = (st >>> 24) &&& 0xFF

// --- Ring management ---
let xhciCmdPut (plo: int) (phi: int) (st: int) (ty: int) (flags: int) =
    let off = xhciCmdRing + xhciCmdIdx * 16
    let mutable t = structAt<Trb> off
    t.paramLo <- plo
    t.paramHi <- phi
    t.status <- st
    t.control <- xhciCmdCycle ||| (ty <<< 10) ||| flags
    xhciCmdIdx <- xhciCmdIdx + 1
    if xhciCmdIdx >= CMD_RING_SIZE - 1 then
        let loff = xhciCmdRing + xhciCmdIdx * 16
        let mutable lt = structAt<Trb> loff
        lt.paramLo <- xhciCmdRing &&& 0xFFFFFFFF
        lt.paramHi <- (xhciCmdRing >>> 32) &&& 0xFFFFFFFF
        lt.status <- 0
        lt.control <- xhciCmdCycle ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciCmdCycle <- xhciCmdCycle ^^^ 1
        xhciCmdIdx <- 0
    ptrWrite32 (xhciDbBase + 0) 0

let xhciAllocTrRing (slot: int) (dci: int) =
    let idx = slot * 32 + dci
    let page = pageAlloc ()
    if page <> 0 then
        memzero page 4096
        xhciTrBase.[idx] <- page
        xhciTrIdx.[idx] <- 0
        xhciTrCycle.[idx] <- 1
    page

let xhciTrPut (slot: int) (dci: int) (plo: int) (phi: int) (st: int) (ctrl: int) =
    let idx = slot * 32 + dci
    let ring = xhciTrBase.[idx]
    let wi = xhciTrIdx.[idx]
    let cyc = xhciTrCycle.[idx]
    let off = ring + wi * 16
    let mutable t = structAt<Trb> off
    t.paramLo <- plo
    t.paramHi <- phi
    t.status <- st
    t.control <- (ctrl &&& ~~~1) ||| cyc
    let nextWi = wi + 1
    if nextWi >= TR_RING_SIZE - 1 then
        let loff = ring + nextWi * 16
        let mutable lt = structAt<Trb> loff
        lt.paramLo <- ring &&& 0xFFFFFFFF
        lt.paramHi <- (ring >>> 32) &&& 0xFFFFFFFF
        lt.status <- 0
        lt.control <- cyc ||| (TRB_LINK <<< 10) ||| (1 <<< 1)
        xhciTrCycle.[idx] <- cyc ^^^ 1
        xhciTrIdx.[idx] <- 0
    else
        xhciTrIdx.[idx] <- nextWi

let xhciRingDoorbell (slot: int) (dci: int) =
    ptrWrite32 (xhciDbBase + slot * 4) dci

let xhciPollEvent () =
    let off = xhciEvtRing + xhciEvtIdx * 16
    let ctrl = ptrRead32 (off + 12)
    if (ctrl &&& 1) = xhciEvtCycle then
        xEvtParamLo <- ptrRead32 off
        xEvtParamHi <- ptrRead32 (off + 4)
        xEvtStatus <- ptrRead32 (off + 8)
        xEvtControl <- ctrl
        1
    else 0

let xhciAckEvent () =
    xhciEvtIdx <- xhciEvtIdx + 1
    if xhciEvtIdx >= EVT_RING_SIZE then
        xhciEvtIdx <- 0
        xhciEvtCycle <- xhciEvtCycle ^^^ 1
    let erdp = xhciEvtRing + xhciEvtIdx * 16
    let mutable intr = structAt<XhciIntr> (xhciRtBase + 0x20)
    intr.erdpLo <- (erdp &&& 0xFFFFFFFF) ||| 0x8
    intr.erdpHi <- (erdp >>> 32) &&& 0xFFFFFFFF

let xhciWaitEvent (evtType: int) =
    let mutable found = 0
    let mutable loops = 0
    while found = 0 && loops < 5000000 do
        if xhciPollEvent () = 1 then
            let ty = trbType xEvtControl
            if ty = evtType then
                found <- 1
            else
                xhciAckEvent ()
        else
            // I/O port access forces QEMU TCG to trap → process device events
            let _ = portIn8 0x80
            cpuPause ()
        loops <- loops + 1
    if found = 0 && loops >= 5000000 then
        putS "[XHCI-TO] idx="; putd xhciEvtIdx; putS " cyc="; putd xhciEvtCycle; nl ()
    if found = 1 then
        let cc = trbCompCode xEvtStatus
        xhciAckEvent ()
        cc
    else 0

let xhciCommand (plo: int) (phi: int) (st: int) (ty: int) (flags: int) =
    xhciCmdPut plo phi st ty flags
    xhciWaitEvent TRB_CMD_COMPLETION

// --- Context helpers using struct types ---
let xhciInputCtrlCtx (inCtx: int) (addFlags: int) (dropFlags: int) =
    let mutable ctx = structAt<XhciInputCtrlCtx> inCtx
    ctx.dropFlags <- dropFlags
    ctx.addFlags <- addFlags
    ctx.dw2 <- 0
    ctx.dw3 <- 0
    ctx.dw4 <- 0
    ctx.dw5 <- 0
    ctx.dw6 <- 0
    ctx.dw7 <- 0

let xhciWriteSlotCtx (inCtx: int) (spd: int) (routeStr: int) (ctxEntries: int) (port: int) =
    let mutable sc = structAt<XhciSlotCtx> (inCtx + xhciCtxSize)
    sc.routeString <- routeStr
    sc.speed <- spd
    sc.rsvd0 <- 0
    sc.mtt <- 0
    sc.hub <- 0
    sc.ctxEntries <- ctxEntries
    sc.maxExitLatency <- 0
    sc.rootHubPort <- port
    sc.numPorts <- 0
    sc.dw2 <- 0
    sc.dw3 <- 0
    sc.dw4 <- 0
    sc.dw5 <- 0
    sc.dw6 <- 0
    sc.dw7 <- 0

let xhciWriteEpCtx (inCtx: int) (dci: int) (epTy: int) (maxPacket: int) (maxBurst: int) (intv: int) (trDeqAddr: int) (dcs: int) =
    let mutable ep = structAt<XhciEpCtx> (inCtx + (dci + 1) * xhciCtxSize)
    ep.epState <- 0
    ep.rsvd0 <- 0
    ep.mult <- 0
    ep.maxPStreams <- 0
    ep.rsvd1 <- 0
    ep.interval <- intv
    ep.rsvd2 <- 0
    ep.rsvd3 <- 0
    ep.cErr <- 3
    ep.epType <- epTy
    ep.rsvd4 <- 0
    ep.maxBurstSize <- maxBurst
    ep.maxPacketSize <- maxPacket
    ep.trDeqLo <- (trDeqAddr &&& 0xFFFFFFFF) ||| dcs
    ep.trDeqHi <- (trDeqAddr >>> 32) &&& 0xFFFFFFFF
    let avgTrb = if epTy = EP_CONTROL then 8 elif epTy = EP_INTR_IN then maxPacket else 1024
    ep.avgTrbLen <- avgTrb
    ep.maxESITPayload <- 0
    ep.dw5 <- 0
    ep.dw6 <- 0
    ep.dw7 <- 0

// --- Controller initialization ---
let xhciInit () =
    if xhciFound = 0 then ()
    else

    let bar = xhciBar
    pciEnableBusMaster xhciBus xhciDev xhciFunc

    let capLen = ptrRead32 bar &&& 0xFF
    let hcsParams1 = ptrRead32 (bar + 0x04)
    let hcsParams2 = ptrRead32 (bar + 0x08)
    let hccParams1 = ptrRead32 (bar + 0x10)
    let dbOff = ptrRead32 (bar + 0x14)
    let rtsOff = ptrRead32 (bar + 0x18)

    xhciOpBase <- bar + capLen
    xhciDbBase <- bar + (dbOff &&& ~~~3)
    xhciRtBase <- bar + (rtsOff &&& ~~~0x1F)
    xhciMaxSlots <- hcsParams1 &&& 0xFF
    xhciMaxPorts <- (hcsParams1 >>> 24) &&& 0xFF
    if hccParams1 &&& 0x04 <> 0 then xhciCtxSize <- 64

    putS "[XHCI] slots="
    putd xhciMaxSlots
    putS " ports="
    putd xhciMaxPorts
    putS " ctx="
    putd xhciCtxSize
    nl ()

    let op = xhciOpBase

    // Stop controller
    let cmd = ptrRead32 op
    ptrWrite32 op (cmd &&& ~~~1)
    let mutable w = 0
    while w < 100000 && (ptrRead32 (op + 0x04) &&& 1) = 0 do
        cpuPause ()
        w <- w + 1

    // Reset controller
    ptrWrite32 op 0x02
    w <- 0
    while w < 1000000 && (ptrRead32 op &&& 0x02) <> 0 do
        cpuPause ()
        w <- w + 1
    w <- 0
    while w < 1000000 && (ptrRead32 (op + 0x04) &&& 0x0800) <> 0 do
        cpuPause ()
        w <- w + 1

    putS "[XHCI] Reset OK\n"

    // Configure max device slots
    let maxSlots = if xhciMaxSlots > 64 then 64 else xhciMaxSlots
    ptrWrite32 (op + 0x38) maxSlots

    // Allocate DCBAAP
    xhciDcbaap <- pageAlloc ()
    memzero xhciDcbaap 4096
    ptrWrite32 (op + 0x30) (xhciDcbaap &&& 0xFFFFFFFF)
    ptrWrite32 (op + 0x34) ((xhciDcbaap >>> 32) &&& 0xFFFFFFFF)

    // Handle scratchpad buffers
    let spHi = (hcsParams2 >>> 21) &&& 0x1F
    let spLo = (hcsParams2 >>> 27) &&& 0x1F
    let scratchCount = (spHi <<< 5) ||| spLo
    if scratchCount > 0 then
        putS "[XHCI] SP="
        putd scratchCount
        nl ()
        let spArray = pageAlloc ()
        memzero spArray 4096
        let mutable si = 0
        while si < scratchCount && si < 256 do
            let spPage = pageAlloc ()
            if spPage <> 0 then
                memzero spPage 4096
                ptrWrite64 (spArray + si * 8) spPage
            si <- si + 1
        ptrWrite64 xhciDcbaap spArray

    // Allocate command ring
    xhciCmdRing <- pageAlloc ()
    memzero xhciCmdRing 4096
    xhciCmdIdx <- 0
    xhciCmdCycle <- 1
    ptrWrite32 (op + 0x18) ((xhciCmdRing &&& 0xFFFFFFFF) ||| 1)
    ptrWrite32 (op + 0x1C) ((xhciCmdRing >>> 32) &&& 0xFFFFFFFF)

    // Allocate event ring + ERST
    xhciEvtRing <- pageAllocContiguous 2
    memzero xhciEvtRing 8192
    xhciEvtIdx <- 0
    xhciEvtCycle <- 1

    xhciEvtErst <- pageAlloc ()
    memzero xhciEvtErst 4096
    let mutable erst = structAt<ErstEntry> xhciEvtErst
    erst.rsBaseLo <- xhciEvtRing &&& 0xFFFFFFFF
    erst.rsBaseHi <- (xhciEvtRing >>> 32) &&& 0xFFFFFFFF
    erst.rsSize <- EVT_RING_SIZE
    erst.rsvd <- 0

    // Configure interrupter 0
    let mutable intr0 = structAt<XhciIntr> (xhciRtBase + 0x20)
    intr0.erstsz <- 1
    intr0.erdpLo <- xhciEvtRing &&& 0xFFFFFFFF
    intr0.erdpHi <- (xhciEvtRing >>> 32) &&& 0xFFFFFFFF
    intr0.erstbaLo <- xhciEvtErst &&& 0xFFFFFFFF
    intr0.erstbaHi <- (xhciEvtErst >>> 32) &&& 0xFFFFFFFF
    intr0.imod <- 0
    intr0.iman <- 0x02

    // Enable MSI-X if available
    let msixCap = pciFindCap xhciBus xhciDev xhciFunc 0x11
    if msixCap > 0 then
        let evtFlagPage = pageAlloc ()
        if evtFlagPage <> 0 then
            memzero evtFlagPage 4096
            xhciEvtFlag <- evtFlagPage
            msixEnable xhciBus xhciDev xhciFunc msixCap
            msixSetEntry msixLastTableBase 0 52
            msixUnmask xhciBus xhciDev xhciFunc msixCap
            // Build ISR stub for vector 52
            if isrStubPage <> 0 then
                let stub52 = isrStubPage + 256
                let eoiAddr = (0xFEE <<< 20) + 0xB0
                let fa0 = xhciEvtFlag &&& 0xFF
                let fa1 = (xhciEvtFlag >>> 8) &&& 0xFF
                let fa2 = (xhciEvtFlag >>> 16) &&& 0xFF
                let fa3 = (xhciEvtFlag >>> 24) &&& 0xFF
                let ea0 = eoiAddr &&& 0xFF
                let ea1 = (eoiAddr >>> 8) &&& 0xFF
                let ea2 = (eoiAddr >>> 16) &&& 0xFF
                let ea3 = (eoiAddr >>> 24) &&& 0xFF
                let isrBytes = [| 0x50; 0x51;
                                  0xB9; fa0; fa1; fa2; fa3;
                                  0xC7; 0x01; 0x01; 0x00; 0x00; 0x00;
                                  0xB9; ea0; ea1; ea2; ea3;
                                  0x31; 0xC0;
                                  0x89; 0x01;
                                  0x59; 0x58;
                                  0x48; 0xCF |]
                let mutable ii = 0
                while ii < Array.length isrBytes do
                    ptrWrite8 (stub52 + ii) isrBytes.[ii]
                    ii <- ii + 1
                idtSetEntry 52 stub52
            putS "[XHCI] MSI-X OK\n"

    // Start controller
    ptrWrite32 op 0x05
    w <- 0
    while w < 10000 do
        cpuPause ()
        w <- w + 1

    putS "[XHCI] Running\n"

// --- Control transfer ---
let xhciControlXfer (slot: int) (bmReqType: int) (bRequest: int) (wValue: int) (wIndex: int) (wLength: int) (dataBuf: int) (dataDir: int) =
    let dci = 1
    let setupLo = (bmReqType &&& 0xFF) ||| ((bRequest &&& 0xFF) <<< 8) ||| ((wValue &&& 0xFFFF) <<< 16)
    let setupHi = (wIndex &&& 0xFFFF) ||| ((wLength &&& 0xFFFF) <<< 16)
    let trt = if wLength = 0 then 0 elif dataDir = 1 then 3 else 2
    let setupCtrl = (TRB_SETUP <<< 10) ||| (1 <<< 6) ||| (trt <<< 16)
    xhciTrPut slot dci setupLo setupHi 8 setupCtrl

    if wLength > 0 then
        let dataLo = dataBuf &&& 0xFFFFFFFF
        let dataHi = (dataBuf >>> 32) &&& 0xFFFFFFFF
        let dir = if dataDir = 1 then (1 <<< 16) else 0
        let dataCtrl = (TRB_DATA <<< 10) ||| dir
        xhciTrPut slot dci dataLo dataHi (wLength &&& 0x1FFFF) dataCtrl

    let statusDir = if dataDir = 1 && wLength > 0 then 0 else (1 <<< 16)
    let statusCtrl = (TRB_STATUS <<< 10) ||| (1 <<< 5) ||| statusDir
    xhciTrPut slot dci 0 0 0 statusCtrl
    xhciRingDoorbell slot dci
    xhciWaitEvent TRB_TRANSFER_EVENT

// --- USB standard requests ---
let usbGetDescriptor (slot: int) (descType: int) (descIdx: int) (buf: int) (len: int) =
    xhciControlXfer slot 0x80 6 ((descType <<< 8) ||| descIdx) 0 len buf 1

let usbSetConfig (slot: int) (configVal: int) =
    xhciControlXfer slot 0x00 9 configVal 0 0 0 0

let usbSetProtocol (slot: int) (ifNum: int) (proto: int) =
    xhciControlXfer slot 0x21 0x0B proto ifNum 0 0 0

let usbSetIdle (slot: int) (ifNum: int) =
    xhciControlXfer slot 0x21 0x0A 0 ifNum 0 0 0

// --- Device enumeration ---
let xhciEp0MaxPacket (spd: int) =
    if spd = XSPEED_LOW then 8
    elif spd = XSPEED_FULL then 8
    elif spd = XSPEED_HIGH then 64
    elif spd = XSPEED_SUPER then 512
    else 64

let xhciAddressDevice (port: int) (spd: int) =
    let cc = xhciCommand 0 0 0 TRB_ENABLE_SLOT 0
    if cc <> CC_SUCCESS then
        putS "[XHCI] EnableSlot fail\n"
        0
    else
    let slot = trbSlotId xEvtControl
    putS "[XHCI] slot="
    putd slot
    putS " port="
    putd port
    putS " spd="
    putd spd
    nl ()

    xhciSlotPort.[slot] <- port
    xhciSlotSpeed.[slot] <- spd

    let outCtx = pageAlloc ()
    memzero outCtx 4096
    xhciOutCtx.[slot] <- outCtx
    ptrWrite64 (xhciDcbaap + slot * 8) outCtx

    let inCtx = pageAlloc ()
    memzero inCtx 4096
    xhciInCtx.[slot] <- inCtx

    let ep0Ring = xhciAllocTrRing slot 1
    if ep0Ring = 0 then
        putS "[XHCI] EP0 alloc fail\n"
        0
    else

    let maxPkt = xhciEp0MaxPacket spd
    xhciInputCtrlCtx inCtx 0x03 0
    xhciWriteSlotCtx inCtx spd 0 1 port
    xhciWriteEpCtx inCtx 1 EP_CONTROL maxPkt 0 0 ep0Ring 1

    let inCtxLo = inCtx &&& 0xFFFFFFFF
    let inCtxHi = (inCtx >>> 32) &&& 0xFFFFFFFF
    let addrCc = xhciCommand inCtxLo inCtxHi 0 TRB_ADDRESS_DEVICE (slot <<< 24)
    if addrCc <> CC_SUCCESS then
        putS "[XHCI] Addr fail cc="
        putd addrCc
        nl ()
        0
    else
        putS "[XHCI] Addressed\n"
        slot

let xhciConfigureEndpoints (slot: int) (numEps: int) (epDcis: int) (epTypes: int) (epMaxPkts: int) (epIntervals: int) =
    let inCtx = xhciInCtx.[slot]
    memzero inCtx 4096
    let spd = xhciSlotSpeed.[slot]
    let port = xhciSlotPort.[slot]

    let mutable addFlags = 1
    let mutable maxDci = 1
    let mutable ei = 0
    while ei < numEps do
        let dci = ptrRead32 (epDcis + ei * 8)
        addFlags <- addFlags ||| (1 <<< dci)
        if dci > maxDci then maxDci <- dci
        ei <- ei + 1

    xhciInputCtrlCtx inCtx addFlags 0
    xhciWriteSlotCtx inCtx spd 0 maxDci port

    let ep0Ring = xhciTrBase.[slot * 32 + 1]
    let ep0MaxPkt = xhciEp0MaxPacket spd
    xhciWriteEpCtx inCtx 1 EP_CONTROL ep0MaxPkt 0 0 ep0Ring 1

    ei <- 0
    while ei < numEps do
        let dci = ptrRead32 (epDcis + ei * 8)
        let epTy = ptrRead32 (epTypes + ei * 8)
        let maxPkt = ptrRead32 (epMaxPkts + ei * 8)
        let intv = ptrRead32 (epIntervals + ei * 8)
        let trRing = xhciAllocTrRing slot dci
        xhciWriteEpCtx inCtx dci epTy maxPkt 0 intv trRing 1
        ei <- ei + 1

    let inCtxLo = inCtx &&& 0xFFFFFFFF
    let inCtxHi = (inCtx >>> 32) &&& 0xFFFFFFFF
    xhciCommand inCtxLo inCtxHi 0 TRB_CONFIGURE_EP (slot <<< 24)

// --- Parse config descriptor and enumerate device ---
let mutable xhciDescBuf = 0

let xhciEnumerateDevice (slot: int) =
    if xhciDescBuf = 0 then
        xhciDescBuf <- pageAlloc ()
        if xhciDescBuf <> 0 then memzero xhciDescBuf 4096

    if xhciDescBuf = 0 then 0
    else

    let buf = xhciDescBuf
    memzero buf 4096

    let devCc = usbGetDescriptor slot USB_DESC_DEVICE 0 buf 18
    if devCc <> CC_SUCCESS && devCc <> CC_SHORT_PACKET then
        putS "[XHCI] DevDesc fail\n"
        0
    else

    let devClass = ptrRead8 (buf + 4)
    let numConfigs = ptrRead8 (buf + 17)
    putS "[XHCI] devCls="
    putx8 devClass
    putS " cfgs="
    putd numConfigs
    nl ()

    if numConfigs = 0 then 0
    else

    memzero buf 4096
    let cfgCc = usbGetDescriptor slot USB_DESC_CONFIG 0 buf 9
    if cfgCc <> CC_SUCCESS && cfgCc <> CC_SHORT_PACKET then 0
    else
    let totalLen = ptrRead8 (buf + 2) ||| (ptrRead8 (buf + 3) <<< 8)
    let configVal = ptrRead8 (buf + 5)
    let fetchLen = if totalLen > 512 then 512 else totalLen

    memzero buf 4096
    let cfgCc2 = usbGetDescriptor slot USB_DESC_CONFIG 0 buf fetchLen
    if cfgCc2 <> CC_SUCCESS && cfgCc2 <> CC_SHORT_PACKET then 0
    else

    putS "[XHCI] cfgLen="
    putd totalLen
    nl ()

    let epDcis = xhciDescBuf + 2048
    let epTypes = xhciDescBuf + 2048 + 128
    let epMaxPkts = xhciDescBuf + 2048 + 256
    let epIntervals = xhciDescBuf + 2048 + 384
    let mutable numEps = 0
    let mutable deviceKind = 0
    let mutable ifClass = 0
    let mutable ifSubClass = 0
    let mutable ifProtocol = 0
    let mutable ifNum = 0
    let mutable pos = 0
    while pos < fetchLen - 1 do
        let dLen = ptrRead8 (buf + pos)
        let dType = ptrRead8 (buf + pos + 1)
        if dLen < 2 then pos <- fetchLen
        else
        if dType = USB_DESC_INTERFACE then
            ifNum <- ptrRead8 (buf + pos + 2)
            ifClass <- ptrRead8 (buf + pos + 5)
            ifSubClass <- ptrRead8 (buf + pos + 6)
            ifProtocol <- ptrRead8 (buf + pos + 7)
            putS "[XHCI] if="
            putd ifNum
            putS " cls="
            putx8 ifClass
            putc 46; putx8 ifSubClass
            putc 46; putx8 ifProtocol
            nl ()
            if ifClass = USB_CLASS_HID && ifProtocol = HID_PROTO_KBD then
                deviceKind <- 1
            elif ifClass = USB_CLASS_HID && ifProtocol = HID_PROTO_MOUSE then
                deviceKind <- 2
            elif ifClass = USB_CLASS_MSC then
                deviceKind <- 3
        elif dType = USB_DESC_ENDPOINT && numEps < 16 then
            let epAddr = ptrRead8 (buf + pos + 2)
            let epAttr = ptrRead8 (buf + pos + 3)
            let epMaxPkt = ptrRead8 (buf + pos + 4) ||| (ptrRead8 (buf + pos + 5) <<< 8)
            let epInterval = ptrRead8 (buf + pos + 6)
            let epNum = epAddr &&& 0x0F
            let epDirIn = (epAddr >>> 7) &&& 1
            let dci = epNum * 2 + epDirIn
            let xferType = epAttr &&& 0x03
            let epTy =
                if xferType = 2 then
                    if epDirIn = 1 then EP_BULK_IN else EP_BULK_OUT
                elif xferType = 3 then
                    if epDirIn = 1 then EP_INTR_IN else EP_INTR_IN // both IN for boot protocol
                else EP_CONTROL
            let intv =
                if xferType = 3 then
                    let sp = xhciSlotSpeed.[slot]
                    if sp = XSPEED_HIGH || sp = XSPEED_SUPER then
                        if epInterval > 0 then epInterval else 1
                    else
                        if epInterval <= 1 then 3
                        elif epInterval <= 2 then 4
                        elif epInterval <= 4 then 5
                        elif epInterval <= 8 then 6
                        elif epInterval <= 16 then 7
                        else 8
                else 0
            ptrWrite32 (epDcis + numEps * 8) dci
            ptrWrite32 (epTypes + numEps * 8) epTy
            ptrWrite32 (epMaxPkts + numEps * 8) epMaxPkt
            ptrWrite32 (epIntervals + numEps * 8) intv

            putS "[XHCI] ep"
            putd epNum
            if epDirIn = 1 then putS "IN" else putS "OUT"
            putS " dci="
            putd dci
            putS " mp="
            putd epMaxPkt
            nl ()

            if deviceKind = 1 && epTy = EP_INTR_IN then
                usbKbdDci <- dci
            elif deviceKind = 2 && epTy = EP_INTR_IN then
                usbMouseDci <- dci
            elif deviceKind = 3 then
                if epTy = EP_BULK_IN then usbMscDciIn <- dci
                elif epTy = EP_BULK_OUT then usbMscDciOut <- dci

            numEps <- numEps + 1
        pos <- pos + dLen

    if numEps = 0 then 0
    else

    let setCfgCc = usbSetConfig slot configVal
    if setCfgCc <> CC_SUCCESS then
        putS "[XHCI] SetCfg fail\n"

    let cfgCc3 = xhciConfigureEndpoints slot numEps epDcis epTypes epMaxPkts epIntervals
    if cfgCc3 <> CC_SUCCESS then
        putS "[XHCI] CfgEP fail cc="
        putd cfgCc3
        nl ()
        0
    else

    if deviceKind = 1 then
        usbKbdSlot <- slot
        let _ = usbSetProtocol slot ifNum 0
        let _ = usbSetIdle slot ifNum
        usbKbdBuf <- pageAlloc ()
        if usbKbdBuf <> 0 then memzero usbKbdBuf 4096
        putS "[USB] Keyboard ready\n"
        1
    elif deviceKind = 2 then
        usbMouseSlot <- slot
        let _ = usbSetProtocol slot ifNum 0
        let _ = usbSetIdle slot ifNum
        usbMouseBuf <- pageAlloc ()
        if usbMouseBuf <> 0 then memzero usbMouseBuf 4096
        putS "[USB] Mouse ready\n"
        2
    elif deviceKind = 3 then
        usbMscSlot <- slot
        usbMscBuf <- pageAlloc ()
        if usbMscBuf <> 0 then memzero usbMscBuf 4096
        usbMscTag <- 1
        putS "[USB] Storage ready\n"
        3
    else
        putS "[USB] Unknown device\n"
        0

// --- Port scanning ---
let xhciEnumeratePorts () =
    if xhciFound = 0 then ()
    else
    if xhciDescBuf = 0 then
        xhciDescBuf <- pageAlloc ()
        if xhciDescBuf <> 0 then memzero xhciDescBuf 4096

    let mutable port = 1
    while port <= xhciMaxPorts do
        let portsc = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
        let ccs = portsc &&& 1
        let ped = (portsc >>> 1) &&& 1
        let spd = (portsc >>> 10) &&& 0xF
        if ccs = 1 then
            putS "[XHCI] Port "
            putd port
            putS " CCS spd="
            putd spd
            nl ()

            if ped = 0 then
                ptrWrite32 (xhciOpBase + 0x400 + (port - 1) * 16) (0x10 ||| (portsc &&& 0x0E000000))
                let mutable rw = 0
                while rw < 1000000 do
                    let ps2 = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
                    if (ps2 >>> 21) &&& 1 = 1 then
                        rw <- 1000000
                    else
                        cpuPause ()
                    rw <- rw + 1
                let ps3 = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
                ptrWrite32 (xhciOpBase + 0x400 + (port - 1) * 16) (ps3 ||| (1 <<< 21))

            let portsc2 = ptrRead32 (xhciOpBase + 0x400 + (port - 1) * 16)
            let ped2 = (portsc2 >>> 1) &&& 1
            let spd2 = (portsc2 >>> 10) &&& 0xF
            if ped2 = 1 && spd2 > 0 then
                let mutable drain = 1
                while drain = 1 do
                    if xhciPollEvent () = 1 then
                        xhciAckEvent ()
                    else drain <- 0

                let slot = xhciAddressDevice port spd2
                if slot > 0 then
                    let kind = xhciEnumerateDevice slot
                    if kind > 0 then ()
        port <- port + 1

// --- HID Keyboard ---
let usbKbdPoll () =
    if usbKbdSlot = 0 || usbKbdDci = 0 || usbKbdBuf = 0 then 0
    else
    let slot = usbKbdSlot
    let dci = usbKbdDci
    let bufLo = usbKbdBuf &&& 0xFFFFFFFF
    let bufHi = (usbKbdBuf >>> 32) &&& 0xFFFFFFFF
    let ctrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dci bufLo bufHi 8 ctrl
    xhciRingDoorbell slot dci
    let cc = xhciWaitEvent TRB_TRANSFER_EVENT
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then
        let residue = xEvtStatus &&& 0xFFFFFF
        8 - residue
    else 0

let usbKbdDecode () =
    if usbKbdBuf = 0 then 0
    else
    let mutable i = 2
    let mutable key = 0
    while i < 8 && key = 0 do
        let k = ptrRead8 (usbKbdBuf + i)
        if k <> 0 then key <- k
        i <- i + 1
    key

// --- HID Mouse ---
let usbMousePoll () =
    if usbMouseSlot = 0 || usbMouseDci = 0 || usbMouseBuf = 0 then 0
    else
    let slot = usbMouseSlot
    let dci = usbMouseDci
    let bufLo = usbMouseBuf &&& 0xFFFFFFFF
    let bufHi = (usbMouseBuf >>> 32) &&& 0xFFFFFFFF
    let ctrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dci bufLo bufHi 8 ctrl
    xhciRingDoorbell slot dci
    let cc = xhciWaitEvent TRB_TRANSFER_EVENT
    if cc = CC_SUCCESS || cc = CC_SHORT_PACKET then
        let residue = xEvtStatus &&& 0xFFFFFF
        8 - residue
    else 0

let usbMouseDecode () =
    if usbMouseBuf = 0 then 0
    else
    let buttons = ptrRead8 usbMouseBuf
    let dx = ptrRead8 (usbMouseBuf + 1)
    let dy = ptrRead8 (usbMouseBuf + 2)
    let sdx = if dx > 127 then dx - 256 else dx
    let sdy = if dy > 127 then dy - 256 else dy
    buttons ||| ((sdx &&& 0xFF) <<< 8) ||| ((sdy &&& 0xFF) <<< 16)

// --- USB Mass Storage Bulk-Only Transport ---
let usbMscCommand (cdb: int) (cdbLen: int) (dataDir: int) (dataBuf: int) (dataLen: int) =
    if usbMscSlot = 0 || usbMscBuf = 0 then -1
    else
    let slot = usbMscSlot
    let dciIn = usbMscDciIn
    let dciOut = usbMscDciOut
    let cbw = usbMscBuf
    let csw = usbMscBuf + 64

    memzero cbw 32
    ptrWrite32 cbw CBW_SIG
    ptrWrite32 (cbw + 4) usbMscTag
    usbMscTag <- usbMscTag + 1
    ptrWrite32 (cbw + 8) dataLen
    ptrWrite8 (cbw + 12) (if dataDir = 1 then 0x80 else 0x00)
    ptrWrite8 (cbw + 13) 0
    ptrWrite8 (cbw + 14) cdbLen
    let mutable ci = 0
    while ci < cdbLen && ci < 16 do
        ptrWrite8 (cbw + 15 + ci) (ptrRead8 (cdb + ci))
        ci <- ci + 1

    let cbwLo = cbw &&& 0xFFFFFFFF
    let cbwHi = (cbw >>> 32) &&& 0xFFFFFFFF
    let outCtrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dciOut cbwLo cbwHi 31 outCtrl
    xhciRingDoorbell slot dciOut
    let cbwCc = xhciWaitEvent TRB_TRANSFER_EVENT
    if cbwCc <> CC_SUCCESS then -1
    else

    if dataLen > 0 then
        let dataLo = dataBuf &&& 0xFFFFFFFF
        let dataHi = (dataBuf >>> 32) &&& 0xFFFFFFFF
        let dataDci = if dataDir = 1 then dciIn else dciOut
        let dataCtrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
        xhciTrPut slot dataDci dataLo dataHi dataLen dataCtrl
        xhciRingDoorbell slot dataDci
        let dataCc = xhciWaitEvent TRB_TRANSFER_EVENT
        if dataCc <> CC_SUCCESS && dataCc <> CC_SHORT_PACKET then
            ()

    memzero csw 16
    let cswLo = csw &&& 0xFFFFFFFF
    let cswHi = (csw >>> 32) &&& 0xFFFFFFFF
    let inCtrl = (TRB_NORMAL <<< 10) ||| (1 <<< 5)
    xhciTrPut slot dciIn cswLo cswHi 13 inCtrl
    xhciRingDoorbell slot dciIn
    let cswCc = xhciWaitEvent TRB_TRANSFER_EVENT
    if cswCc <> CC_SUCCESS && cswCc <> CC_SHORT_PACKET then -1
    else
    let cswSig = ptrRead32 csw
    if cswSig <> CSW_SIG then -1
    else
    ptrRead8 (csw + 12)

let usbMscTestUnitReady () =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x00
    usbMscCommand cdb 6 0 0 0

let usbMscReadCapacity (dataBuf: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x25
    usbMscCommand cdb 10 1 dataBuf 8

let usbMscRead10 (lba: int) (dataBuf: int) (blockSize: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x28
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0
    ptrWrite8 (cdb + 8) 1
    usbMscCommand cdb 10 1 dataBuf blockSize

let usbMscWrite10 (lba: int) (dataBuf: int) (blockSize: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x2A
    ptrWrite8 (cdb + 2) ((lba >>> 24) &&& 0xFF)
    ptrWrite8 (cdb + 3) ((lba >>> 16) &&& 0xFF)
    ptrWrite8 (cdb + 4) ((lba >>> 8) &&& 0xFF)
    ptrWrite8 (cdb + 5) (lba &&& 0xFF)
    ptrWrite8 (cdb + 7) 0
    ptrWrite8 (cdb + 8) 1
    usbMscCommand cdb 10 0 dataBuf blockSize

let usbMscInquiry (dataBuf: int) =
    if usbMscBuf = 0 then -1
    else
    let cdb = usbMscBuf + 128
    memzero cdb 16
    ptrWrite8 cdb 0x12
    ptrWrite8 (cdb + 4) 36
    usbMscCommand cdb 6 1 dataBuf 36

// ============================================================================
// Block device + FAT32 driver processes
// ============================================================================

// IPC helper: send LBA to block driver, wait for response msg address
let blkRead (cmdRing: int) (respRing: int) (lba: int) : int =
    let _ = ringTryWriteWake cmdRing lba
    sync (Recv respRing) 0

// IPC helper: write a 512-byte sector via block driver
// Write command msg payload: [LBA:i32 @0][data:512B @4]
let blkWrite (wrCmdRing: int) (wrRespRing: int) (lba: int) (srcAddr: int) : int =
    // Pass LBA + source address (16 bytes) instead of copying 512B sector data
    putS "[BW"
    putd lba
    putc 93
    let cmd = msgAlloc 16
    if cmd = 0 then 0
    else
        let cp = msgPayload cmd
        ptrWrite32 cp lba
        ptrWrite32 (cp + 4) srcAddr
        let wok = ringTryWriteWake wrCmdRing cmd
        let r = sync (Recv wrRespRing) 0
        r

// SCSI block device driver process
let scsiBlkProc (cmdRing: int) (respRing: int) (wrCmdRing: int) (wrRespRing: int) =
    // Init: TUR twice (first clears unit attention), read capacity
    let tur1 = scsiTestUnitReady ()
    let tur2 = scsiTestUnitReady ()
    putS "[SCSI-BLK] TUR="
    putd tur1
    putc 47  // '/'
    putd tur2
    nl ()

    let capBuf = pageAlloc ()
    if capBuf <> 0 then
        memzero capBuf 4096
        let capOk = scsiReadCapacity capBuf
        if capOk = 1 then
            putS "[SCSI-BLK] "
            putd scsiCapBlocks
            putS " blocks x "
            putd scsiCapBlockSz
            putS "B\n"

            // Event loop: serve read + write requests
            let mutable running = 1
            while running = 1 do
                let rv = ringTryRead cmdRing
                if rv >= 0 then
                    let msg = msgAlloc 512
                    if msg <> 0 then
                        let payload = msgPayload msg
                        let ok = scsiRead rv payload scsiCapBlockSz
                        if ok = 1 then
                            let _ = ringTryWriteWake respRing msg
                            ()
                        else
                            msgRelease msg
                            let _ = ringTryWriteWake respRing 0
                            ()
                    else
                        let _ = ringTryWriteWake respRing 0
                        ()
                else
                    let wv = ringTryRead wrCmdRing
                    if wv >= 0 then
                        let cp = msgPayload wv
                        let lba = ptrRead32 cp
                        let sa = ptrRead32 (cp + 4)
                        msgRelease wv
                        let ok = scsiWrite lba sa scsiCapBlockSz
                        let _ = ringTryWriteWake wrRespRing (if ok = 1 then 1 else 0)
                        ()
                    else
                        // Block on BOTH rings — encode write addresses as negative
                        let v = sync (Choose(Wrap(Recv cmdRing, fun x -> x), Wrap(Recv wrCmdRing, fun x -> 0 - x - 1))) 0
                        if v >= 0 then
                            let msg = msgAlloc 512
                            if msg <> 0 then
                                let payload = msgPayload msg
                                let ok = scsiRead v payload scsiCapBlockSz
                                if ok = 1 then
                                    let _ = ringTryWriteWake respRing msg
                                    ()
                                else
                                    msgRelease msg
                                    let _ = ringTryWriteWake respRing 0
                                    ()
                            else
                                let _ = ringTryWriteWake respRing 0
                                ()
                        else
                            // Write command: decode address
                            let waddr = 0 - v - 1
                            let cp = msgPayload waddr
                            let lba = ptrRead32 cp
                            let sa = ptrRead32 (cp + 4)
                            msgRelease waddr
                            let ok = scsiWrite lba sa scsiCapBlockSz
                            let _ = ringTryWriteWake wrRespRing (if ok = 1 then 1 else 0)
                            ()
        else
            putS "[SCSI-BLK] Cap fail\n"

// USB MSC block device driver process
let usbBlkProc (cmdRing: int) (respRing: int) (wrCmdRing: int) (wrRespRing: int) =
    let _ = usbMscTestUnitReady ()
    let _ = usbMscTestUnitReady ()
    let capBuf = pageAlloc ()
    if capBuf <> 0 then
        memzero capBuf 4096
        let capSt = usbMscReadCapacity capBuf
        if capSt = 0 then
            let lastLba = (ptrRead8 capBuf <<< 24) ||| (ptrRead8 (capBuf + 1) <<< 16) ||| (ptrRead8 (capBuf + 2) <<< 8) ||| ptrRead8 (capBuf + 3)
            let blkSz = (ptrRead8 (capBuf + 4) <<< 24) ||| (ptrRead8 (capBuf + 5) <<< 16) ||| (ptrRead8 (capBuf + 6) <<< 8) ||| ptrRead8 (capBuf + 7)
            putS "[USB-BLK] "
            putd (lastLba + 1)
            putS " blocks x "
            putd blkSz
            putS "B\n"

            // Signal readiness and enter event loop
            usbBlkReady <- 1
            cpuMfence ()
            let mutable running = 1
            while running = 1 do
                let rv = ringTryRead cmdRing
                if rv >= 0 then
                    let msg = msgAlloc 512
                    if msg <> 0 then
                        let payload = msgPayload msg
                        let rc = usbMscRead10 rv payload blkSz
                        if rc = 0 then
                            let _ = ringTryWriteWake respRing msg
                            ()
                        else
                            msgRelease msg
                            let _ = ringTryWriteWake respRing 0
                            ()
                    else
                        let _ = ringTryWriteWake respRing 0
                        ()
                else
                    let wv = ringTryRead wrCmdRing
                    if wv >= 0 then
                        let lba = ptrRead32 jfsWrBuf
                        let sa = ptrRead32 (jfsWrBuf + 4)
                        let rc = usbMscWrite10 lba sa blkSz
                        let _ = ringTryWriteWake wrRespRing (if rc = 0 then 1 else 0)
                        ()
                    else
                        // Block on BOTH rings — encode write addresses as negative
                        let v = sync (Choose(Wrap(Recv cmdRing, fun x -> x), Wrap(Recv wrCmdRing, fun x -> 0 - x - 1))) 0
                        if v >= 0 then
                            // Read command: v = LBA
                            let msg = msgAlloc 512
                            if msg <> 0 then
                                let payload = msgPayload msg
                                let rc = usbMscRead10 v payload blkSz
                                if rc = 0 then
                                    let _ = ringTryWriteWake respRing msg
                                    ()
                                else
                                    msgRelease msg
                                    let _ = ringTryWriteWake respRing 0
                                    ()
                            else
                                let _ = ringTryWriteWake respRing 0
                                ()
                        else
                            // Write command: read params from shared buffer
                            let lba = ptrRead32 jfsWrBuf
                            let sa = ptrRead32 (jfsWrBuf + 4)
                            let rc = usbMscWrite10 lba sa blkSz
                            let _ = ringTryWriteWake wrRespRing (if rc = 0 then 1 else 0)
                            ()
        else
            putS "[USB-BLK] Cap fail\n"

// ============================================================================
// FAT32 helpers — closure-based, device-agnostic via rd/wr functions
// ============================================================================

// Read a single FAT cluster chain entry
let fatReadEntry (rd: int -> int) (fatStart: int) (cluster: int) =
    let off = cluster * 4
    let fm = rd (fatStart + off / 512)
    if fm <= 0 then -1
    else
        let v = ptrRead32 (msgPayload fm + off % 512) &&& 0x0FFFFFFF
        msgRelease fm
        v

// Compare 11-byte 8.3 names
let name83match (entryAddr: int) (nameAddr: int) : int =
    let rec cmp i =
        if i >= 11 then 1
        else if ptrRead8 (entryAddr + i) <> ptrRead8 (nameAddr + i) then 0
        else cmp (i + 1)
    cmp 0

// Fold a function over every valid directory entry in a cluster chain.
// f receives (acc, entryPtr) — entryPtr is borrowed (valid only during the call).
let dirFold (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (dirCluster: int) (init: int) (f: int -> int -> int) =
    let mutable clus = dirCluster
    let mutable acc = init
    let mutable stop = 0
    while clus >= 2 && clus < 0x0FFFFFF8 && stop = 0 do
        let sm = rd (dataStart + (clus - 2) * spc)
        if sm <= 0 then stop <- 1
        else
            let buf = msgPayload sm
            let mutable off = 0
            while off < 512 && stop = 0 do
                let b0 = ptrRead8 (buf + off)
                if b0 = 0 then stop <- 1
                else if b0 <> 0xE5 then
                    let attr = ptrRead8 (buf + off + 11)
                    if attr &&& 0x0F <> 0x0F then
                        acc <- f acc (buf + off)
                off <- off + 32
            msgRelease sm
            if stop = 0 then
                clus <- fatReadEntry rd fatStart clus
    acc

// Find file by 11-byte name. Returns (cluster, size) via captured mutables.
let mutable dirFindClus = 0
let mutable dirFindSize = 0
let dirFind (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (dirCluster: int) (name83: int) =
    dirFindClus <- 0
    dirFindSize <- 0
    let _ = dirFold rd fatStart dataStart spc dirCluster 0 (fun _ entry ->
        if dirFindClus = 0 && name83match entry name83 = 1 then
            let ch = ptrRead16 (entry + 20) &&& 0xFFFF
            let cl = ptrRead16 (entry + 26) &&& 0xFFFF
            dirFindClus <- (ch <<< 16) ||| cl
            dirFindSize <- ptrRead32 (entry + 28)
        0)
    ()

// Read file data into a page buffer. Returns bytes read or -1 on error.
let fatReadFile (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (fileClus: int) (fileSize: int) (outBuf: int) =
    let rec readClusters clus bytesLeft outOff =
        if clus < 2 || clus >= 0x0FFFFFF8 || bytesLeft <= 0 then fileSize - bytesLeft
        else
            let rec readSectors si ok =
                if si >= spc || ok = 0 then ok
                else
                    let secLba = dataStart + (clus - 2) * spc + si
                    let sm = rd secLba
                    if sm <= 0 then 0
                    else
                        let p = msgPayload sm
                        let copyLen = if bytesLeft - si * 512 < 512 then bytesLeft - si * 512 else 512
                        let rec copyBytes bi =
                            if bi >= copyLen then ()
                            else
                                ptrWrite8 (outBuf + outOff + si * 512 + bi) (ptrRead8 (p + bi))
                                copyBytes (bi + 1)
                        copyBytes 0
                        msgRelease sm
                        readSectors (si + 1) 1
            let ok = readSectors 0 1
            if ok = 0 then -1
            else
                let nextClus = fatReadEntry rd fatStart clus
                readClusters nextClus (bytesLeft - spc * 512) (outOff + spc * 512)
    readClusters fileClus fileSize 0

// ============================================================================
// FAT32 write primitives
// ============================================================================

// Read-modify-write a FAT entry. Writes to all FAT copies.
let fatWriteEntry (rd: int -> int) (wr: int -> int -> int) (fatStart: int) (fatSz32: int) (numFats: int) (cluster: int) (value: int) =
    let fatOff = cluster * 4
    let secInFat = fatOff / 512
    let entOff = fatOff % 512
    let fm = rd (fatStart + secInFat)
    if fm <= 0 then 0
    else
        let buf = msgPayload fm
        let old = ptrRead32 (buf + entOff)
        ptrWrite32 (buf + entOff) ((old &&& 0xF0000000) ||| (value &&& 0x0FFFFFFF))
        let rec writeFats i ok =
            if i >= numFats || ok = 0 then ok
            else writeFats (i + 1) (wr (fatStart + i * fatSz32 + secInFat) buf)
        let result = writeFats 0 1
        msgRelease fm
        result

// Find free cluster (FAT entry == 0), mark as end-of-chain (0x0FFFFFFF).
let fatAllocCluster (rd: int -> int) (wr: int -> int -> int) (fatStart: int) (fatSz32: int) (numFats: int) =
    let rec scanSectors sec =
        if sec >= fatSz32 then -1
        else
            let fm = rd (fatStart + sec)
            if fm <= 0 then -1
            else
                let buf = msgPayload fm
                let rec scanEntries off =
                    if off >= 512 then -1
                    else
                        let cluster = (sec * 512 + off) / 4
                        if cluster >= 2 && ptrRead32 (buf + off) &&& 0x0FFFFFFF = 0 then cluster
                        else scanEntries (off + 4)
                let found = scanEntries 0
                msgRelease fm
                if found >= 2 then
                    let ok = fatWriteEntry rd wr fatStart fatSz32 numFats found 0x0FFFFFFF
                    if ok = 1 then found else -1
                else scanSectors (sec + 1)
    scanSectors 0

// Find free directory entry slot (first byte 0x00 or 0xE5).
// Returns (sectorLBA, offsetInSector) via captured mutables.
let mutable dirSlotLba = 0
let mutable dirSlotOff = 0
let dirFindFreeSlot (rd: int -> int) (fatStart: int) (dataStart: int) (spc: int) (dirCluster: int) =
    dirSlotLba <- 0
    dirSlotOff <- 0
    let rec walkClusters clus =
        if clus < 2 || clus >= 0x0FFFFFF8 then 0
        else
            let secLba = dataStart + (clus - 2) * spc
            let sm = rd secLba
            if sm <= 0 then 0
            else
                let buf = msgPayload sm
                let rec scan off =
                    if off >= 512 then -1
                    else
                        let b0 = ptrRead8 (buf + off)
                        if b0 = 0 || b0 = 0xE5 then off
                        else scan (off + 32)
                let found = scan 0
                msgRelease sm
                if found >= 0 then
                    dirSlotLba <- secLba
                    dirSlotOff <- found
                    1
                else walkClusters (fatReadEntry rd fatStart clus)
    walkClusters dirCluster

// Create a 32-byte directory entry at dirSlotLba/dirSlotOff
let dirWriteEntry (rd: int -> int) (wr: int -> int -> int) (name83: int) (fileSize: int) (firstClus: int) =
    let sm = rd dirSlotLba
    if sm <= 0 then 0
    else
        let buf = msgPayload sm
        let e = buf + dirSlotOff
        // Copy 11-byte name
        let rec cpName i =
            if i >= 11 then ()
            else
                ptrWrite8 (e + i) (ptrRead8 (name83 + i))
                cpName (i + 1)
        cpName 0
        ptrWrite8 (e + 11) 0x20  // ATTR_ARCHIVE
        // Zero reserved bytes
        let rec zr i =
            if i >= 20 then ()
            else (ptrWrite8 (e + i) 0; zr (i + 1))
        zr 12
        // Cluster high word
        ptrWrite16 (e + 20) ((firstClus >>> 16) &&& 0xFFFF)
        // Zero time/date fields at 22..25
        ptrWrite16 (e + 22) 0
        ptrWrite16 (e + 24) 0
        // Cluster low word
        ptrWrite16 (e + 26) (firstClus &&& 0xFFFF)
        // File size
        ptrWrite32 (e + 28) fileSize
        // Write sector back
        let ok = wr dirSlotLba buf
        msgRelease sm
        ok

// Top-level create-file: allocate clusters, write data, create dir entry
let fatWriteFile (rd: int -> int) (wr: int -> int -> int) (fatStart: int) (fatSz32: int) (numFats: int) (dataStart: int) (spc: int) (rootClus: int) (name83: int) (data: int) (dataLen: int) =
    // Allocate clusters and write data sector by sector
    let rec allocAndWrite bytesLeft dataOff prevClus firstClus =
        if bytesLeft <= 0 then firstClus
        else
            let c = fatAllocCluster rd wr fatStart fatSz32 numFats
            if c < 2 then -1
            else
                let firstClus2 = if firstClus = 0 then c else firstClus
                if prevClus > 0 then
                    let _ = fatWriteEntry rd wr fatStart fatSz32 numFats prevClus c
                    ()
                // Write cluster's sectors (spc sectors, but only fill what we have)
                let rec writeSectors si ok =
                    if si >= spc || ok = 0 then ok
                    else
                        let secBytes = bytesLeft - si * 512
                        if secBytes <= 0 then ok
                        else
                            let lba = dataStart + (c - 2) * spc + si
                            // Prepare a 512-byte sector buffer
                            let sbuf = pageAlloc ()
                            if sbuf = 0 then 0
                            else
                                memzero sbuf 512
                                let copyLen = if secBytes < 512 then secBytes else 512
                                memcpy sbuf (data + dataOff + si * 512) copyLen
                                let wok = wr lba sbuf
                                wok
                let wok = writeSectors 0 1
                if wok = 0 then -1
                else allocAndWrite (bytesLeft - spc * 512) (dataOff + spc * 512) c firstClus2
    let firstClus = allocAndWrite dataLen 0 0 0
    if firstClus >= 2 then
        let fok = dirFindFreeSlot rd fatStart dataStart spc rootClus
        if fok = 1 then
            dirWriteEntry rd wr name83 dataLen firstClus
        else 0
    else 0

// FAT32 filesystem process — all state is local (supports multiple instances)
let fat32Proc (tag: string) (cmdRing: int) (respRing: int) (wrCmdRing: int) (wrRespRing: int) =
    let rd = fun lba -> blkRead cmdRing respRing lba
    let wr = fun lba src -> blkWrite wrCmdRing wrRespRing lba src

    // Read BPB (sector 0)
    let msg0 = rd 0
    if msg0 > 0 then
        let bpb = msgPayload msg0
        let spc = ptrRead8 (bpb + 13)
        let reserved = ptrRead16 (bpb + 14) &&& 0xFFFF
        let numFats = ptrRead8 (bpb + 16)
        let fatSz32 = ptrRead32 (bpb + 36)
        let rootClus = ptrRead32 (bpb + 44)
        let fatStart = reserved
        let dataStart = reserved + numFats * fatSz32
        msgRelease msg0

        putS "[FAT32] "
        putS tag
        putS " spc="
        putd spc
        putS " fat="
        putd fatStart
        putS " data="
        putd dataStart
        putS " root="
        putd rootClus
        nl ()

        // --- List root directory ---
        putS "[FAT32] "
        putS tag
        putS " dir:\n"
        let _ = dirFold rd fatStart dataStart spc rootClus 0 (fun _ entry ->
            let mutable ni = 0
            while ni < 11 do
                putc (ptrRead8 (entry + ni))
                ni <- ni + 1
            putc 32
            let ch = ptrRead16 (entry + 20) &&& 0xFFFF
            let cl = ptrRead16 (entry + 26) &&& 0xFFFF
            putd ((ch <<< 16) ||| cl); putc 32; putd (ptrRead32 (entry + 28)); nl ()
            0)

        // --- Read HELLO.TXT ---
        // Build "HELLO   TXT" in a temp buffer
        let helloName = pageAlloc ()
        if helloName <> 0 then
            ptrWrite8 helloName 0x48        // H
            ptrWrite8 (helloName + 1) 0x45  // E
            ptrWrite8 (helloName + 2) 0x4C  // L
            ptrWrite8 (helloName + 3) 0x4C  // L
            ptrWrite8 (helloName + 4) 0x4F  // O
            ptrWrite8 (helloName + 5) 0x20  // space
            ptrWrite8 (helloName + 6) 0x20
            ptrWrite8 (helloName + 7) 0x20
            ptrWrite8 (helloName + 8) 0x54  // T
            ptrWrite8 (helloName + 9) 0x58  // X
            ptrWrite8 (helloName + 10) 0x54 // T

            dirFind rd fatStart dataStart spc rootClus helloName
            if dirFindClus > 0 then
                let outBuf = pageAlloc ()
                if outBuf <> 0 then
                    memzero outBuf 4096
                    let bytesRead = fatReadFile rd fatStart dataStart spc dirFindClus dirFindSize outBuf
                    if bytesRead >= 0 then
                        putS "[FAT32] "
                        putS tag
                        putS " HELLO.TXT ("
                        putd dirFindSize
                        putS "B): "
                        let rec printChars fi =
                            if fi < dirFindSize && fi < 80 then
                                putc (ptrRead8 (outBuf + fi))
                                printChars (fi + 1)
                        printChars 0
                        nl ()
                    else
                        putS "[FAT32] "
                        putS tag
                        putS " read error\n"
            else
                putS "[FAT32] "
                putS tag
                putS " file not found\n"

            // --- Create WORLD.TXT ---
            // Build "WORLD   TXT" 8.3 name
            let worldName = helloName + 16
            ptrWrite8 worldName 0x57        // W
            ptrWrite8 (worldName + 1) 0x4F  // O
            ptrWrite8 (worldName + 2) 0x52  // R
            ptrWrite8 (worldName + 3) 0x4C  // L
            ptrWrite8 (worldName + 4) 0x44  // D
            ptrWrite8 (worldName + 5) 0x20  // space
            ptrWrite8 (worldName + 6) 0x20
            ptrWrite8 (worldName + 7) 0x20
            ptrWrite8 (worldName + 8) 0x54  // T
            ptrWrite8 (worldName + 9) 0x58  // X
            ptrWrite8 (worldName + 10) 0x54 // T

            let worldData = "hello from fat32 write"
            let worldAddr = objAddr worldData + 16  // skip header + charCount to UTF-8 bytes
            let worldLen = 22
            let wResult = fatWriteFile rd wr fatStart fatSz32 numFats dataStart spc rootClus worldName worldAddr worldLen
            if wResult > 0 then
                putS "[FAT32] "
                putS tag
                putS " created WORLD.TXT\n"
            else
                putS "[FAT32] "
                putS tag
                putS " write failed\n"

            // --- Re-list directory ---
            putS "[FAT32] "
            putS tag
            putS " dir2:\n"
            let _ = dirFold rd fatStart dataStart spc rootClus 0 (fun _ entry ->
                let rec putName i = if i < 11 then (putc (ptrRead8 (entry + i)); putName (i + 1))
                putName 0; putc 32
                let ch = ptrRead16 (entry + 20) &&& 0xFFFF
                let cl = ptrRead16 (entry + 26) &&& 0xFFFF
                putd ((ch <<< 16) ||| cl); putc 32; putd (ptrRead32 (entry + 28)); nl ()
                0)

            // --- Re-read WORLD.TXT to verify ---
            dirFind rd fatStart dataStart spc rootClus worldName
            if dirFindClus > 0 then
                let outBuf2 = pageAlloc ()
                if outBuf2 <> 0 then
                    memzero outBuf2 4096
                    let bytesRead2 = fatReadFile rd fatStart dataStart spc dirFindClus dirFindSize outBuf2
                    if bytesRead2 >= 0 then
                        putS "[FAT32] "
                        putS tag
                        putS " WORLD.TXT ("
                        putd dirFindSize
                        putS "B): "
                        let rec printChars2 fi =
                            if fi < dirFindSize && fi < 80 then
                                putc (ptrRead8 (outBuf2 + fi))
                                printChars2 (fi + 1)
                        printChars2 0
                        nl ()
                    else
                        putS "[FAT32] "
                        putS tag
                        putS " read error\n"
            else
                putS "[FAT32] "
                putS tag
                putS " WORLD.TXT not found\n"

#load "jfs.fsx"

// ============================================================================
// SMP: Collect sleep deadlines (moved here so AP/BSP scheduler can use it)
// ============================================================================

let collectSleepDeadlines () =
    let mutable pi = 1
    while pi < maxProcs do
        let d = procDesc pi
        let st = ptrRead64 (d + procState)
        if st = PROC_SLEEPING then
            let deadline = ptrRead64 (d + procWakeDeadline)
            if deadline > 0 then
                ptrWrite64 (d + procWakeDeadline) 0
                timerInsert deadline pi
        pi <- pi + 1

// ============================================================================
// SMP: AP entry function
// ============================================================================

let mutable apSchedCount = 0  // count of AP-scheduled process switches

// Flag at fixed address 0x8300: 0 = APs wait, 1 = APs may schedule
let apReadyFlag = 0x8300

let apEntry () =
    lapicInit ()
    let cpuId = getLapicId ()
    setMyPid 0
    // Store AP's context pointer in per-CPU table
    ptrWrite64 (perCpuTable + cpuId * perCpuEntrySize + 32) (ctxSelfAddr ())
    putS "[AP] CPU "
    putd cpuId
    putS " online\n"
    // Wait for BSP to finish init before scheduling
    while ptrRead64 apReadyFlag = 0 do
        cpuPause ()
    putS "[AP] sched start cpu="; putd cpuId; nl ()
    // AP scheduler loop — uses while loop (not let rec) to avoid closure allocation on AP heap
    let mutable apRunning = 1
    while apRunning = 1 do
        // Check if sync transferred schedLock to us via per-CPU flag at offset 40
        let hasLock = ptrRead32 (perCpuTable + cpuId * perCpuEntrySize + 40)
        if hasLock = 1 then
            ptrWrite32 (perCpuTable + cpuId * perCpuEntrySize + 40) 0
        else
            spinLock schedLock
        // Convert YIELDING→READY (state is now fully saved by processSwitch)
        let mutable yi = 1
        while yi < maxProcs do
            if ptrRead64 (procDesc yi + procState) = PROC_YIELDING then
                ptrWrite64 (procDesc yi + procState) PROC_READY
            yi <- yi + 1
        checkTimers ()
        let next = findNextReady ()
        if next <> -1 then
            apSchedCount <- apSchedCount + 1
            if apSchedCount < 0 then
                putS "[AP] d="; putd next; nl ()
            let save = perCpuTable + cpuId * perCpuEntrySize + 8
            ptrWrite64 (procDesc next + procState) PROC_RUNNING
            setMyPid next
            let nextCtx = ptrRead64 (procDesc next + procCtxPtr)
            spinUnlock schedLock
            processSwitch save (procDesc next + procSaveRSP) nextCtx
            // Resume: immediately re-enter loop (do NOT HLT — sync may have transferred lock)
            ()
        else
            spinUnlock schedLock
            lapicOneShot 100000  // short wakeup to check for READY processes
            cpuSti ()
            cpuHlt ()
            cpuCli ()

// ============================================================================
// SMP: AP trampoline and boot
// ============================================================================

// Busy-wait loop for INIT-SIPI-SIPI delays
let busyWait (count: int) =
    let mutable i = 0
    while i < count do
        i <- i + 1

// Write the AP trampoline at physical 0x8000
// Memory layout:
//   0x8000: 16-bit real mode code
//   0x8040: 32-bit protected mode code
//   0x8080: 64-bit long mode entry
//   0x8200: GDT (8 entries)
//   0x8240: GDT pointer
//   0x8250: BSP CR3 (8 bytes)
//   0x8258: AP closure address (8 bytes)
//   0x8260: AP ready counter (8 bytes)
//   0x8268: IDTR address (8 bytes)
//   0x8280: per-AP stack tops (8 bytes × maxCpus)
//   0x82C0: per-AP context ptrs (8 bytes × maxCpus)
let writeApTrampoline () =
    // Zero the page first
    memzero 0x8000 4096

    // --- 16-bit real mode code at 0x8000 ---
    // cli; xor ax,ax; mov ds,ax; lgdt [0x8240]; mov eax,cr0; or al,1; mov cr0,eax; jmp 0x08:0x8040
    let code16 = [| 0xFA;                           // cli
                    0x31; 0xC0;                     // xor ax, ax
                    0x8E; 0xD8;                     // mov ds, ax
                    0x66; 0x0F; 0x01; 0x16; 0x40; 0x82; // lgdt [0x8240] (32-bit operand)
                    0x0F; 0x20; 0xC0;               // mov eax, cr0
                    0x0C; 0x01;                     // or al, 1
                    0x0F; 0x22; 0xC0;               // mov cr0, eax
                    0xEA; 0x40; 0x80; 0x08; 0x00 |] // jmp far 0x0008:0x8040
    let mutable i = 0
    while i < Array.length code16 do
        ptrWrite8 (0x8000 + i) code16.[i]
        i <- i + 1

    // --- 32-bit protected mode code at 0x8040 ---
    let code32 = [| 0x66; 0xB8; 0x10; 0x00;        // mov ax, 0x10
                    0x8E; 0xD8;                     // mov ds, ax
                    0x8E; 0xC0;                     // mov es, ax
                    0x8E; 0xD0;                     // mov ss, ax
                    0x0F; 0x20; 0xE0;               // mov eax, cr4
                    0x83; 0xC8; 0x20;               // or eax, 0x20 (PAE)
                    0x0F; 0x22; 0xE0;               // mov cr4, eax
                    0xA1; 0x50; 0x82; 0x00; 0x00;   // mov eax, [0x8250] (BSP CR3)
                    0x0F; 0x22; 0xD8;               // mov cr3, eax
                    0xB9; 0x80; 0x00; 0x00; 0xC0;   // mov ecx, 0xC0000080
                    0x0F; 0x32;                     // rdmsr
                    0x0D; 0x00; 0x01; 0x00; 0x00;   // or eax, 0x100 (LME)
                    0x0F; 0x30;                     // wrmsr
                    0x0F; 0x20; 0xC0;               // mov eax, cr0
                    0x0D; 0x00; 0x00; 0x00; 0x80;   // or eax, 0x80000000 (PG)
                    0x0F; 0x22; 0xC0;               // mov cr0, eax
                    0xEA; 0x80; 0x80; 0x00; 0x00; 0x38; 0x00 |] // jmp far 0x0038:0x8080
    i <- 0
    while i < Array.length code32 do
        ptrWrite8 (0x8040 + i) code32.[i]
        i <- i + 1

    // --- 64-bit long mode code at 0x8080 ---
    let code64 = [| 0xB8; 0x10; 0x00; 0x00; 0x00;  // mov eax, 0x10
                    0x8E; 0xD8;                     // mov ds, ax
                    0x8E; 0xD0;                     // mov ss, ax
                    // Read LAPIC ID
                    0x67; 0xA1; 0x20; 0x00; 0xE0; 0xFE; // mov eax, [0xFEE00020]
                    0xC1; 0xE8; 0x18;               // shr eax, 24
                    // Load per-AP stack
                    0xB9; 0x80; 0x82; 0x00; 0x00;   // mov ecx, 0x8280
                    0x48; 0x8B; 0x24; 0xC1;         // mov rsp, [rcx + rax*8]
                    // Load per-AP context
                    0xB9; 0xC0; 0x82; 0x00; 0x00;   // mov ecx, 0x82C0
                    0x4C; 0x8B; 0x34; 0xC1;         // mov r14, [rcx + rax*8]
                    // Load alloc ptr from context
                    0x4D; 0x8B; 0x26;               // mov r12, [r14]
                    // Increment AP ready counter atomically
                    0xF0; 0x48; 0xFF; 0x04; 0x25; 0x60; 0x82; 0x00; 0x00; // lock inc qword [0x8260]
                    // Load IDTR address and load IDT
                    0xB8; 0x68; 0x82; 0x00; 0x00;   // mov eax, 0x8268
                    0x48; 0x8B; 0x00;               // mov rax, [rax]
                    0x0F; 0x01; 0x18;               // lidt [rax]
                    // Load AP closure address
                    0xB8; 0x58; 0x82; 0x00; 0x00;   // mov eax, 0x8258
                    0x48; 0x8B; 0x18;               // mov rbx, [rax]
                    // Enable interrupts
                    0xFB;                           // sti
                    // Call closure: mov rdi,rbx; mov r11,[rdi+8]; push rbp; mov rbp,rsp; call r11; hlt; jmp
                    0x48; 0x89; 0xDF;               // mov rdi, rbx
                    0x4C; 0x8B; 0x5F; 0x08;         // mov r11, [rdi+8]
                    0x55;                           // push rbp
                    0x48; 0x89; 0xE5;               // mov rbp, rsp
                    0x41; 0xFF; 0xD3;               // call r11
                    0xF4;                           // hlt
                    0xEB; 0xFD |]                   // jmp $-1
    i <- 0
    while i < Array.length code64 do
        ptrWrite8 (0x8080 + i) code64.[i]
        i <- i + 1

    // --- GDT at 0x8200 ---
    // Entry 0: null
    ptrWrite64 0x8200 0
    // Entry 1 (0x08): 32-bit code segment
    ptrWrite8 0x8208 0xFF; ptrWrite8 0x8209 0xFF   // limit 0-15
    ptrWrite8 0x820A 0; ptrWrite8 0x820B 0          // base 0-15
    ptrWrite8 0x820C 0                               // base 16-23
    ptrWrite8 0x820D 0x9A                            // access: present, exec/read
    ptrWrite8 0x820E 0xCF                            // flags: G=1, D=1, limit 16-19=F
    ptrWrite8 0x820F 0                               // base 24-31
    // Entry 2 (0x10): data segment
    ptrWrite8 0x8210 0xFF; ptrWrite8 0x8211 0xFF
    ptrWrite8 0x8212 0; ptrWrite8 0x8213 0
    ptrWrite8 0x8214 0
    ptrWrite8 0x8215 0x92                            // access: present, read/write
    ptrWrite8 0x8216 0xCF
    ptrWrite8 0x8217 0
    // Entries 3-6: null (already zeroed)
    // Entry 7 (0x38): 64-bit code segment
    ptrWrite8 0x8238 0; ptrWrite8 0x8239 0
    ptrWrite8 0x823A 0; ptrWrite8 0x823B 0
    ptrWrite8 0x823C 0
    ptrWrite8 0x823D 0x9A                            // access: present, exec/read
    ptrWrite8 0x823E 0x20                            // flags: L=1 (64-bit), D=0
    ptrWrite8 0x823F 0

    // --- GDT pointer at 0x8240 ---
    ptrWrite16 0x8240 63           // limit (8 entries × 8 - 1)
    ptrWrite32 0x8242 0x8200       // base

let bootAPs () =
    let cr3 = cpuReadCr3 ()
    writeApTrampoline ()

    // Store BSP's CR3 for APs
    ptrWrite64 0x8250 cr3
    // Store AP ready counter = 0
    ptrWrite64 0x8260 0
    // Ensure AP ready flag is clear (APs wait for BSP to signal)
    ptrWrite64 apReadyFlag 0
    // Store IDTR address (same as BSP's: isrStubPage + 256)
    ptrWrite64 0x8268 (isrStubPage + 256)

    // Create AP entry closure and store its address
    let closureAddr = objAddr (fun () -> apEntry ())
    ptrWrite64 0x8258 closureAddr

    // Allocate per-AP stacks and contexts
    let mutable cpu = 1
    while cpu < maxCpus do
        let stack = pageAllocContiguous 4  // 16KB per AP scheduler stack
        let ctx = pageAllocContiguous 1
        if ctx <> 0 then
            memzero ctx 4096
            // AP heap: 64 pages (256KB) — closures capture many module globals
            let apHeapPages = 64
            let apHeap = pageAllocContiguous apHeapPages
            if apHeap <> 0 then
                ptrWrite64 (ctx + ctxAllocPtr) apHeap
                ptrWrite64 (ctx + ctxAllocEnd) (apHeap + apHeapPages * 4096)
            // Copy shared tables from BSP context
            let copyCtxField off = ptrWrite64 (ctx + off) (ctxRead64 off)
            copyCtxField ctxTypeDescTable; copyCtxField ctxTypeDescCount
            copyCtxField ctxStackMapTable; copyCtxField ctxStackMapCount
            copyCtxField ctxFuncTableBase; copyCtxField ctxFuncTableCount
            copyCtxField ctxBuiltinTableBase; copyCtxField ctxBuiltinTableCount
            copyCtxField ctxFuncGcInfoBase; copyCtxField ctxFuncGcInfoCount
            copyCtxField ctxCodeBaseAddr; copyCtxField ctxGcTrampoline
        // Store stack top and context for this AP
        if stack <> 0 then
            ptrWrite64 (0x8280 + cpu * 8) (stack + 4 * 4096)  // stack top
        if ctx <> 0 then
            ptrWrite64 (0x82C0 + cpu * 8) ctx
        cpu <- cpu + 1

    // Send INIT IPI to all APs (broadcast excluding self)
    // ICR format: bits 18-19 = dest shorthand (11=all-excl-self)
    //             bits 10-8 = delivery mode (101=INIT)
    //             bit 14 = level (1=assert)
    ptrWrite32 (lapicBase + 0x300) 0x000C4500
    busyWait 10000000  // ~10ms delay

    // Send first SIPI: vector 0x08 → start addr = 0x8000
    // delivery mode = 110 (Startup), vector = 0x08
    ptrWrite32 (lapicBase + 0x300) 0x000C4608
    busyWait 1000000   // ~200μs delay

    // Send second SIPI (per Intel spec)
    ptrWrite32 (lapicBase + 0x300) 0x000C4608
    busyWait 1000000

    // Wait for APs to report ready
    let mutable ready = ptrRead64 0x8260
    let mutable timeout = 100000000
    while ready < (maxCpus - 1) && timeout > 0 do
        cpuPause ()
        ready <- ptrRead64 0x8260
        timeout <- timeout - 1
    putS "[SMP] "
    putd (ready + 1)
    putS " CPUs online\n"

// ============================================================================
// Kernel main
// ============================================================================

// --- Init UART ---
uartInit ()
putS "[fsc] "
putS "Booting...\n"

// --- Disable legacy PIC ---
picDisable ()
putS "[PIC] Disabled\n"

// --- Init page allocator ---
pageInit ()
putS "[PAGE] "
putd freePages
putS " free pages\n"

// --- PCI scan ---
putS "[PCI] Bus scan:\n"
pciScan ()

// --- BGA framebuffer ---
bgaFind ()
if bgaFound = 1 then
    putS "[VGA] bar0="
    putx32 bgaFbAddr
    nl ()
    bgaSetMode bgaFbAddr 640 480
    putS "[VGA] 640x480x32\n"
    bgaDrawTestBars ()
    putS "[VGA] Test bars\n"
else
    putS "[VGA] Not found\n"

// --- Find virtio-blk ---
virtioBlkFind ()
if vblkFound = 1 then
    putS "[BLK] Found bar0="
    putx32 vblkBar0
    nl ()
    pciEnableBusMaster vblkBus vblkDev vblkFunc

    // Reset device
    let nb = vblkBar0
    portOut8 (nb + 0x12) 0       // reset
    portOut8 (nb + 0x12) 1       // ACKNOWLEDGE
    portOut8 (nb + 0x12) 3       // ACKNOWLEDGE + DRIVER

    // Read and accept features
    let _ = portIn32 (nb + 0x00)
    portOut32 (nb + 0x04) 0      // accept no optional features

    // Init queue
    virtioBlkInitQueue ()
    putS "[BLK] Queue sz="
    putd vqSize
    nl ()

    // DRIVER_OK
    portOut8 (nb + 0x12) 7

    // Read sector 0 (MBR / FAT boot sector)
    let sectorBuf = pageAlloc ()
    if sectorBuf <> 0 then
        let rc = virtioBlkRead 0 sectorBuf
        if rc = 1 then
            putS "[BLK] Sector 0: "
            // Print first 16 bytes as hex
            let mutable i = 0
            while i < 16 do
                putx8 (ptrRead8 (sectorBuf + i))
                putc 32
                i <- i + 1
            nl ()

            // Check for FAT signature at offset 510: 0x55 0xAA
            let sig0 = ptrRead8 (sectorBuf + 510)
            let sig1 = ptrRead8 (sectorBuf + 511)
            if sig0 = 0x55 && sig1 = 0xAA then
                putS "[BLK] Valid boot sig\n"
            else
                putS "[BLK] No boot sig\n"
        else
            putS "[BLK] Read failed\n"
    else
        putS "[BLK] No mem\n"
else
    putS "[BLK] Not found\n"

// --- Init generalized virtqueue context (needed before SCSI/NET init) ---
if vqCtxBase = 0 then
    vqCtxBase <- pageAllocContiguous 1
    if vqCtxBase <> 0 then
        memzero vqCtxBase 4096

// --- Find and init virtio-scsi ---
virtioScsiFind ()
if vscsiFound = 1 then
    putS "[SCSI] Found bar0="
    putx32 vscsiBar0
    nl ()
    virtioScsiInit ()
else
    putS "[SCSI] Not found\n"

// --- Read current CS for IDT entries ---
currentCS <- cpuReadCS ()

// --- Init LAPIC ---
lapicInit ()
putS "[LAPIC] Init\n"

// --- Init IDT ---
idtInit ()
putS "[IDT] Init\n"

// --- Calibrate TSC ---
calibrateTsc ()
putS "[TSC] "
putd tscPerLapicX256
putS " rx256\n"

// --- LAPIC timer test: fire one-shot, verify HLT wakes up ---
let timerTestTsc0 = cpuRdtsc ()
lapicOneShot 1000000
cpuSti ()
cpuHlt ()
cpuCli ()
let timerTestTsc1 = cpuRdtsc ()
putS "[TMR] "
putd (timerTestTsc1 - timerTestTsc0)
putS " tsc\n"

// --- Init process table ---
procTableInit ()
putS "[PROC] Init\n"

// --- Init per-CPU state and locks ---
perCpuInit ()
setMyPid 0  // BSP is PID 0
putS "[SMP] Per-CPU init\n"

// --- Init timer queue ---
timerInit ()

// --- Find and init virtio-GPU ---
vgpuFind ()
if vgpuFound = 1 then
    putS "[GPU] Found\n"
    vgpuInit ()
else
    putS "[GPU] Not found\n"

// --- Find and init virtio-net ---
virtioNetFind ()
if vnetFound = 1 then
    putS "[NET] Found bar0="
    putx32 vnetBar0
    nl ()

    // Allocate notification page
    notifyPage <- pageAllocContiguous 1
    if notifyPage <> 0 then
        memzero notifyPage 4096
        vnetRxFlag <- notifyPage  // RX flag at notifyPage+0

    // Set up MSI-X ISR stubs (needs isrStubPage from IDT init)
    msixIsrSetup vnetRxFlag

    // Init device (queues, MSI-X, DRIVER_OK, read MAC)
    virtioNetInit ()
else
    putS "[NET] Not found\n"

// --- Find and init xHCI USB controller ---
xhciPciScan ()
if xhciFound = 1 then
    putS "[XHCI] Found bar="
    putx32 (xhciBar &&& 0xFFFFFFFF)
    nl ()
    xhciInit ()
    xhciEnumeratePorts ()
else
    putS "[XHCI] Not found\n"

// --- Direct ptrWrite32/ptrRead32 test ---
putS "[P32] "
let p32buf = pageAllocContiguous 1
ptrWrite32 p32buf 0xAA
ptrWrite32 (p32buf + 4) 0xBB
ptrWrite32 (p32buf + 8) 0xCC
let p32_v0 = ptrRead32 p32buf
let p32_v1 = ptrRead32 (p32buf + 4)
let p32_v2 = ptrRead32 (p32buf + 8)
putd p32_v0; putc 32; putd p32_v1; putc 32; putd p32_v2; nl ()
// Expected: [P32] 170 187 204

// --- Direct ring buffer test (no DU) ---
putS "[RB] "
let rb_test = ringCreate 16
let _ = ringTryWrite rb_test 111
let _ = ringTryWrite rb_test 222
let _ = ringTryWrite rb_test 333
let rb_v1 = ringTryRead rb_test
let rb_v2 = ringTryRead rb_test
let rb_v3 = ringTryRead rb_test
let rb_v4 = ringTryRead rb_test
putd rb_v1; putc 32; putd rb_v2; putc 32; putd rb_v3; putc 32; putd rb_v4; nl ()
// Expected: [RB] 111 222 333 -1

// --- CML test (raw memory ring buffers) ---
putS "[CML] "

// Test 1: Always
let cml1 = trySync (Always 42)
putd cml1
putc 32

// Test 2: Never
let cml2 = trySync Never
putd cml2
putc 32

// Test 3: Choose(Never, Always 99)
let cml3 = trySync (Choose(Never, Always 99))
putd cml3
putc 32

// Test 4: Channel recv/send via CML (raw memory ring buffers)
let ch1 = ringCreate 16
let _ = ringTryWrite ch1 100
let _ = ringTryWrite ch1 200

let cml4 = trySync (Recv ch1)
putd cml4
putc 32

let cml5 = trySync (Recv ch1)
putd cml5
putc 32

// Test 5: Send event
let ch2 = ringCreate 16
let cml6 = trySync (Send(ch2, 77))
putd cml6
putc 32

let cml7 = trySync (Recv ch2)
putd cml7
putc 32

// Test 6: Wrap (closure in DU)
let cml8 = trySync (Wrap(Always 10, fun x -> x * 3))
putd cml8
putc 32

// Test 7: Complex composition
let ch3 = ringCreate 16
let _ = ringTryWrite ch3 7
let cml9 = trySync (Wrap(Choose(Recv ch1, Recv ch3), fun x -> x + 1000))
putd cml9
putc 32

// Test 8: Nested choose
let ch4 = ringCreate 16
let _ = ringTryWrite ch4 55
let cml10 = trySync (Choose(Choose(Recv ch1, Recv ch2), Choose(Recv ch3, Recv ch4)))
putd cml10
nl ()

// Expected: 42 -1 99 100 200 77 77 30 1007 55

// --- Ref-counted message buffer tests ---
putS "[MSG] "

// Test 1: alloc, write, read payload
let m1 = msgAlloc 16
msgWriteI32 m1 0 1234
msgWriteI32 m1 4 5678
let m1_v0 = msgReadI32 m1 0
let m1_v1 = msgReadI32 m1 4
let m1_rc = msgRefCount m1
putd m1_v0; putc 32; putd m1_v1; putc 32; putd m1_rc; putc 32
// Expected: 1234 5678 1 ...

// Test 2: send msg through ring buffer, recv, read payload
let msgCh = ringCreate 16
let m2 = msgAlloc 8
msgWriteI32 m2 0 4242
let _ = ringTryWrite msgCh m2
let m2_recv = ringTryRead msgCh
let m2_val = msgReadI32 m2_recv 0
putd m2_val; putc 32
// Expected: ... 4242 ...

// Test 3: addRef + multi-consumer
let m3 = msgAlloc 8
msgWriteI32 m3 0 999
msgAddRef m3  // refcount = 2
let chA = ringCreate 16
let chB = ringCreate 16
let _ = ringTryWrite chA m3
let _ = ringTryWrite chB m3
let m3a = ringTryRead chA
let m3b = ringTryRead chB
let m3a_val = msgReadI32 m3a 0
let m3b_val = msgReadI32 m3b 0
msgRelease m3a  // refcount 2 -> 1
let m3_rc_after = msgRefCount m3a
putd m3a_val; putc 32; putd m3b_val; putc 32; putd m3_rc_after; putc 32
msgRelease m3b  // refcount 1 -> 0 (freed to slab)
// Expected: ... 999 999 1 ...

// Test 4: slab reclaim — alloc, release, alloc should reuse same address
let m4 = msgAlloc 8
let m4_addr = m4
msgRelease m4  // freed to slab
let m5 = msgAlloc 8  // should reuse m4's slot
let m5_reused = if m5 = m4_addr then 1 else 0
putd m5_reused; putc 32
// Expected: ... 1 ...

// Test 5: CML with message buffers
let cmlCh = ringCreate 16
let m6 = msgAlloc 8
msgWriteI32 m6 0 7777
let cml_send = trySync (Send(cmlCh, m6))
let cml_recv_msg = trySync (Recv cmlCh)
let cml_msg_val = msgReadI32 cml_recv_msg 0
msgRelease cml_recv_msg
putd cml_msg_val
nl ()
// Expected: ... 7777
// Full line: [MSG] 1234 5678 1 4242 999 999 1 1 7777

// Pre-allocate message arena (16 pages = 64KB) to avoid pageAlloc contention
let arenaPool = pageAllocContiguous 16
if arenaPool <> 0 then
    msgArenaBase <- arenaPool
    msgArenaOff <- arenaPool
    msgArenaEnd <- arenaPool + 16 * 4096

// --- Spawn test ---
let testRb = ringCreate 16

let pid1 = spawn (fun () ->
    let _ = ringTryWrite testRb 42
    let _ = ringTryWrite testRb 99
    ()
)
putS "[SPAWN] "
putS "pid="
putd pid1
nl ()

// --- Timed sleep test ---
// Spawn a process that sleeps for a known TSC duration and reports elapsed time
let sleepTestRb = ringCreate 16

// Target: ~50ms worth of TSC ticks (use calibration data)
// LAPIC ticks for 50ms ≈ 50000 * (lapic freq / 1000)
// We know tscPerLapicTick from calibration, so TSC ticks for N LAPIC ticks = N * tscPerLapicTick
// Use 500000 LAPIC ticks as the sleep duration
// Sleep for 100M LAPIC ticks — calculate TSC equivalent using x256 ratio
let sleepLapicTicks = 100000000
let sleepTscTimeout = (sleepLapicTicks / 256) * tscPerLapicX256

let pid2 = spawn (fun () ->
    let tBefore = cpuRdtsc ()
    let _ = sync Never sleepTscTimeout
    let tAfter = cpuRdtsc ()
    let elapsed = tAfter - tBefore
    let _ = ringTryWrite sleepTestRb elapsed
    let _ = ringTryWrite sleepTestRb sleepTscTimeout
    ()
)
putS "[SLEEP] "
putS "pid="
putd pid2
putS " timeout="
putd sleepTscTimeout
nl ()

// --- Spawn SCSI block driver + FAT32 ---
if vscsiFound = 1 then
    let scsiCmdRing = ringCreate 16
    let scsiRespRing = ringCreate 16
    let scsiWrCmdRing = ringCreate 16
    let scsiWrRespRing = ringCreate 16
    let scsiPid = spawn (fun () -> scsiBlkProc scsiCmdRing scsiRespRing scsiWrCmdRing scsiWrRespRing)
    let scsiFsPid = spawn (fun () -> fat32Proc "SCSI" scsiCmdRing scsiRespRing scsiWrCmdRing scsiWrRespRing)
    putS "[SCSI] blk="
    putd scsiPid
    putS " fs="
    putd scsiFsPid
    nl ()

// --- Spawn USB block driver + JFS ---
if usbMscSlot > 0 then
    let usbCmdRing = ringCreate 16
    let usbRespRing = ringCreate 16
    let usbWrCmdRing = ringCreate 16
    let usbWrRespRing = ringCreate 16
    let usbPid = spawn (fun () -> usbBlkProc usbCmdRing usbRespRing usbWrCmdRing usbWrRespRing)
    // Pre-allocate JFS memory on BSP (19 contiguous pages) to avoid SMP lock contention
    let jfsMem = pageAllocContiguous 19
    if jfsMem = 0 then putS "[JFS] pre-alloc fail\n"
    else memzero jfsMem (19 * 4096)
    let usbFsPid = spawn (fun () -> jfsProc "USB" usbCmdRing usbRespRing usbWrCmdRing usbWrRespRing jfsMem)
    putS "[USB] blk="
    putd usbPid
    putS " jfs="
    putd usbFsPid
    nl ()

// --- Spawn NIC driver and test ---
if vnetFound = 1 then
    let netRxRing = ringCreate 64
    let netTxReqRing = ringCreate 64
    let nicPid = spawn (fun () -> nicDriverProc netRxRing netTxReqRing)
    let testPid = spawn (fun () -> netTestProc netRxRing netTxReqRing)
    putS "[NET] NIC pid="
    putd nicPid
    putS " test="
    putd testPid
    nl ()

// --- Boot APs ---
bootAPs ()

// --- SMP test: processes that yield to exercise AP scheduling ---
let mutable si = 0
while si < 4 do
    let p = spawn (fun () ->
        let mutable j = 0
        while j < 3 do
            yield_ ()
            j <- j + 1
    )
    putS "[SMP-T] pid="
    putd p
    nl ()
    si <- si + 1

// --- Done with init, enter scheduler ---
putS "[fsc] Ready.\n"

let mutable dbgCount = 0
// BSP Scheduler loop (PID 0)
// Lock protocol: we hold schedLock at the start of each iteration.
// On first entry and after HLT, we acquire it explicitly.
// On return from processSwitch, we inherit it from yield_/processExit/sync.
let rec schedulerLoop () =
    // schedLock is held here
    // Convert YIELDING→READY (AP yield_ sets YIELDING; state saved by processSwitch)
    let mutable yi = 1
    while yi < maxProcs do
        if ptrRead64 (procDesc yi + procState) = PROC_YIELDING then
            ptrWrite64 (procDesc yi + procState) PROC_READY
        yi <- yi + 1
    checkTimers ()
    collectSleepDeadlines ()
    checkTimers ()
    let next = findNextReady ()
    if dbgCount < 20 then
        dbgCount <- dbgCount + 1
        putc 66; putd next; putc 32  // 'B' for BSP
        // Debug: show state of pids 5 and 6
        putS "s5="; putd (ptrRead64 (procDesc 5 + procState))
        putS " s6="; putd (ptrRead64 (procDesc 6 + procState))
        nl ()
    if next = -1 then
        // No ready process — check if any processes are still alive
        let mutable anyAlive = 0
        let mutable pi = 1
        while pi < maxProcs do
            let st = ptrRead64 (procDesc pi + procState)
            if st = PROC_READY || st = PROC_RUNNING || st = PROC_SLEEPING || st = PROC_YIELDING then
                anyAlive <- 1
            pi <- pi + 1
        spinUnlock schedLock
        if anyAlive = 0 then
            putS "[SCH] done ap="
            putd apSchedCount
            nl ()
        else
            let deadline = timerPeekDeadline ()
            if deadline > 0 then
                let now = cpuRdtsc ()
                let delta = deadline - now
                if delta > 0 then
                    lapicOneShot (tscToLapic delta)
                else
                    lapicOneShot 100000  // short wakeup for missed deadlines
            else
                lapicOneShot 100000  // periodic wakeup to check for newly READY processes
            cpuSti ()
            cpuHlt ()
            spinLock schedLock
            schedulerLoop ()
    else
        // Mark target RUNNING while holding lock
        ptrWrite64 (procDesc next + procState) PROC_RUNNING
        currentPid <- next
        setMyPid next
        spinUnlock schedLock
        // Context switch — when process yields/exits, it acquires schedLock
        // before processSwitch back to us, so we inherit the lock
        let prev = procDesc 0
        let nextCtx = ptrRead64 (procDesc next + procCtxPtr)
        processSwitch (prev + procSaveRSP) (procDesc next + procSaveRSP) nextCtx
        // Returned: we hold schedLock (transferred from yield_/processExit/sync)
        schedulerLoop ()

// Signal APs they can start scheduling
putS "[BSP] setting apReadyFlag\n"
ptrWrite64 apReadyFlag 1
cpuMfence ()
putS "[BSP] flag set, entering scheduler\n"

// Initial lock acquisition, then enter scheduler
spinLock schedLock
schedulerLoop ()

// --- Check spawn test results ---
putS "[TEST] "
let tv1 = ringTryRead testRb
let tv2 = ringTryRead testRb
putd tv1; putc 32; putd tv2; nl ()
// Expected: [TEST] 42 99

// --- Check sleep test results ---
let sleepElapsed = ringTryRead sleepTestRb
let sleepExpected = ringTryRead sleepTestRb
putS "[SLEEP] "
putS "elapsed="
putd sleepElapsed
putS " expected="
putd sleepExpected
nl ()
// If elapsed ≈ expected (within ~2x), the timer is working correctly
// Ratio = elapsed / expected (should be close to 1)
if sleepExpected > 0 then
    let pct = (sleepElapsed * 100) / sleepExpected
    putS "[SLEEP] "
    putS "ratio="
    putd pct
    putS "%\n"

// Halt loop
let rec halt () =
    cpuHlt ()
    halt ()
halt ()
