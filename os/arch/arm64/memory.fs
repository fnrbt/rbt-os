/// Stage-1 EL1 identity map (4 KiB granule, 39-bit VA, TTBR0 -> L1 root) and the page allocator's
/// boot check.
///
/// `arm_memory_prepare` runs once with the MMU off; memory.S then does the cache and TLB
/// maintenance and turns translation on. The tables are never written after that. MAIR attr0 must
/// be Normal write-back write-allocate and attr1 Device-nGnRnE.
///
/// Everything not listed here stays unmapped, including firmware reservations and the initrd:
///   image text                  read-only, executable at EL1
///   image data, usable RAM      read-write, never executable (stack and table pages included)
///   device tree                 read-only, never executable
///   UART, GIC, virtio windows   device, read-write, never executable
///
/// Freestanding subset: uint64/bool scalars, while/if and direct calls only.
module ArmMemory

[<Literal>]
let private Page = 0x1000UL
[<Literal>]
let private PageMask = 0xFFFUL
[<Literal>]
let private PageBase = 0xFFFFFFFFFFFFF000UL
[<Literal>]
let private Block = 0x200000UL
[<Literal>]
let private BlockMask = 0x1FFFFFUL
[<Literal>]
let private BlockBase = 0xFFFFFFFFFFE00000UL
/// End of the 39-bit address space.
[<Literal>]
let private Limit = 0x8000000000UL

[<Literal>]
let private DtbBound = 0x200000UL
/// ArmPlatform's "malformed" result.
[<Literal>]
let private Invalid = 0xFFFFFFFFFFFFFFFFUL
/// Most RAM banks, reservations, runs or virtio windows accepted.
[<Literal>]
let private MaxItems = 1024UL
/// Largest device window accepted (256 MiB).
[<Literal>]
let private MaxDevice = 0x10000000UL

// Descriptor attributes, without the type bits. All set AF (bit 10); AP[1] (bit 6) is always clear,
// so EL0 has no access. SH is bits 9:8, read-only bit 7, AttrIndx bits 4:2, PXN bit 53, UXN bit 54.
[<Literal>]
let private Text = 0x0040000000000780UL     // attr0, inner shareable, read-only, UXN
[<Literal>]
let private Data = 0x0060000000000700UL     // attr0, inner shareable, read-write, UXN PXN
[<Literal>]
let private ReadOnly = 0x0060000000000780UL // attr0, inner shareable, read-only, UXN PXN
[<Literal>]
let private Device = 0x0060000000000604UL   // attr1, outer shareable, read-write, UXN PXN
[<Literal>]
let private NormalNc = 0x0060000000000608UL // attr2 (0x44), outer shareable, read-write, UXN PXN (DMA / simple-fb)

// ---- Non-coherent ARM64 DMA cache maintenance helpers --------------------------
// ARMv8-A CTR_EL0.DminLine is bits [19:16]: log2(words per cache line), minimum 4 bytes.
let dcacheLineBytes (ctrEl0: uint64) : uint64 =
    4UL <<< int ((ctrEl0 >>> 16) &&& 0xFUL)

let dcacheAlignDown (addr: uint64) (lineBytes: uint64) : uint64 =
    if lineBytes = 0UL then addr else addr &&& (~~~(lineBytes - 1UL))

let dcacheAlignUp (addr: uint64) (lineBytes: uint64) : uint64 =
    if lineBytes = 0UL then addr
    else
        let mask = lineBytes - 1UL
        if addr > 0xFFFFFFFFFFFFFFFFUL - mask then addr else (addr + mask) &&& (~~~mask)

/// Number of cache lines touched by a DC CVAC / DC IVAC / DC CIVAC loop over [start, start + size).
let dmaCacheLineCount (start: uint64) (size: uint64) (lineBytes: uint64) : uint64 =
    if size = 0UL || lineBytes = 0UL || (lineBytes &&& (lineBytes - 1UL)) <> 0UL then 0UL
    else
        let first = dcacheAlignDown start lineBytes
        let stop = if start <= 0xFFFFFFFFFFFFFFFFUL - size then start + size else 0xFFFFFFFFFFFFFFFFUL
        let last = dcacheAlignUp stop lineBytes
        if last <= first then 0UL
        else
            let mutable shift = 0
            let mutable s = lineBytes
            while s > 1UL do
                s <- s >>> 1
                shift <- shift + 1
            (last - first) >>> shift

