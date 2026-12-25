module UserProcess

// ============================================================================
// Format-agnostic hierarchical ring-3 spawn capability over os/usermode.fs
// and os/um_section.fs.
//
// Zero knowledge of ELF, PE, BLV4SNAP, or any image format.
// Zero ambient authority and no global mutable state: every domain forms a
// strict ownership tree with carved page/process budgets, attenuated rights,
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

type UserProcessError =
    | Revoked
    | Denied
    | BudgetExceeded
    | ProcessLimitExceeded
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
    | LazyRwNx
    | SharedAlias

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

// Signal numbers (x86-64 POSIX/Linux numbering) and ABI constants matching
// user/dotnet-pal/rbt_pal.h byte-for-byte.
[<Literal>]
let sigIll = 4
[<Literal>]
let sigTrap = 5
[<Literal>]
let sigBus = 7
[<Literal>]
let sigFpe = 8
[<Literal>]
let sigUsr1 = 10
[<Literal>]
let sigSegv = 11
[<Literal>]
let sigUsr2 = 12
[<Literal>]
let sigAlrm = 14
[<Literal>]
let sigMax = 31
[<Literal>]
let sigTableSize = 32

[<Literal>]
let saSiginfo = 0x00000004L
[<Literal>]
let ucontextMagic = 0x5242545543545831L // "RBTUCTX1"
[<Literal>]
let ucontextVersion = 1
[<Literal>]
let ucontextSize = 208
[<Literal>]
let siginfoSize = 48
[<Literal>]
let sigRedZoneBytes = 128L
[<Literal>]
let userCs = 0x23L
[<Literal>]
let userSs = 0x1BL
// User arithmetic flags (CF|PF|AF|ZF|SF|DF|OF) and forced bits (IF|Reserved1).
// Privileged/system bits (IOPL, NT, VM, VIF, VIP, RF, AC, TF, ID) are always stripped.
[<Literal>]
let rflagsUserSafeMask = 0x00000CD5L
[<Literal>]
let rflagsForcedBits = 0x00000202L
[<Literal>]
let supportedSignalMask =
    (1L <<< sigIll)
    ||| (1L <<< sigTrap)
    ||| (1L <<< sigBus)
    ||| (1L <<< sigFpe)
    ||| (1L <<< sigUsr1)
    ||| (1L <<< sigSegv)
    ||| (1L <<< sigUsr2)
    ||| (1L <<< sigAlrm)

type SigAction = {
    HandlerVa: int64
    RestorerVa: int64
    Flags: int64
    Mask: int64
}

let emptySigAction : SigAction = {
    HandlerVa = 0L
    RestorerVa = 0L
    Flags = 0L
    Mask = 0L
}

type UContext = {
    Magic: int64
    Version: int
    Signo: int
    Rax: int64
    Rbx: int64
    Rcx: int64
    Rdx: int64
    Rsi: int64
    Rdi: int64
    Rbp: int64
    Rsp: int64
    R8: int64
    R9: int64
    R10: int64
    R11: int64
    R12: int64
    R13: int64
    R14: int64
    R15: int64
    Rip: int64
    Rflags: int64
    Cs: int64
    Ss: int64
    FaultAddr: int64
    ErrCode: int64
    SigMask: int64
    Reserved: int64
}

type SigInfo = {
    SiSigno: int
    SiErrno: int
    SiCode: int
    SiTid: int
    SiAddr: int64
    SiErrCode: int64
    SiValue: int64
    Reserved: int64
}

type SignalFrameLayout = {
    RetSlotVa: int64
    UContextVa: int64
    SigInfoVa: int64
    FrameHiVa: int64
}

type SegmentSpec = {
    UserVa: int64
    Pages: int
    Kind: SegmentKind
    InitialBytes: byte[] option
}

/// Callback invoked on ring-3 SYSCALL with (rax, rdi, rsi, rdx, r10, r8, r9) -> rax.
type SyscallHandler = int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64 -> int64

type UserProcessStop =
    | SyscallReturn of int64
    | Preempted
    | Exited of int64
    | Faulted of vector: int * errorCode: int64 * faultLocation: int64
    | Killed

type SharedRegion = {
    Owner: Domain
    Pages: int
    mutable RefCount: int
    mutable RwMapCount: int
    mutable HandleLive: bool
    mutable Freed: bool
    mutable FreeCount: int
#if HOST_TEST
    HostPages: byte[][]
#else
    Frames: KPtr[]
#endif
}

and Region = {
    UserVa: int64
    Pages: int
    mutable Kind: SegmentKind
    IsImplicitStack: bool
    Perms: PagePerm[]
    mutable DefaultPerm: PagePerm
    SparsePerms: ResizeArray<struct (int * int * PagePerm)>
    mutable CommittedPages: int
    mutable Shared: SharedRegion option
    SharedOffsetPages: int
#if HOST_TEST
    HostPages: byte[][]
    LazyHostPages: ResizeArray<struct (int * byte[])>
#else
    Frames: KPtr[]
#endif
}

and Domain = {
    mutable Generation: int64
    mutable Parent: Domain option
    mutable MemBudgetPages: int
    mutable MaxProcesses: int
    mutable MaxThreads: int
    mutable UsedPages: int
    mutable UsedProcesses: int
    mutable UsedThreads: int
    Rights: DomainRights
    mutable Active: bool
    Children: ResizeArray<Domain>
    Processes: ResizeArray<UserProc>
    SharedRegions: ResizeArray<SharedRegion>
    mutable Mark: int
#if !HOST_TEST
    mutable Gate: Ring3Gate option
#endif
}

and UserProc = {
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
    Threads: ResizeArray<UserThread>
    mutable NextThreadId: int
    mutable LiveThreadCount: int
    mutable FaultUpcallVa: int64 option
    mutable InFaultUpcall: bool
    SigHandlers: SigAction[]
#if !HOST_TEST
    mutable Root: KPtr
    mutable State: KPtr
    mutable Gate: Ring3Gate option
    mutable SyncedSupervisorEpoch: int64
#endif
}

and UserThread = {
    Id: int
    UserProc: UserProc
    Generation: int64
    EntryVa: int64
    StackVa: int64
    Arg0: int64
    mutable FsBase: int64
    mutable State: ThreadState
    mutable PendingSignals: int64
    mutable SignalMask: int64
    mutable InSignalFrame: bool
#if !HOST_TEST
    mutable HwState: KPtr
#endif
}

type AdoptCap = {
    Target: Domain
    Generation: int64
    MaxPages: int
    MaxProcesses: int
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

let private sameProcess (a: UserProc) (b: UserProc) : bool =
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

let private findProcessIndex (owner: Domain) (sb: UserProc) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < owner.Processes.Count && idx < 0 do
        if sameProcess owner.Processes.[i] sb then idx <- i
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
let createRootWithThreads (memBudgetPages: int) (maxProcesses: int) (maxThreads: int) : Domain =
    {
        Generation = 1L
        Parent = None
        MemBudgetPages = if memBudgetPages < 0 then 0 else memBudgetPages
        MaxProcesses = if maxProcesses < 0 then 0 else maxProcesses
        MaxThreads = if maxThreads < 0 then 0 else maxThreads
        UsedPages = 0
        UsedProcesses = 0
        UsedThreads = 0
        Rights = { CanDerive = true; CanSpawn = true; CanHandover = true }
        Active = true
        Children = ResizeArray<Domain>()
        Processes = ResizeArray<UserProc>()
        SharedRegions = ResizeArray<SharedRegion>()
        Mark = 0
#if !HOST_TEST
        Gate = None
#endif
    }

/// Create a root capability domain with full rights and the specified budgets.
let createRoot (memBudgetPages: int) (maxProcesses: int) : Domain =
    let defaultThreads = max 1 (maxProcesses * 8)
    createRootWithThreads memBudgetPages maxProcesses defaultThreads

#if !HOST_TEST
/// Attach a Ring3Gate explicitly to a domain (propagated to newly derived children
/// and newly spawned user processes). No global gate is stored.
let bindGate (d: Domain) (gate: Ring3Gate) : Result<unit, UserProcessError> =
    if not (domainChainActive d) then Error Revoked
    else
        d.Gate <- Some gate
        Ok ()

/// Create a root domain with an explicitly bound Ring3Gate.
let createRootWithGate (gate: Ring3Gate) (memBudgetPages: int) (maxProcesses: int) : Domain =
    let root = createRoot memBudgetPages maxProcesses
    root.Gate <- Some gate
    root
#endif

/// Strictly carve a child domain's page, process, and thread budgets and attenuated
/// rights out of `parent`.
let deriveWithThreads
    (parent: Domain)
    (memPages: int)
    (maxProcesses: int)
    (maxThreads: int)
    (rights: DomainRights)
    : Result<Domain, UserProcessError> =
    if not (domainChainActive parent) then Error Revoked
    elif not parent.Rights.CanDerive then Error Denied
    elif not (rightsAttenuated parent.Rights rights) then Error Denied
    elif memPages < 0 || maxProcesses < 0 || maxThreads < 0 then Error Denied
    elif memPages > parent.MemBudgetPages - parent.UsedPages then Error BudgetExceeded
    elif maxProcesses > parent.MaxProcesses - parent.UsedProcesses then Error ProcessLimitExceeded
    elif maxThreads > parent.MaxThreads - parent.UsedThreads then Error BudgetExceeded
    else
        let child = {
            Generation = 1L
            Parent = Some parent
            MemBudgetPages = memPages
            MaxProcesses = maxProcesses
            MaxThreads = maxThreads
            UsedPages = 0
            UsedProcesses = 0
            UsedThreads = 0
            Rights = rights
            Active = true
            Children = ResizeArray<Domain>()
            Processes = ResizeArray<UserProc>()
            SharedRegions = ResizeArray<SharedRegion>()
            Mark = 0
#if !HOST_TEST
            Gate = parent.Gate
#endif
        }
        parent.UsedPages <- parent.UsedPages + memPages
        parent.UsedProcesses <- parent.UsedProcesses + maxProcesses
        parent.UsedThreads <- parent.UsedThreads + maxThreads
        parent.Children.Add child
        Ok child

/// Strictly carve a child domain's budget and attenuated rights out of `parent`.
/// Defaults `maxThreads` to `max 1 (maxProcesses * 8)`, capped to parent's remaining thread budget.
let derive
    (parent: Domain)
    (memPages: int)
    (maxProcesses: int)
    (rights: DomainRights)
    : Result<Domain, UserProcessError> =
    let remainingThreads = parent.MaxThreads - parent.UsedThreads
    let requestedThreads = max 1 (maxProcesses * 8)
    let cappedThreads = if remainingThreads <= 0 then 0 else min requestedThreads remainingThreads
    deriveWithThreads parent memPages maxProcesses cappedThreads rights

/// Mint a revocable adoption capability bound to `target`'s current generation.
let mintAdopt
    (target: Domain)
    (maxPages: int)
    (maxProcesses: int)
    (singleUse: bool)
    : Result<AdoptCap, UserProcessError> =
    if not (domainChainActive target) then Error Revoked
    elif maxPages < 0 || maxProcesses < 0 then Error Denied
    else
        Ok {
            Target = target
            Generation = target.Generation
            MaxPages = maxPages
            MaxProcesses = maxProcesses
            SingleUse = singleUse
            Used = false
            Active = true
        }

/// Revoke an adoption capability immediately.
let revokeAdopt (cap: AdoptCap) : unit =
    cap.Active <- false

#if !HOST_TEST
let private syncSupervisorIfNeeded (sb: UserProc) : unit =
    let epoch = pageKernelMapEpoch
    if sb.SyncedSupervisorEpoch <> epoch then
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) sb.Root
        sb.SyncedSupervisorEpoch <- epoch
#endif

let private sharedRegionDecRef (sr: SharedRegion) : unit =
    if sr.RefCount > 0 then
        sr.RefCount <- sr.RefCount - 1
    if sr.RefCount = 0 && not sr.Freed then
        sr.Freed <- true
#if HOST_TEST
        for p = 0 to sr.HostPages.Length - 1 do
            sr.HostPages.[p] <- [||]
        sr.FreeCount <- sr.FreeCount + sr.Pages
#else
        for p = 0 to sr.Frames.Length - 1 do
            if sr.Frames.[p] <> kptrNull then
                pageFreeK sr.Frames.[p]
                sr.Frames.[p] <- kptrNull
                sr.FreeCount <- sr.FreeCount + 1
