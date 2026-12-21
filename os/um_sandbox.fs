module UmSandbox

// ============================================================================
// Format-agnostic hierarchical ring-3 spawn capability over os/usermode.fs
// and os/um_section.fs.
//
// Zero knowledge of ELF, PE, BLV4SNAP, or any image format.
// Zero ambient authority and no global mutable state: every domain forms a
// strict ownership tree with carved page/sandbox budgets, attenuated rights,
// revocable AdoptCaps (single-use or reusable), cycle-checked reparenting,
// atomic handover, and transitive generation-bumped teardown.
// ============================================================================

#if !HOST_TEST
open Units
open Addr
open Base
open Page
open Hw
open Rt
open UmSection
open Usermode
#endif

// Hardware ABI constants matching os/page.fs, os/um_section.fs, os/usermode.fs,
// and os/stubs.fs.
[<Literal>]
let private pageSize = 4096
[<Literal>]
let private pageSize64 = 4096L
[<Literal>]
let private pageMask = 4095L

#if HOST_TEST
let userWindowBase : int64 = 0x8000000000L
let defaultStackVa : int64 = userWindowBase + 0x3FF00000L
let private nxFlag : int64 = 1L <<< 63
#else
let userWindowBase : int64 = int64 umUserWindowBase
let defaultStackVa : int64 = int64 umUserWindowBase + 0x3FF00000L
let private nxFlag : int64 = umNx
// Ring-3 exception state offsets matching os/stubs.fs and os/usermode.fs.
let private faultVectorOff = 1232<bytes>
let private faultAddrOff = 1248<bytes>
let private faultErrorOff = 1256<bytes>
#endif

// x86-64 leaf PTE flags:
//   5L           = Present | User (RX-only: writable=0, NX=0)
//   nxFlag ||| 7L = Present | ReadWrite | User | NoExecute (RW+NX)
let private rxPteFlags : int64 = 5L
let private rwNxPteFlags : int64 = nxFlag ||| 7L

type SandboxError =
    | Revoked
    | Denied
    | BudgetExceeded
    | SandboxLimitExceeded
    | InvalidSegment
    | InvalidAddress
    | NotDirectChild
    | CycleDetected
    | AlreadyExists
    | NotFound
    | BackendError

type DomainRights = {
    CanDerive: bool
    CanSpawn: bool
    CanHandover: bool
}

type SegmentKind =
    | CodeRx
    | DualCodeWx
    | PrivateRwNx

type SegmentSpec = {
    UserVa: int64
    Pages: int
    Kind: SegmentKind
    InitialBytes: byte[] option
}

/// Callback invoked on ring-3 SYSCALL with (rax, rdi, rsi, rdx, r10, r8, r9) -> rax.
type SyscallHandler = int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64

type SandboxStop =
    | SyscallReturn of int64
    | Exited of int64
    | Faulted of vector: int * errorCode: int64 * faultLocation: int64
    | Killed

type Region = {
    UserVa: int64
    Pages: int
    Kind: SegmentKind
    IsImplicitStack: bool
#if HOST_TEST
    HostPages: byte[][]
#else
    Frames: KPtr[]
#endif
}

type Domain = {
    mutable Generation: int64
    mutable Parent: Domain option
    mutable MemBudgetPages: int
    mutable MaxSandboxes: int
    mutable UsedPages: int
    mutable UsedSandboxes: int
    Rights: DomainRights
    mutable Active: bool
    Children: ResizeArray<Domain>
    Sandboxes: ResizeArray<Sandbox>
    mutable Mark: int
#if !HOST_TEST
    mutable Gate: Ring3Gate option
#endif
}

and Sandbox = {
    mutable Owner: Domain
    Regions: Region[]
    EntryVa: int64
    StackVa: int64
    PageCount: int
    mutable Alive: bool
    mutable Running: bool
    mutable Mark: int
#if !HOST_TEST
    mutable Root: KPtr
    mutable State: KPtr
    mutable Gate: Ring3Gate option
#endif
}

type AdoptCap = {
    Target: Domain
    Generation: int64
    MaxPages: int
    MaxSandboxes: int
    SingleUse: bool
    mutable Used: bool
    mutable Active: bool
}

// Physical identity check for tree nodes without global counters or obj.ReferenceEquals.
let private sameDomain (a: Domain) (b: Domain) : bool =
    let saved = a.Mark
    a.Mark <- saved + 1
    let same = b.Mark = a.Mark
    a.Mark <- saved
    same