/// Non-coherent DMA clean/invalidate barrier (CPU <-> device).
let dmaSyncForDevice (start: uint64) (size: uint64) : unit =
    if start <> 0UL && size <> 0UL then
        Mem.kFlushRange (Addr.kptrOf (int64 start)) (int size * 1<bytes>)
        Mem.kFlushFence ()

let dmaSyncForCpu (start: uint64) (size: uint64) : unit =
    if start <> 0UL && size <> 0UL then
        Mem.kFlushRange (Addr.kptrOf (int64 start)) (int size * 1<bytes>)
        Mem.kFlushFence ()

// Descriptor types: 1 is an L2 block, 3 a table (L1, L2) or a page (L3).
[<Literal>]
let private BlockType = 1UL
[<Literal>]
let private TableType = 3UL
[<Literal>]
let private PageType = 3UL
/// Output address bits of a table descriptor.
[<Literal>]
let private TableAddress = 0xFFFFFFFFF000UL

/// 16 MiB of scratch for arm_memory_check.
[<Literal>]
let private ScratchPages = 4096UL
[<Literal>]
let private ScratchBytes = 0x1000000UL
/// Boot info field receiving the free page count.
[<Literal>]
let private FreePagesField = 0x110UL

let private read (at: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 at))) 0<bytes>)

let private write (at: uint64) (value: uint64) : unit =
    Addr.kWr64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 at))) 0<bytes> (int64 value)

// ---- physical address size ------------------------------------------------------

/// End of the identity-mappable addresses for TCR_EL1.IPS `ips`: the CPU's 32-, 36- or 40-bit
/// physical space, capped by the 39-bit VA. 0UL for any other selection.
let internal physicalLimit (ips: uint64) : uint64 =
    if ips = 0UL then 0x100000000UL
    elif ips = 1UL then 0x1000000000UL
    elif ips = 2UL then Limit
    else 0UL

/// The `size` bytes at `start` are nonempty and end at or below `limit`, without wrapping.
let internal rangeFits (start: uint64) (size: uint64) (limit: uint64) : bool =
    size <> 0UL && start < limit && size <= limit - start

// ---- translation tables -------------------------------------------------------

/// A zeroed permanent page; 0UL when RAM runs out.
let private newTable (state: uint64) : uint64 =
    let table = ArmPages.takePage state
    if table <> 0UL then
        let mutable offset = 0UL
        while offset < Page do
            write (table + offset) 0UL
            offset <- offset + 8UL
    table

/// The table the descriptor at `slot` points to, created if the slot is empty. 0UL if the slot
/// holds a block or no page is left.
let private childTable (state: uint64) (slot: uint64) : uint64 =
    let entry = read slot
    if entry = 0UL then
        let table = newTable state
        if table <> 0UL then write slot (table ||| TableType)
        table
    elif (entry &&& 3UL) = TableType then entry &&& TableAddress
    else 0UL

/// Map the page at `at`, or its whole 2 MiB block if that is aligned and fits in `left` bytes.
/// Returns the distance to the next address to map; 0UL on failure. An identical existing mapping
/// is accepted, because small device windows share pages; a different one is a conflict.
let private mapStep (state: uint64) (root: uint64) (at: uint64) (left: uint64) (attrs: uint64) : uint64 =
    let l2 = childTable state (root + ((at >>> 30) <<< 3))
    if l2 = 0UL then 0UL
    else
        let slot = l2 + (((at >>> 21) &&& 511UL) <<< 3)
        let entry = read slot
        let offset = at &&& BlockMask
        let block = (at &&& BlockBase) ||| attrs ||| BlockType
        if entry = block then Block - offset
        elif entry = 0UL && offset = 0UL && left >= Block then
            write slot block
            Block
        else
            let l3 = childTable state slot
            if l3 = 0UL then 0UL
            else
                let pageSlot = l3 + (((at >>> 12) &&& 511UL) <<< 3)
                let old = read pageSlot
                let page = at ||| attrs ||| PageType
                if old = 0UL then
                    write pageSlot page
                    Page
                elif old = page then Page
                else 0UL

/// Identity map the page-aligned range [first, last). The null page is never mapped.
let private mapRange (state: uint64) (root: uint64) (first: uint64) (last: uint64) (attrs: uint64) : bool =
    let mutable at = first
    let mutable ok =
        first <> 0UL && first < last && last <= Limit && ((first ||| last) &&& PageMask) = 0UL
    while ok && at < last do
        let step = mapStep state root at (last - at) attrs
        if step = 0UL then ok <- false
        at <- at + step
    ok

