module UmSection

open Units
open Addr
open Base
open Page
open Hw
open Rt

let internal umPageAddressMask = 0x000FFFFFFFFFF000L
let internal umNx = 1L <<< 63
// A borrowed leaf is never freed by the page-table walker.
let internal umLoan = 0x200L
// A non-present reserved leaf contains only this software bit.
let private umReserved = 0x400L
// The leaf of a copy-on-write view maps the view's own frame, not the section's.
let private umPrivate = 0x800L
let private umAccessedDirty = 0x60L

let internal umTryNewPage () : KPtr =
    let page = pageAllocK ()
    if page <> kptrNull then kZero page pageBytes
    page

// Tables are private to this address space. Never descend into large or
// supervisor mappings, even when the requested leaf is absent.
let private tryTableChild (parent: KPtr) index =
    if parent = kptrNull then kptrNull
    else
        let off = index * 8<bytes>
        let entry = kRd64 parent off
        if entry &&& 1L = 0L then
            let child = umTryNewPage ()
            if child <> kptrNull then kWr64 parent off (int64 (paddrOfKva child) ||| 7L)
            child
        elif entry &&& 0x80L <> 0L || entry &&& 4L = 0L then kptrNull
        else kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))

let private tryInstallUserLeaf (root: KPtr) (va: UserVa) (entry: int64) =
    let address = int64 va
    let pml4i = int ((address >>> 39) &&& 0x1FFL)
    let pdpti = int ((address >>> 30) &&& 0x1FFL)
    let pdi = int ((address >>> 21) &&& 0x1FFL)
    let pti = int ((address >>> 12) &&& 0x1FFL)
    let pdpt = tryTableChild root pml4i
    let pd = tryTableChild pdpt pdpti
    let pt = tryTableChild pd pdi
    let off = pti * 8<bytes>
    if pt = kptrNull || kRd64 pt off &&& (1L ||| umReserved) <> 0L then false
    else
        kWr64 pt off entry
        true

let internal umTryMapUserPage (root: KPtr) (va: UserVa) (page: PAddr) (flags: int64) =
    tryInstallUserLeaf root va ((int64 page &&& umPageAddressMask) ||| flags)

let internal umLeafSlot (root: KPtr) (va: UserVa) =
    let mutable table = root
    let mutable shift = 39
    while shift > 12 && table <> kptrNull do
        let entry = kRd64 table ((int (int64 va >>> shift) &&& 511) * 8<bytes>)
        table <- if entry &&& 0x87L <> 7L then kptrNull else kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
        shift <- shift - 9
    if table = kptrNull then kptrNull
    else kAdd table ((int (int64 va >>> 12) &&& 511) * 8<bytes>)

// This aperture is in the private user PDPT and excludes image, IPC, heap,
// display and stack ranges. The caller chooses addresses within it explicitly.
let apertureBase = umUserWindowBase + 0x4000000L<userva>
let apertureSize = 0x8000000<bytes>
let maxSize = 0x1400000<bytes>

// The ring-3 gate and all its hosts are pinned to the BSP. Its kernel CR3 is
// restored before returning to managed code, and the next entry reloads the
// user CR3. BSP host code can therefore revoke any view synchronously, even
// from a blocked peer, without a cross-CPU TLB protocol. No operation yields.
let private onBsp () = cpuIndex () = 0

// The target page is an address-space lifetime record, not a registry. It
// contains incoming view chunk pointers and, only for owners, pointers to
// lazily allocated private owner slot pages. No heap refs cross proc boundaries.
let private ownerChunks = 4
let private ownersPerChunk = pageBytes / 16<bytes>
let private ownerSlots = ownerChunks * ownersPerChunk
// The pager and host share this supervisor-only stop word on the BSP.
// It belongs to one target lifetime, never to a reusable PID or user VA.
let private stopOffset = 12<bytes>
let private ownerBase = 16<bytes>
let private viewBase = ownerBase + ownerChunks * 8<bytes>
// The host and its caller retain separate leases to this cell. Only a
// stopped pager host can have a subordinate page root selected on its lease.
let private activeOffset = pageBytes - 8<bytes>
// View directory inside cell: up to 16 lazily-allocated 4 KiB view-chunk pages,
// each holding 102 40-byte view records (1,632 simultaneous section views per target).
let private viewChunks = 16
let private viewsPerChunk = pageBytes / 40<bytes>
let private maxViews = 1024
let private ownerChunkPtr cell c = kAdd cell (ownerBase + c * 8<bytes>)
let private ownerSlot cell index =
    let c = index / ownersPerChunk
    let j = index % ownersPerChunk
    let chunk = kRdPtr (ownerChunkPtr cell c) 0<bytes>
    if chunk = kptrNull then kptrNull else kAdd chunk (j * 16<bytes>)
