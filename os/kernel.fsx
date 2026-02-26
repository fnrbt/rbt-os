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
                puts [| 32; 32 |]  // "  "
                putx16 vid; putc 58; putx16 did  // vid:did
                let classCode = pciRead32 0 dev func 0x08
                let baseClass = (classCode >>> 24) &&& 0xFF
                let subClass = (classCode >>> 16) &&& 0xFF
                puts [| 32; 99; 108; 61 |]  // " cl="
                putx8 baseClass; putc 46; putx8 subClass  // class.subclass
                puts [| 32; 100; 101; 118; 61 |]  // " dev="
                putd dev; putc 46; putd func
                let bar0 = pciRead32 0 dev func 0x10 &&& ~~~3
                if bar0 <> 0 then
                    puts [| 32; 98; 97; 114; 48; 61 |]  // " bar0="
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

let pageAlloc () =
    let mutable i = 0
    let mutable found = -1
    while i < maxPages && found = -1 do
        if bitmapTest i = 1 then found <- i
        i <- i + 1
    if found >= 0 then
        bitmapClear found
        freePages <- freePages - 1
        0x100000 + found * pageSize
    else 0

let pageAllocContiguous (count: int) =
    let mutable start = -1
    let mutable run = 0
    let mutable i = 0
    while i < maxPages && run < count do
        if bitmapTest i = 1 then
            if run = 0 then start <- i
            run <- run + 1
        else
            run <- 0
            start <- -1
        i <- i + 1
    if run >= count then
        let mutable j = start
        while j < start + count do
            bitmapClear j
            j <- j + 1
        freePages <- freePages - count
        0x100000 + start * pageSize
    else 0

let pageFree (addr: int) =
    if addr >= 0x100000 then
        let idx = (addr - 0x100000) / pageSize
        if idx >= 0 && idx < maxPages then
            if bitmapTest idx = 0 then
                bitmapSet idx
                freePages <- freePages + 1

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
        puts [| 91; 71; 80; 85; 93; 32; 78; 111; 32; 99; 97; 112; 115; 10 |]  // "[GPU] No caps\n"
    else

    puts [| 91; 71; 80; 85; 93; 32; 99; 111; 109; 109; 111; 110; 61 |]  // "[GPU] common="
    putx32 vgpuCommon
    puts [| 32; 110; 111; 116; 105; 102; 121; 61 |]  // " notify="
    putx32 vgpuNotify
    puts [| 32; 109; 117; 108; 61 |]  // " mul="
    putd vgpuNotifyMul
    nl ()

    virtioModernInit vgpuCommon
    let qSize = vqInitQueueModern vgpuQI vgpuCommon 0
    puts [| 91; 71; 80; 85; 93; 32; 81; 61 |]  // "[GPU] Q="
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
    puts [| 91; 71; 80; 85; 93; 32; 68; 105; 115; 112; 32 |]  // "[GPU] Disp "
    putd vgpuFbW; putc 120; putd vgpuFbH
    puts [| 32; 101; 110; 61 |]  // " en="
    putd dispEn; nl ()

    // RESOURCE_CREATE_2D
    let cmd2 = vgpuCmdBuf
    vgpuWriteHdr cmd2 0x0101
    ptrWrite32 (cmd2 + 24) 1       // resource_id
    ptrWrite32 (cmd2 + 28) 1       // format B8G8R8A8_UNORM
    ptrWrite32 (cmd2 + 32) vgpuFbW
    ptrWrite32 (cmd2 + 36) vgpuFbH
    let r2 = vgpuCmd 40 24
    puts [| 91; 71; 80; 85; 93; 32; 67; 114; 50; 68; 61 |]  // "[GPU] Cr2D="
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
    puts [| 91; 71; 80; 85; 93; 32; 65; 116; 116; 61 |]  // "[GPU] Att="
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
    puts [| 91; 71; 80; 85; 93; 32; 83; 99; 97; 110; 61 |]  // "[GPU] Scan="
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
    puts [| 91; 71; 80; 85; 93; 32; 88; 102; 114; 61 |]  // "[GPU] Xfr="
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
    puts [| 91; 71; 80; 85; 93; 32; 70; 108; 115; 61 |]  // "[GPU] Fls="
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

    puts [| 91; 83; 67; 83; 73; 93; 32; 81; 61 |]  // "[SCSI] Q="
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