// ---- RAM ------------------------------------------------------------------------

/// Restart the page allocator with every RAM bank. `outward` also counts partly covered pages: only
/// for checking devices, never for allocation. Every bank, as described, must end by `limit`, which is
/// page aligned, so rounding outward cannot pass it.
let private addRam (state: uint64) (dtb: uint64) (outward: bool) (limit: uint64) : bool =
    ArmPages.reset state
    let count = ArmPlatform.ramCount dtb DtbBound
    let mutable ok = count <> 0UL && count <= MaxItems
    let mutable i = 0UL
    while ok && i < count do
        let start = ArmPlatform.ramBaseAt dtb DtbBound i
        let size = ArmPlatform.ramSizeAt dtb DtbBound i
        if not (rangeFits start size limit) then ok <- false
        elif outward then
            let lead = start &&& PageMask
            ok <- ArmPages.addBank state (start - lead) ((lead + size + PageMask) &&& PageBase)
        else
            ok <- ArmPages.addBank state start size
        i <- i + 1UL
    ok

/// [first, last) lies in a single run. Before anything is excluded the runs are the coalesced RAM.
let private inRam (state: uint64) (first: uint64) (last: uint64) : bool =
    let count = ArmPages.runCount state
    let mutable found = false
    let mutable i = 0UL
    while not found && i < count && i < MaxItems do
        found <- ArmPages.runBase state i <= first && last <= ArmPages.runEnd state i
        i <- i + 1UL
    found

/// Withhold firmware reservations and the initrd. A counted reservation of size 0 is an error, which
/// `exclude` rejects; an initrd of size 0 is absent.
let private excludeFirmware (state: uint64) (dtb: uint64) : bool =
    let count = ArmPlatform.reservationCount dtb DtbBound
    let mutable ok = count <= MaxItems // also rejects Invalid
    let mutable i = 0UL
    while ok && i < count do
        ok <-
            ArmPages.exclude state
                (ArmPlatform.reservationBase dtb DtbBound i) (ArmPlatform.reservationSize dtb DtbBound i)
        i <- i + 1UL
    if not ok then false
    else
        let start = ArmPlatform.initrdBase dtb DtbBound
        let size = ArmPlatform.initrdSize dtb DtbBound
        if start = Invalid || size = Invalid then false
        elif size = 0UL then true
        else ArmPages.exclude state start size

/// Map every usable run in full. takePage does not change the runs, so table pages are included.
let private mapRam (state: uint64) (root: uint64) : bool =
    let count = ArmPages.runCount state
    let mutable ok = count <> 0UL && count <= MaxItems
    let mutable i = 0UL
    while ok && i < count do
        ok <- mapRange state root (ArmPages.runBase state i) (ArmPages.runEnd state i) Data
        i <- i + 1UL
    ok

// ---- devices ----------------------------------------------------------------------

// These run twice. With root 0UL they only check the windows against the allocator's runs, which
// must then be all RAM rounded outward; with a real root they map them. Checking against the runs
// avoids parsing the device tree's RAM again for every device.

/// No run touches [first, last).
let private outsideRuns (state: uint64) (first: uint64) (last: uint64) : bool =
    let count = ArmPages.runCount state
    let mutable ok = true
    let mutable i = 0UL
    while ok && i < count do
        ok <- last <= ArmPages.runBase state i || ArmPages.runEnd state i <= first
        i <- i + 1UL
    ok

/// Check or map the pages touched by a required register window.
let private visitDevice (state: uint64) (root: uint64) (start: uint64) (size: uint64) (limit: uint64) : bool =
    if start < Page || size > MaxDevice || not (rangeFits start size limit) then false
    else
        let first = start &&& PageBase
        let last = (start + size + PageMask) &&& PageBase
        if root = 0UL then outsideRuns state first last
        else mapRange state root first last Device

let private visitVirtio (state: uint64) (root: uint64) (dtb: uint64) (limit: uint64) : bool =
    let count = ArmPlatform.virtioCount dtb DtbBound
    let mutable ok = count <= MaxItems
    let mutable i = 0UL
    while ok && i < count do
        ok <- visitDevice state root (ArmPlatform.virtioBase dtb DtbBound i) (ArmPlatform.virtioSize dtb DtbBound i) limit
        i <- i + 1UL
    ok