let private viewChunkPtr cell c = kAdd cell (viewBase + c * 8<bytes>)
let private viewInChunk chunk j = kAdd chunk (j * 40<bytes>)

// Target leases are local to the holder; only retain creates a lease for
// spawn wiring. Section keys carry the generation of the owning target slot.
type Target = private { mutable Cell: KPtr }
type Section = private { Owner: Target; Slot: int; Generation: int64 }
type Access = ReadOnly | OwnerWrite | CopyOnWrite

// The root owner creates exactly one target before publication and retires
// it before freeing the root. A target cannot be rebound to a new root.
let internal createTarget (root: KPtr) =
    if not (onBsp ()) || root = kptrNull || kRd64 root 8<bytes> &&& 0x87L <> 7L then None
    else
        let cell = umTryNewPage ()
        if cell = kptrNull then None
        else
            kWrPtr cell 0<bytes> root
            kWrPtr cell activeOffset root
            kWr32 cell 8<bytes> 1
            Some { Cell = cell }

let private liveCell (target: Target) =
    let cell = target.Cell
    if cell <> kptrNull && kRdPtr cell 0<bytes> <> kptrNull then cell else kptrNull

let internal activeRoot (target: Target) = kRdPtr target.Cell activeOffset
let internal stopTarget (target: Target) = kWr32 target.Cell stopOffset 1
let internal stopped (target: Target) = kRd32 target.Cell stopOffset <> 0

let internal selectRoot owner child =
    let cell = liveCell owner
    let selected = liveCell child
    if not (onBsp ()) || cell = kptrNull || selected = kptrNull then false
    else
        kWrPtr cell activeOffset (kRdPtr selected 0<bytes>)
        true

let internal retainTarget (target: Target) =
    if not (onBsp ()) then kernelPanic "section target retain off BSP"
    let cell = liveCell target
    if cell = kptrNull then kernelPanic "invalid section target retain"
    kWr32 cell 8<bytes> (kRd32 cell 8<bytes> + 1)
    { Cell = cell }

let private sectionState section =
    let cell = liveCell section.Owner
    if cell = kptrNull then kptrNull
    else
        let slot = ownerSlot cell section.Slot
        if slot = kptrNull || kRd64 slot 8<bytes> <> section.Generation then kptrNull else kRdPtr slot 0<bytes>

// Section: length, view count, optional writable owner, view list head,
// then a directory of frame-vector pages. Allocate vectors only for the
// requested length. Neither backing nor its vectors need contiguous RAM.
// The last word counts the private frames of all its copy-on-write views.
let private privateOffset = pageBytes - 4<bytes>
let private chunkSpan = (int pageBytes / 8) * pageBytes
let private chunkSlot (offset: int<bytes>) = 24<bytes> + (offset / chunkSpan) * 8<bytes>
let private frameSlot (offset: int<bytes>) = ((offset % chunkSpan) / pageBytes) * 8<bytes>
let private frameAt state offset = kRdPtr (kRdPtr state (chunkSlot offset)) (frameSlot offset)
let private advance (va: UserVa) (offset: int<bytes>) = va + int64 offset * 1L<userva>

// Charge each backing once, regardless of how many roots project it.
// A live target owns its cell, an optional owner directory, and for each
// section its header, frame vectors, data and the private frames of its views.
// Views live inside target cells.
let internal ownership (target: Target) =
    let cell = liveCell target
    let mutable pages = 1
    let mutable sections = 0
    let mutable views = 0
    for c = 0 to ownerChunks - 1 do
        let chunk = kRdPtr (ownerChunkPtr cell c) 0<bytes>
        if chunk <> kptrNull then
            pages <- pages + 1
            for j = 0 to ownersPerChunk - 1 do
                let state = kRdPtr (kAdd chunk (j * 16<bytes>)) 0<bytes>
                if state <> kptrNull then
                    let length = kRd32 state 0<bytes> * 1<bytes>
                    pages <- pages + 1 + (length + chunkSpan - 1<bytes>) / chunkSpan + length / pageBytes
                    pages <- pages + kRd32 state privateOffset
                    sections <- sections + 1
                    views <- views + kRd32 state 4<bytes>
    for c = 0 to viewChunks - 1 do
        if kRdPtr (viewChunkPtr cell c) 0<bytes> <> kptrNull then pages <- pages + 1
    struct (pages, sections, views)