let private sameSandbox (a: Sandbox) (b: Sandbox) : bool =
    let saved = a.Mark
    a.Mark <- saved + 1
    let same = b.Mark = a.Mark
    a.Mark <- saved
    same

let private findChildIndex (parent: Domain) (child: Domain) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < parent.Children.Count && idx < 0 do
        if sameDomain parent.Children.[i] child then idx <- i
        i <- i + 1
    idx

let private findSandboxIndex (owner: Domain) (sb: Sandbox) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < owner.Sandboxes.Count && idx < 0 do
        if sameSandbox owner.Sandboxes.[i] sb then idx <- i
        i <- i + 1
    idx

/// Returns true if `candidate` is `ancestor` itself or any descendant of `ancestor`.
let private isInSubtree (ancestor: Domain) (candidate: Domain) : bool =
    let stack = ResizeArray<Domain>()
    stack.Add ancestor
    let mutable found = false
    while stack.Count > 0 && not found do
        let top = stack.Count - 1
        let cur = stack.[top]
        stack.RemoveAt top
        if sameDomain cur candidate then
            found <- true
        else
            for i = 0 to cur.Children.Count - 1 do
                stack.Add cur.Children.[i]
    found

let private domainChainActive (d: Domain) : bool =
    let mutable cur = Some d
    let mutable active = true
    let mutable doneWalk = false
    while not doneWalk do
        match cur with
        | None -> doneWalk <- true
        | Some node ->
            if not node.Active then
                active <- false
                doneWalk <- true
            else
                cur <- node.Parent
    active

let private checkAdoptLive (cap: AdoptCap) : bool =
    cap.Active &&
    cap.Target.Active &&
    cap.Generation = cap.Target.Generation &&
    (not cap.SingleUse || not cap.Used) &&
    domainChainActive cap.Target

let private rightsAttenuated (parent: DomainRights) (child: DomainRights) : bool =
    (not child.CanDerive || parent.CanDerive) &&
    (not child.CanSpawn || parent.CanSpawn) &&
    (not child.CanHandover || parent.CanHandover)

/// Create a root capability domain with full rights and the specified budgets.
let createRoot (memBudgetPages: int) (maxSandboxes: int) : Domain =
    {
        Generation = 1L
        Parent = None
        MemBudgetPages = if memBudgetPages < 0 then 0 else memBudgetPages
        MaxSandboxes = if maxSandboxes < 0 then 0 else maxSandboxes
        UsedPages = 0
        UsedSandboxes = 0
        Rights = { CanDerive = true; CanSpawn = true; CanHandover = true }
        Active = true
        Children = ResizeArray<Domain>()
        Sandboxes = ResizeArray<Sandbox>()
        Mark = 0
#if !HOST_TEST
        Gate = None
#endif
    }

#if !HOST_TEST
/// Attach a Ring3Gate explicitly to a domain (propagated to newly derived children
/// and newly spawned sandboxes). No global gate is stored.
let bindGate (d: Domain) (gate: Ring3Gate) : Result<unit, SandboxError> =
    if not (domainChainActive d) then Error Revoked
    else
        d.Gate <- Some gate
        Ok ()

/// Create a root domain with an explicitly bound Ring3Gate.
let createRootWithGate (gate: Ring3Gate) (memBudgetPages: int) (maxSandboxes: int) : Domain =
    let root = createRoot memBudgetPages maxSandboxes
    root.Gate <- Some gate
    root
#endif

/// Strictly carve a child domain's budget and attenuated rights out of `parent`.
let derive
    (parent: Domain)
    (memPages: int)
    (maxSandboxes: int)
    (rights: DomainRights)
    : Result<Domain, SandboxError> =
    if not (domainChainActive parent) then Error Revoked
    elif not parent.Rights.CanDerive then Error Denied
    elif not (rightsAttenuated parent.Rights rights) then Error Denied
    elif memPages < 0 || maxSandboxes < 0 then Error Denied
    elif memPages > parent.MemBudgetPages - parent.UsedPages then Error BudgetExceeded
    elif maxSandboxes > parent.MaxSandboxes - parent.UsedSandboxes then Error SandboxLimitExceeded
    else
        let child = {
            Generation = 1L
            Parent = Some parent
            MemBudgetPages = memPages
            MaxSandboxes = maxSandboxes
            UsedPages = 0
            UsedSandboxes = 0
            Rights = rights
            Active = true
            Children = ResizeArray<Domain>()
            Sandboxes = ResizeArray<Sandbox>()
            Mark = 0
#if !HOST_TEST
            Gate = parent.Gate
#endif
        }
        parent.UsedPages <- parent.UsedPages + memPages
        parent.UsedSandboxes <- parent.UsedSandboxes + maxSandboxes
        parent.Children.Add child
        Ok child