#endif
        if sr.Owner.Active then
            sr.Owner.UsedPages <- sr.Owner.UsedPages - sr.Pages

/// Free a user process's backing pages, kill all live threads, bump generation, and mark it dead.
/// Does NOT touch owner accounting (except releasing shared-region refs when their last ref drops).
let private reapProcessPages (sb: UserProc) : int =
    if sb.Alive then
        sb.Alive <- false
        sb.Running <- false
        sb.InSyscall <- false
        sb.Generation <- sb.Generation + 1L
        sb.FaultUpcallVa <- None
        sb.InFaultUpcall <- false
        for s = 0 to sigTableSize - 1 do
            sb.SigHandlers.[s] <- emptySigAction
        for i = 0 to sb.Threads.Count - 1 do
            let th = sb.Threads.[i]
            match th.State with
            | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
                th.State <- ThreadState.Killed
                th.FsBase <- 0L
                th.PendingSignals <- 0L
                th.SignalMask <- 0L
                th.InSignalFrame <- false
            | ThreadState.Exited _ | ThreadState.Killed -> ()
#if !HOST_TEST
            if th.HwState <> kptrNull then
                pageFreeK th.HwState
                th.HwState <- kptrNull
#endif
        let killedThreads = sb.LiveThreadCount
        sb.LiveThreadCount <- 0
#if HOST_TEST
        for i = 0 to sb.Regions.Count - 1 do
            let r = sb.Regions.[i]
            let pages = r.HostPages
            for p = 0 to pages.Length - 1 do
                pages.[p] <- [||]
            match r.Shared with
            | Some sr ->
                if r.DefaultPerm = ReadWrite && sr.RwMapCount > 0 then
                    sr.RwMapCount <- sr.RwMapCount - 1
                r.Shared <- None
                sharedRegionDecRef sr
            | None -> ()
            r.LazyHostPages.Clear()
            r.CommittedPages <- 0
#else
        if sb.Root <> kptrNull then
            // releaseUserPages skips non-present 0x400L (NoAccess) and umLoan (SharedAlias) leaves.
            // Release shared-region refs and free owned NoAccess frames explicitly first.
            for i = 0 to sb.Regions.Count - 1 do
                let r = sb.Regions.[i]
                match r.Shared with
                | Some sr ->
                    if r.DefaultPerm = ReadWrite && sr.RwMapCount > 0 then
                        sr.RwMapCount <- sr.RwMapCount - 1
                    r.Shared <- None
                    sharedRegionDecRef sr
                | None ->
                    for p = 0 to r.Frames.Length - 1 do
                        if r.Perms.[p] = NoAccess && r.Frames.[p] <> kptrNull then
                            pageFreeK r.Frames.[p]
                            r.Frames.[p] <- kptrNull
                r.CommittedPages <- 0
            umFreeUserTable sb.Root 4
            sb.Root <- kptrNull
        if sb.State <> kptrNull then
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

/// Kill a user process, reap all threads, free its backing memory, detach it from its owner,
/// and return its page, process, and thread budgets.
let kill (sb: UserProc) : unit =
    if sb.Alive then
        let owner = sb.Owner
        let killedThreads = reapProcessPages sb
        let idx = findProcessIndex owner sb
        if idx >= 0 then
            owner.Processes.RemoveAt idx
        if owner.Active then
            owner.UsedPages <- owner.UsedPages - sb.PageCount
            owner.UsedProcesses <- owner.UsedProcesses - 1
            owner.UsedThreads <- owner.UsedThreads - killedThreads

/// Bump `d`'s generation, mark inactive, transitively kill every descendant domain
/// and process (reaping threads and freeing physical pages on non-host builds), and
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
            while cur.Processes.Count > 0 do
                let last = cur.Processes.Count - 1
                let sb = cur.Processes.[last]
                cur.Processes.RemoveAt last
                reapProcessPages sb |> ignore
            while cur.SharedRegions.Count > 0 do
                let last = cur.SharedRegions.Count - 1
                let sr = cur.SharedRegions.[last]
                cur.SharedRegions.RemoveAt last
                if sr.HandleLive then
                    sr.HandleLive <- false
                    sharedRegionDecRef sr
            while cur.Children.Count > 0 do
                let last = cur.Children.Count - 1
                let ch = cur.Children.[last]
                cur.Children.RemoveAt last
                ch.Parent <- None
                stack.Add ch
            cur.UsedPages <- 0
            cur.UsedProcesses <- 0
            cur.UsedThreads <- 0
        d.Parent <- None
        match oldParent with
        | Some parent when parent.Active ->
            let idx = findChildIndex parent d
            if idx >= 0 then
                parent.Children.RemoveAt idx
            parent.UsedPages <- parent.UsedPages - d.MemBudgetPages
            parent.UsedProcesses <- parent.UsedProcesses - d.MaxProcesses
            parent.UsedThreads <- parent.UsedThreads - d.MaxThreads
        | _ -> ()

/// Atomically reparent a live user process to `adopt.Target`, transferring page, user process,
/// and live-thread budget accounting away from the old domain.
let reparentProcess (sb: UserProc) (adopt: AdoptCap) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (checkAdoptLive adopt) then Error Revoked
    elif sb.PageCount > adopt.MaxPages then Error BudgetExceeded
    elif 1 > adopt.MaxProcesses then Error ProcessLimitExceeded
    elif sameDomain sb.Owner adopt.Target then
        if adopt.SingleUse then adopt.Used <- true
        Ok ()
    elif sb.PageCount > adopt.Target.MemBudgetPages - adopt.Target.UsedPages then Error BudgetExceeded
    elif 1 > adopt.Target.MaxProcesses - adopt.Target.UsedProcesses then Error ProcessLimitExceeded
    elif sb.LiveThreadCount > adopt.Target.MaxThreads - adopt.Target.UsedThreads then Error BudgetExceeded
    else
        let oldOwner = sb.Owner
        let target = adopt.Target
        let idx = findProcessIndex oldOwner sb
        if idx < 0 then Error NotFound
        else
            oldOwner.Processes.RemoveAt idx
            oldOwner.UsedPages <- oldOwner.UsedPages - sb.PageCount
            oldOwner.UsedProcesses <- oldOwner.UsedProcesses - 1
            oldOwner.UsedThreads <- oldOwner.UsedThreads - sb.LiveThreadCount
            target.UsedPages <- target.UsedPages + sb.PageCount
            target.UsedProcesses <- target.UsedProcesses + 1
            target.UsedThreads <- target.UsedThreads + sb.LiveThreadCount
            sb.Owner <- target
            target.Processes.Add sb
            if adopt.SingleUse then adopt.Used <- true
            Ok ()

/// Atomically reparent a live domain subtree to `adopt.Target`, rejecting cycles
/// where `adopt.Target` is `child` itself or any descendant of `child`.
let reparentDomain (child: Domain) (adopt: AdoptCap) : Result<unit, UserProcessError> =
    if not (domainChainActive child) then Error Revoked
    elif not (checkAdoptLive adopt) then Error Revoked
    elif isInSubtree child adopt.Target then Error CycleDetected
    elif child.MemBudgetPages > adopt.MaxPages then Error BudgetExceeded
    elif child.MaxProcesses > adopt.MaxProcesses then Error ProcessLimitExceeded
    else
        let alreadyChild =
            match child.Parent with
            | Some p -> sameDomain p adopt.Target
            | None -> false
        if alreadyChild then
            if adopt.SingleUse then adopt.Used <- true
            Ok ()
        elif child.MemBudgetPages > adopt.Target.MemBudgetPages - adopt.Target.UsedPages then Error BudgetExceeded
        elif child.MaxProcesses > adopt.Target.MaxProcesses - adopt.Target.UsedProcesses then Error ProcessLimitExceeded
        elif child.MaxThreads > adopt.Target.MaxThreads - adopt.Target.UsedThreads then Error BudgetExceeded
        else
            let target = adopt.Target
            match child.Parent with
            | Some oldParent ->
                let idx = findChildIndex oldParent child
                if idx >= 0 then
                    oldParent.Children.RemoveAt idx
                oldParent.UsedPages <- oldParent.UsedPages - child.MemBudgetPages
                oldParent.UsedProcesses <- oldParent.UsedProcesses - child.MaxProcesses
                oldParent.UsedThreads <- oldParent.UsedThreads - child.MaxThreads
            | None -> ()
            target.UsedPages <- target.UsedPages + child.MemBudgetPages
            target.UsedProcesses <- target.UsedProcesses + child.MaxProcesses
            target.UsedThreads <- target.UsedThreads + child.MaxThreads
            child.Parent <- Some target
            target.Children.Add child
            if adopt.SingleUse then adopt.Used <- true
            Ok ()

/// Atomically promote a direct active child into `current`'s parent slot,
/// inheriting `current`'s parent link and budget ceilings while preserving
/// `promotedChild`'s used accounting. Kills all sibling subtrees and user processes
/// owned directly by `current`, then retires `current`.
let handover (current: Domain) (promotedChild: Domain) : Result<unit, UserProcessError> =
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
            // Kill all direct user processes of `current`.
            while current.Processes.Count > 0 do
                let last = current.Processes.Count - 1
                let sb = current.Processes.[last]
                current.Processes.RemoveAt last
                reapProcessPages sb |> ignore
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
            promotedChild.MaxProcesses <- current.MaxProcesses
            promotedChild.MaxThreads <- current.MaxThreads
            // Retire `current` and invalidate any AdoptCaps it previously minted.
            current.Generation <- current.Generation + 1L
            current.Active <- false
            current.Parent <- None
            current.UsedPages <- 0
            current.UsedProcesses <- 0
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
    | PrivateRwNx | LazyRwNx -> ReadWrite
    | SharedAlias -> ReadOnly

let private pteFlagsForPerm (perm: PagePerm) : int64 =
    match perm with
    | NoAccess -> noAccessPteFlags
    | ReadOnly -> roNxPteFlags
    | ReadWrite -> rwNxPteFlags
    | ExecRead -> rxPteFlags

/// Return the effective guest PTE flags for a `PagePerm` (strictly no RWX).
let sharedPteFlags (perm: PagePerm) : int64 = pteFlagsForPerm perm

let private regionPteFlags (kind: SegmentKind) : int64 =
    match kind with
    | CodeRx -> rxPteFlags
    | DualCodeWx -> rxPteFlags
    | PrivateRwNx | LazyRwNx -> rwNxPteFlags
    | SharedAlias -> roNxPteFlags

/// Return the effective guest PTE flags for a region kind (5L for RX/DualCodeWx, umNx ||| 7L for PrivateRwNx/LazyRwNx).
let pteFlagsForKind (kind: SegmentKind) : int64 = regionPteFlags kind

// ---- LazyRwNx sparse permission & demand-paging helpers --------------------

let private regionPermAt (r: Region) (pg: int) : PagePerm =
    if r.Kind <> LazyRwNx then r.Perms.[pg]
    else
        let sp = r.SparsePerms
        let mutable lo = 0
        let mutable hi = sp.Count - 1
        let mutable found = r.DefaultPerm
        while lo <= hi do
            let mid = (lo + hi) >>> 1
            let struct (s, c, p) = sp.[mid]
            if pg < s then hi <- mid - 1
            elif pg >= s + c then lo <- mid + 1
            else
                found <- p
                lo <- hi + 1
        found

let private setLazyPermRange (r: Region) (startPg: int) (count: int) (perm: PagePerm) : unit =
    if count > 0 then
        let endPg = startPg + count
        let sp = r.SparsePerms
        let updated = ResizeArray<struct (int * int * PagePerm)>(sp.Count + 2)
        let mutable inserted = false
        let push (s: int) (c: int) (p: PagePerm) =
            if c > 0 && p <> r.DefaultPerm then
                if updated.Count > 0 then
                    let lastIdx = updated.Count - 1
                    let struct (ls, lc, lp) = updated.[lastIdx]
                    if lp = p && ls + lc = s then
                        updated.[lastIdx] <- struct (ls, lc + c, lp)
                    else
                        updated.Add (struct (s, c, p))
                else
                    updated.Add (struct (s, c, p))
        for i = 0 to sp.Count - 1 do
            let struct (s, c, p) = sp.[i]
            let e = s + c
            if e <= startPg then
                push s c p
            elif s >= endPg then
                if not inserted then
                    push startPg count perm
                    inserted <- true
                push s c p
            else
                if s < startPg then
                    push s (startPg - s) p
                if not inserted then
                    push startPg count perm
                    inserted <- true
                if e > endPg then
                    push endPg (e - endPg) p
        if not inserted then
            push startPg count perm
        sp.Clear()
        for i = 0 to updated.Count - 1 do
            sp.Add updated.[i]