// Free lists for small allocations, indexed by (totalSize / 8 - 1).
// 32 entries covers sizes 8..256 bytes in 8-byte steps.
let msgFreeLists : int[] = Array.zeroCreate 32

let msgAlign8 (n: int) = (n + 7) &&& ~~~7

let msgAlloc (payloadSize: int) : int =
    let totalSize = msgAlign8 (8 + payloadSize)
    if totalSize <= 256 then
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

let msgPayload (msg: int) = msg + 8
let msgSize (msg: int) = ptrRead32 (msg + 4)
let msgRefCount (msg: int) = ptrRead32 msg

let msgAddRef (msg: int) =
    ptrWrite32 msg (ptrRead32 msg + 1)

let msgRelease (msg: int) =
    let rc = ptrRead32 msg - 1
    if rc <= 0 then
        let totalSize = msgAlign8 (8 + ptrRead32 (msg + 4))
        if totalSize <= 256 then
            let idx = totalSize / 8 - 1
            ptrWrite32 msg msgFreeLists.[idx]
            msgFreeLists.[idx] <- msg
    else
        ptrWrite32 msg rc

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
let processExit () =
    let d = procDesc currentPid
    ptrWrite64 (d + procState) PROC_DEAD
    let schedD = procDesc 0
    let schedCtx = ptrRead64 (schedD + procCtxPtr)
    currentPid <- 0
    processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx
    // Should never reach here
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

        // Allocate stack (16 pages = 64KB — each function frame is ≥4096 bytes)
        let stackPages = 16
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

        // Stack: [trampoline address] — processSwitch's `ret` target
        let newSP = stackTop - 8
        ptrWrite64 newSP tramp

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

let switchTo (pid: int) =
    let prevPid = currentPid
    let prev = procDesc prevPid
    let next = procDesc pid
    ptrWrite64 (prev + procState) PROC_READY
    ptrWrite64 (next + procState) PROC_RUNNING
    currentPid <- pid
    let nextCtx = ptrRead64 (next + procCtxPtr)
    processSwitch (prev + procSaveRSP) (next + procSaveRSP) nextCtx

let findNextReady () =
    // Round-robin starting from currentPid + 1
    let mutable i = 1
    let mutable found = -1
    while i < maxProcs && found = -1 do
        let pid = ((currentPid + i) - ((currentPid + i) / maxProcs) * maxProcs)
        let pid2 = if pid < 0 then pid + maxProcs else pid
        if pid2 > 0 then  // skip PID 0 (scheduler)
            if ptrRead64 (procDesc pid2 + procState) = PROC_READY then
                found <- pid2
        i <- i + 1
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
    let d = procDesc currentPid
    ptrWrite64 (d + procState) PROC_READY
    let schedD = procDesc 0
    ptrWrite64 (schedD + procState) PROC_RUNNING
    let prevPid = currentPid
    currentPid <- 0
    let schedCtx = ptrRead64 (schedD + procCtxPtr)
    processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx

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
let sync (evt: Event) (timeoutTsc: int) : int =
    let r = trySync evt
    if r <> NOT_READY then r
    else
        let d = procDesc currentPid
        ptrWrite64 (d + procState) PROC_SLEEPING
        registerWaiters evt currentPid
        // Double-check: event may have become ready between trySync and registerWaiters
        let r2 = trySync evt
        if r2 <> NOT_READY then
            clearWaiters evt
            ptrWrite64 (d + procState) PROC_RUNNING
            r2
        else
            if timeoutTsc > 0 then
                ptrWrite64 (d + procWakeDeadline) (cpuRdtsc () + timeoutTsc)
            // Switch to scheduler
            let schedD = procDesc 0
            ptrWrite64 (schedD + procState) PROC_RUNNING
            let prevPid = currentPid
            currentPid <- 0
            processSwitch (d + procSaveRSP) (schedD + procSaveRSP) (ptrRead64 (schedD + procCtxPtr))
            // Woken up — try again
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
        puts [| 91; 78; 69; 84; 93; 32; 77; 83; 73; 45; 88; 32; 101; 110; 97; 98; 108; 101; 100; 10 |]
        // "[NET] MSI-X enabled\n"

    // DRIVER_OK
    portOut8 (bar0 + 0x12) 7

    // Read MAC from device config
    // With MSI-X config space is at bar0+0x18, without at bar0+0x14
    let cfgOff = if msixCap <> 0 then 0x18 else 0x14
    puts [| 91; 78; 69; 84; 93; 32; 77; 65; 67; 61 |]  // "[NET] MAC="
    let mutable mi = 0
    while mi < 6 do
        let b = portIn8 (bar0 + cfgOff + mi)
        putx8 b
        if mi < 5 then putc 58  // ':'
        mi <- mi + 1
    nl ()

    puts [| 91; 78; 69; 84; 93; 32; 82; 88; 113; 61 |]  // "[NET] RXq="
    putd rxSize
    puts [| 32; 84; 88; 113; 61 |]  // " TXq="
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

    puts [| 91; 78; 69; 84; 93; 32; 82; 88; 32; 112; 111; 115; 116; 101; 100; 32 |]
    // "[NET] RX posted "
    putd posted
    puts [| 32; 98; 117; 102; 115; 10 |]  // " bufs\n"

    // Main event loop (while loop — let rec closures don't work in spawned procs)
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
            puts [| 91; 78; 73; 67; 93; 32; 84; 88; 32; 108; 61 |]  // "[NIC] TX l="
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
                    puts [| 32; 111; 107; 10 |]  // " ok\n"
                else
                    puts [| 32; 116; 105; 109; 101; 111; 117; 116; 10 |]  // " timeout\n"
            else
                puts [| 32; 110; 111; 100; 101; 115; 99; 10 |]  // " nodesc\n"
            msgRelease txMsg
            txMsg <- ringTryRead txReqRing

        // Block: register TX ring waiter manually + sync on WaitFlag for RX
        let pollTimeout = (5000000 / 256) * tscPerLapicX256
        ringSetWaiter txReqRing currentPid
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
        puts [| 91; 78; 69; 84; 93; 32; 80; 73; 78; 71; 10 |]  // "[NET] PING\n"

