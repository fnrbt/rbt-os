module EnvProcess

// Ring-3 provider for Launch: one single-threaded process whose only authority
// is the ring links that EnvProcessLink maps for its required roles.
//
// The caller passes an already derived Launch.Root, which every start function
// consumes, also on failure. One owner on the BSP then calls step until it
// returns false. Nothing runs between steps, and the guest never sees a host
// handle. It has two syscalls: exit (0x62) and memory (0x63, see EnvMemory).
// Any other one ends it.
//
// The child takes every free page of its root. What the image, the ABI page and
// the shared regions of its roles leave over is what the memory syscall can hand
// out. That syscall maps only its own grants, and only in its own window, so the
// guest cannot remap the start grant, the ABI page or a link.
//
// Guest entry: RDI = grant length in bytes (0 = none), RSI = Bootstrap
// fingerprint, RDX = Work fingerprint. A grant is mapped read-only at grantVa
// as a little-endian uint32 length followed by its bytes.

open Units
open Addr
open Hw
open Rt

let private codeVa = UserProcess.userWindowBase + 0x10000L
let private grantVa = 0x8002000000L
let private maxCodeBytes = 0x800000
let private maxGrantBytes = 61440
let private grantHeader = 4
let private pageSize = 4096

// Physical pages outside the UserProcess domain budget: root, register state
// and page tables (8 of them for the 16 MiB window of EnvMemory), then the ring
// pages of each link (RingLink.backingPages). The table reserve covers the
// largest combination: the maximum code region, stack, status, grant, ABI page,
// extra RingLink slots, memory window and a 960x600 framebuffer can together
// need more than 24 pages.
let private tablePages = 32
let private linkPages = 36

// Shared regions that EnvProcessLink charges to the domain: its ABI table, the
// snapshot areas (15 pages each way) of PackageRead and Block, and the outgoing
// pixels of Window: one 960x600 surface, 4 bytes a pixel, at 0x8010000000.
let private abiPages = 1
let private snapshotPages = 30
let private windowPages = 563
let private packageReadRole = 16
let private blockRole = 18
let private windowRole = 20

let private maxSlots = 15

let private exitSyscall = 0x62L
let private memorySyscall = 0x63L

let private imageMagic = 0x31554252 // "RBU1"
let private imageVersion = 1
let private imageHeader = 16

type private Image = { Code: byte[]; Entry: int; Grant: FrozenBuf; GrantLength: int }

/// Passed through to EnvProcessLink, which calls it with a channel and a frame.
type Route = Wire.Channel<unit> -> Wire.Frame -> Wire.Frame option

type Child = private {
    Gate: Ring3Gate
    Root: Launch.Root
    Domain: UserProcess.Domain
    Process: UserProcess.UserProc
    Links: EnvProcessLink.Links
    Memory: EnvMemory.Space
    Refund: unit -> unit // gives the reserved pages back to Root; call once
    mutable Served: bool // the last syscall was a memory call: the guest goes on
    mutable Fault: int
    mutable Traps: int
    mutable Status: int
    mutable Stepping: bool
    mutable StopRequested: bool
    mutable Closing: bool
    mutable Closed: bool
}

let private onBsp () = cpuIndex () = 0
let private pagesFor bytes = (bytes + pageSize - 1) / pageSize

// ---- teardown ---------------------------------------------------------------

// Memory and links must close while the address space still exists, and the
// pages go back only once their domain is gone. Closing makes this run once.
let private retire (child: Child) : unit =
    if not child.Closing then
        child.Closing <- true
        EnvMemory.close child.Memory
        EnvProcessLink.close child.Links
        UserProcess.revokeDomain child.Domain
        child.Refund ()
        child.Closed <- true

let private revokeRoot (root: Launch.Root) : unit =
    if Launch.active root then Launch.revoke root

// Launch's own Cancel callback. It must not call back into Launch: whoever
// cancels the instance also owns the root. Inside a step, or off the BSP, the
// teardown is left to the end of that step or to the next one.
let private requestStop (child: Child) : unit =
    child.StopRequested <- true
    if onBsp () && not child.Stepping then retire child

// Retire first, so that the Cancel made by Launch.revoke finds nothing to do.
let private release (child: Child) : unit =
    retire child
    revokeRoot child.Root

// ---- construction -----------------------------------------------------------

// 0 without a grant, -1 for one that is not held or is too long.
let private grantLength (grant: FrozenBuf) : int =
    if grant = noFrozenBuf then 0
    else
        let length = bufFrozenLength grant
        if length > maxGrantBytes then -1 else length

