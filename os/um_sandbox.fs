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

// Lower canonical x86-64 user virtual address bounds (4 KiB granularity).
// Excludes the low null/identity guard (< 64 KiB) and the kernel/non-canonical half (>= 0x800000000000L).
let minCanonicalUserVa : int64 = 0x10000L
let maxCanonicalUserVa : int64 = 0x7FFFFFFFF000L
let private canonicalUserEnd : int64 = maxCanonicalUserVa + pageSize64

// Validate that `[userVa, userVa + pages * 4096)` lies entirely inside allowed
// canonical user virtual address space without integer overflow:
//   - PML4[0] (low kernel / identity map) is strictly rejected.
//   - PML4[1] is permitted only inside `userWindowBase .. defaultStackVa + pageSize64`.
//   - PML4[2..255] are permitted only when vacant in the kernel PML4 (non-HOST_TEST)
//     and not supervisor-occupied in `sbRoot` (when non-null).
//   - Non-canonical and kernel-half VAs (>= 0x800000000000L) are strictly rejected.
#if HOST_TEST
let isAllowedUserVaRange (_sbRoot: nativeint) (userVa: int64) (pages: int) : bool =
    if pages <= 0 || userVa < minCanonicalUserVa || userVa > maxCanonicalUserVa then
        false
    else
        let maxPages = (canonicalUserEnd - userVa) / pageSize64
        if int64 pages > maxPages then
            false
        else
            let rangeEnd = userVa + int64 pages * pageSize64
            let firstSlot = int ((userVa >>> 39) &&& 0x1FFL)
            let lastSlot = int (((rangeEnd - 1L) >>> 39) &&& 0x1FFL)
            let winEnd = defaultStackVa + pageSize64
            let mutable ok = true
            let mutable slot = firstSlot
            while ok && slot <= lastSlot do
                if slot = 0 || slot > 255 then
                    ok <- false
                elif slot = 1 then
                    let slotLo = max userVa (1L <<< 39)
                    let slotHi = min rangeEnd (2L <<< 39)
                    if slotLo < userWindowBase || slotHi > winEnd then
                        ok <- false
                slot <- slot + 1
            ok
#else
let isAllowedUserVaRange (sbRoot: KPtr) (userVa: int64) (pages: int) : bool =
    if pages <= 0 || userVa < minCanonicalUserVa || userVa > maxCanonicalUserVa then
        false
    else
        let maxPages = (canonicalUserEnd - userVa) / pageSize64
        if int64 pages > maxPages then
            false
        else
            let rangeEnd = userVa + int64 pages * pageSize64
            let firstSlot = int ((userVa >>> 39) &&& 0x1FFL)
            let lastSlot = int (((rangeEnd - 1L) >>> 39) &&& 0x1FFL)
            let kernelPml4 = kvaOfPaddr (addressSpaceCurrent ())
            let winEnd = defaultStackVa + pageSize64
            let mutable ok = true
            let mutable slot = firstSlot
            while ok && slot <= lastSlot do
                if slot = 0 || slot > 255 then
                    ok <- false
                elif slot = 1 then
                    let slotLo = max userVa (1L <<< 39)
                    let slotHi = min rangeEnd (2L <<< 39)
                    if slotLo < userWindowBase || slotHi > winEnd then
                        ok <- false
                else
                    let off = (slot * 8) * 1<bytes>
                    if kRd64 kernelPml4 off &&& 1L <> 0L then
                        ok <- false
                    elif sbRoot <> kptrNull then
                        let ue = kRd64 sbRoot off
                        if ue &&& 1L <> 0L && ue &&& 4L = 0L then
                            ok <- false
                slot <- slot + 1
            ok
#endif

// x86-64 leaf PTE flags:
//   0x400L        = Non-present reserved software bit (NoAccess guard page)
//   5L            = Present | User (RX-only: writable=0, NX=0)
//   nxFlag ||| 5L = Present | User | NoExecute (RO+NX)
//   nxFlag ||| 7L = Present | ReadWrite | User | NoExecute (RW+NX)
let private noAccessPteFlags : int64 = 0x400L
let private rxPteFlags : int64 = 5L
let private roNxPteFlags : int64 = nxFlag ||| 5L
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

/// Per-page protection states (strictly no RWX).
type PagePerm =
    | NoAccess
    | ReadOnly
    | ReadWrite
    | ExecRead

[<RequireQualifiedAccess>]
type ThreadState =
    | Ready
    | BlockedOnFutex of int64
    | Exited of int64
    | Killed

type FaultDelivery =
    | DeliverToUpcall of handlerVa: int64 * faultLocation: int64 * errorCode: int64
    | PropagateFault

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
    mutable Kind: SegmentKind
    IsImplicitStack: bool
    Perms: PagePerm[]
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
    mutable MaxThreads: int
    mutable UsedPages: int
    mutable UsedSandboxes: int
    mutable UsedThreads: int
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
    mutable Generation: int64
    mutable Owner: Domain
    Regions: ResizeArray<Region>
    EntryVa: int64
    StackVa: int64
    mutable PageCount: int
    mutable Alive: bool
    mutable Running: bool
    mutable InSyscall: bool
    mutable Mark: int
    Threads: ResizeArray<SandboxThread>
    mutable NextThreadId: int
    mutable LiveThreadCount: int
    mutable FaultUpcallVa: int64 option
    mutable InFaultUpcall: bool
#if !HOST_TEST
    mutable Root: KPtr
    mutable State: KPtr
    mutable Gate: Ring3Gate option
    mutable SyncedSupervisorEpoch: int64
#endif
}