let private copySparseSubrange (src: Region) (offsetPg: int) (countPg: int) : ResizeArray<struct (int * int * PagePerm)> =
    let out = ResizeArray<struct (int * int * PagePerm)>()
    let endPg = offsetPg + countPg
    for i = 0 to src.SparsePerms.Count - 1 do
        let struct (s, c, p) = src.SparsePerms.[i]
        let ovS = max s offsetPg
        let ovE = min (s + c) endPg
        if ovS < ovE then
            out.Add (struct (ovS - offsetPg, ovE - ovS, p))
    out

let private lazyRegionNew (userVa: int64) (pages: int) (defaultPerm: PagePerm) : Region =
    {
        UserVa = userVa
        Pages = pages
        Kind = LazyRwNx
        IsImplicitStack = false
        Perms = [||]
        DefaultPerm = defaultPerm
        SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
        CommittedPages = 0
        Shared = None
        SharedOffsetPages = 0
#if HOST_TEST
        HostPages = [||]
        LazyHostPages = ResizeArray<struct (int * byte[])>()
#else
        Frames = [||]
#endif
    }

#if HOST_TEST
let private findLazyHostPage (r: Region) (pg: int) : int =
    let arr = r.LazyHostPages
    let mutable found = -1
    let mutable i = 0
    while i < arr.Count && found < 0 do
        let struct (p, _) = arr.[i]
        if p = pg then found <- i
        i <- i + 1
    found

let private commitLazyPage (sb: UserProc) (r: Region) (pg: int) : Result<unit, UserProcessError> =
    let perm = regionPermAt r pg
    if perm = NoAccess || perm = ExecRead then Error Denied
    elif findLazyHostPage r pg >= 0 then Ok ()
    elif sb.Owner.UsedPages >= sb.Owner.MemBudgetPages then Error BudgetExceeded
    else
        r.LazyHostPages.Add (struct (pg, Array.zeroCreate<byte> pageSize))
        r.CommittedPages <- r.CommittedPages + 1
        sb.PageCount <- sb.PageCount + 1
        sb.Owner.UsedPages <- sb.Owner.UsedPages + 1
        Ok ()

let private uncommitLazyRange (sb: UserProc) (r: Region) (startPg: int) (count: int) : unit =
    let endPg = startPg + count
    let arr = r.LazyHostPages
    let mutable freed = 0
    let mutable i = arr.Count - 1
    while i >= 0 do
        let struct (pg, _) = arr.[i]
        if pg >= startPg && pg < endPg then
            arr.RemoveAt i
            freed <- freed + 1
        i <- i - 1
    if freed > 0 then
        r.CommittedPages <- r.CommittedPages - freed
        sb.PageCount <- sb.PageCount - freed
        if sb.Owner.Active then
            sb.Owner.UsedPages <- sb.Owner.UsedPages - freed
#else
let private lazyLeafKva (sb: UserProc) (r: Region) (pg: int) : KPtr =
    if sb.Root = kptrNull then kptrNull
    else
        let va = (r.UserVa + int64 pg * pageSize64) * 1L<userva>
        let slot = umLeafSlot sb.Root va
        if slot = kptrNull then kptrNull
        else
            let pte = kRd64 slot 0<bytes>
            if pte &&& 1L = 0L then kptrNull
            else kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))

let private commitLazyPage (sb: UserProc) (r: Region) (pg: int) : Result<unit, UserProcessError> =
    let perm = regionPermAt r pg
    if perm = NoAccess || perm = ExecRead then Error Denied
    elif sb.Root = kptrNull then Error BackendError
    else
        let va = (r.UserVa + int64 pg * pageSize64) * 1L<userva>
        let slot = umLeafSlot sb.Root va
        if slot <> kptrNull && (kRd64 slot 0<bytes> &&& 1L) <> 0L then Ok ()
        elif sb.Owner.UsedPages >= sb.Owner.MemBudgetPages then Error BudgetExceeded
        else
            let page = umTryNewPage ()
            if page = kptrNull then Error BackendError
            elif not (umTryMapUserPage sb.Root va (paddrOfKva page) (pteFlagsForPerm perm)) then
                pageFreeK page
                Error BackendError
            else
                r.CommittedPages <- r.CommittedPages + 1
                sb.PageCount <- sb.PageCount + 1
                sb.Owner.UsedPages <- sb.Owner.UsedPages + 1
                Ok ()

let private walkLazyLeaves (root: KPtr) (startVa: int64) (endVa: int64) (mode: int) (newFlags: int64) : int =
    // mode: 0 = count only, 1 = uncommit & free, 2 = update flags on present leaves
    let mutable count = 0
    if root <> kptrNull && startVa < endVa then
        let mutable curVa = startVa
        while curVa < endVa do
            let pml4i = int ((curVa >>> 39) &&& 0x1FFL)
            let pml4e = kRd64 root ((pml4i * 8) * 1<bytes>)
            if pml4e &&& 1L = 0L || pml4e &&& 4L = 0L then
                let nextPml4 = ((curVa >>> 39) + 1L) <<< 39
                curVa <- if nextPml4 < endVa then nextPml4 else endVa
            else
                let pdpt = kvaOfPaddr (paddrOf (pml4e &&& umPageAddressMask))
                let pdpti = int ((curVa >>> 30) &&& 0x1FFL)
                let pdpte = kRd64 pdpt ((pdpti * 8) * 1<bytes>)
                if pdpte &&& 1L = 0L || pdpte &&& 0x80L <> 0L || pdpte &&& 4L = 0L then
                    let nextPdpt = ((curVa >>> 30) + 1L) <<< 30
                    curVa <- if nextPdpt < endVa then nextPdpt else endVa
                else
                    let pd = kvaOfPaddr (paddrOf (pdpte &&& umPageAddressMask))
                    let pdi = int ((curVa >>> 21) &&& 0x1FFL)
                    let pde = kRd64 pd ((pdi * 8) * 1<bytes>)
                    if pde &&& 1L = 0L || pde &&& 0x80L <> 0L || pde &&& 4L = 0L then
                        let nextPd = ((curVa >>> 21) + 1L) <<< 21
                        curVa <- if nextPd < endVa then nextPd else endVa
                    else
                        let pt = kvaOfPaddr (paddrOf (pde &&& umPageAddressMask))
                        let pti = int ((curVa >>> 12) &&& 0x1FFL)
                        let ptEndVa = min endVa (((curVa >>> 21) + 1L) <<< 21)
                        let ptiEnd = pti + int ((ptEndVa - curVa) / pageSize64)
                        let mutable k = pti
                        while k < ptiEnd do
                            let off = (k * 8) * 1<bytes>
                            let pte = kRd64 pt off
                            if pte &&& 1L <> 0L && pte &&& umLoan = 0L then
                                if mode = 1 then
                                    let frame = kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))
                                    kWr64 pt off 0L
                                    pageFreeK frame
                                elif mode = 2 then
                                    let phys = pte &&& umPageAddressMask
                                    kWr64 pt off (phys ||| newFlags)
                                count <- count + 1
                            k <- k + 1
                        curVa <- ptEndVa
    count

let private uncommitLazyRange (sb: UserProc) (r: Region) (startPg: int) (count: int) : unit =
    if sb.Root <> kptrNull && r.CommittedPages > 0 && count > 0 then
        let startVa = r.UserVa + int64 startPg * pageSize64
        let endVa = startVa + int64 count * pageSize64
        let freed = walkLazyLeaves sb.Root startVa endVa 1 0L
        if freed > 0 then
            r.CommittedPages <- r.CommittedPages - freed
            sb.PageCount <- sb.PageCount - freed
            if sb.Owner.Active then
                sb.Owner.UsedPages <- sb.Owner.UsedPages - freed
#endif

let private isAllowedForProcess (sb: UserProc) (userVa: int64) (pages: int) : bool =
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
    : Result<struct (bool * int), UserProcessError> =
    if (stackVa &&& pageMask) <> 0L || not (isAllowedAtRoot stackVa 1) then
        Error InvalidAddress
    elif entryVa < minCanonicalUserVa || entryVa >= canonicalUserEnd ||
         not (isAllowedAtRoot (entryVa &&& ~~~pageMask) 1) then
        Error InvalidAddress
    else
        let mutable okErr : UserProcessError option = None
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
                // Check InitialBytes length fits inside segment (LazyRwNx must have None; SharedAlias disallowed in spawn).
                let byteCap = int64 seg.Pages * pageSize64
                match seg.Kind, seg.InitialBytes with
                | SharedAlias, _ -> okErr <- Some InvalidSegment
                | LazyRwNx, Some _ -> okErr <- Some InvalidSegment
                | _, Some init when int64 init.Length > byteCap -> okErr <- Some InvalidSegment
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
                    | CodeRx | DualCodeWx | LazyRwNx | SharedAlias -> okErr <- Some InvalidSegment
                // Check whether entryVa falls inside an executable segment.
                if okErr = None then
                    let segEnd = seg.UserVa + int64 seg.Pages * pageSize64
                    if entryVa >= seg.UserVa && entryVa < segEnd then
                        match seg.Kind with
                        | CodeRx | DualCodeWx -> hasEntry <- true
                        | PrivateRwNx | LazyRwNx | SharedAlias -> okErr <- Some InvalidAddress
                if okErr = None && seg.Kind <> LazyRwNx then
                    segPages <- segPages + seg.Pages
            i <- i + 1
        match okErr with
        | Some e -> Error e
        | None when not hasEntry -> Error InvalidAddress
        | None ->
            let totalPages = if stackCovered then segPages else segPages + 1
            Ok (struct (stackCovered, totalPages))

/// Spawn an isolated ring-3 user process charged against `d`.
let spawn
    (d: Domain)
    (segments: SegmentSpec[])
    (entryVa: int64)
    (stackVa: int64)
    : Result<UserProc, UserProcessError> =
    if not (domainChainActive d) then Error Revoked
    elif not d.Rights.CanSpawn then Error Denied
    else
        match validateSpawnSpec segments entryVa stackVa with
        | Error e -> Error e
        | Ok (struct (stackCovered, totalPages)) ->
            if totalPages > d.MemBudgetPages - d.UsedPages then Error BudgetExceeded
            elif 1 > d.MaxProcesses - d.UsedProcesses then Error ProcessLimitExceeded
            else
#if HOST_TEST
                let regions = ResizeArray<Region>()
                for i = 0 to segments.Length - 1 do
                    let spec = segments.[i]
                    if spec.Kind = LazyRwNx then
                        regions.Add (lazyRegionNew spec.UserVa spec.Pages ReadWrite)
                    else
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
                            DefaultPerm = defaultPermForKind spec.Kind
                            SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                            CommittedPages = 0
                            Shared = None
                            SharedOffsetPages = 0
                            HostPages = hostPages
                            LazyHostPages = ResizeArray<struct (int * byte[])>()
                        }
                if not stackCovered then
                    regions.Add {
                        UserVa = stackVa
                        Pages = 1
                        Kind = PrivateRwNx
                        IsImplicitStack = true
                        Perms = [| ReadWrite |]
                        DefaultPerm = ReadWrite
                        SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                        CommittedPages = 0
                        Shared = None
                        SharedOffsetPages = 0
                        HostPages = [| Array.zeroCreate<byte> pageSize |]
                        LazyHostPages = ResizeArray<struct (int * byte[])>()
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
                    Threads = ResizeArray<UserThread>()
                    NextThreadId = 1
                    LiveThreadCount = 0
                    FaultUpcallVa = None
                    InFaultUpcall = false
                    SigHandlers = Array.create sigTableSize emptySigAction
                }
                d.UsedPages <- d.UsedPages + totalPages
                d.UsedProcesses <- d.UsedProcesses + 1
                d.Processes.Add sb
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
                            if spec.Kind = LazyRwNx then
                                regions.Add (lazyRegionNew spec.UserVa spec.Pages ReadWrite)
                            else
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
                                        DefaultPerm = defaultPermForKind spec.Kind
                                        SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                                        CommittedPages = 0
                                        Shared = None
                                        SharedOffsetPages = 0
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
                                    DefaultPerm = ReadWrite
                                    SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                                    CommittedPages = 0
                                    Shared = None
                                    SharedOffsetPages = 0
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
                                Threads = ResizeArray<UserThread>()
                                NextThreadId = 1
                                LiveThreadCount = 0
                                FaultUpcallVa = None
                                InFaultUpcall = false
                                SigHandlers = Array.create sigTableSize emptySigAction
                                Root = root
                                State = state
                                Gate = d.Gate
                                SyncedSupervisorEpoch = pageKernelMapEpoch
                            }
                            d.UsedPages <- d.UsedPages + totalPages
                            d.UsedProcesses <- d.UsedProcesses + 1
                            d.Processes.Add sb
                            Ok sb