/// Mint a revocable adoption capability bound to `target`'s current generation.
let mintAdopt
    (target: Domain)
    (maxPages: int)
    (maxSandboxes: int)
    (singleUse: bool)
    : Result<AdoptCap, SandboxError> =
    if not (domainChainActive target) then Error Revoked
    elif maxPages < 0 || maxSandboxes < 0 then Error Denied
    else
        Ok {
            Target = target
            Generation = target.Generation
            MaxPages = maxPages
            MaxSandboxes = maxSandboxes
            SingleUse = singleUse
            Used = false
            Active = true
        }

/// Revoke an adoption capability immediately.
let revokeAdopt (cap: AdoptCap) : unit =
    cap.Active <- false

/// Free a sandbox's backing pages and mark it dead. Does NOT touch owner accounting.
let private reapSandboxPages (sb: Sandbox) : unit =
    if sb.Alive then
        sb.Alive <- false
        sb.Running <- false
#if HOST_TEST
        for i = 0 to sb.Regions.Length - 1 do
            let pages = sb.Regions.[i].HostPages
            for p = 0 to pages.Length - 1 do
                pages.[p] <- [||]
#else
        if sb.Root <> kptrNull then
            umFreeUserTable sb.Root 4
            sb.Root <- kptrNull
        if sb.State <> kptrNull then
            pageFreeK sb.State
            sb.State <- kptrNull
        for i = 0 to sb.Regions.Length - 1 do
            let frames = sb.Regions.[i].Frames
            for p = 0 to frames.Length - 1 do
                frames.[p] <- kptrNull
#endif

/// Kill a sandbox, free its backing memory, detach it from its owner, and return its budget.
let kill (sb: Sandbox) : unit =
    if sb.Alive then
        let owner = sb.Owner
        reapSandboxPages sb
        let idx = findSandboxIndex owner sb
        if idx >= 0 then
            owner.Sandboxes.RemoveAt idx
        if owner.Active then
            owner.UsedPages <- owner.UsedPages - sb.PageCount
            owner.UsedSandboxes <- owner.UsedSandboxes - 1

/// Bump `d`'s generation, mark inactive, transitively kill every descendant domain
/// and sandbox (freeing physical pages on non-host builds), and return `d`'s
/// reserved budget to its parent.
let revokeDomain (d: Domain) : unit =
    if d.Active then
        let oldParent = d.Parent
        let stack = ResizeArray<Domain>()
        stack.Add d
        while stack.Count > 0 do
            let top = stack.Count - 1
            let cur = stack.[top]
            stack.RemoveAt top
            if cur.Active then
                cur.Generation <- cur.Generation + 1L
                cur.Active <- false
            while cur.Sandboxes.Count > 0 do
                let last = cur.Sandboxes.Count - 1
                let sb = cur.Sandboxes.[last]
                cur.Sandboxes.RemoveAt last
                reapSandboxPages sb
            while cur.Children.Count > 0 do
                let last = cur.Children.Count - 1
                let ch = cur.Children.[last]
                cur.Children.RemoveAt last
                ch.Parent <- None
                stack.Add ch
            cur.UsedPages <- 0
            cur.UsedSandboxes <- 0
        d.Parent <- None
        match oldParent with
        | Some parent when parent.Active ->
            let idx = findChildIndex parent d
            if idx >= 0 then
                parent.Children.RemoveAt idx
            parent.UsedPages <- parent.UsedPages - d.MemBudgetPages
            parent.UsedSandboxes <- parent.UsedSandboxes - d.MaxSandboxes
        | _ -> ()