// Frames that writes to copy-on-write views of this owner's sections have taken.
let internal privatePages (target: Target) =
    let cell = liveCell target
    let mutable pages = 0
    if cell <> kptrNull then
        for c = 0 to ownerChunks - 1 do
            let chunk = kRdPtr (ownerChunkPtr cell c) 0<bytes>
            if chunk <> kptrNull then
                for j = 0 to ownersPerChunk - 1 do
                    let state = kRdPtr (kAdd chunk (j * 16<bytes>)) 0<bytes>
                    if state <> kptrNull then pages <- pages + kRd32 state privateOffset
    pages

let private freeBacking state =
    let mutable freed = 0
    let mutable slot = 24<bytes>
    let mutable chunk = kRdPtr state slot
    while chunk <> kptrNull do
        let mutable offset = 0<bytes>
        let mutable frame = kRdPtr chunk offset
        while offset < pageBytes && frame <> kptrNull do
            pageFreeK frame
            freed <- freed + 1
            offset <- offset + 8<bytes>
            if offset < pageBytes then frame <- kRdPtr chunk offset
        pageFreeK chunk
        freed <- freed + 1
        slot <- slot + 8<bytes>
        chunk <- kRdPtr state slot
    pageFreeK state
    freed + 1

let create (owner: Target) (length: int<bytes>) allowOwnerWrite =
    if not (onBsp ()) || length <= 0<bytes> || length > maxSize || length % pageBytes <> 0<bytes> then None
    else
        let cell = liveCell owner
        if cell = kptrNull then None
        else
            let mutable freeIdx = -1
            let mutable c = 0
            while freeIdx < 0 && c < ownerChunks do
                let mutable chunk = kRdPtr (ownerChunkPtr cell c) 0<bytes>
                if chunk = kptrNull then
                    chunk <- umTryNewPage ()
                    if chunk <> kptrNull then kWrPtr (ownerChunkPtr cell c) 0<bytes> chunk
                if chunk <> kptrNull then
                    let mutable j = 0
                    while j < ownersPerChunk && kRdPtr (kAdd chunk (j * 16<bytes>)) 0<bytes> <> kptrNull do j <- j + 1
                    if j < ownersPerChunk then freeIdx <- c * ownersPerChunk + j
                c <- c + 1
            if freeIdx < 0 then None
            else
                let i = freeIdx
                let state = umTryNewPage ()
                if state = kptrNull then None
                else
                    let mutable allocated = 0<bytes>
                    let mutable chunk = kptrNull
                    let mutable ok = true
                    while ok && allocated < length do
                        let slot = frameSlot allocated
                        if slot = 0<bytes> then
                            chunk <- umTryNewPage ()
                            if chunk <> kptrNull then kWrPtr state (chunkSlot allocated) chunk
                        if chunk = kptrNull then ok <- false
                        else
                            let frame = umTryNewPage ()
                            if frame = kptrNull then ok <- false
                            else
                                kWrPtr chunk slot frame
                                allocated <- allocated + pageBytes
                    if not ok then
                        freeBacking state |> ignore
                        None
                    else
                        let slot = ownerSlot cell i
                        let generation = kRd64 slot 8<bytes> + 1L
                        kWr32 state 0<bytes> (int length)
                        if allowOwnerWrite then kWrPtr state 8<bytes> cell
                        kWr64 slot 8<bytes> generation
                        kWrPtr slot 0<bytes> state
                        Some { Owner = owner; Slot = i; Generation = generation }

let private sectionFlags writable = umNx ||| umLoan ||| (if writable then 7L else 5L)
let private sectionLeaf state offset flags = int64 (paddrOfKva (frameAt state offset)) ||| flags

let private privateLeaf (entry: int64) =
    let flags = entry &&& ~~~(umAccessedDirty ||| umPageAddressMask)
    flags = (sectionFlags true ||| umPrivate)

