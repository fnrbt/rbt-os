/// EL0 address spaces for the two boot tasks (4 KiB granule, 39-bit VA, TTBR0 -> L1 root).
///
/// `arm_user_tables` runs once per pair, after arm_memory and before SMP. Each task gets its own L1, a copy of
/// the kernel root, so every EL1 mapping stays valid while the task runs. The copy shares the kernel's
/// lower tables; neither they nor the kernel root are ever written here. One new L1 slot leads to the
/// task's private L2 and its two L3 tables, which map the same addresses for both tasks:
///   0x4000000000  text, 1 to 16 pages       read-only, executable at EL0 only
///   0x4000011000  data, 1 page              read-write, never executable
///   0x4000013000  stack, 4 pages            read-write, never executable
///   0x4000020000  managed text, 8 pages     read-only, executable at EL0 only
///   0x4000028000  managed constants, 1 page read-only, never executable
///   0x4000029000  managed data, 1 page      read-write, never executable
///   0x4000400000  managed heap, 1 MiB       read-write, never executable
///   0x4000500000  managed stack, 1 MiB      read-write, never executable
/// One more page, the grant, is shared by moving its mapping and never by copying:
///   0x4000019000  grant, 1 page             client read-write, later service read-only; never executable
/// All other user addresses stay unmapped, including guard pages on both sides of data, stack, grant,
/// the managed image and the managed window (heap and stack, one physically contiguous range).
///
/// The caller does the barriers and the instruction cache maintenance for the copies of both texts before
/// using a TTBR0 value. After boot, `arm_user_page_step` moves the grant; only its two L3 slots change.
///
/// Freestanding subset: uint64/bool scalars, while/if and direct calls only.
module ArmUserSpace

[<Literal>]
let private Page = 0x1000UL
[<Literal>]
let private PageMask = 0xFFFUL
/// End of the 39-bit address space.
[<Literal>]
let private Limit = 0x8000000000UL

// User virtual addresses. All share one L1 slot, and all but the window one L2 slot.
[<Literal>]
let private TextVa = 0x4000000000UL
[<Literal>]
let private DataVa = 0x4000011000UL
[<Literal>]
let private StackVa = 0x4000013000UL
[<Literal>]
let private GrantVa = 0x4000019000UL
[<Literal>]
let private WindowVa = 0x4000400000UL

[<Literal>]
let private MaxTextBytes = 0x10000UL
[<Literal>]
let private StackBytes = 0x4000UL
/// Managed heap and stack. Fills one L3 table.
[<Literal>]
let private WindowBytes = 0x200000UL

// Physical layout of one task: byte offsets from its first page. The text copy comes last.
[<Literal>]
let private L1Offset = 0UL
[<Literal>]
let private L2Offset = 0x1000UL
[<Literal>]
let private L3Offset = 0x2000UL
[<Literal>]
let private DataOffset = 0x3000UL
[<Literal>]
let private StackOffset = 0x4000UL
[<Literal>]
let private WindowL3Offset = 0x8000UL
[<Literal>]
let private ImageOffset = 0x9000UL
[<Literal>]
let private WindowOffset = 0x13000UL
[<Literal>]
let private TextOffset = 0x213000UL

// Page attributes, without the type bits. Both set AF (bit 10), nG (bit 11), inner shareable
// (bits 9:8) and AP[1] (bit 6, EL0 access) with attr0. Read-only is bit 7, PXN bit 53, UXN bit 54.
[<Literal>]
let private UserText = 0x0020000000000FC0UL // read-only, PXN
[<Literal>]
let private UserData = 0x0060000000000F40UL // read-write, UXN PXN
[<Literal>]
let private UserReadOnly = 0x0060000000000FC0UL // read-only, UXN PXN

/// Descriptor type of a table (L1, L2) and of a page (L3).
[<Literal>]
let private TableType = 3UL
[<Literal>]
let private PageType = 3UL

// Task tags, also used as ASIDs; the kernel uses 0.
[<Literal>]
let private ClientTag = 1UL
[<Literal>]
let private ServiceTag = 2UL

// Grant states: who has the page mapped.
[<Literal>]
let private Retired = 0UL      // nobody, for good
[<Literal>]
let private ClientOwned = 1UL  // client, read-write
[<Literal>]
let private ServiceOwned = 2UL // service, read-only
[<Literal>]
let private Queued = 3UL       // nobody, on its way to the service