/// Atomically reparent a live sandbox to `adopt.Target`, transferring budget and
/// teardown ownership away from the old domain.
let reparentSandbox (sb: Sandbox) (adopt: AdoptCap) : Result<unit, SandboxError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (checkAdoptLive adopt) then Error Revoked
    elif sb.PageCount > adopt.MaxPages then Error BudgetExceeded
    elif 1 > adopt.MaxSandboxes then Error SandboxLimitExceeded
    elif sameDomain sb.Owner adopt.Target then
        if adopt.SingleUse then adopt.Used <- true
        Ok ()
    elif sb.PageCount > adopt.Target.MemBudgetPages - adopt.Target.UsedPages then Error BudgetExceeded
    elif 1 > adopt.Target.MaxSandboxes - adopt.Target.UsedSandboxes then Error SandboxLimitExceeded
    else
        let oldOwner = sb.Owner
        let target = adopt.Target
        let idx = findSandboxIndex oldOwner sb
        if idx < 0 then Error NotFound
        else
            oldOwner.Sandboxes.RemoveAt idx
            oldOwner.UsedPages <- oldOwner.UsedPages - sb.PageCount
            oldOwner.UsedSandboxes <- oldOwner.UsedSandboxes - 1
            target.UsedPages <- target.UsedPages + sb.PageCount
            target.UsedSandboxes <- target.UsedSandboxes + 1
            sb.Owner <- target
            target.Sandboxes.Add sb
            if adopt.SingleUse then adopt.Used <- true
            Ok ()

/// Atomically reparent a live domain subtree to `adopt.Target`, rejecting cycles
/// where `adopt.Target` is `child` itself or any descendant of `child`.
let reparentDomain (child: Domain) (adopt: AdoptCap) : Result<unit, SandboxError> =
    if not (domainChainActive child) then Error Revoked
    elif not (checkAdoptLive adopt) then Error Revoked
    elif isInSubtree child adopt.Target then Error CycleDetected
    elif child.MemBudgetPages > adopt.MaxPages then Error BudgetExceeded
    elif child.MaxSandboxes > adopt.MaxSandboxes then Error SandboxLimitExceeded
    else
        let alreadyChild =
            match child.Parent with
            | Some p -> sameDomain p adopt.Target
            | None -> false
        if alreadyChild then
            if adopt.SingleUse then adopt.Used <- true
            Ok ()
        elif child.MemBudgetPages > adopt.Target.MemBudgetPages - adopt.Target.UsedPages then Error BudgetExceeded
        elif child.MaxSandboxes > adopt.Target.MaxSandboxes - adopt.Target.UsedSandboxes then Error SandboxLimitExceeded
        else
            let target = adopt.Target
            match child.Parent with
            | Some oldParent ->
                let idx = findChildIndex oldParent child
                if idx >= 0 then
                    oldParent.Children.RemoveAt idx
                oldParent.UsedPages <- oldParent.UsedPages - child.MemBudgetPages
                oldParent.UsedSandboxes <- oldParent.UsedSandboxes - child.MaxSandboxes
            | None -> ()
            target.UsedPages <- target.UsedPages + child.MemBudgetPages
            target.UsedSandboxes <- target.UsedSandboxes + child.MaxSandboxes
            child.Parent <- Some target
            target.Children.Add child
            if adopt.SingleUse then adopt.Used <- true
            Ok ()

/// Atomically promote a direct active child into `current`'s parent slot,
/// inheriting `current`'s parent link and budget ceilings while preserving
/// `promotedChild`'s used accounting. Kills all sibling subtrees and sandboxes
/// owned directly by `current`, then retires `current`.
let handover (current: Domain) (promotedChild: Domain) : Result<unit, SandboxError> =
    if not (domainChainActive current) then Error Revoked
    elif not current.Rights.CanHandover then Error Denied
    elif not promotedChild.Active then Error Revoked
    else
        let isDirect =
            match promotedChild.Parent with
            | Some p -> sameDomain p current
            | None -> false
        let childIdx = if isDirect then findChildIndex current promotedChild else -1
        if childIdx < 0 then Error NotDirectChild
        else
            // Kill all direct sandboxes of `current`.
            while current.Sandboxes.Count > 0 do
                let last = current.Sandboxes.Count - 1
                let sb = current.Sandboxes.[last]
                current.Sandboxes.RemoveAt last
                reapSandboxPages sb
            // Revoke all sibling children of `promotedChild`.
            let siblings = ResizeArray<Domain>()
            for i = 0 to current.Children.Count - 1 do
                let c = current.Children.[i]
                if not (sameDomain c promotedChild) then
                    siblings.Add c
            current.Children.Clear()
            for i = 0 to siblings.Count - 1 do
                revokeDomain siblings.[i]
            // Replace `current` inside `current.Parent` without changing parent usage,
            // since `promotedChild` inherits `current`'s exact ceiling.
            let newParent = current.Parent
            match newParent with
            | Some parent ->
                let parentSlot = findChildIndex parent current
                if parentSlot >= 0 then
                    parent.Children.[parentSlot] <- promotedChild
                else
                    parent.Children.Add promotedChild
            | None -> ()
            promotedChild.Parent <- newParent
            promotedChild.MemBudgetPages <- current.MemBudgetPages
            promotedChild.MaxSandboxes <- current.MaxSandboxes
            // Retire `current` and invalidate any AdoptCaps it previously minted.
            current.Generation <- current.Generation + 1L
            current.Active <- false
            current.Parent <- None
            current.UsedPages <- 0
            current.UsedSandboxes <- 0
            Ok ()