// Returns how many private frames this freed. Their contents end with the view.
let private clearLeaves root va state offset length flags sparse copied =
    let mutable freed = 0
    let mutable i = 0<bytes>
    while i < length do
        let leaf = umLeafSlot root (advance va i)
        if leaf = kptrNull then kernelPanic "shared section leaf changed"
        let entry = kRd64 leaf 0<bytes>
        let own = copied && privateLeaf entry
        // Hardware may set accessed/dirty bits on a published leaf only.
        if not own && not (sparse && entry = umReserved) &&
           entry &&& ~~~umAccessedDirty <> sectionLeaf state (offset + i) flags then
            kernelPanic "shared section leaf changed"
        kWr64 leaf 0<bytes> 0L
        if own then
            pcidFlushSpaceVa root (int64 (advance va i))
            pageFreeK (kvaOfPaddr (paddrOf (entry &&& umPageAddressMask)))
            freed <- freed + 1
        i <- i + pageBytes
    if length > 0<bytes> then
        pcidFlushSpaceRange root (int64 va) (int (length / pageBytes))
    freed

// View: backing state, next view of that backing, target root, user VA,
// byte offset into backing, and signed byte length (negative for owner RW).
// The length is page-aligned, so its low bits mark a sparse view and a
// copy-on-write one. The latter's leaves are read-only until privatize.
let private sparseView = 1
let private copyView = 2
let private viewLength size = abs (size &&& ~~~(sparseView ||| copyView)) * 1<bytes>

let private removeView (link: KPtr) (view: KPtr) =
    let state = kRdPtr view 0<bytes>
    let size = kRd32 view 36<bytes>
    let freed =
        clearLeaves (kRdPtr view 16<bytes>) (kRd64 view 24<bytes> * 1L<userva>) state
            (kRd32 view 32<bytes> * 1<bytes>) (viewLength size) (sectionFlags (size < 0))
            (size &&& sparseView <> 0) (size &&& copyView <> 0)
    kWr32 state privateOffset (kRd32 state privateOffset - freed)
    kWrPtr link 0<bytes> (kRdPtr view 8<bytes>)
    kWrPtr view 0<bytes> kptrNull
    kWr32 state 4<bytes> (kRd32 state 4<bytes> - 1)
    freed

let private closeSlot slot =
    let mutable freed = 0
    let state = kRdPtr slot 0<bytes>
    let head = kAdd state 16<bytes>
    let mutable view = kRdPtr head 0<bytes>
    while view <> kptrNull do
        freed <- freed + removeView head view
        view <- kRdPtr head 0<bytes>
    kWrPtr slot 0<bytes> kptrNull
    freed + freeBacking state

let private retireCell cell =
    let mutable freed = 0
    if kRdPtr cell 0<bytes> <> kptrNull then
        for c in 0 .. ownerChunks - 1 do
            let owners = kRdPtr (ownerChunkPtr cell c) 0<bytes>
            if owners <> kptrNull then
                for j in 0 .. ownersPerChunk - 1 do
                    let slot = kAdd owners (j * 16<bytes>)
                    if kRdPtr slot 0<bytes> <> kptrNull then freed <- freed + closeSlot slot
                pageFreeK owners
                freed <- freed + 1
                kWrPtr (ownerChunkPtr cell c) 0<bytes> kptrNull
        for c in 0 .. viewChunks - 1 do
            let chunk = kRdPtr (viewChunkPtr cell c) 0<bytes>
            if chunk <> kptrNull then
                for j in 0 .. viewsPerChunk - 1 do
                    let view = viewInChunk chunk j
                    let state = kRdPtr view 0<bytes>
                    if state <> kptrNull then
                        let mutable link = kAdd state 16<bytes>
                        while kRdPtr link 0<bytes> <> view do link <- kAdd (kRdPtr link 0<bytes>) 8<bytes>
                        freed <- freed + removeView link view
                pageFreeK chunk
                freed <- freed + 1
                kWrPtr (viewChunkPtr cell c) 0<bytes> kptrNull
        kWrPtr cell 0<bytes> kptrNull
        kWrPtr cell activeOffset kptrNull
    freed

// Quiesce before destroying the page tables, regardless of who holds leases.
let retireTarget (target: Target) =
    if not (onBsp ()) then kernelPanic "section target retire off BSP"
    if target.Cell <> kptrNull then retireCell target.Cell |> ignore

let internal releaseCounted (target: Target) =
    if not (onBsp ()) then kernelPanic "section target release off BSP"
    let cell = target.Cell
    if cell = kptrNull then 0
    else
        target.Cell <- kptrNull
        let refs = kRd32 cell 8<bytes> - 1
        if refs = 0 then
            let freed = retireCell cell
            pageFreeK cell
            freed + 1
        else
            kWr32 cell 8<bytes> refs
            0

let releaseTarget target = releaseCounted target |> ignore

