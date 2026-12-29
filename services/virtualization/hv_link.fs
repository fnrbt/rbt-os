module HvLink

// ============================================================================
// Native SPSC link between a VMM and a guest without devices: one 2 MiB slot
// of guest-physical space in the MMIO hole, backed by independent 4 KiB frames.
// createBulk adds 8 MiB per direction in the eight slots directly above it.
// The VMM proc that owns the nested root creates the link after guest RAM and
// before any vCPU starts, and releases it after every worker has retired.
// ============================================================================

/// First byte above low guest RAM. A framebuffer VM uses the same slot, so
/// create refuses it there.
let gpa = 0xC0000000L

type Link = private {
    Adapter: HvLinkGuest.Link
    Frames: KPtr[]
    Bulk: KPtr[]            // guest TX half, then host TX half; empty without bulk
    Leaves: KPtr[]
    Slot: KPtr              // address of the first PD entry; one per Leaves table
    mutable Live: bool
}

let pages (laneCount: int) : int = HvLinkAbi.pages laneCount

let bulkPages (laneCount: int) : int = HvLinkAbi.bulkPages laneCount

let private tableEntries = 512
let private bulkFrames = 4096

let private entryAt (index: int) = index * 8<bytes>

// A present entry naming a table, never a large leaf.
let private isTable (entry: int64) = hvNptPresent entry && entry &&& 0x80L = 0L

// Write-back, never executable. The guest writes only its own half.
let private leafOf vendor (frame: KPtr) writable =
    let access = if writable then 3L else 1L
    let pa = int64 (paddrOfKva frame)
    if vendor = HV_VMX then pa ||| (6L <<< 3) ||| access
    else pa ||| (1L <<< 63) ||| 4L ||| access

let private zeroedPage () : KPtr =
    let page = pageAllocK ()
    if not (kIsNull page) then kZero page pageBytes
    page

let private freeFrames (frames: KPtr[]) =
    for i = 0 to frames.Length - 1 do
        if not (kIsNull frames.[i]) then pageFreeK frames.[i]
        frames.[i] <- kptrNull

let private allocFrames (frames: KPtr[]) =
    let mutable i = 0
    let mutable ok = true
    while i < frames.Length && ok do
        let frame = zeroedPage ()
        frames.[i] <- frame
        ok <- not (kIsNull frame)
        i <- i + 1
    ok

let private slotsEmpty (slot: KPtr) (count: int) =
    let mutable empty = true
    for i = 0 to count - 1 do
        if kRd64 slot (entryAt i) <> 0L then empty <- false
    empty

// Allocate everything first. The PD entries that publish the slots are written
// last, so a failure never leaves a trace in the nested tables. No vCPU runs on
// this root yet, so writing several entries cannot be observed halfway.
let private install vendor (pdpt: KPtr) (oldPd: KPtr) count bulkCount : Link option =
    let frames : KPtr[] = Array.zeroCreate count
    let bulk : KPtr[] = Array.zeroCreate bulkCount
    let leaves : KPtr[] = Array.zeroCreate (1 + bulkCount / tableEntries)
    let allocated = allocFrames frames && allocFrames bulk && allocFrames leaves
    let pd =
        if not allocated then kptrNull
        elif kIsNull oldPd then zeroedPage ()
        else oldPd
    if kIsNull pd then
        freeFrames leaves
        freeFrames bulk
        freeFrames frames
        None
    else
        for i = 0 to count - 1 do
            kWr64 leaves.[0] (entryAt i) (leafOf vendor frames.[i] (HvLinkAbi.writable i))
        for i = 0 to bulkCount - 1 do
            let leaf = leafOf vendor bulk.[i] (i < bulkCount / 2)
            kWr64 leaves.[1 + i / tableEntries] (entryAt (i % tableEntries)) leaf
        let adapter = HvLinkGuest.makeWithBulk true frames bulk
        let slot = kAdd pd (entryAt (int ((gpa >>> 21) &&& 511L)))
        for i = 0 to leaves.Length - 1 do
            kWr64 slot (entryAt i) (hvNptTable vendor (paddrOfKva leaves.[i]))
        if kIsNull oldPd then
            kWr64 pdpt (entryAt (int ((gpa >>> 30) &&& 511L))) (hvNptTable vendor (paddrOfKva pd))
        cpuMfence ()
        Some { Adapter = adapter; Frames = frames; Bulk = bulk; Leaves = leaves; Slot = slot; Live = true }