// ---- Segment validation & spawn --------------------------------------------

let private rangesOverlap (aStart: int64) (aPages: int) (bStart: int64) (bPages: int) : bool =
    let aEnd = aStart + int64 aPages * pageSize64
    let bEnd = bStart + int64 bPages * pageSize64
    aStart < bEnd && bStart < aEnd

let private regionPteFlags (kind: SegmentKind) : int64 =
    match kind with
    | CodeRx -> rxPteFlags
    | DualCodeWx -> rxPteFlags
    | PrivateRwNx -> rwNxPteFlags

/// Return the effective guest PTE flags for a region kind (5L for RX/DualCodeWx, umNx ||| 7L for PrivateRwNx).
let pteFlagsForKind (kind: SegmentKind) : int64 = regionPteFlags kind

let private validateSpawnSpec
    (segments: SegmentSpec[])
    (entryVa: int64)
    (stackVa: int64)
    : Result<struct (bool * int), SandboxError> =
    let windowEnd = defaultStackVa + pageSize64
    if stackVa < userWindowBase || stackVa > defaultStackVa || (stackVa &&& pageMask) <> 0L then
        Error InvalidAddress
    elif entryVa < userWindowBase || entryVa >= windowEnd then
        Error InvalidAddress
    else
        let mutable okErr : SandboxError option = None
        let mutable segPages = 0
        let mutable hasEntry = false
        let mutable stackCovered = false
        let mutable i = 0
        while i < segments.Length && okErr = None do
            let seg = segments.[i]
            if seg.Pages <= 0 || (seg.UserVa &&& pageMask) <> 0L then
                okErr <- Some InvalidSegment
            elif seg.UserVa < userWindowBase || seg.UserVa >= windowEnd then
                okErr <- Some InvalidAddress
            else
                let maxPages = int ((windowEnd - seg.UserVa) / pageSize64)
                if seg.Pages > maxPages then
                    okErr <- Some InvalidAddress
                else
                    // Check InitialBytes length fits inside segment.
                    let byteCap = int64 seg.Pages * pageSize64
                    match seg.InitialBytes with
                    | Some init when int64 init.Length > byteCap -> okErr <- Some InvalidSegment
                    | _ -> ()
                    // Check overlap against all earlier segments.
                    if okErr = None then
                        let mutable j = 0
                        while j < i && okErr = None do
                            if rangesOverlap seg.UserVa seg.Pages segments.[j].UserVa segments.[j].Pages then
                                okErr <- Some InvalidSegment
                            j <- j + 1
                    // Check stack page overlap: allowed only if PrivateRwNx.
                    if okErr = None && rangesOverlap seg.UserVa seg.Pages stackVa 1 then
                        match seg.Kind with
                        | PrivateRwNx -> stackCovered <- true
                        | CodeRx | DualCodeWx -> okErr <- Some InvalidSegment
                    // Check whether entryVa falls inside an executable segment.
                    if okErr = None then
                        let segEnd = seg.UserVa + int64 seg.Pages * pageSize64
                        if entryVa >= seg.UserVa && entryVa < segEnd then
                            match seg.Kind with
                            | CodeRx | DualCodeWx -> hasEntry <- true
                            | PrivateRwNx -> okErr <- Some InvalidAddress
                    if okErr = None then
                        segPages <- segPages + seg.Pages
            i <- i + 1
        match okErr with
        | Some e -> Error e
        | None when not hasEntry -> Error InvalidAddress
        | None ->
            let totalPages = if stackCovered then segPages else segPages + 1
            Ok (struct (stackCovered, totalPages))

/// Spawn an isolated ring-3 sandbox charged against `d`.
let spawn
    (d: Domain)
    (segments: SegmentSpec[])
    (entryVa: int64)
    (stackVa: int64)
    : Result<Sandbox, SandboxError> =
    if not (domainChainActive d) then Error Revoked
    elif not d.Rights.CanSpawn then Error Denied
    else
        match validateSpawnSpec segments entryVa stackVa with
        | Error e -> Error e
        | Ok (struct (stackCovered, totalPages)) ->
            if totalPages > d.MemBudgetPages - d.UsedPages then Error BudgetExceeded
            elif 1 > d.MaxSandboxes - d.UsedSandboxes then Error SandboxLimitExceeded
            else
                let regionCount = if stackCovered then segments.Length else segments.Length + 1