let private fits (total: int<bytes>) (offset: int<bytes>) (length: int<bytes>) =
    offset >= 0<bytes> && length > 0<bytes> && offset <= total - length

// The issuer can initialize read-only backing without granting user write
// access. The other end is caller-owned kernel memory, never a guest VA.
let private copy section offset (buffer: KPtr) length intoSection =
    if not (onBsp ()) || buffer = kptrNull then false
    else
        let state = sectionState section
        if state = kptrNull || not (fits (kRd32 state 0<bytes> * 1<bytes>) offset length) then false
        else
            let mutable copied = 0<bytes>
            while copied < length do
                let at = offset + copied
                let within = at % pageBytes
                let count = min (length - copied) (pageBytes - within)
                let remote = kAdd (frameAt state at) within
                let local = kAdd buffer copied
                if intoSection then kCopy remote local count else kCopy local remote count
                copied <- copied + count
            true

let copyIn section offset source length = copy section offset source length true
let copyOut section offset destination length = copy section offset destination length false

let private installView sparse section issuer (target: Target) (va: UserVa) offset length access =
    let vaOffset = va - apertureBase
    if not (onBsp ()) || va < apertureBase || vaOffset > int64 (apertureSize - pageBytes) * 1L<userva> ||
       int64 vaOffset % int64 pageBytes <> 0L || offset % pageBytes <> 0<bytes> || length % pageBytes <> 0<bytes> ||
       not (fits apertureSize (int vaOffset * 1<bytes>) length) || hwReadMsr 0xC0000080 &&& 0x800L = 0L then false
    else
        let state = sectionState section
        let cell = liveCell target
        if state = kptrNull || cell = kptrNull || kRd32 state 4<bytes> = maxViews ||
           not (fits (kRd32 state 0<bytes> * 1<bytes>) offset length) ||
           (access = OwnerWrite && (liveCell issuer = kptrNull || kRdPtr state 8<bytes> <> liveCell issuer)) then false
        else
            let mutable view = kptrNull
            let mutable c = 0
            while c < viewChunks && view = kptrNull do
                let mutable chunk = kRdPtr (viewChunkPtr cell c) 0<bytes>
                if chunk = kptrNull then
                    chunk <- umTryNewPage ()
                    if chunk <> kptrNull then kWrPtr (viewChunkPtr cell c) 0<bytes> chunk
                if chunk <> kptrNull then
                    let mutable j = 0
                    while j < viewsPerChunk && kRdPtr (viewInChunk chunk j) 0<bytes> <> kptrNull do j <- j + 1
                    if j < viewsPerChunk then view <- viewInChunk chunk j
                c <- c + 1
            if view = kptrNull then false
            else
                let root = kRdPtr cell 0<bytes>
                let writable = access = OwnerWrite
                let flags = sectionFlags writable
                let mutable mapped = 0<bytes>
                let mutable ok = true
                while ok && mapped < length do
                    let entry = if sparse then umReserved else sectionLeaf state (offset + mapped) flags
                    ok <- tryInstallUserLeaf root (advance va mapped) entry
                    if ok then mapped <- mapped + pageBytes
                if not ok then clearLeaves root va state offset mapped flags sparse false |> ignore
                else
                    kWrPtr view 0<bytes> state
                    kWrPtr view 8<bytes> (kRdPtr state 16<bytes>)
                    kWrPtr view 16<bytes> root
                    kWr64 view 24<bytes> (int64 va)
                    kWr32 view 32<bytes> (int offset)
                    let size =
                        if writable then -(int length)
                        elif access = CopyOnWrite then int length ||| copyView
                        else int length
                    kWr32 view 36<bytes> (if sparse then size ||| sparseView else size)
                    kWrPtr state 16<bytes> view
                    kWr32 state 4<bytes> (kRd32 state 4<bytes> + 1)
                ok

let map section target va offset length access = installView false section target target va offset length access


// Issuing a writable projection into another root requires the backing
// owner's live lease as well as the destination lease, never just a view.
let internal reserveInto section issuer target va offset length access =
    installView true section issuer target va offset length access