let private visitPcieEcam (state: uint64) (root: uint64) (dtb: uint64) (limit: uint64) : bool =
    let start = ArmFdtRanges.pcieEcamBase dtb DtbBound
    let rawSize = ArmFdtRanges.pcieEcamSize dtb DtbBound
    if start = 0UL || rawSize = 0UL then true // optional on minimal DTBs
    else
        // Map up to 16 MiB (buses 0..15) if it fits within `limit`.
        let size = if rawSize > 0x1000000UL then 0x1000000UL else rawSize
        // Never map into L1 slot 256 (0x40_0000_0000..0x40_3FFF_FFFF), which is reserved for EL0 user spaces.
        if not (rangeFits start size limit) || (start >= 0x4000000000UL && start < 0x4040000000UL) then true
        else visitDevice state root start size limit

let private visitPcieMmio (state: uint64) (root: uint64) (dtb: uint64) (limit: uint64) : bool =
    let start = ArmFdtRanges.pcieMmio32Base dtb DtbBound
    let rawSize = ArmFdtRanges.pcieMmio32Size dtb DtbBound
    let ok32 =
        if start = 0UL || rawSize = 0UL then true // optional on minimal DTBs
        else
            // Map up to 64 MiB of PCIe MMIO32 (L2 2 MiB blocks) for >16 MiB BARs.
            let size = if rawSize > 0x4000000UL then 0x4000000UL else rawSize
            if not (rangeFits start size limit) then true
            else visitDevice state root start size limit
    let start64 = ArmFdtRanges.pcieMmio64Base dtb DtbBound
    let rawSize64 = ArmFdtRanges.pcieMmio64Size dtb DtbBound
    let ok64 =
        if start64 = 0UL || rawSize64 = 0UL then true
        else
            let size64 = if rawSize64 > 0x4000000UL then 0x4000000UL else rawSize64
            if not (rangeFits start64 size64 limit) then true
            else visitDevice state root start64 size64 limit
    ok32 && ok64

let private visitSimpleFb (state: uint64) (root: uint64) (dtb: uint64) (limit: uint64) : bool =
    let start = ArmFdtRanges.simpleFbBase dtb DtbBound
    let size = ArmFdtRanges.simpleFbSize dtb DtbBound
    if start = 0UL || size = 0UL then true
    elif start < Page || size > MaxDevice || not (rangeFits start size limit) then true
    else
        let first = start &&& PageBase
        let last = (start + size + PageMask) &&& PageBase
        if root = 0UL then true // simple-framebuffer may live in reserved RAM or dedicated VRAM
        elif outsideRuns state first last then mapRange state root first last NormalNc
        else true

let private visitOptDevice (state: uint64) (root: uint64) (start: uint64) (size: uint64) (limit: uint64) : bool =
    if start = 0UL || size = 0UL then true
    else visitDevice state root start size limit

let private visitSpinTable (state: uint64) (root: uint64) (dtb: uint64) (limit: uint64) : bool =
    let ra = ArmFdtRanges.cpuReleaseAddrAt dtb DtbBound 1UL
    if ra = 0UL || ra < Page || not (rangeFits (ra &&& PageBase) Page limit) then true
    elif root = 0UL then true // spin-table lives in reserved RAM
    else
        let first = ra &&& PageBase
        if outsideRuns state first (first + Page) then mapRange state root first (first + Page) Data
        else true