let private grantPages length = if length = 0 then 0 else pagesFor (grantHeader + length)

let private copyGrant (region: UserProcess.SharedRegion) (grant: FrozenBuf) (length: int) : bool =
    kWr32 region.Frames.[0] 0<bytes> length
    let mutable copied = 0
    let mutable ok = true
    while ok && copied < length do
        let at = grantHeader + copied
        let within = at % pageSize
        let count = min (length - copied) (pageSize - within)
        let target = kAdd region.Frames.[at / pageSize] (within * 1<bytes>)
        ok <- bufFrozenCopyOut grant (copied * 1<bytes>) target (count * 1<bytes>)
        copied <- copied + count
    ok

// The mapping keeps the pages alive after the handle is released.
let private mapGrant (domain: UserProcess.Domain) (sb: UserProcess.UserProc) (image: Image) : bool =
    if image.GrantLength = 0 then true
    else
        let pages = grantPages image.GrantLength
        match UserProcess.createSharedRegion domain pages with
        | Error _ -> false
        | Ok region ->
            let mapped =
                copyGrant region image.Grant image.GrantLength
                && (match UserProcess.mapSharedRegion sb region grantVa 0 pages UserProcess.ReadOnly with
                    | Ok _ -> true
                    | Error _ -> false)
            UserProcess.releaseSharedRegion region
            mapped

let private setEntryRegisters (sb: UserProcess.UserProc) (length: int) : unit =
    kWr64 sb.State 40<bytes> (int64 length)
    kWr64 sb.State 32<bytes> (Wire.abi (Environment.BootstrapCodec.encode Environment.Bootstrap.Ready))
    kWr64 sb.State 24<bytes> (Wire.abi (Environment.WorkCodec.encode Environment.Work.Quiesce))

let private rolePages (role: Environment.Role) : int =
    if role.Id = packageReadRole || role.Id = blockRole then snapshotPages
    elif role.Id = windowRole then windowPages
    else 0

// Pages the domain needs before the guest runs: code, one stack page, the grant
// and the shared regions of EnvProcessLink. startAt has bounded every input, so
// neither this sum nor outsidePages can overflow.
let private startPages (image: Image) (required: Environment.Role[]) : int =
    let mutable pages = pagesFor image.Code.Length + 1 + grantPages image.GrantLength + abiPages
    for i = 0 to required.Length - 1 do pages <- pages + rolePages required.[i]
    pages

// The bootstrap link, one link per required role, and room for the extra slots.
let private outsidePages (required: Environment.Role[]) (extraSlots: int) : int =
    tablePages + linkPages * (1 + required.Length + extraSlots)

// EnvMemory carves scopes out of the process's own domain, hence CanDerive.
let private spawn (owner: UserProcess.Domain) (image: Image) (pages: int) : (UserProcess.Domain * UserProcess.UserProc) option =
    let rights : UserProcess.DomainRights = { CanDerive = true; CanSpawn = true; CanHandover = false }
    match UserProcess.deriveWithThreads owner pages 1 1 rights with
    | Error _ -> None
    | Ok domain ->
        let code : UserProcess.SegmentSpec =
            { UserVa = codeVa
              Pages = pagesFor image.Code.Length
              Kind = UserProcess.CodeRx
              InitialBytes = Some image.Code }
        match UserProcess.spawn domain [| code |] (codeVa + int64 image.Entry) UserProcess.defaultStackVa with
        | Error _ -> None
        | Ok sb -> Some (domain, sb)

// Takes over refund: called here on failure, and by retire after success.
let private build (gate: Ring3Gate) (root: Launch.Root) (required: Environment.Role[]) (route: Route option)
                  (extraSlots: int) (image: Image) (pages: int) (refund: unit -> unit) : Child option =
    let owner = UserProcess.createRootWithGate gate pages 1
    let ready =
        match spawn owner image pages with
        | Some (domain, sb) when mapGrant domain sb image ->
            setEntryRegisters sb image.GrantLength
            match EnvProcessLink.create sb root required route extraSlots with
            | Some links -> Some (sb, links)
            | None -> None
        | _ -> None
    match ready with
    | None ->
        UserProcess.revokeDomain owner
        refund ()
        None
    | Some (sb, links) ->
        // Attached last: code, stack, grant and link regions are charged by now,
        // so the guest cannot be offered their pages as free memory.
        let memory = EnvMemory.attach root sb
        Some { Gate = gate; Root = root; Domain = owner; Process = sb; Links = links
               Memory = memory; Refund = refund; Served = false
               Fault = 0; Traps = 0; Status = -1
               Stepping = false; StopRequested = false; Closing = false; Closed = false }