#endif

// ---- Region & guest memory access ------------------------------------------

let private findRegionForVa (sb: UserProc) (userVa: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while i < sb.Regions.Count && found < 0 do
        let r = sb.Regions.[i]
        let rEnd = r.UserVa + int64 r.Pages * pageSize64
        if userVa >= r.UserVa && userVa < rEnd then found <- i
        i <- i + 1
    found

let private isExecutableVa (sb: UserProc) (userVa: int64) : bool =
    let rIdx = findRegionForVa sb userVa
    if rIdx < 0 then false
    else
        let r = sb.Regions.[rIdx]
        let pg = int ((userVa - r.UserVa) / pageSize64)
        regionPermAt r pg = ExecRead

let private isWritableVa (sb: UserProc) (userVa: int64) : bool =
    let rIdx = findRegionForVa sb userVa
    if rIdx < 0 then false
    else
        let r = sb.Regions.[rIdx]
        let pg = int ((userVa - r.UserVa) / pageSize64)
        (r.Kind = PrivateRwNx || r.Kind = LazyRwNx || r.Kind = SharedAlias) && regionPermAt r pg = ReadWrite

/// Query the current per-page permission at `userVa` without allocating or committing pages.
let queryPagePerm (sb: UserProc) (userVa: int64) : PagePerm option =
    if not sb.Alive then None
    else
        let rIdx = findRegionForVa sb userVa
        if rIdx < 0 then None
        else
            let r = sb.Regions.[rIdx]
            let pg = int ((userVa - r.UserVa) / pageSize64)
            Some (regionPermAt r pg)

let private validateGuestRange (sb: UserProc) (userVa: int64) (len: int) (requireWritable: bool) : Result<unit, UserProcessError> =
    if len = 0 then
        if userVa = defaultStackVa + pageSize64 then Ok ()
        elif userVa < minCanonicalUserVa || userVa >= canonicalUserEnd then Error InvalidAddress
        elif not (isAllowedForProcess sb (userVa &&& ~~~pageMask) 1) then Error InvalidAddress
        else Ok ()
    else
        if userVa < minCanonicalUserVa || userVa >= canonicalUserEnd || int64 len > canonicalUserEnd - userVa then
            Error InvalidAddress
        else
            let firstPage = userVa &&& ~~~pageMask
            let lastPage = (userVa + int64 len - 1L) &&& ~~~pageMask
            let pageSpan = int ((lastPage - firstPage) / pageSize64) + 1
            if not (isAllowedForProcess sb firstPage pageSpan) then
                Error InvalidAddress
            else
                let mutable remaining = len
                let mutable curVa = userVa
                let mutable err : UserProcessError option = None
                while remaining > 0 && err = None do
                    let rIdx = findRegionForVa sb curVa
                    if rIdx < 0 then
                        err <- Some InvalidAddress
                    else
                        let r = sb.Regions.[rIdx]
                        let rel64 = curVa - r.UserVa
                        let pg = int (rel64 / pageSize64)
                        let within = int (rel64 &&& pageMask)
                        let perm = regionPermAt r pg
                        if requireWritable then
                            if (r.Kind <> PrivateRwNx && r.Kind <> LazyRwNx && r.Kind <> SharedAlias) || perm <> ReadWrite then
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
let writeDualCode (sb: UserProc) (regionId: int) (offset: int) (bytes: byte[]) : Result<unit, UserProcessError> =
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
/// Strictly rejects granting `ExecRead` on `LazyRwNx` regions.
/// Strictly prohibits `RWX` (no writable+executable `PagePerm` exists).
/// For `LazyRwNx` ranges, operates per region slice (sparse-safe on multi-GiB reservations),
/// and setting `NoAccess` uncommits present frames and refunds `sb.Owner.UsedPages`.
let protectPages (sb: UserProc) (userVa: int64) (pageCount: int) (perm: PagePerm) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    else
        if pageCount <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa pageCount) then
            Error InvalidAddress
        else
            let endVa = userVa + int64 pageCount * pageSize64
            // Pass 1: validate every region slice atomically before mutating any state or PTE.
            let mutable err : UserProcessError option = None
            let mutable curVa = userVa
            while curVa < endVa && err = None do
                let rIdx = findRegionForVa sb curVa
                if rIdx < 0 then
                    err <- Some InvalidAddress
                else
                    let r = sb.Regions.[rIdx]
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    let sliceEnd = min endVa rEnd
                    if perm = ReadWrite && (r.Kind = CodeRx || r.Kind = DualCodeWx) then
                        err <- Some Denied
                    elif r.Kind = LazyRwNx && perm = ExecRead then
                        err <- Some Denied
                    elif r.Kind = SharedAlias &&
                         ((r.DefaultPerm = ExecRead && perm = ReadWrite) ||
                          (r.DefaultPerm = ReadWrite && perm = ExecRead) ||
                          (r.DefaultPerm = ReadOnly && (perm = ReadWrite || perm = ExecRead))) then
                        err <- Some Denied
#if !HOST_TEST
                    elif r.Kind <> LazyRwNx then
                        let mutable va = curVa
                        while va < sliceEnd && err = None do
                            if sb.Root = kptrNull || umLeafSlot sb.Root (va * 1L<userva>) = kptrNull then
                                err <- Some BackendError
                            va <- va + pageSize64
#endif
                    curVa <- sliceEnd
            match err with
            | Some e -> Error e
            | None ->
                let flags = pteFlagsForPerm perm
                let mutable applyVa = userVa
                while applyVa < endVa do
                    let r = sb.Regions.[findRegionForVa sb applyVa]
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    let sliceEnd = min endVa rEnd
                    let startPg = int ((applyVa - r.UserVa) / pageSize64)
                    let slicePages = int ((sliceEnd - applyVa) / pageSize64)
                    if r.Kind = LazyRwNx then
                        setLazyPermRange r startPg slicePages perm
                        if perm = NoAccess then
                            uncommitLazyRange sb r startPg slicePages
                        else
#if !HOST_TEST
                            walkLazyLeaves sb.Root applyVa sliceEnd 2 flags |> ignore
#else
                            ignore flags
#endif
                    else
                        for p = 0 to slicePages - 1 do
                            let pg = startPg + p
                            r.Perms.[pg] <- perm
#if !HOST_TEST
                            let va = applyVa + int64 p * pageSize64
                            let slot = umLeafSlot sb.Root (va * 1L<userva>)
                            let phys = int64 (paddrOfKva r.Frames.[pg]) &&& umPageAddressMask
                            let loanBit = if r.Kind = SharedAlias then umLoan else 0L
                            kWr64 slot 0<bytes> (phys ||| flags ||| loanBit)
#else
                            ignore flags
#endif
                    applyVa <- sliceEnd
                Ok ()

/// Reserve a new non-overlapping `LazyRwNx` virtual region with zero eager physical
/// frames or page tables. Strictly rejects `ExecRead` (data reservations are NX).
let allocVirtualRegion (sb: UserProc) (userVa: int64) (pages: int) (defaultPerm: PagePerm) : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L then Error InvalidSegment
    elif defaultPerm = ExecRead then Error Denied
    elif not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
    else
        let mutable overlaps = false
        let mutable i = 0
        while i < sb.Regions.Count && not overlaps do
            let r = sb.Regions.[i]
            if rangesOverlap userVa pages r.UserVa r.Pages then overlaps <- true
            i <- i + 1
        if overlaps then Error InvalidSegment
        else
            sb.Regions.Add (lazyRegionNew userVa pages defaultPerm)
            Ok (sb.Regions.Count - 1)

/// Uncommit and release a page-aligned range covered strictly by `LazyRwNx` region(s).
/// Supports full removal, edge trimming, and splitting so the VA range can be reused.
let freeVirtualRegion (sb: UserProc) (userVa: int64) (pages: int) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
    else
        let endVa = userVa + int64 pages * pageSize64
        // Pass 1: confirm full coverage by LazyRwNx regions only.
        let mutable curVa = userVa
        let mutable ok = true
        let mutable err = InvalidAddress
        while curVa < endVa && ok do
            let rIdx = findRegionForVa sb curVa
            if rIdx < 0 then
                ok <- false
                err <- InvalidAddress
            else
                let r = sb.Regions.[rIdx]
                if r.Kind <> LazyRwNx then
                    ok <- false
                    err <- Denied
                else
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    curVa <- min endVa rEnd
        if not ok then Error err
        else
            let mutable i = sb.Regions.Count - 1
            while i >= 0 do
                let r = sb.Regions.[i]
                if r.Kind = LazyRwNx then
                    let rEnd = r.UserVa + int64 r.Pages * pageSize64
                    let ovStart = max userVa r.UserVa
                    let ovEnd = min endVa rEnd
                    if ovStart < ovEnd then
                        let ovStartPg = int ((ovStart - r.UserVa) / pageSize64)
                        let ovCountPg = int ((ovEnd - ovStart) / pageSize64)
                        uncommitLazyRange sb r ovStartPg ovCountPg
                        let hasLeft = ovStart > r.UserVa
                        let hasRight = ovEnd < rEnd
                        if not hasLeft && not hasRight then
                            sb.Regions.RemoveAt i
                        else
                            let leftPages = int ((ovStart - r.UserVa) / pageSize64)
                            let rightStartPg = int ((ovEnd - r.UserVa) / pageSize64)
                            let rightPages = r.Pages - rightStartPg
                            let makeSub (subVa: int64) (subOffPg: int) (subCountPg: int) : Region =
                                let sp = copySparseSubrange r subOffPg subCountPg
#if HOST_TEST
                                let hp = ResizeArray<struct (int * byte[])>()
                                for k = 0 to r.LazyHostPages.Count - 1 do
                                    let struct (pg, bytes) = r.LazyHostPages.[k]
                                    if pg >= subOffPg && pg < subOffPg + subCountPg then
                                        hp.Add (struct (pg - subOffPg, bytes))
                                {
                                    UserVa = subVa
                                    Pages = subCountPg
                                    Kind = LazyRwNx
                                    IsImplicitStack = false
                                    Perms = [||]
                                    DefaultPerm = r.DefaultPerm
                                    SparsePerms = sp
                                    CommittedPages = hp.Count
                                    Shared = None
                                    SharedOffsetPages = 0
                                    HostPages = [||]
                                    LazyHostPages = hp
                                }
#else
                                let subEndVa = subVa + int64 subCountPg * pageSize64
                                let cnt = if r.CommittedPages = 0 then 0 else walkLazyLeaves sb.Root subVa subEndVa 0 0L
                                {
                                    UserVa = subVa
                                    Pages = subCountPg
                                    Kind = LazyRwNx
                                    IsImplicitStack = false
                                    Perms = [||]
                                    DefaultPerm = r.DefaultPerm
                                    SparsePerms = sp
                                    CommittedPages = cnt
                                    Shared = None
                                    SharedOffsetPages = 0
                                    Frames = [||]
                                }
#endif
                            if hasLeft && hasRight then
                                let leftR = makeSub r.UserVa 0 leftPages
                                let rightR = makeSub ovEnd rightStartPg rightPages
                                sb.Regions.[i] <- leftR
                                sb.Regions.Insert (i + 1, rightR)
                            elif hasLeft then
                                sb.Regions.[i] <- makeSub r.UserVa 0 leftPages
                            else
                                sb.Regions.[i] <- makeSub ovEnd rightStartPg rightPages
                i <- i - 1
            Ok ()