let private visitDevices (state: uint64) (root: uint64) (dtb: uint64) (limit: uint64) : bool =
    let conBase = ArmFdtRanges.detectConsoleBase dtb DtbBound
    let conSize = ArmFdtRanges.detectConsoleSize dtb DtbBound
    let uBase = if conBase <> 0UL then conBase else ArmPlatform.uartBase dtb DtbBound
    let uSize = if conSize <> 0UL then conSize else ArmPlatform.uartSize dtb DtbBound
    let irqKind = ArmFdtRanges.detectIrqChipKind dtb DtbBound
    let irqOk =
        if irqKind = ArmFdtRanges.IrqAppleAic then
            visitDevice state root (ArmFdtRanges.detectIrqChipBase dtb DtbBound) (ArmFdtRanges.detectIrqChipSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.detectIrqChipReg1Base dtb DtbBound) (ArmFdtRanges.detectIrqChipReg1Size dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleDartBase dtb DtbBound) (ArmFdtRanges.appleDartSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleSartBase dtb DtbBound) (ArmFdtRanges.appleSartSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.applePmgrBase dtb DtbBound) (ArmFdtRanges.applePmgrSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleSmcBase dtb DtbBound) (ArmFdtRanges.appleSmcSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleSmcSramBase dtb DtbBound) (ArmFdtRanges.appleSmcSramSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleSmcMboxBase dtb DtbBound) (ArmFdtRanges.appleSmcMboxSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleAnsCoprocBase dtb DtbBound) (ArmFdtRanges.appleAnsCoprocSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleAnsMboxBase dtb DtbBound) (ArmFdtRanges.appleAnsMboxSize dtb DtbBound) limit
            && visitOptDevice state root (ArmFdtRanges.appleNvmeBase dtb DtbBound) (ArmFdtRanges.appleNvmeSize dtb DtbBound) limit
            && visitSpinTable state root dtb limit
        else
            visitDevice state root (ArmPlatform.gicDistBase dtb DtbBound) (ArmPlatform.gicDistSize dtb DtbBound) limit
            && visitDevice state root (ArmPlatform.gicRedistBase dtb DtbBound) (ArmPlatform.gicRedistSize dtb DtbBound) limit
            && (if outsideRuns state 0x09010000UL 0x09011000UL then visitDevice state root 0x09010000UL Page limit else true)
            && (if outsideRuns state 0x09020000UL 0x09021000UL then visitDevice state root 0x09020000UL Page limit else true)
    visitDevice state root uBase uSize limit
    && irqOk
    && visitVirtio state root dtb limit
    && visitPcieEcam state root dtb limit
    && visitPcieMmio state root dtb limit
    && visitSimpleFb state root dtb limit

// ---- prepare ------------------------------------------------------------------------

/// Page-aligned labels in order, ending by `limit`, with the state page inside the writable part.
let private imageValid (state: uint64) (imageStart: uint64) (dataStart: uint64) (imageEnd: uint64) (limit: uint64) : bool =
    ((state ||| imageStart ||| dataStart ||| imageEnd) &&& PageMask) = 0UL
    && imageStart <> 0UL
    && imageStart < dataStart
    && dataStart < imageEnd
    && imageEnd <= limit
    && state >= dataStart
    && state < imageEnd

/// Build the identity map. Returns the TTBR0 value (the L1 root, ASID 0), or 0UL if the platform
/// description is unusable; the state page and any tables are then meaningless. `ips` is the
/// TCR_EL1.IPS value the MMU will use; nothing beyond that physical size is accepted.
[<NoAllocSysV("arm_memory_prepare")>]
let prepare (state: uint64) (dtb: uint64) (imageStart: uint64) (dataStart: uint64) (imageEnd: uint64) (ips: uint64) : uint64 =
    let limit = physicalLimit ips
    if limit = 0UL then 0UL
    elif not (imageValid state imageStart dataStart imageEnd limit) then 0UL
    elif dtb < Page || dtb >= limit then 0UL
    else
        // Once dtbSize accepts the blob, the parser stays within its size and DtbBound is safe.
        let available = limit - dtb
        let bound = if available < DtbBound then available else DtbBound
        let size = ArmPlatform.dtbSize dtb bound
        if size > DtbBound || not (rangeFits dtb size limit) then 0UL
        else
            let dtbFirst = dtb &&& PageBase
            let dtbLast = (dtb + size + PageMask) &&& PageBase
            if dtbFirst < imageEnd && imageStart < dtbLast then 0UL
            else
                // Devices are checked against outward-rounded RAM, then the runs are rebuilt.
                // Containment is checked against all RAM, so it must precede the exclusions, and
                // those must all precede the first takePage.
                let ready =
                    addRam state dtb true limit
                    && visitDevices state 0UL dtb limit
                    && addRam state dtb false limit
                    && inRam state imageStart imageEnd
                    && inRam state dtbFirst dtbLast
                    && ArmPages.exclude state imageStart (imageEnd - imageStart)
                    && ArmPages.exclude state dtbFirst (dtbLast - dtbFirst)
                    && excludeFirmware state dtb
                if not ready then 0UL
                else
                    let root = newTable state
                    if root = 0UL then 0UL
                    else
                        let mapped =
                            mapRange state root imageStart dataStart Text
                            && mapRange state root dataStart imageEnd Data
                            && mapRange state root dtbFirst dtbLast ReadOnly
                            && mapRam state root
                            && visitDevices state root dtb limit
                        if mapped then root else 0UL