#if HOST_TEST
                let regions = Array.zeroCreate<Region> regionCount
                for i = 0 to segments.Length - 1 do
                    let spec = segments.[i]
                    let hostPages = Array.init spec.Pages (fun _ -> Array.zeroCreate<byte> pageSize)
                    match spec.InitialBytes with
                    | Some init ->
                        let mutable copied = 0
                        while copied < init.Length do
                            let p = copied / pageSize
                            let within = copied % pageSize
                            let chunk = min (init.Length - copied) (pageSize - within)
                            Array.blit init copied hostPages.[p] within chunk
                            copied <- copied + chunk
                    | None -> ()
                    regions.[i] <- {
                        UserVa = spec.UserVa
                        Pages = spec.Pages
                        Kind = spec.Kind
                        IsImplicitStack = false
                        HostPages = hostPages
                    }
                if not stackCovered then
                    regions.[segments.Length] <- {
                        UserVa = stackVa
                        Pages = 1
                        Kind = PrivateRwNx
                        IsImplicitStack = true
                        HostPages = [| Array.zeroCreate<byte> pageSize |]
                    }
                let sb = {
                    Owner = d
                    Regions = regions
                    EntryVa = entryVa
                    StackVa = stackVa
                    PageCount = totalPages
                    Alive = true
                    Running = false
                    Mark = 0
                }
                d.UsedPages <- d.UsedPages + totalPages
                d.UsedSandboxes <- d.UsedSandboxes + 1
                d.Sandboxes.Add sb
                Ok sb
#else
                let root = umTryCreateAddressSpace ()
                if root = kptrNull then Error BackendError
                else
                    let state = umTryNewPage ()
                    if state = kptrNull then
                        umFreeUserTable root 4
                        Error BackendError
                    else
                        let regions = Array.zeroCreate<Region> regionCount
                        let mutable ok = true
                        let mutable i = 0
                        while ok && i < segments.Length do
                            let spec = segments.[i]
                            let flags = regionPteFlags spec.Kind
                            let frames = Array.create spec.Pages kptrNull
                            let mutable p = 0
                            while ok && p < spec.Pages do
                                let page = umTryNewPage ()
                                if page = kptrNull then
                                    ok <- false
                                else
                                    let va = (spec.UserVa + int64 p * pageSize64) * 1L<userva>
                                    if not (umTryMapUserPage root va (paddrOfKva page) flags) then
                                        pageFreeK page
                                        ok <- false
                                    else
                                        frames.[p] <- page
                                        p <- p + 1
                            if ok then
                                match spec.InitialBytes with
                                | Some init ->
                                    let mutable copied = 0
                                    while copied < init.Length do
                                        let pg = copied / pageSize
                                        let within = copied % pageSize
                                        let chunk = min (init.Length - copied) (pageSize - within)
                                        let dst = frames.[pg]
                                        for k = 0 to chunk - 1 do
                                            kWr8 dst ((within + k) * 1<bytes>) (int init.[copied + k])
                                        copied <- copied + chunk
                                | None -> ()
                                regions.[i] <- {
                                    UserVa = spec.UserVa
                                    Pages = spec.Pages
                                    Kind = spec.Kind
                                    IsImplicitStack = false
                                    Frames = frames
                                }
                            i <- i + 1
                        if ok && not stackCovered then
                            let stackPage = umTryNewPage ()
                            if stackPage = kptrNull then
                                ok <- false
                            elif not (umTryMapUserPage root (stackVa * 1L<userva>) (paddrOfKva stackPage) rwNxPteFlags) then
                                pageFreeK stackPage
                                ok <- false
                            else
                                regions.[segments.Length] <- {
                                    UserVa = stackVa
                                    Pages = 1
                                    Kind = PrivateRwNx
                                    IsImplicitStack = true
                                    Frames = [| stackPage |]
                                }
                        if not ok then
                            umFreeUserTable root 4
                            pageFreeK state
                            Error BackendError
                        else
                            let sp = stackVa + pageSize64 - 8L
                            umInitState state (paddrOfKva root) (entryVa * 1L<userva>) sp 0L
                            let sb = {
                                Owner = d
                                Regions = regions
                                EntryVa = entryVa
                                StackVa = stackVa
                                PageCount = totalPages
                                Alive = true
                                Running = false
                                Mark = 0
                                Root = root
                                State = state
                                Gate = d.Gate
                            }
                            d.UsedPages <- d.UsedPages + totalPages
                            d.UsedSandboxes <- d.UsedSandboxes + 1
                            d.Sandboxes.Add sb
                            Ok sb