/// Demand zero-fill a non-present user `#PF` on a `LazyRwNx` page whose policy permits
/// the attempted read/write. Strictly rejects present-page faults, supervisor faults,
/// reserved-bit faults, instruction fetches (NX), `NoAccess`, writes to `ReadOnly`,
/// non-lazy regions, and budget exhaustion (returning `false` to propagate `#PF`).
let tryHandleDemandPageFault (sb: UserProc) (faultVa: int64) (errCode: int64) : bool =
    if not sb.Alive || not (domainChainActive sb.Owner) then false
    // Require P=0 (not present), U=1 (user), RSVD=0, I/D=0 (not instruction fetch).
    elif (errCode &&& 0x1DL) <> 0x04L then false
    else
        let pageVa = faultVa &&& ~~~pageMask
        if not (isAllowedForProcess sb pageVa 1) then false
        else
            let rIdx = findRegionForVa sb pageVa
            if rIdx < 0 then false
            else
                let r = sb.Regions.[rIdx]
                if r.Kind <> LazyRwNx then false
                else
                    let pg = int ((pageVa - r.UserVa) / pageSize64)
                    let perm = regionPermAt r pg
                    let isWrite = (errCode &&& 2L) <> 0L
                    let allowed =
                        if isWrite then perm = ReadWrite
                        else perm = ReadOnly || perm = ReadWrite
                    if not allowed then false
                    else
                        match commitLazyPage sb r pg with
                        | Ok () -> true
                        | Error _ -> false

/// Allocate a new non-overlapping `DualCodeWx` region in a live user process, charging
/// `sb.Owner.MemBudgetPages`. Returns the regionId for `writeDualCode` and `sealRegionRx`.
let allocDualRegion (sb: UserProc) (userVa: int64) (pages: int) : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif pages <= 0 || (userVa &&& pageMask) <> 0L then Error InvalidSegment
    else
        if not (isAllowedForProcess sb userVa pages) then Error InvalidAddress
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
                    DefaultPerm = ExecRead
                    SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                    CommittedPages = 0
                    Shared = None
                    SharedOffsetPages = 0
                    HostPages = hostPages
                    LazyHostPages = ResizeArray<struct (int * byte[])>()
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
                            DefaultPerm = ExecRead
                            SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                            CommittedPages = 0
                            Shared = None
                            SharedOffsetPages = 0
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
let sealRegionRx (sb: UserProc) (regionId: int) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif regionId < 0 || regionId >= sb.Regions.Count then Error NotFound
    else
        let r = sb.Regions.[regionId]
        if r.IsImplicitStack || r.Kind = LazyRwNx || r.Kind = SharedAlias then Error Denied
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

// ---- Refcounted shared-frame dual-VA mappings (strict W^X) ----------------

let private sameShared (a: SharedRegion) (b: SharedRegion) : bool =
    let saved = a.HandleLive
    a.HandleLive <- not saved
    let same = b.HandleLive = a.HandleLive
    a.HandleLive <- saved
    same

let private findSharedIndex (owner: Domain) (sr: SharedRegion) : int =
    let mutable idx = -1
    let mutable i = 0
    while i < owner.SharedRegions.Count && idx < 0 do
        if sameShared owner.SharedRegions.[i] sr then idx <- i
        i <- i + 1
    idx

/// Allocate a refcounted shared-frame backing object charged against `d.MemBudgetPages`.
/// Frames stay alive until the handle is released AND every mapped alias is unmapped or reaped.
let createSharedRegion (d: Domain) (pages: int) : Result<SharedRegion, UserProcessError> =
    if not (domainChainActive d) then Error Revoked
    elif pages <= 0 then Error InvalidSegment
    elif pages > d.MemBudgetPages - d.UsedPages then Error BudgetExceeded
    else
#if HOST_TEST
        let hostPages = Array.init pages (fun _ -> Array.zeroCreate<byte> pageSize)
        let sr = {
            Owner = d
            Pages = pages
            RefCount = 1
            RwMapCount = 0
            HandleLive = true
            Freed = false
            FreeCount = 0
            HostPages = hostPages
        }
        d.UsedPages <- d.UsedPages + pages
        d.SharedRegions.Add sr
        Ok sr
#else
        let frames = Array.create pages kptrNull
        let mutable ok = true
        let mutable p = 0
        while ok && p < pages do
            let page = umTryNewPage ()
            if page = kptrNull then
                ok <- false
            else
                frames.[p] <- page
                p <- p + 1
        if not ok then
            for q = 0 to p - 1 do
                pageFreeK frames.[q]
            Error BackendError
        else
            let sr = {
                Owner = d
                Pages = pages
                RefCount = 1
                RwMapCount = 0
                HandleLive = true
                Freed = false
                FreeCount = 0
                Frames = frames
            }
            d.UsedPages <- d.UsedPages + pages
            d.SharedRegions.Add sr
            Ok sr
#endif

/// Release the creator handle reference on `sr`. Idempotent.
/// Existing mappings remain valid until unmapped or reaped; frames are freed and
/// domain budget returned only when the final reference drops.
let releaseSharedRegion (sr: SharedRegion) : unit =
    if sr.HandleLive then
        sr.HandleLive <- false
        if sr.Owner.Active then
            let idx = findSharedIndex sr.Owner sr
            if idx >= 0 then
                sr.Owner.SharedRegions.RemoveAt idx
        sharedRegionDecRef sr

let private hasRegionOverlap (sb: UserProc) (userVa: int64) (pages: int) : bool =
    let mutable overlaps = false
    let mutable i = 0
    while i < sb.Regions.Count && not overlaps do
        let r = sb.Regions.[i]
        if rangesOverlap userVa pages r.UserVa r.Pages then overlaps <- true
        i <- i + 1
    overlaps

/// Map a subrange `[offsetPages, offsetPages + mapPages)` of `sr` into `sb` at `userVa`
/// with a single strict-W^X `PagePerm` (`ExecRead`, `ReadWrite`, `ReadOnly`, or `NoAccess`).
/// On kernel builds, leaf PTEs carry `umLoan` so `umFreeUserTable` never double-frees shared frames.
let mapSharedRegion
    (sb: UserProc)
    (sr: SharedRegion)
    (userVa: int64)
    (offsetPages: int)
    (mapPages: int)
    (perm: PagePerm)
    : Result<int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not sr.HandleLive || sr.Freed || not (domainChainActive sr.Owner) then Error Revoked
    elif mapPages <= 0 || offsetPages < 0 || offsetPages > sr.Pages - mapPages then Error InvalidSegment
    elif (userVa &&& pageMask) <> 0L then Error InvalidSegment
    elif not (isAllowedForProcess sb userVa mapPages) then Error InvalidAddress
    elif hasRegionOverlap sb userVa mapPages then Error InvalidSegment
    else
#if HOST_TEST
        let aliasPages = Array.init mapPages (fun p -> sr.HostPages.[offsetPages + p])
        let region = {
            UserVa = userVa
            Pages = mapPages
            Kind = SharedAlias
            IsImplicitStack = false
            Perms = Array.create mapPages perm
            DefaultPerm = perm
            SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
            CommittedPages = 0
            Shared = Some sr
            SharedOffsetPages = offsetPages
            HostPages = aliasPages
            LazyHostPages = ResizeArray<struct (int * byte[])>()
        }
        sr.RefCount <- sr.RefCount + 1
        if perm = ReadWrite then
            sr.RwMapCount <- sr.RwMapCount + 1
        sb.Regions.Add region
        Ok (sb.Regions.Count - 1)
#else
        if sb.Root = kptrNull then Error BackendError
        else
            let flags = pteFlagsForPerm perm ||| umLoan
            let aliasFrames = Array.create mapPages kptrNull
            let mutable ok = true
            let mutable p = 0
            while ok && p < mapPages do
                let frame = sr.Frames.[offsetPages + p]
                let va = (userVa + int64 p * pageSize64) * 1L<userva>
                if frame = kptrNull || not (umTryMapUserPage sb.Root va (paddrOfKva frame) flags) then
                    ok <- false
                else
                    aliasFrames.[p] <- frame
                    p <- p + 1
            if not ok then
                for q = 0 to p - 1 do
                    let va = (userVa + int64 q * pageSize64) * 1L<userva>
                    let slot = umLeafSlot sb.Root va
                    if slot <> kptrNull then
                        kWr64 slot 0<bytes> 0L
                Error BackendError
            else
                let region = {
                    UserVa = userVa
                    Pages = mapPages
                    Kind = SharedAlias
                    IsImplicitStack = false
                    Perms = Array.create mapPages perm
                    DefaultPerm = perm
                    SparsePerms = ResizeArray<struct (int * int * PagePerm)>()
                    CommittedPages = 0
                    Shared = Some sr
                    SharedOffsetPages = offsetPages
                    Frames = aliasFrames
                }
                sr.RefCount <- sr.RefCount + 1
                if perm = ReadWrite then
                    sr.RwMapCount <- sr.RwMapCount + 1
                sb.Regions.Add region
                Ok (sb.Regions.Count - 1)
#endif

/// Unmap a `SharedAlias` region whose base matches `userVa`, clearing its leaf PTEs
/// and decrementing the backing `SharedRegion` refcount.
let unmapSharedRegion (sb: UserProc) (userVa: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif (userVa &&& pageMask) <> 0L || not (isAllowedForProcess sb userVa 1) then Error InvalidAddress
    else
        let mutable idx = -1
        let mutable i = 0
        while i < sb.Regions.Count && idx < 0 do
            let r = sb.Regions.[i]
            if r.UserVa = userVa && r.Kind = SharedAlias then
                idx <- i
            i <- i + 1
        if idx < 0 then Error NotFound
        else
            let r = sb.Regions.[idx]
            sb.Regions.RemoveAt idx
#if HOST_TEST
            for p = 0 to r.HostPages.Length - 1 do
                r.HostPages.[p] <- [||]
#else
            if sb.Root <> kptrNull then
                for p = 0 to r.Pages - 1 do
                    let va = (r.UserVa + int64 p * pageSize64) * 1L<userva>
                    let slot = umLeafSlot sb.Root va
                    if slot <> kptrNull then
                        kWr64 slot 0<bytes> 0L
            for p = 0 to r.Frames.Length - 1 do
                r.Frames.[p] <- kptrNull
#endif
            match r.Shared with
            | Some sr ->
                if r.DefaultPerm = ReadWrite && sr.RwMapCount > 0 then
                    sr.RwMapCount <- sr.RwMapCount - 1
                r.Shared <- None
                sharedRegionDecRef sr
            | None -> ()
            Ok ()

/// Atomically map two separate non-overlapping canonical VAs backed by the exact same
/// physical frames of `sr`: `rxVa` as `ExecRead` (`rxPteFlags`, no write) and `rwVa` as
/// `ReadWrite` (`rwNxPteFlags`, no exec). Never maps `RWX`.
let mapDualSharedPair
    (sb: UserProc)
    (sr: SharedRegion)
    (rxVa: int64)
    (rwVa: int64)
    (offsetPages: int)
    (mapPages: int)
    : Result<int * int, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not sr.HandleLive || sr.Freed || not (domainChainActive sr.Owner) then Error Revoked
    elif mapPages <= 0 || offsetPages < 0 || offsetPages > sr.Pages - mapPages then Error InvalidSegment
    elif (rxVa &&& pageMask) <> 0L || (rwVa &&& pageMask) <> 0L then Error InvalidSegment
    elif not (isAllowedForProcess sb rxVa mapPages) || not (isAllowedForProcess sb rwVa mapPages) then Error InvalidAddress
    elif rangesOverlap rxVa mapPages rwVa mapPages then Error InvalidSegment
    else
        match mapSharedRegion sb sr rxVa offsetPages mapPages ExecRead with
        | Error e -> Error e
        | Ok rxId ->
            match mapSharedRegion sb sr rwVa offsetPages mapPages ReadWrite with
            | Error e ->
                unmapSharedRegion sb rxVa |> ignore
                Error e
            | Ok rwId ->
                Ok (rxId, rwId)

/// Register an executable ring-3 `#PF` fault upcall handler in `sb`.
let registerFaultUpcall (sb: UserProc) (handlerVa: int64) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif not (isExecutableVa sb handlerVa) then Error InvalidAddress
    else
        sb.FaultUpcallVa <- Some handlerVa
        Ok ()

/// Mark the end of an active `#PF` fault upcall so subsequent faults may be delivered.
let completeFaultUpcall (sb: UserProc) : unit =
    sb.InFaultUpcall <- false

/// Decide whether a `#PF` should be delivered to the registered ring-3 upcall or propagated.
/// Sets `sb.InFaultUpcall` when returning `DeliverToUpcall` to guard against recursive `#PF`.
let simulateFaultDelivery (sb: UserProc) (faultLocation: int64) (errorCode: int64) : FaultDelivery =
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
let spawnThread (sb: UserProc) (entryVa: int64) (stackVa: int64) (arg0: int64) : Result<UserThread, UserProcessError> =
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
                    UserProc = sb
                    Generation = sb.Generation
                    EntryVa = entryVa
                    StackVa = stackVa
                    Arg0 = arg0
                    FsBase = 0L
                    State = ThreadState.Ready
                    PendingSignals = 0L
                    SignalMask = 0L
                    InSignalFrame = false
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
            UserProc = sb
            Generation = sb.Generation
            EntryVa = entryVa
            StackVa = stackVa
            Arg0 = arg0
            FsBase = 0L
            State = ThreadState.Ready
            PendingSignals = 0L
            SignalMask = 0L
            InSignalFrame = false
        }
        sb.NextThreadId <- sb.NextThreadId + 1
        sb.Threads.Add th
        sb.LiveThreadCount <- sb.LiveThreadCount + 1
        sb.Owner.UsedThreads <- sb.Owner.UsedThreads + 1
        Ok th