// Results of a grant step.
[<Literal>]
let private StepFailed = 0UL
[<Literal>]
let private StepIdle = 1UL
[<Literal>]
let private StepDone = 2UL

// Boot info fields. The TTBR, data, text, image copy and window fields hold one word per task.
[<Literal>]
let private RootField = 0x100UL
[<Literal>]
let private AllocatorField = 0x108UL
[<Literal>]
let private FreePagesField = 0x110UL
[<Literal>]
let private TtbrField = 0x180UL
[<Literal>]
let private DataField = 0x190UL
[<Literal>]
let private TextField = 0x1A0UL
[<Literal>]
let private GrantPageField = 0x500UL
[<Literal>]
let private GrantClientParField = 0x508UL  // address translation evidence, written by the assembly
[<Literal>]
let private GrantServiceParField = 0x510UL
[<Literal>]
let private GrantDesiredField = 0x518UL    // written by the kernel once it has authorized the change
[<Literal>]
let private GrantStateField = 0x520UL
[<Literal>]
let private GrantVerifiedField = 0x528UL   // mask written by the assembly
[<Literal>]
let private ImageField = 0x900UL           // start of the client/service pair, set before arm_user_tables
[<Literal>]
let private ImageCopyField = 0x908UL
[<Literal>]
let private WindowField = 0x918UL
[<Literal>]
let private WindowParField = 0x928UL       // address translation evidence, written by the assembly

// The scheduler's reap must be complete, with both roots offline, before release.
// Only the evidence at 0xb40..0xb68 survives release. The allocator pointer pins
// the live extent to the allocator that issued it and is initially zero in BSS.
[<Literal>]
let private Reaped = 0xB38UL
[<Literal>]
let private FreeBefore = 0xB40UL
[<Literal>]
let private FreeActive = 0xB48UL
[<Literal>]
let private FreeAfter = 0xB50UL
[<Literal>]
let private ExtentBase = 0xB58UL
[<Literal>]
let private ExtentPages = 0xB60UL
[<Literal>]
let private ScrubbedPages = 0xB68UL
[<Literal>]
let private LiveAllocator = 0xB70UL
[<Literal>]
let private LiveKernelRoot = 0xB78UL

let private read (at: uint64) : uint64 =
    uint64 (Addr.kRd64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 at))) 0<bytes>)

let private write (at: uint64) (value: uint64) : unit =
    Addr.kWr64 (Addr.kvaOfPaddr (Addr.paddrOf (int64 at))) 0<bytes> (int64 value)

let private clear (start: uint64) (bytes: uint64) : unit =
    let mutable offset = 0UL
    while offset < bytes do
        write (start + offset) 0UL
        offset <- offset + 8UL

let private copy (source: uint64) (target: uint64) (bytes: uint64) : unit =
    let mutable offset = 0UL
    while offset < bytes do
        write (target + offset) (read (source + offset))
        offset <- offset + 8UL

/// A nonzero page address inside the 39-bit space.
let private pageValid (at: uint64) : bool =
    at <> 0UL && at < Limit && (at &&& PageMask) = 0UL

/// One to 16 whole pages.
let private textValid (first: uint64) (last: uint64) : bool =
    pageValid first
    && (last &&& PageMask) = 0UL
    && first < last
    && last <= Limit
    && last - first <= MaxTextBytes

/// Address of the L1 slot covering the user addresses.
let private userSlot (root: uint64) : uint64 =
    root + ((TextVa >>> 30) <<< 3)

/// Address of the L2 slot for the user address `va`.
let private tableSlot (l2: uint64) (va: uint64) : uint64 =
    l2 + (((va >>> 21) &&& 511UL) <<< 3)

/// Address of the L3 slot for the user address `va`.
let private pageSlot (l3: uint64) (va: uint64) : uint64 =
    l3 + (((va >>> 12) &&& 511UL) <<< 3)

/// Map `bytes` at `va` to the physical range at `pa`. `l3` is the table covering all of them.
let private mapPages (l3: uint64) (va: uint64) (pa: uint64) (bytes: uint64) (attrs: uint64) : unit =
    let mutable offset = 0UL
    while offset < bytes do
        write (pageSlot l3 (va + offset)) ((pa + offset) ||| attrs ||| PageType)
        offset <- offset + Page