let private startAt (gate: Ring3Gate) (root: Launch.Root) (code: byte[]) (entry: int)
                    (required: Environment.Role[]) (grant: FrozenBuf)
                    (route: Route option) (extraSlots: int) : Child option =
    let length = grantLength grant
    let noExecute = (hwReadMsr 0xC0000080 &&& 0x800L) <> 0L
    if not (onBsp ()) || not noExecute || length < 0 ||
       code.Length = 0 || code.Length > maxCodeBytes || entry < 0 || entry >= code.Length ||
       extraSlots < 0 || extraSlots > maxSlots - required.Length then
        revokeRoot root
        None
    else
        let started : Child option[] = [| None |]
        let construct (image: Image) (scope: Launch.Root) (pages: int) (refund: unit -> unit) : Launch.Instance option =
            match build gate scope required route extraSlots image pages refund with
            | None -> None
            | Some child ->
                started.[0] <- Some child
                Some { Cancel = (fun () -> requestStop child)
                       Retired = (fun () -> child.Closed) }
        // Reserve every free page, so that the root cannot promise them again.
        let run (image: Image) (scope: Launch.Root) : Launch.Instance option =
            let free = (Launch.available scope).Pages
            let pages = free - outsidePages required extraSlots
            if pages < startPages image required then None
            else
                match Launch.reservePages scope free with
                | None -> None
                | Some refund ->
                    let entered : bool[] = [| false |]
                    let begin_ () : Launch.Instance option =
                        entered.[0] <- true
                        construct image scope pages refund
                    let scheduled = Launch.schedule scope begin_
                    // Not entered: there was no thread slot. Otherwise build has
                    // taken over the refund; if it threw, the pages stay reserved.
                    if not entered.[0] then refund ()
                    scheduled
        let launcher : Launch.Launcher<Image> = { Isolation = 1; Start = run }
        let program : Launch.Program<Image> =
            { Image = { Code = code; Entry = entry; Grant = grant; GrantLength = length }
              Needs = Array.map (fun role -> ({ Role = role; Optional = false } : Launch.Need)) required
              MinimumIsolation = 1 }
        let launched = Launch.launch launcher program root
        match started.[0] with
        | Some child when launched.IsSome && not child.Closed -> Some child
        | Some child ->
            release child
            None
        | None ->
            revokeRoot root
            None

let private word (bytes: byte[]) (index: int) : int =
    let at = 4 * index
    int bytes.[at]
    ||| (int bytes.[at + 1] <<< 8)
    ||| (int bytes.[at + 2] <<< 16)
    ||| (int bytes.[at + 3] <<< 24)

let private startRbu (gate: Ring3Gate) (root: Launch.Root) (rbu: byte[]) (required: Environment.Role[])
                     (grant: FrozenBuf) (route: Route option) (extraSlots: int) : Child option =
    // The size is checked before the code is copied out.
    if rbu.Length <= imageHeader || rbu.Length > imageHeader + maxCodeBytes || word rbu 0 <> imageMagic || word rbu 1 <> imageVersion ||
       word rbu 2 <> rbu.Length - imageHeader then
        revokeRoot root
        None
    else
        // startAt checks the entry offset against the code.
        startAt gate root (Array.sub rbu imageHeader (rbu.Length - imageHeader)) (word rbu 3) required grant route extraSlots

// ---- public interface -------------------------------------------------------

/// Start raw position-independent code at its first byte. The grant is copied,
/// so the caller keeps it; noFrozenBuf means none.
let start (gate: Ring3Gate) (root: Launch.Root) (code: byte[]) (required: Environment.Role[])
          (grant: FrozenBuf) : Child option =
    startAt gate root code 0 required grant None 0

/// Start an RBU1 image: magic, version, code length and entry offset as
/// little-endian int32, then code that fills the rest exactly.
let startImage (gate: Ring3Gate) (root: Launch.Root) (rbu: byte[]) (required: Environment.Role[])
               (grant: FrozenBuf) : Child option =
    startRbu gate root rbu required grant None 0

/// startImage with a route for EnvProcessLink and pages set aside for extraSlots
/// more links. Required roles and extra slots together are at most 15.
let startRouted (gate: Ring3Gate) (root: Launch.Root) (rbu: byte[]) (required: Environment.Role[])
                (grant: FrozenBuf) (route: Route) (extraSlots: int) : Child option =
    startRbu gate root rbu required grant (Some route) extraSlots