#endif

/// Set a live thread's x86-64 `%fs` TLS base (MSR 0xC0000100).
/// Accepts 0L (cleared) or any canonical user VA in `minCanonicalUserVa .. maxCanonicalUserVa`.
let setThreadFsBase (th: UserThread) (fsBase: int64) : Result<unit, UserProcessError> =
    let sb = th.UserProc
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
let exitThread (th: UserThread) (code: int64) : unit =
    match th.State with
    | ThreadState.Ready | ThreadState.BlockedOnFutex _ ->
        th.State <- ThreadState.Exited code
        th.FsBase <- 0L
#if !HOST_TEST
        if th.HwState <> kptrNull then
            pageFreeK th.HwState
            th.HwState <- kptrNull
#endif
        let sb = th.UserProc
        if sb.LiveThreadCount > 0 then
            sb.LiveThreadCount <- sb.LiveThreadCount - 1
        if sb.Alive && sb.Owner.Active && sb.Owner.UsedThreads > 0 then
            sb.Owner.UsedThreads <- sb.Owner.UsedThreads - 1
    | ThreadState.Exited _ | ThreadState.Killed -> ()

let private readGuestInt32Le (sb: UserProc) (userVa: int64) : Result<int32, UserProcessError> =
    match validateGuestRange sb userVa 4 false with
    | Error e -> Error e
    | Ok () ->
        let b = Array.zeroCreate<byte> 4
        let mutable ok = true
        let mutable i = 0
        while i < 4 && ok do
            let curVa = userVa + int64 i
            let r = sb.Regions.[findRegionForVa sb curVa]
            let rel64 = curVa - r.UserVa
            let pg = int (rel64 / pageSize64)
            let within = int (rel64 &&& pageMask)
            if r.Kind = LazyRwNx then
#if HOST_TEST
                let hIdx = findLazyHostPage r pg
                if hIdx >= 0 then
                    let struct (_, page) = r.LazyHostPages.[hIdx]
                    b.[i] <- page.[within]
                else
                    b.[i] <- 0uy
#else
                let src = lazyLeafKva sb r pg
                if src <> kptrNull then
                    b.[i] <- byte (kRd8 src (within * 1<bytes>))
                else
                    b.[i] <- 0uy
#endif
            else
#if HOST_TEST
                b.[i] <- r.HostPages.[pg].[within]
#else
                b.[i] <- byte (kRd8 r.Frames.[pg] (within * 1<bytes>))
#endif
            i <- i + 1
        Ok (int32 ((int b.[0] &&& 0xFF) ||| ((int b.[1] &&& 0xFF) <<< 8) ||| ((int b.[2] &&& 0xFF) <<< 16) ||| ((int b.[3] &&& 0xFF) <<< 24)))

/// Park `th` on `wordVa` if the 32-bit little-endian value at `wordVa` equals `expected`.
/// Returns `Ok true` if parked, `Ok false` if the value did not match.
let futexWait (sb: UserProc) (th: UserThread) (wordVa: int64) (expected: int32) : Result<bool, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (sameProcess th.UserProc sb) || th.Generation <> sb.Generation then Error Denied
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
let futexWake (sb: UserProc) (wordVa: int64) (maxWake: int) : Result<int, UserProcessError> =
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

/// Read guest memory from a stopped user process with full bounds and mapping validation.
let readGuest (sb: UserProc) (userVa: int64) (dst: byte[]) (dstOff: int) (len: int) : Result<unit, UserProcessError> =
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
                let rel64 = curVa - r.UserVa
                let pg = int (rel64 / pageSize64)
                let within = int (rel64 &&& pageMask)
                let chunk = min (len - copied) (pageSize - within)
                if r.Kind = LazyRwNx then
#if HOST_TEST
                    let hIdx = findLazyHostPage r pg
                    if hIdx >= 0 then
                        let struct (_, page) = r.LazyHostPages.[hIdx]
                        Array.blit page within dst (dstOff + copied) chunk
                    else
                        System.Array.Clear (dst, dstOff + copied, chunk)
#else
                    let src = lazyLeafKva sb r pg
                    if src <> kptrNull then
                        for k = 0 to chunk - 1 do
                            dst.[dstOff + copied + k] <- byte (kRd8 src ((within + k) * 1<bytes>))
                    else
                        for k = 0 to chunk - 1 do
                            dst.[dstOff + copied + k] <- 0uy
#endif
                else
#if HOST_TEST
                    Array.blit r.HostPages.[pg] within dst (dstOff + copied) chunk
#else
                    let src = r.Frames.[pg]
                    for k = 0 to chunk - 1 do
                        dst.[dstOff + copied + k] <- byte (kRd8 src ((within + k) * 1<bytes>))
#endif
                copied <- copied + chunk
            Ok ()

/// Write guest memory into a stopped user process's `PrivateRwNx` or `LazyRwNx` regions only.
/// Rejects writes to `CodeRx` and `DualCodeWx` regions to preserve W^X.
/// Lazily commits zero-filled pages on write into `LazyRwNx`.
let writeGuest (sb: UserProc) (userVa: int64) (src: byte[]) (srcOff: int) (len: int) : Result<unit, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif sb.Running && not sb.InSyscall then Error Denied
    elif len < 0 || srcOff < 0 || srcOff > src.Length - len then Error InvalidAddress
    else
        match validateGuestRange sb userVa len true with
        | Error e -> Error e
        | Ok () ->
            let mutable copied = 0
            let mutable writeErr : UserProcessError option = None
            while copied < len && writeErr = None do
                let curVa = userVa + int64 copied
                let r = sb.Regions.[findRegionForVa sb curVa]
                let rel64 = curVa - r.UserVa
                let pg = int (rel64 / pageSize64)
                let within = int (rel64 &&& pageMask)
                let chunk = min (len - copied) (pageSize - within)
                if r.Kind = LazyRwNx then
                    match commitLazyPage sb r pg with
                    | Error e -> writeErr <- Some e
                    | Ok () ->
#if HOST_TEST
                        let hIdx = findLazyHostPage r pg
                        let struct (_, page) = r.LazyHostPages.[hIdx]
                        Array.blit src (srcOff + copied) page within chunk
#else
                        let dst = lazyLeafKva sb r pg
                        for k = 0 to chunk - 1 do
                            kWr8 dst ((within + k) * 1<bytes>) (int src.[srcOff + copied + k])
#endif
                else
#if HOST_TEST
                    Array.blit src (srcOff + copied) r.HostPages.[pg] within chunk
#else
                    let dst = r.Frames.[pg]
                    for k = 0 to chunk - 1 do
                        kWr8 dst ((within + k) * 1<bytes>) (int src.[srcOff + copied + k])
#endif
                copied <- copied + chunk
            match writeErr with
            | Some e -> Error e
            | None -> Ok ()

#if HOST_TEST
/// Return direct backing byte[] pages for a validated contiguous PrivateRwNx region.
let getRegionBackingPages (sb: UserProc) (userVa: int64) (pages: int) : byte[][] option =
    if not sb.Alive || pages <= 0 || (userVa &&& pageMask) <> 0L then None
    else
        let idx = findRegionForVa sb userVa
        if idx < 0 then None
        else
            let r = sb.Regions.[idx]
            if r.Kind <> PrivateRwNx || userVa < r.UserVa then None
            else
                let startPg = int ((userVa - r.UserVa) / pageSize64)
                if startPg < 0 || startPg + pages > r.Pages then None
                else Some (Array.init pages (fun i -> r.HostPages.[startPg + i]))
#else
/// Return direct kernel page pointers for a validated contiguous PrivateRwNx region.
let getRegionBackingPages (sb: UserProc) (userVa: int64) (pages: int) : KPtr[] option =
    if not sb.Alive || pages <= 0 || (userVa &&& pageMask) <> 0L then None
    else
        let idx = findRegionForVa sb userVa
        if idx < 0 then None
        else
            let r = sb.Regions.[idx]
            if r.Kind <> PrivateRwNx || userVa < r.UserVa then None
            else
                let startPg = int ((userVa - r.UserVa) / pageSize64)
                if startPg < 0 || startPg + pages > r.Pages then None
                else Some (Array.init pages (fun i -> r.Frames.[startPg + i]))
#endif

// ---- Full x86-64 ucontext_t signal upcalls, sigreturn & pthread_kill --------

let private putSigU32LE (buf: byte[]) (off: int) (v: int64) : unit =
    buf.[off]     <- byte (v &&& 0xFFL)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFL)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFL)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFL)

let private putSigI32LE (buf: byte[]) (off: int) (v: int) : unit =
    putSigU32LE buf off (int64 v)

let private putSigI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    let u = uint64 v
    let mutable i = 0
    while i < 8 do
        buf.[off + i] <- byte ((u >>> (i * 8)) &&& 0xFFUL)
        i <- i + 1

let private getSigU32LE (buf: byte[]) (off: int) : uint32 =
    uint32 buf.[off]
    ||| (uint32 buf.[off + 1] <<< 8)
    ||| (uint32 buf.[off + 2] <<< 16)
    ||| (uint32 buf.[off + 3] <<< 24)

let private getSigI32LE (buf: byte[]) (off: int) : int =
    int (getSigU32LE buf off)

let private getSigI64LE (buf: byte[]) (off: int) : int64 =
    let lo = int64 (getSigU32LE buf off)
    let hi = int64 (getSigU32LE buf (off + 4))
    lo ||| (hi <<< 32)

/// Returns true iff `signo` is one of the supported Phase-1 POSIX signal numbers.
let isSupportedSignal (signo: int) : bool =
    signo >= 1 && signo <= sigMax && (supportedSignalMask &&& (1L <<< signo)) <> 0L

/// Strictly validate that `va` lies in the lower canonical x86-64 user half
/// (`minCanonicalUserVa <= va < 0x0000800000000000L`).
let isCanonicalUserVa (va: int64) : bool =
    va >= minCanonicalUserVa && va < canonicalUserEnd

/// Strip privileged/system RFLAGS bits (IOPL, NT, VM, VIF, VIP, RF, AC, TF, ID,
/// and all upper bits) while preserving user arithmetic flags + DF and forcing IF=1.
let sanitizeRflags (raw: int64) : int64 =
    (raw &&& rflagsUserSafeMask) ||| rflagsForcedBits

/// Map an x86-64 hardware exception vector to its Phase-1 signal number (0 if unmapped).
let vectorToSignal (vec: int) : int =
    match vec with
    | 0 | 4 | 7 | 16 | 19 -> sigFpe
    | 1 | 3 -> sigTrap
    | 6 -> sigIll
    | 13 | 14 -> sigSegv
    | 17 -> sigBus
    | _ -> 0