let internal populate section (offset: int<bytes>) (length: int<bytes>) : bool =
    if not (onBsp ()) || offset % pageBytes <> 0<bytes> || length % pageBytes <> 0<bytes> then false
    else
        let state = sectionState section
        if state = kptrNull || not (fits (kRd32 state 0<bytes> * 1<bytes>) offset length) then false
        else
            let finish = offset + length
            let mutable view = kRdPtr state 16<bytes>
            while view <> kptrNull do
                let size = kRd32 view 36<bytes>
                if size &&& sparseView <> 0 then
                    let first = kRd32 view 32<bytes> * 1<bytes>
                    let mutable at = max offset first
                    let limit = min finish (first + viewLength size)
                    if at < limit then
                        let root = kRdPtr view 16<bytes>
                        let va = kRd64 view 24<bytes> * 1L<userva>
                        let flags = sectionFlags (size < 0)
                        while at < limit do
                            let leaf = umLeafSlot root (advance va (at - first))
                            if leaf = kptrNull then kernelPanic "shared section leaf changed"
                            let entry = kRd64 leaf 0<bytes>
                            let expected = sectionLeaf state at flags
                            if entry = umReserved then kWr64 leaf 0<bytes> expected
                            elif size &&& copyView <> 0 && privateLeaf entry then ()
                            elif entry &&& ~~~umAccessedDirty <> expected then kernelPanic "shared section leaf changed"
                            at <- at + pageBytes
                view <- kRdPtr view 8<bytes>
            true

// Give one page of a copy-on-write view a frame of its own, with the section's
// current bytes, and let its root write there. All other pages of the view, and
// every other view, still map the section. The frame is freed with the view.
// 0: the page is private now, or already was. 1: it is not a committed
// copy-on-write page. 3: no memory, or no allowance for it.
let internal privatize (target: Target) (va: UserVa) allowed =
    let cell = if onBsp () then liveCell target else kptrNull
    if cell = kptrNull || int64 va % int64 pageBytes <> 0L then 1
    else
        let covers (view: KPtr) =
            if kRdPtr view 0<bytes> = kptrNull then false
            else
                let size = kRd32 view 36<bytes>
                let delta = int64 va - kRd64 view 24<bytes>
                size &&& copyView <> 0 && delta >= 0L && delta < int64 (viewLength size)
        let mutable found = kptrNull
        let mutable c = 0
        while c < viewChunks && found = kptrNull do
            let chunk = kRdPtr (viewChunkPtr cell c) 0<bytes>
            if chunk <> kptrNull then
                let mutable j = 0
                while j < viewsPerChunk && found = kptrNull do
                    let v = viewInChunk chunk j
                    if covers v then found <- v
                    j <- j + 1
            c <- c + 1
        if found = kptrNull then 1
        else
            let view = found
            let state = kRdPtr view 0<bytes>
            let offset = (kRd32 view 32<bytes> + int (int64 va - kRd64 view 24<bytes>)) * 1<bytes>
            let leaf = umLeafSlot (kRdPtr cell 0<bytes>) va
            if leaf = kptrNull then kernelPanic "shared section leaf changed"
            let entry = kRd64 leaf 0<bytes>
            if privateLeaf entry then 0
            elif entry = umReserved then 1
            else
                if entry &&& ~~~umAccessedDirty <> sectionLeaf state offset (sectionFlags false) then
                    kernelPanic "shared section leaf changed"
                let frame = if allowed then pageAllocK () else kptrNull
                if frame = kptrNull then 3
                else
                    kCopy frame (frameAt state offset) pageBytes
                    kWr64 leaf 0<bytes> (int64 (paddrOfKva frame) ||| sectionFlags true ||| umPrivate)
                    pcidFlushSpaceVa (kRdPtr cell 0<bytes>) (int64 va)
                    kWr32 state privateOffset (kRd32 state privateOffset + 1)
                    0

// Only the section issuer can remove a specific grant or revoke the whole
// backing. Reader retirement drops its view but not other readers' grants.
let unmap section (target: Target) (va: UserVa) =
    if not (onBsp ()) then false
    else
        let state = sectionState section
        let cell = liveCell target
        if state = kptrNull || cell = kptrNull then false
        else
            let root = kRdPtr cell 0<bytes>
            let mutable link = kAdd state 16<bytes>
            let mutable view = kRdPtr link 0<bytes>
            while view <> kptrNull && (kRdPtr view 16<bytes> <> root || kRd64 view 24<bytes> <> int64 va) do
                link <- kAdd view 8<bytes>
                view <- kRdPtr link 0<bytes>
            if view = kptrNull then false
            else
                removeView link view |> ignore
                true

let revoke section =
    if not (onBsp ()) || sectionState section = kptrNull then false
    else
        closeSlot (ownerSlot section.Owner.Cell section.Slot) |> ignore
        true