#endif

// ---- Region & guest memory access ------------------------------------------

let private findRegionForVa (sb: Sandbox) (userVa: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < sb.Regions.Length && found < 0 do
        let r = sb.Regions.[i]
        let rEnd = r.UserVa + int64 r.Pages * pageSize64
        if userVa >= r.UserVa && userVa < rEnd then found <- i
        i <- i + 1
    found

let private validateGuestRange (sb: Sandbox) (userVa: int64) (len: int) (requireWritable: bool) : Result<unit, SandboxError> =
    if len = 0 then
        if userVa < userWindowBase || userVa > defaultStackVa + pageSize64 then Error InvalidAddress
        else Ok ()
    else
        let windowEnd = defaultStackVa + pageSize64
        if userVa < userWindowBase || userVa >= windowEnd || int64 len > windowEnd - userVa then
            Error InvalidAddress
        else
            let mutable remaining = len
            let mutable curVa = userVa
            let mutable err : SandboxError option = None
            while remaining > 0 && err = None do
                let rIdx = findRegionForVa sb curVa
                if rIdx < 0 then
                    err <- Some InvalidAddress
                else
                    let r = sb.Regions.[rIdx]
                    if requireWritable && r.Kind <> PrivateRwNx then
                        err <- Some Denied
                    else
                        let rEnd = r.UserVa + int64 r.Pages * pageSize64
                        let avail = rEnd - curVa
                        let step = if int64 remaining < avail then remaining else int avail
                        curVa <- curVa + int64 step
                        remaining <- remaining - step
            match err with
            | Some e -> Error e
            | None -> Ok ()

/// Write bytes into the kernel/host RW alias of a `DualCodeWx` region (0-based
/// index into the `segments` array passed to `spawn`). The ring-3 PTE stays RX-only.
let writeDualCode (sb: Sandbox) (regionId: int) (offset: int) (bytes: byte[]) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    elif regionId < 0 || regionId >= sb.Regions.Length then Error NotFound
    else
        let r = sb.Regions.[regionId]
        if r.IsImplicitStack || r.Kind <> DualCodeWx then Error Denied
        else
            let cap = int64 r.Pages * pageSize64
            if offset < 0 || int64 offset > cap - int64 bytes.Length then Error InvalidAddress
            else
                let mutable written = 0
                while written < bytes.Length do
                    let at = offset + written
                    let pg = at / pageSize
                    let within = at % pageSize
                    let chunk = min (bytes.Length - written) (pageSize - within)
#if HOST_TEST
                    Array.blit bytes written r.HostPages.[pg] within chunk
#else
                    let dst = r.Frames.[pg]
                    for k = 0 to chunk - 1 do
                        kWr8 dst ((within + k) * 1<bytes>) (int bytes.[written + k])
#endif
                    written <- written + chunk
                Ok ()

/// Read guest memory from a stopped sandbox with full bounds and mapping validation.
let readGuest (sb: Sandbox) (userVa: int64) (dst: byte[]) (dstOff: int) (len: int) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    elif sb.Running then Error Denied
    elif len < 0 || dstOff < 0 || dstOff > dst.Length - len then Error InvalidAddress
    else
        match validateGuestRange sb userVa len false with
        | Error e -> Error e
        | Ok () ->
            let mutable copied = 0
            while copied < len do
                let curVa = userVa + int64 copied
                let r = sb.Regions.[findRegionForVa sb curVa]
                let rel = int (curVa - r.UserVa)
                let pg = rel / pageSize
                let within = rel % pageSize
                let chunk = min (len - copied) (pageSize - within)
#if HOST_TEST
                Array.blit r.HostPages.[pg] within dst (dstOff + copied) chunk
#else
                let src = r.Frames.[pg]
                for k = 0 to chunk - 1 do
                    dst.[dstOff + copied + k] <- byte (kRd8 src ((within + k) * 1<bytes>))
#endif
                copied <- copied + chunk
            Ok ()

/// Write guest memory into a stopped sandbox's `PrivateRwNx` regions only.
/// Rejects writes to `CodeRx` and `DualCodeWx` regions to preserve W^X.
let writeGuest (sb: Sandbox) (userVa: int64) (src: byte[]) (srcOff: int) (len: int) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    elif sb.Running then Error Denied
    elif len < 0 || srcOff < 0 || srcOff > src.Length - len then Error InvalidAddress
    else
        match validateGuestRange sb userVa len true with
        | Error e -> Error e
        | Ok () ->
            let mutable copied = 0
            while copied < len do
                let curVa = userVa + int64 copied
                let r = sb.Regions.[findRegionForVa sb curVa]
                let rel = int (curVa - r.UserVa)
                let pg = rel / pageSize
                let within = rel % pageSize
                let chunk = min (len - copied) (pageSize - within)
#if HOST_TEST
                Array.blit src (srcOff + copied) r.HostPages.[pg] within chunk
#else
                let dst = r.Frames.[pg]
                for k = 0 to chunk - 1 do
                    kWr8 dst ((within + k) * 1<bytes>) (int src.[srcOff + copied + k])
#endif
                copied <- copied + chunk
            Ok ()

// ---- Ring-3 execution ------------------------------------------------------

#if !HOST_TEST
/// Resume a sandbox using an explicitly supplied Ring3Gate.
let resumeWithGate (gate: Ring3Gate) (sb: Sandbox) (onSyscall: SyscallHandler) : SandboxStop =
    if not sb.Alive || sb.Root = kptrNull || sb.State = kptrNull then Killed
    elif sb.Running then Faulted (-1, 0L, 0L)
    else
        sb.Running <- true
        let mutable resultStop : SandboxStop option = None
        while resultStop = None do
            if not sb.Alive then
                resultStop <- Some Killed
            else
                umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) sb.Root
                let wasEnabled = irqSaveDisable ()
                kCopy gate.Ring3State sb.State 688<bytes>
                let reason = ring3Dispatch gate
                kCopy sb.State gate.Ring3State 688<bytes>
                if reason = 3 then
                    kWr64 sb.State faultVectorOff (kRd64 gate.Ring3State faultVectorOff)
                    if kRd64 sb.State faultVectorOff = 14L then
                        kWr64 sb.State faultAddrOff (kRd64 gate.Ring3State faultAddrOff)
                        kWr64 sb.State faultErrorOff (kRd64 gate.Ring3State faultErrorOff)
                irqRestore wasEnabled
                if reason = 1 then
                    let rax = kRd64 sb.State 0<bytes>
                    let rdi = kRd64 sb.State 40<bytes>
                    let rsi = kRd64 sb.State 32<bytes>
                    let rdx = kRd64 sb.State 24<bytes>
                    let r10 = kRd64 sb.State 80<bytes>
                    let r8  = kRd64 sb.State 64<bytes>
                    let r9  = kRd64 sb.State 72<bytes>
                    let ret = onSyscall rax rdi rsi rdx r10 r8 r9
                    if sb.Alive && sb.State <> kptrNull then
                        kWr64 sb.State 0<bytes> ret
                    resultStop <- Some (SyscallReturn ret)
                elif reason = 2 then
                    yield_ ()
                elif reason = 3 then
                    let vec = int (kRd64 sb.State faultVectorOff)
                    let err = kRd64 sb.State faultErrorOff
                    let faultVa = kRd64 sb.State faultAddrOff
                    resultStop <- Some (Faulted (vec, err, faultVa))
                else
                    resultStop <- Some (Faulted (-2, int64 reason, 0L))
        sb.Running <- false
        match resultStop with
        | Some s -> s
        | None -> Killed

/// Resume a sandbox using the gate bound to its domain when spawned.
let resume (sb: Sandbox) (onSyscall: SyscallHandler) : SandboxStop =
    if not sb.Alive then Killed
    else
        match sb.Gate with
        | Some gate -> resumeWithGate gate sb onSyscall
        | None -> Faulted (-1, 0L, 0L)
#else
/// Host-test stub for `resume`: returns `Killed` for dead sandboxes, otherwise
/// invokes `onSyscall` with zeroed registers and returns `SyscallReturn`.
let resume (sb: Sandbox) (onSyscall: SyscallHandler) : SandboxStop =
    if not sb.Alive then Killed
    elif sb.Running then Faulted (-1, 0L, 0L)
    else
        sb.Running <- true
        let ret = onSyscall 0L 0L 0L 0L 0L 0L 0L
        sb.Running <- false
        SyscallReturn ret
#endif