/// Encode `UContext` into its exact 208-byte little-endian ABI representation.
let encodeUContext (uc: UContext) : byte[] =
    let buf = Array.zeroCreate<byte> ucontextSize
    putSigI64LE buf 0 uc.Magic
    putSigI32LE buf 8 uc.Version
    putSigI32LE buf 12 uc.Signo
    putSigI64LE buf 16 uc.Rax
    putSigI64LE buf 24 uc.Rbx
    putSigI64LE buf 32 uc.Rcx
    putSigI64LE buf 40 uc.Rdx
    putSigI64LE buf 48 uc.Rsi
    putSigI64LE buf 56 uc.Rdi
    putSigI64LE buf 64 uc.Rbp
    putSigI64LE buf 72 uc.Rsp
    putSigI64LE buf 80 uc.R8
    putSigI64LE buf 88 uc.R9
    putSigI64LE buf 96 uc.R10
    putSigI64LE buf 104 uc.R11
    putSigI64LE buf 112 uc.R12
    putSigI64LE buf 120 uc.R13
    putSigI64LE buf 128 uc.R14
    putSigI64LE buf 136 uc.R15
    putSigI64LE buf 144 uc.Rip
    putSigI64LE buf 152 uc.Rflags
    putSigI64LE buf 160 uc.Cs
    putSigI64LE buf 168 uc.Ss
    putSigI64LE buf 176 uc.FaultAddr
    putSigI64LE buf 184 uc.ErrCode
    putSigI64LE buf 192 uc.SigMask
    putSigI64LE buf 200 uc.Reserved
    buf

/// Decode a 208-byte little-endian `rbt_ucontext_t` from `buf.[off..]`.
let decodeUContext (buf: byte[]) (off: int) : Result<UContext, UserProcessError> =
    if off < 0 || off > buf.Length - ucontextSize then
        Error InvalidAddress
    else
        Ok {
            Magic = getSigI64LE buf (off + 0)
            Version = getSigI32LE buf (off + 8)
            Signo = getSigI32LE buf (off + 12)
            Rax = getSigI64LE buf (off + 16)
            Rbx = getSigI64LE buf (off + 24)
            Rcx = getSigI64LE buf (off + 32)
            Rdx = getSigI64LE buf (off + 40)
            Rsi = getSigI64LE buf (off + 48)
            Rdi = getSigI64LE buf (off + 56)
            Rbp = getSigI64LE buf (off + 64)
            Rsp = getSigI64LE buf (off + 72)
            R8 = getSigI64LE buf (off + 80)
            R9 = getSigI64LE buf (off + 88)
            R10 = getSigI64LE buf (off + 96)
            R11 = getSigI64LE buf (off + 104)
            R12 = getSigI64LE buf (off + 112)
            R13 = getSigI64LE buf (off + 120)
            R14 = getSigI64LE buf (off + 128)
            R15 = getSigI64LE buf (off + 136)
            Rip = getSigI64LE buf (off + 144)
            Rflags = getSigI64LE buf (off + 152)
            Cs = getSigI64LE buf (off + 160)
            Ss = getSigI64LE buf (off + 168)
            FaultAddr = getSigI64LE buf (off + 176)
            ErrCode = getSigI64LE buf (off + 184)
            SigMask = getSigI64LE buf (off + 192)
            Reserved = getSigI64LE buf (off + 200)
        }

/// Encode `SigInfo` into its exact 48-byte little-endian ABI representation.
let encodeSigInfo (si: SigInfo) : byte[] =
    let buf = Array.zeroCreate<byte> siginfoSize
    putSigI32LE buf 0 si.SiSigno
    putSigI32LE buf 4 si.SiErrno
    putSigI32LE buf 8 si.SiCode
    putSigI32LE buf 12 si.SiTid
    putSigI64LE buf 16 si.SiAddr
    putSigI64LE buf 24 si.SiErrCode
    putSigI64LE buf 32 si.SiValue
    putSigI64LE buf 40 si.Reserved
    buf

/// Register or clear (`handlerVa = 0L`) a full `ucontext_t` signal handler in `sb`.
let registerSigHandler (sb: UserProc) (signo: int) (handlerVa: int64) (flags: int64) (mask: int64) (restorerVa: int64) : Result<unit, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) then Error Revoked
    elif not (isSupportedSignal signo) then Error InvalidAddress
    elif (flags &&& ~~~saSiginfo) <> 0L then Error InvalidAddress
    elif handlerVa = 0L then
        sb.SigHandlers.[signo] <- emptySigAction
        Ok ()
    elif not (isCanonicalUserVa handlerVa) || not (isExecutableVa sb handlerVa) then Error InvalidAddress
    elif restorerVa <> 0L && (not (isCanonicalUserVa restorerVa) || not (isExecutableVa sb restorerVa)) then Error InvalidAddress
    else
        sb.SigHandlers.[signo] <- {
            HandlerVa = handlerVa
            RestorerVa = restorerVa
            Flags = flags
            Mask = mask &&& supportedSignalMask
        }
        Ok ()

/// True iff `sb` has a registered `ucontext_t` handler for `signo`.
let hasSigHandler (sb: UserProc) (signo: int) : bool =
    sb.Alive && isSupportedSignal signo && sb.SigHandlers.[signo].HandlerVa <> 0L

/// Latch a pending signal bit on a sibling thread within the same user process/CR3.
/// Cross-user process targets are strictly rejected with `Error Denied` (mapped to `-RBT_EPERM`).
let threadSignal (caller: UserThread) (target: UserThread) (signo: int) : Result<unit, UserProcessError> =
    let callerSb = caller.UserProc
    let targetSb = target.UserProc
    if not callerSb.Alive || not (domainChainActive callerSb.Owner) || caller.Generation <> callerSb.Generation then
        Error Revoked
    elif not (sameProcess callerSb targetSb) then
        Error Denied
    elif not targetSb.Alive || target.Generation <> targetSb.Generation then
        Error Revoked
    else
        match target.State with
        | ThreadState.Exited _ | ThreadState.Killed -> Error NotFound
        | ThreadState.Ready ->
            if signo = 0 then Ok ()
            elif not (isSupportedSignal signo) then Error InvalidAddress
            else
                target.PendingSignals <- target.PendingSignals ||| (1L <<< signo)
                Ok ()
        | ThreadState.BlockedOnFutex _ ->
            if signo = 0 then Ok ()
            elif not (isSupportedSignal signo) then Error InvalidAddress
            else
                target.PendingSignals <- target.PendingSignals ||| (1L <<< signo)
                if hasSigHandler targetSb signo && (target.SignalMask &&& (1L <<< signo)) = 0L then
                    target.State <- ThreadState.Ready
#if !HOST_TEST
                    if target.HwState <> kptrNull then
                        kWr64 target.HwState 0<bytes> -4L
#endif
                Ok ()

/// Compute overflow-free, red-zone-safe, SysV-aligned signal frame layout on user stack.
/// `UContextVa` and `SigInfoVa` are 16-byte aligned; `RetSlotVa % 16 = 8` on handler entry.
let computeSignalFrameLayout (origRsp: int64) : Result<SignalFrameLayout, UserProcessError> =
    let minFrameBytes = int64 (ucontextSize + siginfoSize + 8)
    let minSafeOrigRsp = minCanonicalUserVa + sigRedZoneBytes + minFrameBytes
    if not (isCanonicalUserVa origRsp) || origRsp < minSafeOrigRsp then
        Error InvalidAddress
    else
        let safeTop = origRsp - sigRedZoneBytes
        let frameHi = safeTop &&& ~~~15L
        let sigInfoVa = frameHi - int64 siginfoSize
        let uctxVa = sigInfoVa - int64 ucontextSize
        let retSlotVa = uctxVa - 8L
        if retSlotVa < minCanonicalUserVa || frameHi > canonicalUserEnd || retSlotVa >= frameHi then
            Error InvalidAddress
        else
            Ok {
                RetSlotVa = retSlotVa
                UContextVa = uctxVa
                SigInfoVa = sigInfoVa
                FrameHiVa = frameHi
            }

/// Push a `rbt_siginfo_t`, `rbt_ucontext_t`, and restorer return address onto the
/// guest's writable user stack and return the handler-entry `UContext` + layout.
/// Fails closed if the stack cannot hold the frame or the handler is invalid/unmapped.
let pushSignalFrame (sb: UserProc) (th: UserThread) (signo: int) (faultAddr: int64) (errCode: int64) (ctx: UContext) : Result<UContext * SignalFrameLayout, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then
        Error Revoked
    elif not (sameProcess sb th.UserProc) then
        Error Denied
    elif th.InSignalFrame || not (isSupportedSignal signo) then
        Error Denied
    else
        let action = sb.SigHandlers.[signo]
        if action.HandlerVa = 0L || not (isCanonicalUserVa action.HandlerVa) || not (isExecutableVa sb action.HandlerVa) then
            Error NotFound
        elif action.RestorerVa <> 0L && (not (isCanonicalUserVa action.RestorerVa) || not (isExecutableVa sb action.RestorerVa)) then
            Error InvalidAddress
        else
            match computeSignalFrameLayout ctx.Rsp with
            | Error e -> Error e
            | Ok layout ->
                let totalBytes = ucontextSize + siginfoSize + 8
                let savedCtx = {
                    ctx with
                        Magic = ucontextMagic
                        Version = ucontextVersion
                        Signo = signo
                        Rflags = sanitizeRflags ctx.Rflags
                        Cs = userCs
                        Ss = userSs
                        FaultAddr = faultAddr
                        ErrCode = errCode
                        SigMask = th.SignalMask
                        Reserved = 0L
                }
                let info = {
                    SiSigno = signo
                    SiErrno = 0
                    SiCode = 0
                    SiTid = th.Id
                    SiAddr = faultAddr
                    SiErrCode = errCode
                    SiValue = 0L
                    Reserved = 0L
                }
                let frame = Array.zeroCreate<byte> totalBytes
                putSigI64LE frame 0 action.RestorerVa
                let uctxBytes = encodeUContext savedCtx
                let infoBytes = encodeSigInfo info
                Array.blit uctxBytes 0 frame 8 ucontextSize
                Array.blit infoBytes 0 frame (8 + ucontextSize) siginfoSize
                let wasInSyscall = sb.InSyscall
                sb.InSyscall <- true
                let writeRes = writeGuest sb layout.RetSlotVa frame 0 totalBytes
                sb.InSyscall <- wasInSyscall
                match writeRes with
                | Error e -> Error e
                | Ok () ->
                    th.InSignalFrame <- true
                    th.SignalMask <- (th.SignalMask ||| action.Mask ||| (1L <<< signo)) &&& supportedSignalMask
                    let entryCtx = {
                        ctx with
                            Magic = ucontextMagic
                            Version = ucontextVersion
                            Signo = signo
                            Rdi = int64 signo
                            Rsi = layout.SigInfoVa
                            Rdx = layout.UContextVa
                            Rsp = layout.RetSlotVa
                            Rip = action.HandlerVa
                            Rflags = rflagsForcedBits
                            Cs = userCs
                            Ss = userSs
                    }
                    Ok (entryCtx, layout)

/// Strictly validate a candidate `UContext` before restoring into ring-3 hardware state.
/// Rejects wrong magic/version, non-user CS/SS, non-canonical or non-executable RIP,
/// and non-canonical or non-writable RSP. Always sanitizes RFLAGS and signal mask.
let validateUContextForRestore (sb: UserProc) (uc: UContext) : Result<UContext, UserProcessError> =
    if not sb.Alive then Error Revoked
    elif uc.Magic <> ucontextMagic || uc.Version <> ucontextVersion then Error InvalidAddress
    elif uc.Cs <> userCs || uc.Ss <> userSs then Error InvalidAddress
    elif not (isCanonicalUserVa uc.Rip) || not (isExecutableVa sb uc.Rip) then Error InvalidAddress
    elif not (isCanonicalUserVa uc.Rsp) || not (isWritableVa sb uc.Rsp) then Error InvalidAddress
    else
        Ok {
            uc with
                Rflags = sanitizeRflags uc.Rflags
                Cs = userCs
                Ss = userSs
                SigMask = uc.SigMask &&& supportedSignalMask
                Reserved = 0L
        }