let netTestProc (rxRing: int) (txReqRing: int) =
    puts [| 91; 78; 69; 84; 93; 32; 84; 101; 115; 116; 32; 114; 101; 97; 100; 121; 10 |]
    // "[NET] Test ready\n"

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
        puts [| 91; 78; 69; 84; 93; 32; 65; 82; 80; 32; 112; 114; 111; 98; 101; 10 |]
        // "[NET] ARP probe\n"

    // Main event loop (while loop — let rec closures don't work in spawned procs)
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

            puts [| 91; 78; 69; 84; 93; 32; 82; 88; 35 |]  // "[NET] RX#"
            putd pktCount
            puts [| 32; 108; 61 |]  // " l="
            putd pktLen
            puts [| 32; 101; 116; 61 |]  // " et="
            putx16 ethertype
            nl ()

            // ARP (ethertype 0x0806)
            if ethertype = 0x0806 then
                let arpOp = (ptrRead8 (eth + 20) <<< 8) ||| ptrRead8 (eth + 21)
                if arpOp = 2 then  // ARP reply — log gateway MAC and send ping
                    puts [| 91; 78; 69; 84; 93; 32; 65; 82; 80; 32; 103; 119; 10 |]  // "[NET] ARP gw\n"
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
                        puts [| 91; 78; 69; 84; 93; 32; 65; 82; 80; 32; 114; 101; 112; 108; 121; 10 |]
                        // "[NET] ARP reply\n"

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
                            puts [| 91; 78; 69; 84; 93; 32; 73; 67; 77; 80; 32; 114; 101; 112; 108; 121; 10 |]
                            // "[NET] ICMP reply\n"
                    else if icmpType = 0 then  // Echo reply (PONG)
                        puts [| 91; 78; 69; 84; 93; 32; 80; 79; 78; 71; 10 |]
                        // "[NET] PONG\n"

            msgRelease pktMsg
        pktCount <- pktCount + 1

// ============================================================================
// Kernel main
// ============================================================================

// --- Init UART ---
uartInit ()
puts [| 91; 102; 115; 99; 93; 32 |]  // "[fsc] "
puts [| 66; 111; 111; 116; 105; 110; 103; 46; 46; 46; 10 |]  // "Booting...\n"

// --- Disable legacy PIC ---
picDisable ()
puts [| 91; 80; 73; 67; 93; 32; 68; 105; 115; 97; 98; 108; 101; 100; 10 |]  // "[PIC] Disabled\n"

// --- Init page allocator ---
pageInit ()
puts [| 91; 80; 65; 71; 69; 93; 32 |]  // "[PAGE] "
putd freePages
puts [| 32; 102; 114; 101; 101; 32; 112; 97; 103; 101; 115; 10 |]  // " free pages\n"