and SandboxThread = {
    Id: int
    Sandbox: Sandbox
    Generation: int64
    EntryVa: int64
    StackVa: int64
    Arg0: int64
    mutable FsBase: int64
    mutable State: ThreadState
#if !HOST_TEST
    mutable HwState: KPtr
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

/// Create a root capability domain with full rights and explicit thread budget.
let createRootWithThreads (memBudgetPages: int) (maxSandboxes: int) (maxThreads: int) : Domain =
    {
        Generation = 1L
        Parent = None
        MemBudgetPages = if memBudgetPages < 0 then 0 else memBudgetPages
        MaxSandboxes = if maxSandboxes < 0 then 0 else maxSandboxes
        MaxThreads = if maxThreads < 0 then 0 else maxThreads
        UsedPages = 0
        UsedSandboxes = 0
        UsedThreads = 0
        Rights = { CanDerive = true; CanSpawn = true; CanHandover = true }
        Active = true
        Children = ResizeArray<Domain>()
        Sandboxes = ResizeArray<Sandbox>()
        Mark = 0
#if !HOST_TEST
        Gate = None
#endif
    }

/// Create a root capability domain with full rights and the specified budgets.
let createRoot (memBudgetPages: int) (maxSandboxes: int) : Domain =
    let defaultThreads = max 1 (maxSandboxes * 8)
    createRootWithThreads memBudgetPages maxSandboxes defaultThreads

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

/// Strictly carve a child domain's page, sandbox, and thread budgets and attenuated
/// rights out of `parent`.
let deriveWithThreads
    (parent: Domain)
    (memPages: int)
    (maxSandboxes: int)
    (maxThreads: int)
    (rights: DomainRights)
    : Result<Domain, SandboxError> =
    if not (domainChainActive parent) then Error Revoked
    elif not parent.Rights.CanDerive then Error Denied
    elif not (rightsAttenuated parent.Rights rights) then Error Denied
    elif memPages < 0 || maxSandboxes < 0 || maxThreads < 0 then Error Denied
    elif memPages > parent.MemBudgetPages - parent.UsedPages then Error BudgetExceeded
    elif maxSandboxes > parent.MaxSandboxes - parent.UsedSandboxes then Error SandboxLimitExceeded
    elif maxThreads > parent.MaxThreads - parent.UsedThreads then Error BudgetExceeded
    else
        let child = {
            Generation = 1L
            Parent = Some parent
            MemBudgetPages = memPages
            MaxSandboxes = maxSandboxes
            MaxThreads = maxThreads
            UsedPages = 0
            UsedSandboxes = 0
            UsedThreads = 0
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
        parent.UsedThreads <- parent.UsedThreads + maxThreads
        parent.Children.Add child
        Ok child

/// Strictly carve a child domain's budget and attenuated rights out of `parent`.
/// Defaults `maxThreads` to `max 1 (maxSandboxes * 8)`, capped to parent's remaining thread budget.
let derive
    (parent: Domain)
    (memPages: int)
    (maxSandboxes: int)
    (rights: DomainRights)
    : Result<Domain, SandboxError> =
    let remainingThreads = parent.MaxThreads - parent.UsedThreads
    let requestedThreads = max 1 (maxSandboxes * 8)
    let cappedThreads = if remainingThreads <= 0 then 0 else min requestedThreads remainingThreads
    deriveWithThreads parent memPages maxSandboxes cappedThreads rights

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

#if !HOST_TEST
// Gate-resident register state cache (BSP-pinned Ring3Gate).
// When the same sandbox/thread resumes consecutively on the same gate with no
// intervening `umResumeWithTls` or yield, `gate.Ring3State` already holds its
// live registers, FXSAVE64 image, and CR3 — skipping both 688-byte `kCopy` calls.
let mutable private gateOwnerState : KPtr = kptrNull
let mutable private gateOwnerRing3State : KPtr = kptrNull
let mutable private gateOwnerGen : int64 = 0L
let mutable private gateOwnerEntry : CodePtr = codeOf 0L
let mutable private gateFlushRegistered : bool = false

let private flushGateOwnerState () : unit =
    if gateOwnerState <> kptrNull && gateOwnerRing3State <> kptrNull then
        kCopy gateOwnerState gateOwnerRing3State 688<bytes>
    gateOwnerState <- kptrNull
    gateOwnerRing3State <- kptrNull
    gateOwnerGen <- 0L
    gateOwnerEntry <- codeOf 0L

let private invalidateGateOwnerIf (state: KPtr) : unit =
    if state <> kptrNull && gateOwnerState = state then
        gateOwnerState <- kptrNull
        gateOwnerRing3State <- kptrNull
        gateOwnerGen <- 0L
        gateOwnerEntry <- codeOf 0L

let private ensureGateFlushHook () : unit =
    if not gateFlushRegistered then
        umGateFlushHook <- flushGateOwnerState
        gateFlushRegistered <- true

let private syncSupervisorIfNeeded (sb: Sandbox) : unit =
    let epoch = pageKernelMapEpoch
    if sb.SyncedSupervisorEpoch <> epoch then
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) sb.Root
        sb.SyncedSupervisorEpoch <- epoch
#endif

/// Free a sandbox's backing pages, kill all live threads, bump generation, and mark it dead.
/// Does NOT touch owner accounting.
let private reapSandboxPages (sb: Sandbox) : int =
    if sb.Alive then
        sb.Alive <- false
        sb.Running <- false
        sb.InSyscall <- false
        sb.Generation <- sb.Generation + 1L
        sb.FaultUpcallVa <- None
        sb.InFaultUpcall <- false
        for i = 0 to sb.Threads.Count - 1 do
            let th = sb.Threads.[i]
            match th.State with
            | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
                th.State <- ThreadState.Killed
                th.FsBase <- 0L
            | ThreadState.Exited _ | ThreadState.Killed -> ()
#if !HOST_TEST
            if th.HwState <> kptrNull then
                invalidateGateOwnerIf th.HwState
                pageFreeK th.HwState
                th.HwState <- kptrNull
#endif
        let killedThreads = sb.LiveThreadCount
        sb.LiveThreadCount <- 0
#if HOST_TEST
        for i = 0 to sb.Regions.Count - 1 do
            let pages = sb.Regions.[i].HostPages
            for p = 0 to pages.Length - 1 do
                pages.[p] <- [||]
#else
        if sb.Root <> kptrNull then
            // releaseUserPages skips non-present 0x400L (NoAccess) leaves; free those frames explicitly first.
            for i = 0 to sb.Regions.Count - 1 do
                let r = sb.Regions.[i]
                for p = 0 to r.Frames.Length - 1 do
                    if r.Perms.[p] = NoAccess && r.Frames.[p] <> kptrNull then
                        pageFreeK r.Frames.[p]
                        r.Frames.[p] <- kptrNull
            umFreeUserTable sb.Root 4
            sb.Root <- kptrNull
        if sb.State <> kptrNull then
            invalidateGateOwnerIf sb.State
            pageFreeK sb.State
            sb.State <- kptrNull
        for i = 0 to sb.Regions.Count - 1 do
            let frames = sb.Regions.[i].Frames
            for p = 0 to frames.Length - 1 do
                frames.[p] <- kptrNull
#endif
        killedThreads
    else
        0

/// Kill a sandbox, reap all threads, free its backing memory, detach it from its owner,
/// and return its page, sandbox, and thread budgets.
let kill (sb: Sandbox) : unit =
    if sb.Alive then
        let owner = sb.Owner
        let killedThreads = reapSandboxPages sb
        let idx = findSandboxIndex owner sb
        if idx >= 0 then
            owner.Sandboxes.RemoveAt idx
        if owner.Active then
            owner.UsedPages <- owner.UsedPages - sb.PageCount
            owner.UsedSandboxes <- owner.UsedSandboxes - 1
            owner.UsedThreads <- owner.UsedThreads - killedThreads

/// Bump `d`'s generation, mark inactive, transitively kill every descendant domain
/// and sandbox (reaping threads and freeing physical pages on non-host builds), and
/// return `d`'s reserved budgets to its parent.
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
                reapSandboxPages sb |> ignore
            while cur.Children.Count > 0 do
                let last = cur.Children.Count - 1
                let ch = cur.Children.[last]
                cur.Children.RemoveAt last
                ch.Parent <- None
                stack.Add ch
            cur.UsedPages <- 0
            cur.UsedSandboxes <- 0
            cur.UsedThreads <- 0
        d.Parent <- None
        match oldParent with
        | Some parent when parent.Active ->
            let idx = findChildIndex parent d
            if idx >= 0 then
                parent.Children.RemoveAt idx
            parent.UsedPages <- parent.UsedPages - d.MemBudgetPages
            parent.UsedSandboxes <- parent.UsedSandboxes - d.MaxSandboxes
            parent.UsedThreads <- parent.UsedThreads - d.MaxThreads
        | _ -> ()

/// Atomically reparent a live sandbox to `adopt.Target`, transferring page, sandbox,
/// and live-thread budget accounting away from the old domain.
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
    elif sb.LiveThreadCount > adopt.Target.MaxThreads - adopt.Target.UsedThreads then Error BudgetExceeded
    else
        let oldOwner = sb.Owner
        let target = adopt.Target
        let idx = findSandboxIndex oldOwner sb
        if idx < 0 then Error NotFound
        else
            oldOwner.Sandboxes.RemoveAt idx
            oldOwner.UsedPages <- oldOwner.UsedPages - sb.PageCount
            oldOwner.UsedSandboxes <- oldOwner.UsedSandboxes - 1
            oldOwner.UsedThreads <- oldOwner.UsedThreads - sb.LiveThreadCount
            target.UsedPages <- target.UsedPages + sb.PageCount
            target.UsedSandboxes <- target.UsedSandboxes + 1
            target.UsedThreads <- target.UsedThreads + sb.LiveThreadCount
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
        elif child.MaxThreads > adopt.Target.MaxThreads - adopt.Target.UsedThreads then Error BudgetExceeded
        else
            let target = adopt.Target
            match child.Parent with
            | Some oldParent ->
                let idx = findChildIndex oldParent child
                if idx >= 0 then
                    oldParent.Children.RemoveAt idx
                oldParent.UsedPages <- oldParent.UsedPages - child.MemBudgetPages
                oldParent.UsedSandboxes <- oldParent.UsedSandboxes - child.MaxSandboxes
                oldParent.UsedThreads <- oldParent.UsedThreads - child.MaxThreads
            | None -> ()
            target.UsedPages <- target.UsedPages + child.MemBudgetPages
            target.UsedSandboxes <- target.UsedSandboxes + child.MaxSandboxes
            target.UsedThreads <- target.UsedThreads + child.MaxThreads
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
                reapSandboxPages sb |> ignore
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
            promotedChild.MaxThreads <- current.MaxThreads
            // Retire `current` and invalidate any AdoptCaps it previously minted.
            current.Generation <- current.Generation + 1L
            current.Active <- false
            current.Parent <- None
            current.UsedPages <- 0
            current.UsedSandboxes <- 0
            current.UsedThreads <- 0
            Ok ()

// ---- Segment validation & spawn --------------------------------------------

let private rangesOverlap (aStart: int64) (aPages: int) (bStart: int64) (bPages: int) : bool =
    let aEnd = aStart + int64 aPages * pageSize64
    let bEnd = bStart + int64 bPages * pageSize64
    aStart < bEnd && bStart < aEnd

let private defaultPermForKind (kind: SegmentKind) : PagePerm =
    match kind with
    | CodeRx | DualCodeWx -> ExecRead
    | PrivateRwNx -> ReadWrite

let private pteFlagsForPerm (perm: PagePerm) : int64 =
    match perm with
    | NoAccess -> noAccessPteFlags
    | ReadOnly -> roNxPteFlags
    | ReadWrite -> rwNxPteFlags
    | ExecRead -> rxPteFlags

let private regionPteFlags (kind: SegmentKind) : int64 =
    match kind with
    | CodeRx -> rxPteFlags
    | DualCodeWx -> rxPteFlags
    | PrivateRwNx -> rwNxPteFlags

/// Return the effective guest PTE flags for a region kind (5L for RX/DualCodeWx, umNx ||| 7L for PrivateRwNx).
let pteFlagsForKind (kind: SegmentKind) : int64 = regionPteFlags kind

let private isAllowedForSandbox (sb: Sandbox) (userVa: int64) (pages: int) : bool =
#if HOST_TEST
    ignore sb
    isAllowedUserVaRange 0n userVa pages
#else
    isAllowedUserVaRange sb.Root userVa pages
#endif

let private isAllowedAtRoot (userVa: int64) (pages: int) : bool =
#if HOST_TEST
    isAllowedUserVaRange 0n userVa pages
#else
    isAllowedUserVaRange kptrNull userVa pages
#endif

let private validateSpawnSpec
    (segments: SegmentSpec[])
    (entryVa: int64)
    (stackVa: int64)
    : Result<struct (bool * int), SandboxError> =
    if (stackVa &&& pageMask) <> 0L || not (isAllowedAtRoot stackVa 1) then
        Error InvalidAddress
    elif entryVa < minCanonicalUserVa || entryVa >= canonicalUserEnd ||
         not (isAllowedAtRoot (entryVa &&& ~~~pageMask) 1) then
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
            elif not (isAllowedAtRoot seg.UserVa seg.Pages) then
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
#if HOST_TEST
                let regions = ResizeArray<Region>()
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
                    regions.Add {
                        UserVa = spec.UserVa
                        Pages = spec.Pages
                        Kind = spec.Kind
                        IsImplicitStack = false
                        Perms = Array.create spec.Pages (defaultPermForKind spec.Kind)
                        HostPages = hostPages
                    }
                if not stackCovered then
                    regions.Add {
                        UserVa = stackVa
                        Pages = 1
                        Kind = PrivateRwNx
                        IsImplicitStack = true
                        Perms = [| ReadWrite |]
                        HostPages = [| Array.zeroCreate<byte> pageSize |]
                    }
                let sb = {
                    Generation = 1L
                    Owner = d
                    Regions = regions
                    EntryVa = entryVa
                    StackVa = stackVa
                    PageCount = totalPages
                    Alive = true
                    Running = false
                    InSyscall = false
                    Mark = 0
                    Threads = ResizeArray<SandboxThread>()
                    NextThreadId = 1
                    LiveThreadCount = 0
                    FaultUpcallVa = None
                    InFaultUpcall = false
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
                        let regions = ResizeArray<Region>()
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
                                regions.Add {
                                    UserVa = spec.UserVa
                                    Pages = spec.Pages
                                    Kind = spec.Kind
                                    IsImplicitStack = false
                                    Perms = Array.create spec.Pages (defaultPermForKind spec.Kind)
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
                                regions.Add {
                                    UserVa = stackVa
                                    Pages = 1
                                    Kind = PrivateRwNx
                                    IsImplicitStack = true
                                    Perms = [| ReadWrite |]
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
                                Generation = 1L
                                Owner = d
                                Regions = regions
                                EntryVa = entryVa
                                StackVa = stackVa
                                PageCount = totalPages
                                Alive = true
                                Running = false
                                InSyscall = false
                                Mark = 0
                                Threads = ResizeArray<SandboxThread>()
                                NextThreadId = 1
                                LiveThreadCount = 0
                                FaultUpcallVa = None
                                InFaultUpcall = false
                                Root = root
                                State = state
                                Gate = d.Gate
                                SyncedSupervisorEpoch = pageKernelMapEpoch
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
    while i < sb.Regions.Count && found < 0 do
        let r = sb.Regions.[i]
        let rEnd = r.UserVa + int64 r.Pages * pageSize64
        if userVa >= r.UserVa && userVa < rEnd then found <- i
        i <- i + 1
    found

let private isExecutableVa (sb: Sandbox) (userVa: int64) : bool =
    let rIdx = findRegionForVa sb userVa
    if rIdx < 0 then false
    else
        let r = sb.Regions.[rIdx]
        let pg = int ((userVa - r.UserVa) / pageSize64)
        r.Perms.[pg] = ExecRead

let private isWritableVa (sb: Sandbox) (userVa: int64) : bool =
    let rIdx = findRegionForVa sb userVa
    if rIdx < 0 then false
    else
        let r = sb.Regions.[rIdx]
        let pg = int ((userVa - r.UserVa) / pageSize64)
        r.Kind = PrivateRwNx && r.Perms.[pg] = ReadWrite

let private validateGuestRange (sb: Sandbox) (userVa: int64) (len: int) (requireWritable: bool) : Result<unit, SandboxError> =
    if len = 0 then
        if userVa = defaultStackVa + pageSize64 then Ok ()
        elif userVa < minCanonicalUserVa || userVa >= canonicalUserEnd then Error InvalidAddress
        elif not (isAllowedForSandbox sb (userVa &&& ~~~pageMask) 1) then Error InvalidAddress
        else Ok ()
    else
        if userVa < minCanonicalUserVa || userVa >= canonicalUserEnd || int64 len > canonicalUserEnd - userVa then
            Error InvalidAddress
        else
            let firstPage = userVa &&& ~~~pageMask
            let lastPage = (userVa + int64 len - 1L) &&& ~~~pageMask
            let pageSpan = int ((lastPage - firstPage) / pageSize64) + 1
            if not (isAllowedForSandbox sb firstPage pageSpan) then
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
                        let rel = int (curVa - r.UserVa)
                        let pg = rel / pageSize
                        let within = rel % pageSize
                        let perm = r.Perms.[pg]
                        if requireWritable then
                            if r.Kind <> PrivateRwNx || perm <> ReadWrite then
                                err <- Some Denied
                        elif perm = NoAccess then
                            err <- Some Denied
                        if err = None then
                            let avail = pageSize - within
                            let step = if remaining < avail then remaining else avail
                            curVa <- curVa + int64 step
                            remaining <- remaining - step
                match err with
                | Some e -> Error e
                | None -> Ok ()

/// Write bytes into the kernel/host RW alias of a `DualCodeWx` region (0-based
/// index into the `segments` array passed to `spawn`, or returned by `allocDualRegion`).
/// The ring-3 PTE stays RX-only.
let writeDualCode (sb: Sandbox) (regionId: int) (offset: int) (bytes: byte[]) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    elif regionId < 0 || regionId >= sb.Regions.Count then Error NotFound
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

// ---- Dynamic page protection, W^X commit & fault upcalls -------------------

/// Change per-page protection for a page-aligned range inside mapped regions of `sb`.
/// Strictly rejects upgrading `CodeRx` or `DualCodeWx` regions to `ReadWrite`.
/// Strictly prohibits `RWX` (no writable+executable `PagePerm` exists).
let protectPages (sb: Sandbox) (userVa: int64) (pageCount: int) (perm: PagePerm) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    else
        if pageCount <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForSandbox sb userVa pageCount) then
            Error InvalidAddress
        else
            // Pass 1: validate every page atomically before mutating any state or PTE.
            let mutable err : SandboxError option = None
            let mutable p = 0
            while p < pageCount && err = None do
                let va = userVa + int64 p * pageSize64
                let rIdx = findRegionForVa sb va
                if rIdx < 0 then
                    err <- Some InvalidAddress
                else
                    let r = sb.Regions.[rIdx]
                    if perm = ReadWrite && (r.Kind = CodeRx || r.Kind = DualCodeWx) then
                        err <- Some Denied
#if !HOST_TEST
                    elif sb.Root = kptrNull || umLeafSlot sb.Root (va * 1L<userva>) = kptrNull then
                        err <- Some BackendError
#endif
                p <- p + 1
            match err with
            | Some e -> Error e
            | None ->
                let flags = pteFlagsForPerm perm
                for p = 0 to pageCount - 1 do
                    let va = userVa + int64 p * pageSize64
                    let r = sb.Regions.[findRegionForVa sb va]
                    let pg = int ((va - r.UserVa) / pageSize64)
                    r.Perms.[pg] <- perm
#if !HOST_TEST
                    let slot = umLeafSlot sb.Root (va * 1L<userva>)
                    let phys = int64 (paddrOfKva r.Frames.[pg]) &&& umPageAddressMask
                    kWr64 slot 0<bytes> (phys ||| flags)
#else
                    ignore flags
#endif
                Ok ()

/// Allocate a new non-overlapping `DualCodeWx` region in a live sandbox, charging
/// `sb.Owner.MemBudgetPages`. Returns the regionId for `writeDualCode` and `sealRegionRx`.
let allocDualRegion (sb: Sandbox) (userVa: int64) (pages: int) : Result<int, SandboxError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L then Error InvalidSegment
    else
        if not (isAllowedForSandbox sb userVa pages) then Error InvalidAddress
        else
            let mutable overlaps = false
            let mutable i = 0
            while i < sb.Regions.Count && not overlaps do
                let r = sb.Regions.[i]
                if rangesOverlap userVa pages r.UserVa r.Pages then overlaps <- true
                i <- i + 1
            if overlaps then Error InvalidSegment
            elif pages > sb.Owner.MemBudgetPages - sb.Owner.UsedPages then Error BudgetExceeded
            else
#if HOST_TEST
                let hostPages = Array.init pages (fun _ -> Array.zeroCreate<byte> pageSize)
                let region = {
                    UserVa = userVa
                    Pages = pages
                    Kind = DualCodeWx
                    IsImplicitStack = false
                    Perms = Array.create pages ExecRead
                    HostPages = hostPages
                }
                sb.Regions.Add region
                sb.PageCount <- sb.PageCount + pages
                sb.Owner.UsedPages <- sb.Owner.UsedPages + pages
                Ok (sb.Regions.Count - 1)
#else
                if sb.Root = kptrNull then Error BackendError
                else
                    let frames = Array.create pages kptrNull
                    let mutable ok = true
                    let mutable p = 0
                    while ok && p < pages do
                        let page = umTryNewPage ()
                        if page = kptrNull then
                            ok <- false
                        else
                            let va = (userVa + int64 p * pageSize64) * 1L<userva>
                            if not (umTryMapUserPage sb.Root va (paddrOfKva page) rxPteFlags) then
                                pageFreeK page
                                ok <- false
                            else
                                frames.[p] <- page
                                p <- p + 1
                    if not ok then
                        // Roll back pages mapped during this failed call.
                        for q = 0 to p - 1 do
                            let va = (userVa + int64 q * pageSize64) * 1L<userva>
                            let slot = umLeafSlot sb.Root va
                            if slot <> kptrNull then
                                kWr64 slot 0<bytes> 0L
                            pageFreeK frames.[q]
                        Error BackendError
                    else
                        let region = {
                            UserVa = userVa
                            Pages = pages
                            Kind = DualCodeWx
                            IsImplicitStack = false
                            Perms = Array.create pages ExecRead
                            Frames = frames
                        }
                        sb.Regions.Add region
                        sb.PageCount <- sb.PageCount + pages
                        sb.Owner.UsedPages <- sb.Owner.UsedPages + pages
                        Ok (sb.Regions.Count - 1)
#endif

/// One-way transition turning a `PrivateRwNx` or `DualCodeWx` region into immutable `CodeRx`.
/// Permanently drops writeability: subsequent `writeDualCode`, `writeGuest`, or
/// `protectPages ... ReadWrite` return `Error Denied`.
let sealRegionRx (sb: Sandbox) (regionId: int) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    elif regionId < 0 || regionId >= sb.Regions.Count then Error NotFound
    else
        let r = sb.Regions.[regionId]
        if r.IsImplicitStack then Error Denied
        elif r.Kind = CodeRx then Ok ()
        else
#if !HOST_TEST
            let mutable missing = false
            for p = 0 to r.Pages - 1 do
                if r.Perms.[p] <> NoAccess then
                    let va = (r.UserVa + int64 p * pageSize64) * 1L<userva>
                    if sb.Root = kptrNull || umLeafSlot sb.Root va = kptrNull then
                        missing <- true
            if missing then Error BackendError
            else
                r.Kind <- CodeRx
                for p = 0 to r.Pages - 1 do
                    if r.Perms.[p] <> NoAccess then
                        r.Perms.[p] <- ExecRead
                        let va = (r.UserVa + int64 p * pageSize64) * 1L<userva>
                        let slot = umLeafSlot sb.Root va
                        let phys = int64 (paddrOfKva r.Frames.[p]) &&& umPageAddressMask
                        kWr64 slot 0<bytes> (phys ||| rxPteFlags)
                Ok ()
#else
            r.Kind <- CodeRx
            for p = 0 to r.Pages - 1 do
                if r.Perms.[p] <> NoAccess then
                    r.Perms.[p] <- ExecRead
            Ok ()
#endif

/// Register an executable ring-3 `#PF` fault upcall handler in `sb`.
let registerFaultUpcall (sb: Sandbox) (handlerVa: int64) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    elif not (isExecutableVa sb handlerVa) then Error InvalidAddress
    else
        sb.FaultUpcallVa <- Some handlerVa
        Ok ()

/// Mark the end of an active `#PF` fault upcall so subsequent faults may be delivered.
let completeFaultUpcall (sb: Sandbox) : unit =
    sb.InFaultUpcall <- false

/// Decide whether a `#PF` should be delivered to the registered ring-3 upcall or propagated.
/// Sets `sb.InFaultUpcall` when returning `DeliverToUpcall` to guard against recursive `#PF`.
let simulateFaultDelivery (sb: Sandbox) (faultLocation: int64) (errorCode: int64) : FaultDelivery =
    if not sb.Alive then PropagateFault
    else
        match sb.FaultUpcallVa with
        | None -> PropagateFault
        | Some _ when sb.InFaultUpcall -> PropagateFault
        | Some handlerVa ->
            sb.InFaultUpcall <- true
            DeliverToUpcall (handlerVa, faultLocation, errorCode)

// ---- Multi-thread shared CR3 & futex wait/wake -----------------------------

/// Spawn a new thread sharing `sb`'s address space (CR3), charging `sb.Owner.UsedThreads`.
/// Validates `entryVa` is executable and `stackVa` is 16-byte aligned and writable.
/// On kernel builds, allocates and initializes a private hardware register state page.
let spawnThread (sb: Sandbox) (entryVa: int64) (stackVa: int64) (arg0: int64) : Result<SandboxThread, SandboxError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif sb.Owner.UsedThreads >= sb.Owner.MaxThreads then Error BudgetExceeded
    elif not (isExecutableVa sb entryVa) then Error InvalidAddress
    elif (stackVa &&& 15L) <> 0L || not (isWritableVa sb stackVa) then Error InvalidAddress
    else
#if !HOST_TEST
        if sb.Root = kptrNull then Error BackendError
        else
            let thState = umTryNewPage ()
            if thState = kptrNull then Error BackendError
            else
                umInitState thState (paddrOfKva sb.Root) (entryVa * 1L<userva>) stackVa arg0
                let th = {
                    Id = sb.NextThreadId
                    Sandbox = sb
                    Generation = sb.Generation
                    EntryVa = entryVa
                    StackVa = stackVa
                    Arg0 = arg0
                    FsBase = 0L
                    State = ThreadState.Ready
                    HwState = thState
                }
                sb.NextThreadId <- sb.NextThreadId + 1
                sb.Threads.Add th
                sb.LiveThreadCount <- sb.LiveThreadCount + 1
                sb.Owner.UsedThreads <- sb.Owner.UsedThreads + 1
                Ok th
#else
        let th = {
            Id = sb.NextThreadId
            Sandbox = sb
            Generation = sb.Generation
            EntryVa = entryVa
            StackVa = stackVa
            Arg0 = arg0
            FsBase = 0L
            State = ThreadState.Ready
        }
        sb.NextThreadId <- sb.NextThreadId + 1
        sb.Threads.Add th
        sb.LiveThreadCount <- sb.LiveThreadCount + 1
        sb.Owner.UsedThreads <- sb.Owner.UsedThreads + 1
        Ok th
#endif

/// Set a live thread's x86-64 `%fs` TLS base (MSR 0xC0000100).
/// Accepts 0L (cleared) or any canonical user VA in `minCanonicalUserVa .. maxCanonicalUserVa`.
let setThreadFsBase (th: SandboxThread) (fsBase: int64) : Result<unit, SandboxError> =
    let sb = th.Sandbox
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then Error Revoked
    else
        match th.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error Revoked
        | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
            if fsBase = 0L || (fsBase >= minCanonicalUserVa && fsBase <= maxCanonicalUserVa) then
                th.FsBase <- fsBase
                Ok ()
            else
                Error InvalidAddress

/// Mark a thread exited, free its hardware state page, and release its thread budget slot.
/// Idempotent: calling on an already exited or killed thread is a no-op.
let exitThread (th: SandboxThread) (code: int64) : unit =
    match th.State with
    | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
        th.State <- ThreadState.Exited code
        th.FsBase <- 0L
#if !HOST_TEST
        if th.HwState <> kptrNull then
            invalidateGateOwnerIf th.HwState
            pageFreeK th.HwState
            th.HwState <- kptrNull
#endif
        let sb = th.Sandbox
        if sb.LiveThreadCount > 0 then
            sb.LiveThreadCount <- sb.LiveThreadCount - 1
        if sb.Alive && sb.Owner.Active && sb.Owner.UsedThreads > 0 then
            sb.Owner.UsedThreads <- sb.Owner.UsedThreads - 1
    | ThreadState.Exited _ | ThreadState.Killed -> ()

let private readGuestInt32Le (sb: Sandbox) (userVa: int64) : Result<int32, SandboxError> =
    match validateGuestRange sb userVa 4 false with
    | Error e -> Error e
    | Ok () ->
        let r = sb.Regions.[findRegionForVa sb userVa]
        let rel = int (userVa - r.UserVa)
        let pg = rel / pageSize
        let within = rel % pageSize
#if HOST_TEST
        let page = r.HostPages.[pg]
        let b0 = int page.[within]
        let b1 = int page.[within + 1]
        let b2 = int page.[within + 2]
        let b3 = int page.[within + 3]
#else
        let src = r.Frames.[pg]
        let b0 = kRd8 src (within * 1<bytes>)
        let b1 = kRd8 src ((within + 1) * 1<bytes>)
        let b2 = kRd8 src ((within + 2) * 1<bytes>)
        let b3 = kRd8 src ((within + 3) * 1<bytes>)
#endif
        Ok (int32 ((b0 &&& 0xFF) ||| ((b1 &&& 0xFF) <<< 8) ||| ((b2 &&& 0xFF) <<< 16) ||| ((b3 &&& 0xFF) <<< 24)))

/// Park `th` on `wordVa` if the 32-bit little-endian value at `wordVa` equals `expected`.
/// Returns `Ok true` if parked, `Ok false` if the value did not match.
let futexWait (sb: Sandbox) (th: SandboxThread) (wordVa: int64) (expected: int32) : Result<bool, SandboxError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (sameSandbox th.Sandbox sb) || th.Generation <> sb.Generation then Error Denied
    else
        match th.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error Revoked
        | ThreadState.BlockedOnFutex _ -> Error Denied
        | ThreadState.Ready ->
            if (wordVa &&& 3L) <> 0L then Error InvalidAddress
            else
                match readGuestInt32Le sb wordVa with
                | Error e -> Error e
                | Ok actual ->
                    if actual = expected then
                        th.State <- ThreadState.BlockedOnFutex wordVa
                        Ok true
                    else
                        Ok false

/// Wake up to `maxWake` threads in `sb` blocked on `wordVa`, returning the count woken.
let futexWake (sb: Sandbox) (wordVa: int64) (maxWake: int) : Result<int, SandboxError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif (wordVa &&& 3L) <> 0L then Error InvalidAddress
    elif maxWake <= 0 then Ok 0
    else
        let mutable woken = 0
        let mutable i = 0
        while i < sb.Threads.Count && woken < maxWake do
            let th = sb.Threads.[i]
            match th.State with
            | ThreadState.BlockedOnFutex va when va = wordVa ->
                th.State <- ThreadState.Ready
                woken <- woken + 1
            | _ -> ()
            i <- i + 1
        Ok woken

/// Read guest memory from a stopped sandbox with full bounds and mapping validation.
let readGuest (sb: Sandbox) (userVa: int64) (dst: byte[]) (dstOff: int) (len: int) : Result<unit, SandboxError> =
    if not sb.Alive then Error Revoked
    elif sb.Running && not sb.InSyscall then Error Denied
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
    elif sb.Running && not sb.InSyscall then Error Denied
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
        ensureGateFlushHook ()
        sb.Running <- true
        let mutable resultStop : SandboxStop option = None
        while resultStop = None do
            if not sb.Alive then
                resultStop <- Some Killed
            else
                syncSupervisorIfNeeded sb
                let targetState = sb.State
                let wasEnabled = irqSaveDisable ()
                if gateOwnerState <> targetState || gateOwnerGen <> sb.Generation || gateOwnerEntry <> gate.Ring3Entry || gateOwnerRing3State <> gate.Ring3State then
                    flushGateOwnerState ()
                    kCopy gate.Ring3State targetState 688<bytes>
                    gateOwnerState <- targetState
                    gateOwnerRing3State <- gate.Ring3State
                    gateOwnerGen <- sb.Generation
                    gateOwnerEntry <- gate.Ring3Entry
                let reason = ring3Dispatch gate
                if reason = 3 then
                    kCopy targetState gate.Ring3State 688<bytes>
                    kWr64 targetState faultVectorOff (kRd64 gate.Ring3State faultVectorOff)
                    if kRd64 targetState faultVectorOff = 14L then
                        kWr64 targetState faultAddrOff (kRd64 gate.Ring3State faultAddrOff)
                        kWr64 targetState faultErrorOff (kRd64 gate.Ring3State faultErrorOff)
                    invalidateGateOwnerIf targetState
                elif reason = 2 then
                    flushGateOwnerState ()
                irqRestore wasEnabled
                if reason = 1 then
                    let gs = gate.Ring3State
                    let rax = kRd64 gs 0<bytes>
                    let rdi = kRd64 gs 40<bytes>
                    let rsi = kRd64 gs 32<bytes>
                    let rdx = kRd64 gs 24<bytes>
                    let r10 = kRd64 gs 80<bytes>
                    let r8  = kRd64 gs 64<bytes>
                    let r9  = kRd64 gs 72<bytes>
                    sb.InSyscall <- true
                    let ret = onSyscall rax rdi rsi rdx r10 r8 r9
                    sb.InSyscall <- false
                    if sb.Alive && sb.State <> kptrNull then
                        if gateOwnerState = targetState && gateOwnerRing3State = gs then
                            kWr64 gs 0<bytes> ret
                        else
                            kWr64 sb.State 0<bytes> ret
                    resultStop <- Some (SyscallReturn ret)
                elif reason = 2 then
                    yield_ ()
                elif reason = 3 then
                    let vec = int (kRd64 targetState faultVectorOff)
                    let err = kRd64 targetState faultErrorOff
                    let faultVa = kRd64 targetState faultAddrOff
                    if vec = 14 then
                        match simulateFaultDelivery sb faultVa err with
                        | DeliverToUpcall (handlerVa, fva, ferr) ->
                            kWr64 targetState 40<bytes> fva
                            kWr64 targetState 32<bytes> ferr
                            kWr64 targetState 128<bytes> handlerVa
                            kWr64 targetState 136<bytes> 0x202L
                        | PropagateFault ->
                            resultStop <- Some (Faulted (vec, err, faultVa))
                    else
                        resultStop <- Some (Faulted (vec, err, faultVa))
                else
                    flushGateOwnerState ()
                    resultStop <- Some (Faulted (-2, int64 reason, 0L))
        sb.Running <- false
        match resultStop with
        | Some s -> s
        | None -> Killed

/// Resume a single `SandboxThread` using an explicitly supplied Ring3Gate.
/// Saves/restores `MSR 0xC0000100` (`%fs` base) around `ring3Dispatch`, matching
/// `umResumeWithTls` in `os/usermode.fs`, and handles syscall, yield, `#PF` upcall
/// delivery, and faults identically to `resumeWithGate`.
let resumeThreadWithGate (gate: Ring3Gate) (th: SandboxThread) (onSyscall: SyscallHandler) : SandboxStop =
    let sb = th.Sandbox
    if not sb.Alive || th.Generation <> sb.Generation || sb.Root = kptrNull || th.HwState = kptrNull then Killed
    elif sb.Running then Faulted (-1, 0L, 0L)
    else
        match th.State with
        | ThreadState.Exited code -> Exited code
        | ThreadState.Killed -> Killed
        | ThreadState.BlockedOnFutex _ -> Faulted (-1, 0L, 0L)
        | ThreadState.Ready ->
            ensureGateFlushHook ()
            sb.Running <- true
            let mutable resultStop : SandboxStop option = None
            while resultStop = None do
                if not sb.Alive || th.Generation <> sb.Generation || th.HwState = kptrNull then
                    resultStop <- Some Killed
                else
                    match th.State with
                    | ThreadState.Exited code -> resultStop <- Some (Exited code)
                    | ThreadState.Killed -> resultStop <- Some Killed
                    | ThreadState.BlockedOnFutex _ -> resultStop <- Some (Faulted (-1, 0L, 0L))
                    | ThreadState.Ready ->
                        syncSupervisorIfNeeded sb
                        let targetState = th.HwState
                        let fs = th.FsBase
                        let wasEnabled = irqSaveDisable ()
                        if gateOwnerState <> targetState || gateOwnerGen <> th.Generation || gateOwnerEntry <> gate.Ring3Entry || gateOwnerRing3State <> gate.Ring3State then
                            flushGateOwnerState ()
                            kCopy gate.Ring3State targetState 688<bytes>
                            gateOwnerState <- targetState
                            gateOwnerRing3State <- gate.Ring3State
                            gateOwnerGen <- th.Generation
                            gateOwnerEntry <- gate.Ring3Entry
                        let savedFs = if fs <> 0L then hwReadMsr 0xC0000100 else 0L
                        if fs <> 0L then hwWriteMsr 0xC0000100 fs
                        let reason = ring3Dispatch gate
                        if fs <> 0L then hwWriteMsr 0xC0000100 savedFs
                        if reason = 3 then
                            kCopy targetState gate.Ring3State 688<bytes>
                            kWr64 targetState faultVectorOff (kRd64 gate.Ring3State faultVectorOff)
                            if kRd64 targetState faultVectorOff = 14L then
                                kWr64 targetState faultAddrOff (kRd64 gate.Ring3State faultAddrOff)
                                kWr64 targetState faultErrorOff (kRd64 gate.Ring3State faultErrorOff)
                            invalidateGateOwnerIf targetState
                        elif reason = 2 then
                            flushGateOwnerState ()
                        irqRestore wasEnabled
                        if reason = 1 then
                            let gs = gate.Ring3State
                            let rax = kRd64 gs 0<bytes>
                            let rdi = kRd64 gs 40<bytes>
                            let rsi = kRd64 gs 32<bytes>
                            let rdx = kRd64 gs 24<bytes>
                            let r10 = kRd64 gs 80<bytes>
                            let r8  = kRd64 gs 64<bytes>
                            let r9  = kRd64 gs 72<bytes>
                            sb.InSyscall <- true
                            let ret = onSyscall rax rdi rsi rdx r10 r8 r9
                            sb.InSyscall <- false
                            if sb.Alive && th.HwState <> kptrNull then
                                if gateOwnerState = targetState && gateOwnerRing3State = gs then
                                    kWr64 gs 0<bytes> ret
                                else
                                    kWr64 th.HwState 0<bytes> ret
                            resultStop <- Some (SyscallReturn ret)
                        elif reason = 2 then
                            yield_ ()
                        elif reason = 3 then
                            let vec = int (kRd64 targetState faultVectorOff)
                            let err = kRd64 targetState faultErrorOff
                            let faultVa = kRd64 targetState faultAddrOff
                            if vec = 14 then
                                match simulateFaultDelivery sb faultVa err with
                                | DeliverToUpcall (handlerVa, fva, ferr) ->
                                    kWr64 targetState 40<bytes> fva
                                    kWr64 targetState 32<bytes> ferr
                                    kWr64 targetState 128<bytes> handlerVa
                                    kWr64 targetState 136<bytes> 0x202L
                                | PropagateFault ->
                                    resultStop <- Some (Faulted (vec, err, faultVa))
                            else
                                resultStop <- Some (Faulted (vec, err, faultVa))
                        else
                            flushGateOwnerState ()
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
        sb.InSyscall <- true
        let ret = onSyscall 0L 0L 0L 0L 0L 0L 0L
        sb.InSyscall <- false
        sb.Running <- false
        SyscallReturn ret
#endif