/// Read, validate, sanitize, and pop a user-stack `rbt_ucontext_t` frame.
/// On error, leaves `th.SignalMask` and `th.InSignalFrame` untouched.
let sigreturnWithContext (sb: UserProc) (th: UserThread) (uctxVa: int64) : Result<UContext, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then
        Error Revoked
    elif not (sameProcess sb th.UserProc) then
        Error Denied
    elif not (isCanonicalUserVa uctxVa) || (uctxVa &&& 7L) <> 0L then
        Error InvalidAddress
    else
        let buf = Array.zeroCreate<byte> ucontextSize
        match readGuest sb uctxVa buf 0 ucontextSize with
        | Error e -> Error e
        | Ok () ->
            match decodeUContext buf 0 with
            | Error e -> Error e
            | Ok rawUc ->
                match validateUContextForRestore sb rawUc with
                | Error e -> Error e
                | Ok safeUc ->
                    th.SignalMask <- safeUc.SigMask
                    th.InSignalFrame <- false
                    Ok safeUc

/// Attempt to deliver the lowest-numbered unmasked pending signal with a registered
/// handler on `th`. Clears the delivered pending bit once pushed (delivers once).
let tryDeliverPendingSignal (sb: UserProc) (th: UserThread) (ctx: UContext) : Result<UContext option, UserProcessError> =
    if not sb.Alive || not (domainChainActive sb.Owner) || th.Generation <> sb.Generation then
        Error Revoked
    elif th.InSignalFrame then
        Ok None
    else
        let deliverable = th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask
        if deliverable = 0L then
            Ok None
        else
            let mutable picked = 0
            let mutable s = 1
            while s <= sigMax && picked = 0 do
                if (deliverable &&& (1L <<< s)) <> 0L && hasSigHandler sb s then
                    picked <- s
                s <- s + 1
            if picked = 0 then
                Ok None
            else
                match pushSignalFrame sb th picked 0L 0L ctx with
                | Error e -> Error e
                | Ok (entryCtx, _) ->
                    th.PendingSignals <- th.PendingSignals &&& ~~~(1L <<< picked)
                    Ok (Some entryCtx)

// ---- Ring-3 execution ------------------------------------------------------

#if !HOST_TEST
let private readHwUContext (state: KPtr) (signo: int) (faultAddr: int64) (errCode: int64) (sigMask: int64) : UContext =
    {
        Magic = ucontextMagic
        Version = ucontextVersion
        Signo = signo
        Rax = kRd64 state 0<bytes>
        Rbx = kRd64 state 8<bytes>
        Rcx = kRd64 state 16<bytes>
        Rdx = kRd64 state 24<bytes>
        Rsi = kRd64 state 32<bytes>
        Rdi = kRd64 state 40<bytes>
        Rbp = kRd64 state 48<bytes>
        Rsp = kRd64 state 56<bytes>
        R8  = kRd64 state 64<bytes>
        R9  = kRd64 state 72<bytes>
        R10 = kRd64 state 80<bytes>
        R11 = kRd64 state 88<bytes>
        R12 = kRd64 state 96<bytes>
        R13 = kRd64 state 104<bytes>
        R14 = kRd64 state 112<bytes>
        R15 = kRd64 state 120<bytes>
        Rip = kRd64 state 128<bytes>
        Rflags = sanitizeRflags (kRd64 state 136<bytes>)
        Cs = userCs
        Ss = userSs
        FaultAddr = faultAddr
        ErrCode = errCode
        SigMask = sigMask
        Reserved = 0L
    }

let private writeHwUContext (state: KPtr) (uc: UContext) : unit =
    kWr64 state 0<bytes> uc.Rax
    kWr64 state 8<bytes> uc.Rbx
    kWr64 state 16<bytes> uc.Rcx
    kWr64 state 24<bytes> uc.Rdx
    kWr64 state 32<bytes> uc.Rsi
    kWr64 state 40<bytes> uc.Rdi
    kWr64 state 48<bytes> uc.Rbp
    kWr64 state 56<bytes> uc.Rsp
    kWr64 state 64<bytes> uc.R8
    kWr64 state 72<bytes> uc.R9
    kWr64 state 80<bytes> uc.R10
    kWr64 state 88<bytes> uc.R11
    kWr64 state 96<bytes> uc.R12
    kWr64 state 104<bytes> uc.R13
    kWr64 state 112<bytes> uc.R14
    kWr64 state 120<bytes> uc.R15
    kWr64 state 128<bytes> uc.Rip
    kWr64 state 136<bytes> (sanitizeRflags uc.Rflags)
    kWr64 state 144<bytes> userCs
    kWr64 state 152<bytes> userSs

/// Kernel syscall backend for `RBT_SYS_SIGRETURN`: validates and restores a user-stack
/// `rbt_ucontext_t` into `th.HwState`, returning the restored `rax` so the syscall exit
/// path does not clobber it. On validation failure leaves hardware state untouched.
let sigreturnThread (sb: UserProc) (th: UserThread) (uctxVa: int64) : Result<int64, UserProcessError> =
    if th.HwState = kptrNull then Error BackendError
    else
        match sigreturnWithContext sb th uctxVa with
        | Error e -> Error e
        | Ok safeUc ->
            writeHwUContext th.HwState safeUc
            Ok safeUc.Rax

/// Resume a user process using an explicitly supplied Ring3Gate.
let resumeWithGate (gate: Ring3Gate) (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    if not sb.Alive || sb.Root = kptrNull || sb.State = kptrNull then Killed
    elif sb.Running then Faulted (-1, 0L, 0L)
    else
        sb.Running <- true
        let mutable resultStop : UserProcessStop option = None
        while resultStop = None do
            if not sb.Alive then
                resultStop <- Some Killed
            else
                syncSupervisorIfNeeded sb
                let targetState = sb.State
                let wasEnabled = irqSaveDisable ()
                kCopy gate.Ring3State targetState 688<bytes>
                procTimerArm (usToCycles 10000L<us>)
                let reason = ring3Dispatch gate
                procTimerStop ()
                kCopy targetState gate.Ring3State 688<bytes>
                if reason = 3 then
                    kWr64 targetState faultVectorOff (kRd64 gate.Ring3State faultVectorOff)
                    if kRd64 targetState faultVectorOff = 14L then
                        kWr64 targetState faultAddrOff (kRd64 gate.Ring3State faultAddrOff)
                        kWr64 targetState faultErrorOff (kRd64 gate.Ring3State faultErrorOff)
                irqRestore wasEnabled
                if reason = 1 then
                    let rax = kRd64 targetState 0<bytes>
                    let rdi = kRd64 targetState 40<bytes>
                    let rsi = kRd64 targetState 32<bytes>
                    let rdx = kRd64 targetState 24<bytes>
                    let r10 = kRd64 targetState 80<bytes>
                    let r8  = kRd64 targetState 64<bytes>
                    let r9  = kRd64 targetState 72<bytes>
                    sb.InSyscall <- true
                    let ret = onSyscall rax rdi rsi rdx r10 r8 r9
                    sb.InSyscall <- false
                    if sb.Alive && sb.State <> kptrNull then
                        kWr64 targetState 0<bytes> ret
                    resultStop <- Some (SyscallReturn ret)
                elif reason = 2 then
                    yield_ ()
                elif reason = 3 then
                    let vec = int (kRd64 targetState faultVectorOff)
                    let err = kRd64 targetState faultErrorOff
                    let faultVa = kRd64 targetState faultAddrOff
                    if vec = 14 then
                        if tryHandleDemandPageFault sb faultVa err then
                            ()
                        else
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
                    resultStop <- Some (Faulted (-2, int64 reason, 0L))
        sb.Running <- false
        match resultStop with
        | Some s -> s
        | None -> Killed

/// Resume a single `UserThread` using an explicitly supplied Ring3Gate.
/// Saves/restores `MSR 0xC0000100` (`%fs` base) around `ring3Dispatch`, matching
/// `umResumeWithTls` in `os/usermode.fs`, and handles syscall, yield, `#PF` upcall
/// delivery, and faults identically to `resumeWithGate`.
let resumeThreadWithGate (gate: Ring3Gate) (th: UserThread) (onSyscall: SyscallHandler) : UserProcessStop =
    let sb = th.UserProc
    if not sb.Alive || th.Generation <> sb.Generation || sb.Root = kptrNull || th.HwState = kptrNull then Killed
    elif sb.Running then Faulted (-1, 0L, 0L)
    else
        match th.State with
        | ThreadState.Exited code -> Exited code
        | ThreadState.Killed -> Killed
        | ThreadState.BlockedOnFutex _ -> Faulted (-1, 0L, 0L)
        | ThreadState.Ready ->
            sb.Running <- true
            let mutable resultStop : UserProcessStop option = None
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
                        let pendingOk =
                            if not th.InSignalFrame && (th.PendingSignals &&& ~~~th.SignalMask &&& supportedSignalMask) <> 0L then
                                let curCtx = readHwUContext targetState 0 0L 0L th.SignalMask
                                match tryDeliverPendingSignal sb th curCtx with
                                | Ok (Some entryCtx) ->
                                    writeHwUContext targetState entryCtx
                                    true
                                | Ok None -> true
                                | Error _ -> false
                            else
                                true
                        if not pendingOk then
                            resultStop <- Some Killed
                        else
                            let fs = th.FsBase
                            let wasEnabled = irqSaveDisable ()
                            kCopy gate.Ring3State targetState 688<bytes>
                            let savedFs = if fs <> 0L then hwReadMsr 0xC0000100 else 0L
                            if fs <> 0L then hwWriteMsr 0xC0000100 fs
                            procTimerArm (usToCycles 5000L<us>)
                            let reason = ring3Dispatch gate
                            procTimerStop ()
                            if fs <> 0L then hwWriteMsr 0xC0000100 savedFs
                            kCopy targetState gate.Ring3State 688<bytes>
                            if reason = 3 then
                                kWr64 targetState faultVectorOff (kRd64 gate.Ring3State faultVectorOff)
                                if kRd64 targetState faultVectorOff = 14L then
                                    kWr64 targetState faultAddrOff (kRd64 gate.Ring3State faultAddrOff)
                                    kWr64 targetState faultErrorOff (kRd64 gate.Ring3State faultErrorOff)
                            irqRestore wasEnabled
                            if reason = 1 then
                                let rax = kRd64 targetState 0<bytes>
                                let rdi = kRd64 targetState 40<bytes>
                                let rsi = kRd64 targetState 32<bytes>
                                let rdx = kRd64 targetState 24<bytes>
                                let r10 = kRd64 targetState 80<bytes>
                                let r8  = kRd64 targetState 64<bytes>
                                let r9  = kRd64 targetState 72<bytes>
                                sb.InSyscall <- true
                                let ret = onSyscall rax rdi rsi rdx r10 r8 r9
                                sb.InSyscall <- false
                                if sb.Alive && th.HwState <> kptrNull then
                                    kWr64 targetState 0<bytes> ret
                                resultStop <- Some (SyscallReturn ret)
                            elif reason = 2 then
                                yield_ ()
                                resultStop <- Some Preempted
                            elif reason = 3 then
                                let vec = int (kRd64 targetState faultVectorOff)
                                let err = kRd64 targetState faultErrorOff
                                let faultVa = kRd64 targetState faultAddrOff
                                let signo = vectorToSignal vec
                                if vec = 14 && tryHandleDemandPageFault sb faultVa err then
                                    ()
                                elif signo <> 0 && hasSigHandler sb signo && not th.InSignalFrame then
                                    let fAddr = if vec = 14 then faultVa else 0L
                                    let fErr = if vec = 14 then err else 0L
                                    let faultCtx = readHwUContext targetState signo fAddr fErr th.SignalMask
                                    match pushSignalFrame sb th signo fAddr fErr faultCtx with
                                    | Ok (entryCtx, _) ->
                                        writeHwUContext targetState entryCtx
                                    | Error _ ->
                                        resultStop <- Some (Faulted (vec, err, faultVa))
                                elif vec = 14 then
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
                                resultStop <- Some (Faulted (-2, int64 reason, 0L))
            sb.Running <- false
            match resultStop with
            | Some s -> s
            | None -> Killed

/// Resume a user process using the gate bound to its domain when spawned.
let resume (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
    if not sb.Alive then Killed
    else
        match sb.Gate with
        | Some gate -> resumeWithGate gate sb onSyscall
        | None -> Faulted (-1, 0L, 0L)
#else
/// Host-test stub for `resume`: returns `Killed` for dead user processes, otherwise
/// invokes `onSyscall` with zeroed registers and returns `SyscallReturn`.
let resume (sb: UserProc) (onSyscall: SyscallHandler) : UserProcessStop =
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