let private createWith (vendor: int) (root: KPtr) (pageBudget: int) (laneCount: int) (withBulk: bool) : Link option =
    if (vendor <> HV_VMX && vendor <> HV_SVM) || kIsNull root ||
       not (HvLinkAbi.validLaneCount laneCount) ||
       pageBudget < (if withBulk then bulkPages laneCount else pages laneCount) then None
    // Bit 63 of a nested entry is reserved unless the host enabled NX.
    elif vendor = HV_SVM && hwReadMsr 0xC0000080 &&& 0x800L = 0L then None
    else
        let count = HvLinkAbi.lanePages * laneCount
        let bulkCount = if withBulk then bulkFrames else 0
        let top = kRd64 root (entryAt (int ((gpa >>> 39) &&& 511L)))
        if count <= 0 || count > tableEntries || not (isTable top) then None
        else
            let pdpt = hvNptAddr top
            let upper = kRd64 pdpt (entryAt (int ((gpa >>> 30) &&& 511L)))
            if upper = 0L then install vendor pdpt kptrNull count bulkCount
            elif not (isTable upper) then None
            else
                let pd = hvNptAddr upper
                let slot = kAdd pd (entryAt (int ((gpa >>> 21) &&& 511L)))
                if not (slotsEmpty slot (1 + bulkCount / tableEntries)) then None
                else install vendor pdpt pd count bulkCount

/// Map a link into a nested root whose vCPUs have not started. None, with the
/// root unchanged, if the arguments, budget, slot or memory do not allow it.
let create (vendor: int) (root: KPtr) (pageBudget: int) (laneCount: int) : Link option =
    createWith vendor root pageBudget laneCount false

/// create plus the bulk aperture: 8 MiB of guest TX at gpa + 2 MiB, then 8 MiB
/// of host TX that the guest can only read. Budget with bulkPages.
let createBulk (vendor: int) (root: KPtr) (pageBudget: int) (laneCount: int) : Link option =
    createWith vendor root pageBudget laneCount true

/// Call after every vCPU was put and its worker retired, and before hvNptFree,
/// which frees the page directory. Repeated calls do nothing. The aperture is
/// gone afterwards, but received buffers may still be in use: see drained.
let release (link: Link) : unit =
    if link.Live then
        link.Live <- false
        HvLinkGuest.release link.Adapter
        for i = 0 to link.Leaves.Length - 1 do
            let entry = kRd64 link.Slot (entryAt i)
            if not (isTable entry) || hvNptAddr entry <> link.Leaves.[i] then
                kernelPanic "HV: link page table changed"
        for i = 0 to link.Leaves.Length - 1 do
            kWr64 link.Slot (entryAt i) 0L
        cpuMfence ()
        freeFrames link.Leaves
        freeFrames link.Bulk
        freeFrames link.Frames

/// Whether the link is released and every buffer received from the guest has been
/// freed. Keep the link's page budget reserved until then. Poll it from the proc
/// that released the link: it never waits, touches neither the aperture nor the
/// nested root, and stays true once true.
let drained (link: Link) : bool = HvLinkGuest.drained link.Adapter

let bind (link: Link) (slot: int) (tx: SendEndpoint) (rx: RecvEndpoint) : bool =
    HvLinkGuest.bind link.Adapter slot tx rx

let pump (link: Link) : bool = HvLinkGuest.pump link.Adapter

let trySend (link: Link) (slot: int) (frame: Wire.Frame) : bool =
    HvLinkGuest.trySend link.Adapter slot frame

let tryRecv (link: Link) (slot: int) : Wire.Frame option =
    HvLinkGuest.tryRecv link.Adapter slot

let close (link: Link) (slot: int) : unit = HvLinkGuest.close link.Adapter slot

let transport (link: Link) (slot: int) : Wire.Transport =
    HvLinkGuest.transport link.Adapter slot