/// Start the userspace image of a signature-checked OS generation, which the
/// caller still owns and must close.
let startGeneration (gate: Ring3Gate) (root: Launch.Root) (generation: InstalledDeployment.OsGeneration)
                    (required: Environment.Role[]) (grant: FrozenBuf) : Child option =
    match GenerationLoader.userspace generation with
    | Some (_, rbu) -> startImage gate root rbu required grant
    | None ->
        revokeRoot root
        None

// Record why ring 3 stopped. True when the child cannot continue: every syscall
// except a memory call is terminal, exit or not.
let private ended (child: Child) (stop: UserProcess.UserProcessStop) : bool =
    match stop with
    | UserProcess.UserProcessStop.Preempted -> false
    | UserProcess.UserProcessStop.SyscallReturn _ ->
        child.Traps <- child.Traps + 1
        not child.Served
    | UserProcess.UserProcessStop.Faulted (vector, _, _) ->
        child.Fault <- vector
        // Negative vectors are host refusals, not guest traps.
        if vector >= 0 then child.Traps <- child.Traps + 1
        true
    | UserProcess.UserProcessStop.Exited _ | UserProcess.UserProcessStop.Killed -> true

// One step. Without a slice length it runs the default slice, unmetered.
let private advance (child: Child) (slice: int64 option) : struct (bool * int64) =
    if child.Closed then
        // Launch may have cancelled the instance without revoking the root.
        revokeRoot child.Root
        struct (false, 0L)
    elif child.Stepping || child.Closing || not (onBsp ()) then
        // Closing here means a callback of the teardown, which has not finished.
        struct (true, 0L)
    else
        child.Stepping <- true
        let mutable spent = 0L
        // A pump can revoke the root synchronously, through a provider or a route.
        // Stepping is set, so the Cancel only sets StopRequested and never closes
        // the links under the pump. release does that below.
        let runnable () = not child.StopRequested && Launch.active child.Root
        let mutable live = runnable ()
        if live then live <- EnvProcessLink.pump child.Links && runnable ()
        if live then
            child.Served <- false
            let onSyscall : UserProcess.SyscallHandler =
                fun rax rdi rsi rdx r10 r8 r9 ->
                    if rax = memorySyscall then
                        child.Served <- true
                        EnvMemory.call child.Memory rdi rsi rdx r10 r8
                    else
                        match UserProcess.dispatchSmpSyscall child.Process None rax rdi rsi rdx r10 r8 r9 with
                        | Some ret ->
                            child.Served <- true
                            ret
                        | None ->
                            // The mask keeps a guest from reporting -1, "still running".
                            if rax = exitSyscall then child.Status <- int (rdi &&& 0x7FFFFFFFL)
                            0L
            let stop =
                match slice with
                | None -> UserProcess.resumeSliceWithGate child.Gate child.Process onSyscall
                | Some us ->
                    let struct (metered, elapsed) =
                        UserProcess.resumeMeteredSliceWithGate child.Gate child.Process onSyscall us
                    spent <- elapsed
                    metered
            let finished = ended child stop
            let linked = EnvProcessLink.pump child.Links
            live <- linked && not finished && runnable ()
        child.Stepping <- false
        if not live then release child
        struct (live, spent)

/// Forward messages, run at most one time slice, and forward again, so that
/// messages sent just before an exit still arrive. False once the child has
/// ended and its resources are gone. Never yields; the caller decides when to.
let step (child: Child) : bool =
    let struct (live, _) = advance child None
    live

/// step with a slice of at most us microseconds, 1 to 10000. Also returns the
/// TSC cycles that passed in ring 3, including in the step that ends the child.
/// A slice out of range ends the child with fault -1.
let stepMetered (child: Child) (us: int64) : struct (bool * int64) =
    advance child (Some us)

/// Vector of the fault that ended the child (6 = #UD), or 0. A divide error is
/// vector 0 too; it shows as an ended child with one trap and status -1.
let fault (child: Child) : int = child.Fault

/// Syscalls, memory calls included, and CPU exceptions taken so far; timer stops
/// are not counted.
let traps (child: Child) : int = child.Traps

/// Exit status, or -1 while running or if the child ended without an exit.
let status (child: Child) : int = child.Status

/// Stop the child and consume its root. Idempotent. During a step it takes
/// effect when that step ends.
let cancel (child: Child) : unit =
    requestStop child
    if child.Closed then revokeRoot child.Root