/// Fill in the uncleared extent at `task`, except for the managed parts: clear L2 up to the window's L3
/// (the L1 and text copies overwrite their pages), then page contents, then L3, L2 and L1.
let private buildTask (task: uint64) (kernelRoot: uint64) (textStart: uint64) (textBytes: uint64) (tag: uint64) : unit =
    let l1 = task + L1Offset
    let l2 = task + L2Offset
    let l3 = task + L3Offset
    clear (task + L2Offset) (WindowL3Offset - L2Offset)
    copy textStart (task + TextOffset) textBytes
    write (task + DataOffset) tag
    mapPages l3 TextVa (task + TextOffset) textBytes UserText
    mapPages l3 DataVa (task + DataOffset) Page UserData
    mapPages l3 StackVa (task + StackOffset) StackBytes UserData
    write (tableSlot l2 TextVa) (l3 ||| TableType)
    copy kernelRoot l1 Page
    write (userSlot l1) (l2 ||| TableType)

/// Copy the complete role-specific linked pages, including padding and initial
/// writable data, never the following metadata page. The window fills all 512
/// slots, so its L3 needs no clearing.
let private addManaged (task: uint64) (image: uint64) : unit =
    let l3 = task + L3Offset
    let windowL3 = task + WindowL3Offset
    let text = task + ImageOffset
    let imageVa = ArmUserLayout.ImageBase
    let constants = ArmUserLayout.TextLimit
    let data = constants + Page
    copy image text ArmUserLayout.ImageBytes
    clear (task + WindowOffset) WindowBytes
    mapPages l3 imageVa text constants UserText
    mapPages l3 (imageVa + constants) (text + constants) Page UserReadOnly
    mapPages l3 (imageVa + data) (text + data) Page UserData
    mapPages windowL3 WindowVa (task + WindowOffset) WindowBytes UserData
    write (tableSlot (task + L2Offset) WindowVa) (windowL3 ||| TableType)

/// Store the boot info words of task `tag` (1 or 2).
let private publishTask (bootInfo: uint64) (task: uint64) (tag: uint64) : unit =
    let index = (tag - 1UL) <<< 3
    write (bootInfo + TtbrField + index) ((task + L1Offset) ||| (tag <<< 48))
    write (bootInfo + DataField + index) (task + DataOffset)
    write (bootInfo + TextField + index) (task + TextOffset)
    write (bootInfo + ImageCopyField + index) (task + ImageOffset)
    write (bootInfo + WindowField + index) (task + WindowOffset)
    write (bootInfo + WindowParField + index) 0UL

/// Zero the grant page, the only time the kernel touches its contents, and give it to the client.
let private publishGrant (bootInfo: uint64) (client: uint64) (page: uint64) : unit =
    clear page Page
    mapPages (client + L3Offset) GrantVa page Page UserData
    write (bootInfo + GrantPageField) page
    write (bootInfo + GrantClientParField) 0UL
    write (bootInfo + GrantServiceParField) 0UL
    write (bootInfo + GrantDesiredField) ClientOwned
    write (bootInfo + GrantStateField) ClientOwned
    write (bootInfo + GrantVerifiedField) 0UL