// --- PCI scan ---
puts [| 91; 80; 67; 73; 93; 32; 66; 117; 115; 32; 115; 99; 97; 110; 58; 10 |]  // "[PCI] Bus scan:\n"
pciScan ()

// --- BGA framebuffer ---
bgaFind ()
if bgaFound = 1 then
    puts [| 91; 86; 71; 65; 93; 32; 98; 97; 114; 48; 61 |]  // "[VGA] bar0="
    putx32 bgaFbAddr
    nl ()
    bgaSetMode bgaFbAddr 640 480
    puts [| 91; 86; 71; 65; 93; 32; 54; 52; 48; 120; 52; 56; 48; 120; 51; 50; 10 |]  // "[VGA] 640x480x32\n"
    bgaDrawTestBars ()
    puts [| 91; 86; 71; 65; 93; 32; 84; 101; 115; 116; 32; 98; 97; 114; 115; 10 |]  // "[VGA] Test bars\n"
else
    puts [| 91; 86; 71; 65; 93; 32; 78; 111; 116; 32; 102; 111; 117; 110; 100; 10 |]  // "[VGA] Not found\n"

// --- Find virtio-blk ---
virtioBlkFind ()
if vblkFound = 1 then
    puts [| 91; 66; 76; 75; 93; 32; 70; 111; 117; 110; 100; 32; 98; 97; 114; 48; 61 |]  // "[BLK] Found bar0="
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
    puts [| 91; 66; 76; 75; 93; 32; 81; 117; 101; 117; 101; 32; 115; 122; 61 |]  // "[BLK] Queue sz="
    putd vqSize
    nl ()

    // DRIVER_OK
    portOut8 (nb + 0x12) 7

    // Read sector 0 (MBR / FAT boot sector)
    let sectorBuf = pageAlloc ()
    if sectorBuf <> 0 then
        let rc = virtioBlkRead 0 sectorBuf
        if rc = 1 then
            puts [| 91; 66; 76; 75; 93; 32; 83; 101; 99; 116; 111; 114; 32; 48; 58; 32 |]  // "[BLK] Sector 0: "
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
                puts [| 91; 66; 76; 75; 93; 32; 86; 97; 108; 105; 100; 32; 98; 111; 111; 116; 32; 115; 105; 103; 10 |]  // "[BLK] Valid boot sig\n"
            else
                puts [| 91; 66; 76; 75; 93; 32; 78; 111; 32; 98; 111; 111; 116; 32; 115; 105; 103; 10 |]  // "[BLK] No boot sig\n"
        else
            puts [| 91; 66; 76; 75; 93; 32; 82; 101; 97; 100; 32; 102; 97; 105; 108; 101; 100; 10 |]  // "[BLK] Read failed\n"
    else
        puts [| 91; 66; 76; 75; 93; 32; 78; 111; 32; 109; 101; 109; 10 |]  // "[BLK] No mem\n"
else
    puts [| 91; 66; 76; 75; 93; 32; 78; 111; 116; 32; 102; 111; 117; 110; 100; 10 |]  // "[BLK] Not found\n"

// --- Init generalized virtqueue context (needed before SCSI/NET init) ---
if vqCtxBase = 0 then
    vqCtxBase <- pageAllocContiguous 1
    if vqCtxBase <> 0 then
        memzero vqCtxBase 4096