// ---- allocator check ------------------------------------------------------------------

/// Write the first and last word of each page: its address xor `salt`, or zero if `salt` is zero.
let private fill (start: uint64) (pages: uint64) (salt: uint64) : unit =
    let mutable at = start
    let mutable left = pages
    while left <> 0UL do
        let tail = at + Page - 8UL
        if salt = 0UL then
            write at 0UL
            write tail 0UL
        else
            write at (at ^^^ salt)
            write tail (tail ^^^ salt)
        at <- at + Page
        left <- left - 1UL

/// The words written by `fill` with a nonzero salt are intact. Address-dependent values expose
/// two addresses reaching the same memory.
let private intact (start: uint64) (pages: uint64) (salt: uint64) : bool =
    let mutable at = start
    let mutable left = pages
    let mutable ok = true
    while ok && left <> 0UL do
        let tail = at + Page - 8UL
        ok <- read at = (at ^^^ salt) && read tail = (tail ^^^ salt)
        at <- at + Page
        left <- left - 1UL
    ok

/// A plausible allocation of `pages` pages.
let private allocated (start: uint64) (pages: uint64) : bool =
    start <> 0UL
    && (start &&& PageMask) = 0UL
    && start < Limit
    && pages <= ((Limit - start) >>> 12)

/// Release an extent, leaving `free` pages free. A second release must fail and change nothing.
let private releasedOnce (state: uint64) (start: uint64) (pages: uint64) (free: uint64) : bool =
    ArmPages.releasePages state start pages
    && not (ArmPages.releasePages state start pages)
    && ArmPages.freePages state = free

/// With `scratch` held and `free` pages left, take one more page and probe both extents: every page
/// edge of the scratch, hence also its far end. Then release the page, get it again and release it.
let private checkPair (state: uint64) (scratch: uint64) (free: uint64) : bool =
    let extra = ArmPages.allocPages state 1UL
    if not (allocated extra 1UL) then false
    elif extra < scratch + ScratchBytes && scratch < extra + Page then false
    elif ArmPages.freePages state <> free - 1UL then false
    else
        fill scratch ScratchPages 0x5A5AA5A5C3C33C3CUL
        fill extra 1UL 0x3C3CC3C3A5A55A5AUL
        let ok =
            intact scratch ScratchPages 0x5A5AA5A5C3C33C3CUL
            && intact extra 1UL 0x3C3CC3C3A5A55A5AUL
        fill extra 1UL 0UL
        ok
        && releasedOnce state extra 1UL free
        && ArmPages.allocPages state 1UL = extra
        && releasedOnce state extra 1UL free

/// Exercise the live allocator with the MMU on. Returns the base of 16 MiB of contiguous scratch,
/// which stays allocated, and stores the remaining free page count in the boot info; 0UL on
/// failure. The scratch probes are cleared, but its other contents are undefined.
[<NoAllocSysV("arm_memory_check")>]
let check (state: uint64) (bootInfo: uint64) : uint64 =
    if state = 0UL || bootInfo = 0UL || (bootInfo &&& 7UL) <> 0UL then 0UL
    else
        // freePages is zero until the allocator is frozen.
        let mutable total = ArmPages.freePages state
        if total = 0UL then total <- ArmPages.freeze state
        if total <= ScratchPages then 0UL
        else
            let free = total - ScratchPages
            let scratch = ArmPages.allocPages state ScratchPages
            if not (allocated scratch ScratchPages) || ArmPages.freePages state <> free then 0UL
            elif not (checkPair state scratch free) then 0UL
            elif not (releasedOnce state scratch ScratchPages total) then 0UL
            // First fit from the same free pages must give the same extent again.
            elif ArmPages.allocPages state ScratchPages <> scratch then 0UL
            else
                fill scratch ScratchPages 0xA5A55A5A3C3CC3C3UL
                let ok = intact scratch ScratchPages 0xA5A55A5A3C3CC3C3UL
                fill scratch ScratchPages 0UL
                if not ok || ArmPages.freePages state <> free then 0UL
                else
                    write (bootInfo + FreePagesField) free
                    scratch