/// Build both address spaces from the shared shim [textStart, textEnd) and the
/// two linked managed images. The sources are identity mapped, outside allocator RAM.
/// Returns 1UL on success. On failure returns 0UL with nothing allocated and the boot info unchanged:
/// the allocation is the last step that can fail.
[<NoAllocSysV("arm_user_tables")>]
let tables (bootInfo: uint64) (textStart: uint64) (textEnd: uint64) : uint64 =
    if not (pageValid bootInfo) || not (textValid textStart textEnd) then 0UL
    elif read (bootInfo + LiveAllocator) <> 0UL || read (bootInfo + Reaped) <> 0UL then 0UL
    else
        let kernelRoot = read (bootInfo + RootField)
        let state = read (bootInfo + AllocatorField)
        if not (pageValid kernelRoot) || not (pageValid state) then 0UL
        elif read (userSlot kernelRoot) <> 0UL then 0UL
        else
            let textBytes = textEnd - textStart
            let taskBytes = TextOffset + textBytes
            // One extent: client, service, grant page.
            let count = (taskBytes + taskBytes + Page) >>> 12
            let before = ArmPages.freePages state
            let first =
                if before < count || not (ArmUserImage.admit bootInfo) then 0UL
                else ArmPages.allocPages state count
            if first = 0UL then 0UL
            else
                let second = first + taskBytes
                let clientImage = read (bootInfo + ImageField)
                buildTask first kernelRoot textStart textBytes ClientTag
                buildTask second kernelRoot textStart textBytes ServiceTag
                addManaged first clientImage
                addManaged second (ArmUserImage.serviceSource clientImage)
                publishTask bootInfo first ClientTag
                publishTask bootInfo second ServiceTag
                ArmUserImage.publish bootInfo (first + ImageOffset) (second + ImageOffset)
                publishGrant bootInfo first (second + taskBytes)
                let active = ArmPages.freePages state
                write (bootInfo + FreePagesField) active
                write (bootInfo + FreeBefore) before
                write (bootInfo + FreeActive) active
                write (bootInfo + FreeAfter) 0UL
                write (bootInfo + ExtentBase) first
                write (bootInfo + ExtentPages) count
                write (bootInfo + ScrubbedPages) 0UL
                write (bootInfo + LiveKernelRoot) kernelRoot
                write (bootInfo + LiveAllocator) state
                1UL

/// First page of task `tag`, from its published TTBR0 value. Not a valid page if the ASID is wrong.
let private taskOf (bootInfo: uint64) (tag: uint64) : uint64 =
    (read (bootInfo + TtbrField + ((tag - 1UL) <<< 3)) ^^^ (tag <<< 48)) - L1Offset

/// The state one step from `current` towards a different `desired`, or `current` if that is not allowed.
/// The client's mapping always goes through Queued on its way to the service.
let private nextState (current: uint64) (desired: uint64) : uint64 =
    if current = Retired then current
    elif desired = Retired then Retired
    elif current = ClientOwned && (desired = Queued || desired = ServiceOwned) then Queued
    elif current = Queued && desired = ServiceOwned then ServiceOwned
    else current

/// Move the grant one step towards the desired state. Returns 2UL after a step, 1UL if there is nothing
/// to do, and 0UL with nothing changed for a forbidden transition or if the state, the page or either
/// L3 slot is not as expected.
///
/// Runs at EL1 with DAIF masked, one call at a time. After 2UL the caller must finish the barriers and
/// the TLB invalidation before calling again or returning to EL0. Each step changes at most one slot,
/// between empty and valid, so no valid descriptor is ever replaced by another.
[<NoAllocSysV("arm_user_page_step")>]
let pageStep (bootInfo: uint64) : uint64 =
    if not (pageValid bootInfo) then StepFailed
    else
        let page = read (bootInfo + GrantPageField)
        let client = taskOf bootInfo ClientTag
        let service = taskOf bootInfo ServiceTag
        let current = read (bootInfo + GrantStateField)
        let desired = read (bootInfo + GrantDesiredField)
        if not (pageValid page) || not (pageValid client) || not (pageValid service) then StepFailed
        elif current > Queued then StepFailed
        else
            let clientSlot = pageSlot (client + L3Offset) GrantVa
            let serviceSlot = pageSlot (service + L3Offset) GrantVa
            let clientEntry = if current = ClientOwned then page ||| UserData ||| PageType else 0UL
            let serviceEntry = page ||| UserReadOnly ||| PageType
            let serviceExpected = if current = ServiceOwned then serviceEntry else 0UL
            if read clientSlot <> clientEntry || read serviceSlot <> serviceExpected then StepFailed
            elif desired = current then StepIdle
            else
                let next = nextState current desired
                if next = current then StepFailed
                else
                    if next = ServiceOwned then write serviceSlot serviceEntry
                    elif current = ClientOwned then write clientSlot 0UL
                    elif current = ServiceOwned then write serviceSlot 0UL
                    write (bootInfo + GrantStateField) next
                    StepDone