// --- Find and init virtio-scsi ---
virtioScsiFind ()
if vscsiFound = 1 then
    puts [| 91; 83; 67; 83; 73; 93; 32; 70; 111; 117; 110; 100; 32; 98; 97; 114; 48; 61 |]  // "[SCSI] Found bar0="
    putx32 vscsiBar0
    nl ()
    virtioScsiInit ()

    // Test SCSI device — first TUR may return CHECK CONDITION (unit attention)
    let tur1 = scsiTestUnitReady ()
    let tur2 = scsiTestUnitReady ()  // second clears unit attention
    puts [| 91; 83; 67; 83; 73; 93; 32; 84; 85; 82; 61 |]  // "[SCSI] TUR="
    putd tur1
    putc 47  // '/'
    putd tur2
    nl ()

    let capBuf = pageAlloc ()
    if capBuf <> 0 then
        memzero capBuf 4096
        let capOk = scsiReadCapacity capBuf
        if capOk = 1 then
            puts [| 91; 83; 67; 83; 73; 93; 32 |]  // "[SCSI] "
            putd scsiCapBlocks
            puts [| 32; 98; 108; 111; 99; 107; 115; 32; 120; 32 |]  // " blocks x "
            putd scsiCapBlockSz
            puts [| 66; 10 |]  // "B\n"

            // Read sector 0
            let secBuf = capBuf + 512
            let rdOk = scsiRead 0 secBuf scsiCapBlockSz
            if rdOk = 1 then
                puts [| 91; 83; 67; 83; 73; 93; 32; 83; 48; 58; 32 |]  // "[SCSI] S0: "
                let mutable si = 0
                while si < 16 do
                    putx8 (ptrRead8 (secBuf + si))
                    putc 32
                    si <- si + 1
                nl ()
            else
                puts [| 91; 83; 67; 83; 73; 93; 32; 82; 101; 97; 100; 32; 102; 97; 105; 108; 10 |]  // "[SCSI] Read fail\n"
        else
            puts [| 91; 83; 67; 83; 73; 93; 32; 67; 97; 112; 32; 102; 97; 105; 108; 10 |]  // "[SCSI] Cap fail\n"
else
    puts [| 91; 83; 67; 83; 73; 93; 32; 78; 111; 116; 32; 102; 111; 117; 110; 100; 10 |]  // "[SCSI] Not found\n"

// --- Read current CS for IDT entries ---
currentCS <- cpuReadCS ()

// --- Init LAPIC ---
lapicInit ()
puts [| 91; 76; 65; 80; 73; 67; 93; 32; 73; 110; 105; 116; 10 |]  // "[LAPIC] Init\n"

// --- Init IDT ---
idtInit ()
puts [| 91; 73; 68; 84; 93; 32; 73; 110; 105; 116; 10 |]  // "[IDT] Init\n"

// --- Calibrate TSC ---
calibrateTsc ()
puts [| 91; 84; 83; 67; 93; 32 |]  // "[TSC] "
putd tscPerLapicX256
puts [| 32; 114; 120; 50; 53; 54; 10 |]  // " rx256\n"

// --- LAPIC timer test: fire one-shot, verify HLT wakes up ---
let timerTestTsc0 = cpuRdtsc ()
lapicOneShot 1000000
cpuSti ()
cpuHlt ()
cpuCli ()
let timerTestTsc1 = cpuRdtsc ()
puts [| 91; 84; 77; 82; 93; 32 |]  // "[TMR] "
putd (timerTestTsc1 - timerTestTsc0)
puts [| 32; 116; 115; 99; 10 |]  // " tsc\n"

// --- Init process table ---
procTableInit ()
puts [| 91; 80; 82; 79; 67; 93; 32; 73; 110; 105; 116; 10 |]  // "[PROC] Init\n"

// --- Init timer queue ---
timerInit ()

// --- Find and init virtio-GPU ---
vgpuFind ()
if vgpuFound = 1 then
    puts [| 91; 71; 80; 85; 93; 32; 70; 111; 117; 110; 100; 10 |]  // "[GPU] Found\n"
    vgpuInit ()
else
    puts [| 91; 71; 80; 85; 93; 32; 78; 111; 116; 32; 102; 111; 117; 110; 100; 10 |]  // "[GPU] Not found\n"

// --- Find and init virtio-net ---
virtioNetFind ()
if vnetFound = 1 then
    puts [| 91; 78; 69; 84; 93; 32; 70; 111; 117; 110; 100; 32; 98; 97; 114; 48; 61 |]  // "[NET] Found bar0="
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
    puts [| 91; 78; 69; 84; 93; 32; 78; 111; 116; 32; 102; 111; 117; 110; 100; 10 |]  // "[NET] Not found\n"

// --- Direct ptrWrite32/ptrRead32 test ---
puts [| 91; 80; 51; 50; 93; 32 |]  // "[P32] "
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
puts [| 91; 82; 66; 93; 32 |]  // "[RB] "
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
puts [| 91; 67; 77; 76; 93; 32 |]  // "[CML] "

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
puts [| 91; 77; 83; 71; 93; 32 |]  // "[MSG] "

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

// --- Spawn test ---
let testRb = ringCreate 16