/// Check the private table links and every shared kernel root entry without
/// following any descriptor from the retiring address space.
let private detachedTask (boot: uint64) (root: uint64) (task: uint64) (index: uint64) : bool =
    let l2 = task + L2Offset
    let l3 = task + L3Offset
    let mutable ok =
        read (boot + DataField + index) = task + DataOffset
        && read (boot + TextField + index) = task + TextOffset
        && read (boot + ImageCopyField + index) = task + ImageOffset
        && read (boot + WindowField + index) = task + WindowOffset
        && read (pageSlot l3 GrantVa) = 0UL
    let mutable off = 0UL
    while ok && off < Page do
        let l1Entry =
            if root + off = userSlot root then l2 ||| TableType
            else read (root + off)
        let l2Entry =
            if l2 + off = tableSlot l2 TextVa then l3 ||| TableType
            elif l2 + off = tableSlot l2 WindowVa then (task + WindowL3Offset) ||| TableType
            else 0UL
        ok <- read (task + L1Offset + off) = l1Entry && read (l2 + off) = l2Entry
        off <- off + 8UL
    ok

/// Both TTBRs must name the original pair in order. Derive its size from their
/// spacing and cross-check it against the allocation and the final grant page.
let private ownsExtent (boot: uint64) (state: uint64) (first: uint64) (count: uint64) : bool =
    let root = read (boot + RootField)
    let second = taskOf boot ServiceTag
    let stride = second - first
    pageValid state && state = read (boot + AllocatorField)
    && pageValid first && first = taskOf boot ClientTag && pageValid second
    && stride > TextOffset && stride <= TextOffset + MaxTextBytes
    && count = ((stride + stride + Page) >>> 12)
    && read (boot + FreeBefore) - read (boot + FreeActive) = count
    && read (boot + GrantPageField) = second + stride
    && read (boot + GrantDesiredField) = Retired && read (boot + GrantStateField) = Retired
    && ArmPages.allocatedPages state first count
    && root = read (boot + LiveKernelRoot) && pageValid root && read (userSlot root) = 0UL
    && detachedTask boot root first 0UL && detachedTask boot root second 8UL

/// Read back separately from the stores, while the entire range is still held.
let private scrub (first: uint64) (bytes: uint64) : bool =
    clear first bytes
    let mutable offset = 0UL
    let mutable ok = true
    while ok && offset < bytes do
        ok <- read (first + offset) = 0UL
        offset <- offset + 8UL
    ok

/// Build a pure split-TTBR0 EL0-only L1 root with ZERO kernel entries (for TTBR1_EL1 kernel /
/// TTBR0_EL1 user split). Only the user L1 slot (0x4000000000) is populated; all other L1 slots
/// remain invalid so EL0 cannot even observe kernel page-table entries in TTBR0_EL1.
/// Returns the ASID-tagged TTBR0_EL1 value `(asid <<< 48) ||| l1`.
let buildSplitTask (task: uint64) (textStart: uint64) (textBytes: uint64) (asid: uint64) : uint64 =
    let l1 = task + L1Offset
    let l2 = task + L2Offset
    let l3 = task + L3Offset
    clear l1 (WindowL3Offset - L1Offset)
    copy textStart (task + TextOffset) textBytes
    write (task + DataOffset) asid
    mapPages l3 TextVa (task + TextOffset) textBytes UserText
    mapPages l3 DataVa (task + DataOffset) Page UserData
    mapPages l3 StackVa (task + StackOffset) StackBytes UserData
    write (tableSlot l2 TextVa) (l3 ||| TableType)
    write (userSlot l1) (l2 ||| TableType)
    l1 ||| ((asid &&& 0xFFFFUL) <<< 48)

/// Only after both tasks have stopped, on the boot CPU's kernel root with
/// interrupts masked. No user ASID runs again until arm_user_prepare completes
/// its cache maintenance and VMALLE1. Never recycle a partially scrubbed extent.
let release (boot: uint64) : uint64 =
    if not (pageValid boot) || read (boot + Reaped) <> 1UL then 0UL
    else
        let state = read (boot + LiveAllocator)
        let first = read (boot + ExtentBase)
        let count = read (boot + ExtentPages)
        if not (ownsExtent boot state first count) then 0UL
        elif not (scrub first (count <<< 12)) then 0UL
        elif not (ArmPages.releasePages state first count) then 0UL
        else
            let free = ArmPages.freePages state
            clear (boot + TtbrField) 48UL
            clear (boot + ImageCopyField) 48UL
            clear (boot + GrantPageField) 48UL
            write (boot + FreePagesField) free
            write (boot + FreeAfter) free
            write (boot + ScrubbedPages) count
            write (boot + LiveKernelRoot) 0UL
            write (boot + LiveAllocator) 0UL
            write (boot + Reaped) 0UL
            1UL