let pid1 = spawn (fun () ->
    let _ = ringTryWrite testRb 42
    let _ = ringTryWrite testRb 99
    ()
)
puts [| 91; 83; 80; 65; 87; 78; 93; 32 |]  // "[SPAWN] "
puts [| 112; 105; 100; 61 |]  // "pid="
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
puts [| 91; 83; 76; 69; 69; 80; 93; 32 |]  // "[SLEEP] "
puts [| 112; 105; 100; 61 |]  // "pid="
putd pid2
puts [| 32; 116; 105; 109; 101; 111; 117; 116; 61 |]  // " timeout="
putd sleepTscTimeout
nl ()

// --- Spawn NIC driver and test ---
if vnetFound = 1 then
    let netRxRing = ringCreate 64
    let netTxReqRing = ringCreate 64
    let nicPid = spawn (fun () -> nicDriverProc netRxRing netTxReqRing)
    let testPid = spawn (fun () -> netTestProc netRxRing netTxReqRing)
    puts [| 91; 78; 69; 84; 93; 32; 78; 73; 67; 32; 112; 105; 100; 61 |]  // "[NET] NIC pid="
    putd nicPid
    puts [| 32; 116; 101; 115; 116; 61 |]  // " test="
    putd testPid
    nl ()

// --- Done with init, enter scheduler ---
puts [| 91; 102; 115; 99; 93; 32; 82; 101; 97; 100; 121; 46; 10 |]  // "[fsc] Ready.\n"

// Collect sleeping processes' deadlines into the timer queue
let collectSleepDeadlines () =
    let mutable pi = 1
    while pi < maxProcs do
        let d = procDesc pi
        let st = ptrRead64 (d + procState)
        if st = PROC_SLEEPING then
            let deadline = ptrRead64 (d + procWakeDeadline)
            if deadline > 0 then
                // Move deadline from descriptor to timer queue (only once)
                ptrWrite64 (d + procWakeDeadline) 0
                timerInsert deadline pi
        pi <- pi + 1

// Scheduler loop (PID 0)
// Returns when all non-scheduler processes are free or dead
let rec schedulerLoop () =
    checkTimers ()
    collectSleepDeadlines ()
    checkTimers ()
    let next = findNextReady ()
    if next = -1 then
        // No ready process — check if any processes are still alive
        let mutable anyAlive = 0
        let mutable pi = 1
        while pi < maxProcs do
            let st = ptrRead64 (procDesc pi + procState)
            if st = PROC_READY || st = PROC_RUNNING || st = PROC_SLEEPING then
                anyAlive <- 1
            pi <- pi + 1
        if anyAlive = 0 then
            puts [| 91; 83; 67; 72; 93; 32; 100; 111; 110; 101; 10 |]  // "[SCH] done\n"
        else
            let deadline = timerPeekDeadline ()
            if deadline > 0 then
                let now = cpuRdtsc ()
                let delta = deadline - now
                if delta > 0 then
                    lapicOneShot (tscToLapic delta)
            cpuSti ()
            cpuHlt ()
            cpuCli ()
            schedulerLoop ()
    else
        switchTo next
        schedulerLoop ()

schedulerLoop ()

// --- Check spawn test results ---
puts [| 91; 84; 69; 83; 84; 93; 32 |]  // "[TEST] "
let tv1 = ringTryRead testRb
let tv2 = ringTryRead testRb
putd tv1; putc 32; putd tv2; nl ()
// Expected: [TEST] 42 99

// --- Check sleep test results ---
let sleepElapsed = ringTryRead sleepTestRb
let sleepExpected = ringTryRead sleepTestRb
puts [| 91; 83; 76; 69; 69; 80; 93; 32 |]  // "[SLEEP] "
puts [| 101; 108; 97; 112; 115; 101; 100; 61 |]  // "elapsed="
putd sleepElapsed
puts [| 32; 101; 120; 112; 101; 99; 116; 101; 100; 61 |]  // " expected="
putd sleepExpected
nl ()
// If elapsed ≈ expected (within ~2x), the timer is working correctly
// Ratio = elapsed / expected (should be close to 1)
if sleepExpected > 0 then
    let pct = (sleepElapsed * 100) / sleepExpected
    puts [| 91; 83; 76; 69; 69; 80; 93; 32 |]  // "[SLEEP] "
    puts [| 114; 97; 116; 105; 111; 61 |]  // "ratio="
    putd pct
    puts [| 37; 10 |]  // "%\n"

// Halt loop
let rec halt () =
    cpuHlt ()
    halt ()
halt ()
