[<AutoOpen>]
module Usermode

open UmSection

let private umStackVa = umUserWindowBase + 0x3FF00000L<userva>
let private faultStackEnd = umStackVa - 65536L<userva>
let private umSharedVa = umUserWindowBase + 0x10000L<userva>
let private umExchangeVa = umUserWindowBase + 0x30000L<userva>
let private engineDiskVa = umUserWindowBase + 0x35000L<userva>
let private engineWaveVa = umUserWindowBase + 0x36000L<userva>
// The file window, at most 2 MiB and 12 KiB: all of page directory entry 1 and the
// first three pages of entry 2. No image page can lie there, as an image leaves
// 0x200000 to 0xE00000 free, and engineShared lends both entries to every child root.
let private engineFileVa = umUserWindowBase + 0x200000L<userva>

// Each PT_LOAD receives zeroed physical pages; the kernel copies through
// their kernel aliases, never dereferencing an ELF virtual address.
let private umLoadSegment (root: KPtr) (elf: KPtr) (fileOff: int64) (va: int64)
                          (fileSize: int64) (memSize: int64) (flags: int64) : bool =
    let mutable at = va &&& ~~~4095L
    let last = (va + memSize + 4095L) &&& ~~~4095L
    let mutable ok = true
    while at < last && ok do
        let page = umTryNewPage ()
        if page = kptrNull then ok <- false
        elif not (umTryMapUserPage root (at * 1L<userva>) (paddrOfKva page) flags) then
            pageFreeK page
            ok <- false
        else
            let lo = max at va
            let hi = min (at + 4096L) (va + fileSize)
            if hi > lo then
                let src = kAddL elf ((fileOff + lo - va) * 1L<bytes>)
                let dst = kAdd page (int (lo - at) * 1<bytes>)
                kCopy dst src (int (hi - lo) * 1<bytes>)
            at <- at + 4096L
    ok

// Only kernel-bundled ET_EXEC images are accepted. On failure the caller
// destroys the private root, including any segments already installed.
let internal umLoadElfBelow (limit: UserVa) (root: KPtr) (elf: KPtr) (length: int<bytes>) dataFlags : UserVa =
    let len = int64 length
    if len < 64L || kRd32 elf 0<bytes> <> 0x464C457F || kRd8 elf 4<bytes> <> 2 ||
       kRd8 elf 5<bytes> <> 1 || kRd16 elf 16<bytes> <> 2 || kRd16 elf 18<bytes> <> 62 then
        0L<userva>
    else
        let entry = kRd64 elf 24<bytes>
        let phoff = kRd64 elf 32<bytes>
        let entsize = int64 (kRd16 elf 54<bytes>)
        let count = int64 (kRd16 elf 56<bytes>)
        if phoff < 0L || entsize < 56L || phoff > len || count > (len - phoff) / entsize then
            0L<userva>
        else
            let mutable i = 0L
            let mutable valid = true
            let mutable hasEntry = false
            while i < count && valid do
                let ph = kAddL elf ((phoff + i * entsize) * 1L<bytes>)
                let kind = kRd32 ph 0<bytes>
                if kind = 2 || kind = 3 then valid <- false // PT_DYNAMIC or PT_INTERP
                elif kind = 1 then
                    let pf = kRd32 ph 4<bytes>
                    let off = kRd64 ph 8<bytes>
                    let va = kRd64 ph 16<bytes>
                    let filesz = kRd64 ph 32<bytes>
                    let memsz = kRd64 ph 40<bytes>
                    // Keep ELF pages below the reserved IPC and stack addresses.
                    if off < 0L || filesz < 0L || memsz < filesz || off > len || filesz > len - off ||
                       va < int64 umUserWindowBase || va >= int64 limit ||
                       memsz > int64 limit - va then
                        valid <- false
                    elif memsz <> 0L then
                        let flags = if pf &&& 1 <> 0 then 5L elif pf &&& 2 <> 0 then dataFlags else dataFlags &&& ~~~2L
                        valid <- pf &&& 3 <> 3 && umLoadSegment root elf off va filesz memsz flags
                        if pf &&& 1 <> 0 && entry >= va && entry < va + memsz then hasEntry <- true
                i <- i + 1L
            if valid && hasEntry then entry * 1L<userva> else 0L<userva>

let private umLoadElf root elf length dataFlags =
    umLoadElfBelow umSharedVa root elf length dataFlags

// The host proc receives this explicit root; all mutable ring-3 data lives
// outside both the boot heap and the host proc's moving heap.
// A local slot number is never an endpoint token. Only the host that
// received a grant can invoke it; bindings are sealed before publication.
type UmCall = { Send: SendEndpoint; Receive: RecvEndpoint }
type UmSlots = private {
    Exchange: KPtr; Outputs: SendEndpoint[]; Call: UmCall option; Native: NtSession.View option
    Graphics: GpuPort; Renderer: Render.Port option; Sections: UmSection.Target option
    // Pager selects the demand-paging root. It grants no process creation;
    // only the owner's explicit supervision lease does.
    Pager: bool; Supervision: UserProcess.SupervisionLease option
    // Supervisor-only page shared with the pager for one render request. It is
    // never mapped in a guest root; the pager frees it after joining the host.
    Staging: KPtr }
type UmHost =
    { State: KPtr; Root: KPtr; Shared: KPtr; Gate: Ring3Gate; OwnsRoot: bool
      WorkerImage: KPtr; Report: SendEndpoint; Slots: UmSlots option; DataFlags: int64; Storm: int }

let private umEmit (slots: UmSlots) (offset: int64) (length: int64) =
    // One 12-byte record: local slot, payload size, nonnegative word.
    // The producer is stopped on this syscall. Its exchange frame is
    // private, so no other thread can change the record during validation.
    if length <> 12L || offset < 0L || offset > int64 pageBytes - length || offset &&& 3L <> 0L then -22L
    else
        let p = kAdd slots.Exchange (int offset * 1<bytes>)
        let slot = kRd32 p 0<bytes>
        let size = kRd32 p 4<bytes>
        if size <> 4 then -22L
        elif slot < 0 || slot >= slots.Outputs.Length then -1L
        else
            let value = kRd32 p 8<bytes>
            if value < 0 then -22L
            else
                let result = endpointTrySend slots.Outputs.[slot] value
                if result = 1 then 0L elif result = ENDPOINT_CLOSED then -32L else -11L
// Test-only scalar request/reply. No guest pointer, slot lookup by name or
// access to endpoint control rights. A lost reply retires this session.
let private umCall (port: UmCall) word =
    if word < 0L || word > 0x7FFFFFFFL then -22L
    elif endpointTrySend port.Send (int word) <> 1 then -32L
    else
        let reply = syncUntil (endpointRecvEvent port.Receive) (deadlineInMs 30000L<ms>)
        if reply >= 0 then int64 reply
        else
            endpointCloseSend port.Send |> ignore
            endpointCloseRecv port.Receive |> ignore
            -32L

let umNativeTurnsOff = 1216<bytes>
let umNativePreemptsOff = 1224<bytes>
let private umNativeFaultOff = 1232<bytes>
let private faultAddress = 1248<bytes>
let private faultError = 1256<bytes>

let internal umPageFault state =
    if kRd64 state umNativeFaultOff <> 14L then None
    else Some (struct (kRd64 state faultAddress, kRd64 state faultError))

// A continuation belongs to one stopped host, never to the component.
// Preserve GPRs, CR3 and the entire user FXSAVE image across a local upcall.
let private suspended state = kAdd state 2048<bytes>
let private currentRoot (h: UmHost) =
    match h.Slots with
    | Some { Pager = true; Sections = Some target } -> UmSection.activeRoot target
    | _ -> h.Root

let private mappedForFault (h: UmHost) =
    let slot = umLeafSlot (currentRoot h) (kRd64 h.State faultAddress * 1L<userva>)
    let flags = umLoan ||| umNx ||| 5L ||| (kRd64 h.State faultError &&& 2L)
    slot <> kptrNull && kRd64 slot 0<bytes> &&& flags = flags

// Demand-mapped PE images occupy two disjoint page intervals of PML4[1],
// plus an optional 2 MiB fixed-base Win64 EXE window at 0x140000000 in PML4[0]
// (pseudo-pages 0x3fc00..0x3fdff, fitting inside 18-bit page tags).
let private fixedExePageStart = 0x3fc00L
let private fixedExePageEnd = 0x3fe00L
let private fixedExeUnitStart = 0x3fc0
let private fixedExeUnitEnd = 0x3fe0

let private engineImageVa (page: int64) : UserVa =
    if page >= fixedExePageStart && page < fixedExePageEnd then
        (pageFixedExeBase + (page - fixedExePageStart) * 4096L) * 1L<userva>
    else
        umUserWindowBase + page * 4096L<userva>

let private enginePageOfVa (address: UserVa) : int64 =
    if pageFixedExeContains (int64 address) then
        fixedExePageStart + ((int64 address - pageFixedExeBase) >>> 12)
    else
        int64 (address - umUserWindowBase) / int64 pageBytes

let private engineImagePage (page: int64) =
    (page >= 0x1900L && page < 0x4000L) ||
    (page >= 0x10200L && page < 0x3fc00L) ||
    (pageFixedExeActive () && page >= fixedExePageStart && page < fixedExePageEnd)

// Ask the owner for one admitted image page. The reply is not trusted: the
// exact leaf must now permit the access.
let private retryImage root port (address: UserVa) err =
    let page = enginePageOfVa address
    if not (engineImagePage page) || (err <> 4L && err <> 6L && err <> 20L) then false
    elif umCall port (0x50000000L ||| (err <<< 18) ||| page) <> 0L then false
    else
        let leaf = umLeafSlot root address
        let pte = if leaf = kptrNull then 0L else kRd64 leaf 0<bytes>
        let need = 5L ||| (err &&& 2L)
        pte &&& need = need && (err <> 20L || pte &&& (umNx ||| 2L) = 0L)

// 0: fatal, 1: owner installed a mapping, 2: run a local resolver.
// Image faults are resolved only by the external owner; the component
// cannot manufacture the high-bit fault records or grant itself execute.
let private retryPage (h: UmHost) =
    match h.Slots with
    | Some { Pager = true; Call = Some port; Sections = Some _ } ->
        let err = kRd64 h.State faultError
        let address = kRd64 h.State faultAddress * 1L<userva>
        let delta = address - UmSection.apertureBase
        let imagePage = enginePageOfVa address
        if NtSparse.contains (int64 address) then
            // Nonpresent data read (4), data write (6), or instruction fetch (20 = 0x14, V8 JIT RX/RWX).
            // The reply is not trusted: the exact leaf must now permit the access.
            let spPage = (int64 address - 0x8100000000L) >>> 12
            let spBank = int (spPage >>> 24)
            let spOp = if spBank = 0 then 0x25000000L else int64 (0x28 + spBank) <<< 24
            if err <> 4L && err <> 6L && err <> 20L then 0
            elif umCall port (spOp ||| (spPage &&& 0xffffffL)) <> 0L then 0
            else
                let leaf = umLeafSlot (currentRoot h) address
                let pte = if leaf = kptrNull then 0L else kRd64 leaf 0<bytes>
                let need = 5L ||| (err &&& 2L)
                if pte &&& need = need && (err <> 20L || pte &&& umNx = 0L) then 1 else 0
        elif NtSparse.containsLow (int64 address) then
            if err <> 4L && err <> 6L then 0
            elif umCall port (0x25800000L ||| ((int64 address - pageLowBase) >>> 12)) <> 0L then 0
            else
                let leaf = umLeafSlot (currentRoot h) address
                let need = umNx ||| 5L ||| (err &&& 2L)
                if leaf <> kptrNull && kRd64 leaf 0<bytes> &&& need = need then 1 else 0
        elif engineImagePage imagePage then
            if retryImage (currentRoot h) port address err then 1 else 0
        // 7 is a write to a present page, which may be copy-on-write.
        elif (err <> 4L && err <> 6L && err <> 7L) || address < UmSection.apertureBase ||
           delta >= int64 UmSection.apertureSize * 1L<userva> then 0
        else
            let page = int64 delta / int64 pageBytes
            let request = 0x40000000L ||| ((err &&& 2L) <<< 16) ||| page
            match umCall port request with
            | 0L when mappedForFault h -> 1
            | 2L ->
                fpuSyncToMemory h.State
                kCopy (suspended h.State) h.State 688<bytes>
                kWr64 h.State 128<bytes> (int64 umUserWindowBase + 0x20080L)
                kWr64 h.State 136<bytes> 0x202L
                kWr64 h.State 56<bytes> (int64 faultStackEnd - 8L)
                kWr64 h.State 40<bytes> (int64 address)
                kWr64 h.State 32<bytes> ((err &&& 2L) >>> 1)
                2
            | _ -> 0
    | _ -> 0

let private umImagePages (length: int) = (length + int pageBytes - 1) / int pageBytes

let private umCopyImage (blob: int[]) : KPtr =
    let elf = pageAllocContiguousK (umImagePages blob.Length)
    if elf = kptrNull then kernelPanic "ring-3 ELF allocation failed"
    for i in 0 .. blob.Length - 1 do kWr8 elf (i * 1<bytes>) blob.[i]
    elf

let private umFreeImage (elf: KPtr) (length: int) =
    for i in 0 .. umImagePages length - 1 do pageFreeK (kAdd elf (i * pageBytes))

// Simulate the SysV function-entry alignment, with a zero return slot.
let private umStackTop = int64 umStackVa + int64 pageBytes - 8L

// opt/fsc/nt-metrics, read once at boot: a fw_cfg lookup is not safe against
// another one. Constant from then on; every counter belongs to one engine host.
let mutable private ntWaitProfileRequested = false
let mutable private ntMetricsRequested = false
// opt/fsc/supervision-pair, read once at boot for the same reason.
let mutable private supervisionPairRequested = false
// opt/fsc/supervision-withdraw, likewise. The two fixtures exclude each other.
let mutable private supervisionWithdrawRequested = false

// Call after procInit has installed the timer gate and before starting APs.
let usermodeInit requireNx storm qualify =
    if ArchHw.isArm64 then
        let gateState = umNewTable ()
        let gate = ring3Install gateState procTimerCounter
        if fwcfgFind "opt/fsc/engine-screen" <> 0 then NtSparse.enable ()
        if fwcfgFind "opt/fsc/nt-wait-profile" <> 0 then ntWaitProfileRequested <- true
        if fwcfgFind "opt/fsc/nt-metrics" <> 0 then ntMetricsRequested <- true
        { State = kptrNull; Root = kptrNull; Shared = kptrNull; Gate = gate; OwnsRoot = false
          WorkerImage = kptrNull; Report = 0L<sendendpoint>; Slots = None; DataFlags = 7L ||| umNx; Storm = storm }
    else
    let probe = cpuIdOpen ()
    let nx = (cpuIdQuery probe 0x80000000u 0u).Eax >= 0x80000001u &&
             (cpuIdQuery probe 0x80000001u 0u).Edx &&& 0x100000u <> 0u
    cpuIdClose probe
    if nx then hwWriteMsr 0xC0000080 (hwReadMsr 0xC0000080 ||| 0x800L)
    let enabled = nx && hwReadMsr 0xC0000080 &&& 0x800L <> 0L
    if requireNx && not enabled then kernelPanic "component images require NX"
    let dataFlags = if enabled then 7L ||| umNx else 7L
    let gateState = umNewTable ()
    let gate = ring3Install gateState procTimerCounter
    if fwcfgFind "opt/fsc/supervision-ap" <> 0 || fwcfgFind "opt/fsc/smp-ring3" <> 0 then
        supervisionApEnable gate
    idtSetIst 8<vector> 1
    // Before any root exists, so every root is created with the same layout.
    if fwcfgFind "opt/fsc/engine-screen" <> 0 then NtSparse.enable ()
    if fwcfgFind "opt/fsc/nt-wait-profile" <> 0 then ntWaitProfileRequested <- true
    if fwcfgFind "opt/fsc/nt-metrics" <> 0 then ntMetricsRequested <- true
    if fwcfgFind "opt/fsc/supervision-pair" <> 0 then supervisionPairRequested <- true
    if fwcfgFind "opt/fsc/supervision-withdraw" <> 0 then supervisionWithdrawRequested <- true
    if not qualify then
        { State = kptrNull; Root = kptrNull; Shared = kptrNull; Gate = gate; OwnsRoot = false
          WorkerImage = kptrNull; Report = 0L<sendendpoint>; Slots = None; DataFlags = dataFlags; Storm = storm }
    else
        let state = umNewTable ()
        let root = umCreateAddressSpace ()
        let stack = umNewTable ()
        let shared = umNewTable ()
        let elf = umCopyImage helloElf
        let entry = umLoadElf root elf (helloElfLen * 1<bytes>) dataFlags
        umFreeImage elf helloElfLen
        if entry = 0L<userva> then kernelPanic "ring-3 ELF load failed"
        umMapUserPage root umStackVa (paddrOfKva stack) dataFlags
        umMapUserPage root umSharedVa (paddrOfKva shared) dataFlags
        kWr8 shared 0<bytes> 0x69
        kWr8 shared 1<bytes> 0x70
        kWr8 shared 2<bytes> 0x63
        kWr8 shared 3<bytes> 0x21
        kWr8 shared 4<bytes> 10
        umInitState state (paddrOfKva root) entry umStackTop 0L
        { State = state; Root = root; Shared = shared; Gate = gate; OwnsRoot = false
          WorkerImage = umCopyImage workerElf; Report = 0L<sendendpoint>; Slots = None; DataFlags = dataFlags; Storm = storm }

let private umNativeOutput (shared: KPtr) (arg: int64) =
    if arg = 0xFFL && shared <> kptrNull then
        let mutable i = 128<bytes>
        let mutable c = kRd8 shared i
        while i < pageBytes && c <> 0 do
            putcSerial c
            i <- i + 1<bytes>
            if i < pageBytes then c <- kRd8 shared i
    else putcSerial (int (arg &&& 0xFFL))

// A subordinate root borrows whole executive tables as well as image
// leaves. Never charge them again, or descend through a borrowed PDE.
let rec private ntOwnedPages table level =
    let mutable total = 1
    for i = 0 to 511 do
        let entry = kRd64 table (i * 8<bytes>)
        if entry &&& (umLoan ||| 5L) = 5L then
            if level > 1 then
                let child = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
                total <- total + ntOwnedPages child (level - 1)
            else total <- total + 1
    total

let private ntChangePage root va protection =
    let slot = umLeafSlot root va
    if slot = kptrNull then kernelPanic "NT missing private table"
    let entry = kRd64 slot 0<bytes>
    if entry &&& (umLoan ||| 5L) <> 5L then kernelPanic "NT missing private frame"
    if protection = 0 then
        kWr64 slot 0<bytes> 0L
        pcidFlushSpaceVa root (int64 va)
        pageFreeK (kvaOfPaddr (paddrOf (entry &&& umPageAddressMask)))
    else
        kWr64 slot 0<bytes> (if protection = NtPrivate.pageReadWrite then entry ||| 2L else entry &&& ~~~2L)
        pcidFlushSpaceVa root (int64 va)

// A reservation need not have backing. Commit missing pages first; rollback
// never tears down existing mappings on a repeated or partial commit.
let private ntApplyPages root arena plan =
    let count = if NtPrivate.needsMapping plan then NtPrivate.planPages plan else 0
    let mutable donePages = 0
    let mutable ok = true
    while ok && donePages < count do
        let change = NtPrivate.planPage plan donePages
        if change.Before = 0 && change.After <> 0 then
            let page = umTryNewPage ()
            let access = if change.After = NtPrivate.pageReadWrite then 7L else 5L
            if page = kptrNull then ok <- false
            elif not (umTryMapUserPage root change.Address (paddrOfKva page) (umNx ||| access)) then
                pageFreeK page
                ok <- false
        elif change.Before <> change.After then ntChangePage root change.Address change.After
        if ok then donePages <- donePages + 1
    if not ok then
        for i = 0 to donePages - 1 do
            let change = NtPrivate.planPage plan i
            if change.Before = 0 && change.After <> 0 then ntChangePage root change.Address 0
    elif not (NtPrivate.apply arena plan) then kernelPanic "NT private arena changed while stopped"
    ok

let private ntVm (h: UmHost) (view: NtSession.View) op =
    let addr = kRd64 h.State 32<bytes> * 1L<userva>
    let length = kRd64 h.State 24<bytes>
    let prot = kRd64 h.State 64<bytes>
    let arena = view.Arena
    let size = int length * 1<bytes>
    let struct (status, planned) =
        if length < 0L || length > int64 NtPrivate.arenaSize then struct (NtStatus.invalidParameter, None)
        elif op = 1L && addr = 0L<userva> && prot = 4L then NtPrivate.planAllocate arena addr size 0x3000 4
        elif op = 2L && (prot = 2L || prot = 4L) then NtPrivate.planProtect arena addr size (int prot)
        elif op = 3L && prot = 0L then NtPrivate.planRelease arena addr size
        else struct (NtStatus.invalidParameter, None)
    match planned with
    | None -> u32ToI64 (int status)
    | Some plan ->
        if not (ntApplyPages h.Root arena plan) then u32ToI64 (int NtStatus.noResources)
        else
            let output =
                if op = 1L then 1 + int (NtPrivate.planBase plan - NtPrivate.arenaBase) / int pageBytes
                elif op = 2L then NtPrivate.planOldProtection plan
                else 0
            int64 output <<< 32

// Resolve one bounded, private Win64 argument while its sole thread is
// stopped. Never resolve a supervisor mapping, loan, or cross-page field.
let private ntArg root (address: int64) (size: int<bytes>) =
    let off = int (address &&& 4095L) * 1<bytes>
    if address < int64 umUserWindowBase || address >= int64 umStackVa + int64 pageBytes ||
       size > pageBytes - off then kptrNull
    else
        let slot = umLeafSlot root (address * 1L<userva>)
        let pte = if kIsNull slot then 0L else kRd64 slot 0<bytes>
        if pte &&& (umLoan ||| umNx ||| 7L) <> (umNx ||| 7L) then kptrNull
        else kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) off

// INT 2D is not a user-callable IDT gate here. Only the NT personality
// consumes the AMD64 DebugService PRINT sequence and its trailing INT3.
let private ntDebugPrint (h: UmHost) =
    let pc = kRd64 h.State 128<bytes>
    let size = kRd64 h.State 24<bytes>
    if pc < int64 umUserWindowBase || pc >= int64 umStackVa || pc &&& 4095L > 4093L ||
       kRd64 h.State 0<bytes> <> 1L || size < 0L || size > 512L then false
    else
        let slot = umLeafSlot h.Root (pc * 1L<userva>)
        let pte = if kIsNull slot then 0L else kRd64 slot 0<bytes>
        if pte &&& (umNx ||| 7L) <> 5L then false
        else
            let op = kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) (int (pc &&& 4095L) * 1<bytes>)
            if kRd16 op 0<bytes> <> 0x2dcd || kRd8 op 2<bytes> <> 0xcc then false
            else
                let address = kRd64 h.State 16<bytes>
                let mutable valid = true
                putS "[NT-DBG] "
                for i = 0 to int size - 1 do
                    let p = ntArg h.Root (address + int64 i) 1<bytes>
                    if kIsNull p then valid <- false
                    elif valid then
                        let ch = kRd8 p 0<bytes>
                        if ch >= 32 && ch < 127 then putc ch
                nl ()
                kWr64 h.State 0<bytes> (if valid then 0L else 0xc0000005L)
                kWr64 h.State 128<bytes> (pc + 3L)
                true

// The NT5 table is local to this launch, not a machine-wide syscall namespace.
// The AMD64 syscall veneer leaves the first argument in R10, not RCX.
let private ntBasicInfo (view: NtSession.View) info =
    kZero info 64<bytes>
    kWr32 info 8<bytes> (int pageBytes)
    let pages = NtPrivate.capacity view.Arena / pageBytes
    kWr32 info 12<bytes> pages
    kWr32 info 20<bytes> (pages - 1)
    kWr32 info 24<bytes> 65536
    kWr64 info 32<bytes> (int64 umUserWindowBase)
    kWr64 info 40<bytes> (int64 umStackVa + int64 pageBytes - 1L)
    kWr64 info 48<bytes> 1L
    kWr8 info 56<bytes> 1

// The hosted loader can change only the NX IAT pages of the pinned images.
// KERNEL32 and USER32 each span two pages; publish neither until both COW
// allocations have succeeded. No client thread runs while these PTEs change.
let private csrIatSpan offset =
    match offset with
    | 0x107e000L | 0x1439000L -> 8192L
    | 0x15000L | 0x180e000L | 0x182c000L | 0x14d9000L
    | 0xf8e000L | 0xfab000L | 0xff3000L | 0x125e000L | 0x12f3000L
    | 0x1315000L | 0x1397000L | 0x151a000L | 0x1528000L -> 4096L
    | _ -> 0L

let private ntSetDataAccess root page span writable =
    let first = umLeafSlot root (page * 1L<userva>)
    let last = if span = 4096L then first else umLeafSlot root ((page + 4096L) * 1L<userva>)
    let read slot = if kIsNull slot then 0L else kRd64 slot 0<bytes>
    let a = read first
    let b = read last
    let valid pte = pte &&& (umNx ||| 5L) = (umNx ||| 5L)
    if not (valid a && valid b) then int NtStatus.accessDenied
    else
        let prepare pte =
            let source = kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))
            if writable && pte &&& umLoan <> 0L then
                let copy = umTryNewPage ()
                if not (kIsNull copy) then kCopy copy source pageBytes
                copy
            else source
        let frame = prepare a
        let tail = if first = last || kIsNull frame then frame else prepare b
        if kIsNull tail then
            if not (kIsNull frame) && a &&& umLoan <> 0L then pageFreeK frame
            int NtStatus.noResources
        else
            let install slot pte data =
                let flags = if writable then 7L else 5L ||| (pte &&& umLoan)
                kWr64 slot 0<bytes> (int64 (paddrOfKva data) ||| umNx ||| flags)
            install first a frame
            if first <> last then install last b tail
            pcidFlushSpaceRange root page (int ((span + 4095L) / 4096L))
            0

// Ring-3 userland per-page image protection (0=RO, 1=RW, 2=RX, 3=RWX).
// Always CoW-privatizes loaned template frames before enabling write so
// shared .text / .rdata frames remain strictly immutable across processes.
let private ntSetImagePageAccess root (va: UserVa) perm =
    let slot = umLeafSlot root va
    if kIsNull slot then false
    else
        let pte = kRd64 slot 0<bytes>
        if pte &&& 5L <> 5L then false
        else
            let writable = perm = 1 || perm = 3
            let exec = perm = 2 || perm = 3
            let nx = if exec then 0L else umNx
            if writable && pte &&& umLoan <> 0L then
                let source = kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))
                let copy = umTryNewPage ()
                if kIsNull copy then false
                else
                    kCopy copy source pageBytes
                    kWr64 slot 0<bytes> (int64 (paddrOfKva copy) ||| nx ||| 7L)
                    pcidFlushSpaceVa root (int64 va)
                    true
            else
                let phys = pte &&& umPageAddressMask
                let loan = pte &&& umLoan
                let flags = if writable then 7L else 5L
                kWr64 slot 0<bytes> (phys ||| nx ||| flags ||| loan)
                pcidFlushSpaceVa root (int64 va)
                true

let private ntProtectImage root page span writable address length old =
    let slot = umLeafSlot root (page * 1L<userva>)
    let a = if kIsNull slot then 0L else kRd64 slot 0<bytes>
    let status = ntSetDataAccess root page span writable
    if status = 0 then
        kWr64 address 0<bytes> page
        kWr64 length 0<bytes> span
        kWr32 old 0<bytes> (if a &&& 2L <> 0L then 4 else 2)
    u32ToI64 status

let private ntUpstream (h: UmHost) (view: NtSession.View) nr csr =
    let reg off = kRd64 h.State off
    let first = reg 80<bytes>
    let second = reg 24<bytes>
    let third = reg 64<bytes>
    let fourth = reg 72<bytes>
    let invalid = u32ToI64 (int NtStatus.invalidParameter)
    let fault = 0xc0000005L
    let stack off = ntArg h.Root (reg 56<bytes> + off) 8<bytes>
    match nr with
    | 181L when int first = 0 ->
        let info = ntArg h.Root second 64<bytes>
        if int third <> 64 then 0xc0000004L
        elif kIsNull info then fault
        else
            let dest = fourth
            let length = ntArg h.Root dest 4<bytes>
            if dest <> 0L && kIsNull length then fault
            else
                ntBasicInfo view info
                if dest <> 0L then kWr32 length 0<bytes> 64
                0L
    | 150L | 164L ->
        let language = ntArg h.Root first 2<bytes>
        if kIsNull language then fault
        else
            kWr16 language 0<bytes> 0x409
            0L
    | 299L | 300L ->
        // Pinned NLS sections are supplied by the composer, never opened
        // by pathname or looked up in a machine-wide section namespace.
        let struct (offset, length) =
            if nr = 299L then struct (0xe60000L<userva>, 795254<bytes>)
            else
                match int first, int second with
                | 9, 0 -> struct (0x1a00000L<userva>, 3396708<bytes>)
                | 10, 0 -> struct (0xe50000L<userva>, 5654<bytes>)
                | 11, 1252 -> struct (0xe10000L<userva>, 66082<bytes>)
                | 11, 437 -> struct (0xe30000L<userva>, 66594<bytes>)
                | 11, 20127 -> struct (0x1e10000L<userva>, 66082<bytes>)
                | 12, 1 -> struct (0x1e00000L<userva>, 60706<bytes>)
                | _ -> struct (0L<userva>, 0<bytes>)
        let addr = umUserWindowBase + offset
        let out = ntArg h.Root (if nr = 299L then first else fourth) 8<bytes>
        let lcid = ntArg h.Root second 4<bytes>
        let sp = stack 40L
        let size = if nr = 299L then ntArg h.Root third 8<bytes>
                   elif kIsNull sp then kptrNull else ntArg h.Root (kRd64 sp 0<bytes>) 8<bytes>
        let mutable granted = length > 0<bytes>
        let mutable i = 0<bytes>
        while granted && i < length do
            let leaf = umLeafSlot h.Root (addr + int64 i * 1L<userva>)
            granted <- not (kIsNull leaf) && kRd64 leaf 0<bytes> &&& (umNx ||| umLoan ||| 7L) = (umNx ||| umLoan ||| 5L)
            i <- i + pageBytes
        if not granted then u32ToI64 (int NtStatus.nameNotFound)
        elif kIsNull out || kIsNull size || (nr = 299L && kIsNull lcid) then fault
        else
            kWr64 out 0<bytes> (int64 addr)
            kWr64 size 0<bytes> (int64 length)
            if nr = 299L then kWr32 lcid 0<bytes> 0x409
            0L
    | 149L ->
        let out = ntArg h.Root second 4<bytes>
        if kIsNull out then fault
        else
            kWr32 out 0<bytes> 0x409
            0L
    | 18L | 87L when first = -1L ->
        let address = ntArg h.Root second 8<bytes>
        let length = ntArg h.Root (if nr = 18L then fourth else third) 8<bytes>
        let kind = stack 40L
        let prot = stack 48L
        if kIsNull address || kIsNull length then fault
        elif nr = 18L && (kIsNull kind || kIsNull prot || third <> 0L) then invalid
        else
            let addr = kRd64 address 0<bytes> * 1L<userva>
            let amount = kRd64 length 0<bytes>
            let size = int amount * 1<bytes>
            let struct (status, planned) =
                if amount < 0L || amount > int64 (NtPrivate.capacity view.Arena) then struct (NtStatus.invalidParameter, None)
                elif nr = 18L then
                    let flags = kRd32 kind 0<bytes>
                    let allocation = if flags = 0x1000 && int64 addr = 0L then 0x3000 else flags
                    NtPrivate.planAllocate view.Arena addr size allocation (kRd32 prot 0<bytes>)
                elif int fourth = 0x8000 then NtPrivate.planRelease view.Arena addr size
                else struct (NtStatus.invalidParameter, None)
            match planned with
            | None -> u32ToI64 (int status)
            | Some plan ->
                let start = int64 (NtPrivate.planBase plan)
                let stop = start + int64 (NtPrivate.planSize plan)
                let inside ptr = ptr >= start && ptr < stop
                if nr = 87L && (inside second || inside third) then invalid
                elif not (ntApplyPages h.Root view.Arena plan) then u32ToI64 (int NtStatus.noResources)
                else
                    kWr64 address 0<bytes> start
                    kWr64 length 0<bytes> (stop - start)
                    0L
    | 143L when first = -1L ->
        let address = ntArg h.Root second 8<bytes>
        let length = ntArg h.Root third 8<bytes>
        let prev = stack 40L
        if kIsNull address || kIsNull length || kIsNull prev then fault
        else
            let old = ntArg h.Root (kRd64 prev 0<bytes>) 4<bytes>
            let start = kRd64 address 0<bytes>
            let count = kRd64 length 0<bytes>
            let page = start &&& ~~~4095L
            let offset = page - int64 umUserWindowBase
            let allowed = if csr then csrIatSpan offset elif offset >= 0L && offset < 0x20000L then 4096L else 0L
            if kIsNull old then fault
            elif count <= 0L || count > allowed - (start - page) ||
                 (int fourth <> 4 && int fourth <> 2) then u32ToI64 (int NtStatus.accessDenied)
            else
                let span = if count <= 4096L - (start - page) then 4096L else 8192L
                ntProtectImage h.Root page span (int fourth = 4) address length old
    | 82L when first = -1L ->
        // x86 coherent instruction fetch; no writeable executable mappings.
        0L
    // This boot profile has no registry, namespace creation or token grant.
    | 36L | 43L -> u32ToI64 (int NtStatus.accessDenied)
    | 27L | 185L | 256L -> u32ToI64 (int NtStatus.invalidHandle)
    | 268L -> 0L // single-thread launch: no outstanding APC
    | 119L | 125L | 122L | 145L | 131L -> u32ToI64 (int NtStatus.nameNotFound)
    | 0x10070L ->
        putS "[NT-PERF] sample="; putd (int first); putS " cycles="; putdU second
        putS " count="; putd (int third); putS " ticks/us="; putd tscPerUs; nl ()
        0L
    | _ ->
        putS "[NT] unsupported service="; putd (int nr); nl ()
        0xc0000002L

let private sectionView (h: UmHost) (view: NtSession.View) nr arg arg2 =
    let va = umUserWindowBase + 0x40000L<userva>
    if nr = 0x68L then
        if not view.Open || arg <> NtSession.sectionToken || arg2 <> 6L || view.Frame = kptrNull then 0L
        elif umTryMapUserPage h.Root va (paddrOfKva view.Frame) (umNx ||| umLoan ||| 7L) then int64 va
        else 0L
    elif arg <> int64 va || view.Frame = kptrNull then int64 NtStatus.invalidParameter
    else
        let slot = umLeafSlot h.Root va
        if slot = kptrNull || kRd64 slot 0<bytes> &&& (umPageAddressMask ||| umLoan ||| 1L) <> (int64 (paddrOfKva view.Frame) ||| umLoan ||| 1L) then
            int64 NtStatus.invalidParameter
        else
            kWr64 slot 0<bytes> 0L
            pcidFlushSpaceVa h.Root (int64 va)
            0L

// Caller masks interrupts before computing the remaining slice. The CPU
// transition scratch is CPU-local; durable registers belong to each host.
// ring3Template executes SWAPGS on entry/exit, so user GS_BASE is staged in
// IA32_KERNEL_GS_BASE (0xC0000102) while kernel IA32_GS_BASE (0xC0000101)
// stays undisturbed on every core.
let private umResumeWithTls (gate: Ring3Gate) state (teb: UserVa) (fs: UserVa) remaining =
    let hasTeb = int64 teb <> 0L
    ring3EnterPrepared gate state
    let savedFs = hwReadMsr 0xC0000100
    hwWriteMsr 0xC0000100 (int64 fs)
    let savedKgs = hwReadMsr 0xC0000102
    hwWriteMsr 0xC0000102 (if hasTeb then int64 teb else 0L)
    procTimerArm remaining
    let reason = ring3Dispatch gate
    procTimerStop ()
    hwWriteMsr 0xC0000102 savedKgs
    hwWriteMsr 0xC0000100 savedFs
    ring3AfterDispatch gate state
    if reason = 3 then
        kWr64 state umNativeFaultOff (kRd64 gate.Ring3State umNativeFaultOff)
        kWr64 state faultAddress (kRd64 gate.Ring3State faultAddress)
        kWr64 state faultError (kRd64 gate.Ring3State faultError)
    reason

let private umResumeRing3 gate state hasTeb remaining =
    umResumeWithTls gate state (if hasTeb then NtSession.teb else 0L<userva>) 0L<userva> remaining

let private umCanonical va = va >= 0L && va < 0x800000000000L
let private umCompat32Va va = va >= 0L && va < 0x100000000L

/// Run one slice of a supervised component. The caller masks interrupts,
/// owns the state page, and has synchronized root's supervisor mappings.
/// Returns 1 (syscall), 2 (timer) or 3 (fault), with registers in state.
/// Preserves CS = 0x23 (32-bit WoW64 compat, validating RIP/RSP < 4 GiB) or CS = 0x33 (64-bit).
let umSupervisedSlice (gate: Ring3Gate) (state: KPtr) (root: KPtr) (gs: UserVa) (remaining: int64<tsc>) : int =
    let curCs = kRd64 state 144<bytes>
    let targetCs = if curCs = 0x23L then 0x23L else 0x33L
    let rip = kRd64 state 128<bytes>
    let rsp = kRd64 state 56<bytes>
    let addrOk =
        if targetCs = 0x23L then umCompat32Va rip && umCompat32Va rsp && umCanonical (int64 gs)
        else umCanonical rip && umCanonical rsp && umCanonical (int64 gs)
    // IRET or WRMSR would take a kernel fault on a noncanonical or out-of-range compat value.
    if not addrOk then
        kWr64 state umNativeFaultOff 13L
        3
    else
        // Only the arithmetic flags and DF are the component's to choose, as in
        // UserProcess. TF, AC and every system flag are stripped.
        kWr64 state 136<bytes> ((kRd64 state 136<bytes> &&& 0xCD5L) ||| 0x202L)
        kWr64 state 144<bytes> targetCs
        kWr64 state 152<bytes> 0x2BL
        ring3SetCr3 state (paddrOfKva root)
        let savedFs = hwReadMsr 0xC0000100
        hwWriteMsr 0xC0000100 0L
        let reason = umResumeWithTls gate state gs 0L<userva> remaining
        hwWriteMsr 0xC0000100 savedFs
        reason

// Page-directory indices of the user window. An engine child borrows the
// executive's tables; its application sees only the child's own ranges.
// Index 128 holds the executive's ring link: neither shared nor client.
let private engineShared index =
    index < 10 || (index >= 32 && index < 52) || (index >= 96 && index < 128) || index = 511
let private engineExtended index = index >= 129 && index < 510
let private engineClient index =
    (index >= 10 && index < 32) || (index >= 52 && index < 96) || engineExtended index

let private engineDirectory root =
    let pdpt = kvaOfPaddr (paddrOf (kRd64 root 8<bytes> &&& umPageAddressMask))
    kvaOfPaddr (paddrOf (kRd64 pdpt 0<bytes> &&& umPageAddressMask))

// A vacant, nonpresent PML4 entry counts the page tables added to the
// extended image range. Those tables live as long as the child root.
let private engineExtendedOff = 4080<bytes>

let private appLinkVa = 0x800c000000L<userva>
// The link's 35 pages share one page table, which only the link uses.
let private appLinkIndex = 0xc000000 >>> 21
let private engineLinkVa = 0x8010000000L<userva>
let private appFrameSize = 192L
// A desktop record appends the FXSAVE64 image to the legacy fields.
let private desktopFrameSize = 704L
let private desktopFxOff = 192<bytes>
let private stateFxOff = 176<bytes>
let private appThreadLimit = 128
// Live child roots of one engine, each of which may run one application.
let private engineChildLimit = 8
let private appRenderCall = 0x71000002L
// In that call's length: the batch only draws, so the caller does not wait for it.
let private renderDeferredBit = 0x100000000L
let private appTcpCall = 0x71000003L
let private appResourceCall = 0x71000004L
// Render one small batch without presenting, and return exactly what it read back.
let private appReadbackCall = 0x71000006L
let private readbackMaxCommands = 1024L
let private readbackMaxOutput = 262144L
// The application's bounded wait for a reply: RDI = 1 (park), RSI = 1 (until
// readable). Only a worker serves it; elsewhere it is an ordinary syscall.
let private appParkCall = 0x71000005L
// Ring doorbells: a desktop application's, and a legacy one's. The legacy
// number is a GUI service in a desktop application.
let private appDoorbellCall = 0x71000000L
let private legacyDoorbellCall = 0x10b1L
// A desktop application sees the code at RVA 0x17fe000 in place of the page
// at RVA 0x17ff000. Both leaves are in this page table.
let private appServiceIndex = 0x17ff000 >>> 21
let private appServiceSource = 510 * 8<bytes>
let private appServiceTarget = 511 * 8<bytes>

// One execution. UserProcess owns its register state, ticket and lifetime;
// this record ties it to the executive's exit record.
type private EngineThread =
    { Execution: UserProcess.DelegatedThread; ThreadSlot: int
      // The executive's record address, which identifies a desktop thread.
      mutable ThreadFrame: int64
      // Kernel address of the exit record validated when execution began.
      mutable ThreadRecord: KPtr
      mutable ThreadGs: UserVa }

// Fixed by the first successful entry, for the life of the child root.
type private AppMode = AppUnset | AppLegacy | AppDesktop

// ---- syscall volume (opt/fsc/nt-metrics) --------------------------------------
//
// Cumulative counts that exist only while measuring. The engine's host is their
// one reader and writer. Every counted syscall is in exactly one class.

// The executive's own syscalls, for all applications of one engine.
type private NtExecMetrics =
    { mutable ExecPresents: int64; mutable ExecProbe: int64; mutable ExecReload: int64
      mutable ExecControl: int64; mutable ExecRender: int64; mutable ExecTcp: int64
      mutable ExecResource: int64; mutable ExecOther: int64 }

// One application's syscalls and GPU submissions. MetricRoot is the pager's
// token for its root, or 0 before its first present.
type private NtAppMetrics =
    { MetricEngine: NtExecMetrics; MetricId: int64; mutable MetricRoot: int64
      mutable MetricPresents: int64; mutable MetricNt: int64; mutable MetricGui: int64
      mutable MetricSubmit: int64; mutable MetricReadback: int64; mutable MetricBell: int64
      mutable MetricPark: int64; mutable MetricOther: int64
      mutable MetricQueued: int64; mutable MetricWaits: int64; mutable MetricWaitCycles: int64 }

let private metricsExecCreate () : NtExecMetrics =
    { ExecPresents = 0L; ExecProbe = 0L; ExecReload = 0L; ExecControl = 0L
      ExecRender = 0L; ExecTcp = 0L; ExecResource = 0L; ExecOther = 0L }

let private metricsAppCreate (engine: NtExecMetrics) (id: int64) : NtAppMetrics =
    { MetricEngine = engine; MetricId = id; MetricRoot = 0L; MetricPresents = 0L
      MetricNt = 0L; MetricGui = 0L; MetricSubmit = 0L; MetricReadback = 0L
      MetricBell = 0L; MetricPark = 0L; MetricOther = 0L
      MetricQueued = 0L; MetricWaits = 0L; MetricWaitCycles = 0L }

// Count one syscall of an application by its number. Only a desktop application
// has GUI services and the 0x710000xx calls; a legacy one has just its doorbell.
let private metricsAppCall (m: NtAppMetrics) (desktop: bool) (nr: int64) : unit =
    if nr >= 0L && nr <= 0xfffL then m.MetricNt <- m.MetricNt + 1L
    elif nr = (if desktop then appDoorbellCall else legacyDoorbellCall) then m.MetricBell <- m.MetricBell + 1L
    elif not desktop then m.MetricOther <- m.MetricOther + 1L
    elif nr >= 0x1000L && nr <= 0x1fffL then m.MetricGui <- m.MetricGui + 1L
    elif nr = appRenderCall then m.MetricSubmit <- m.MetricSubmit + 1L
    elif nr = appReadbackCall then m.MetricReadback <- m.MetricReadback + 1L
    elif nr = appParkCall then m.MetricPark <- m.MetricPark + 1L
    else m.MetricOther <- m.MetricOther + 1L

// Count one syscall of the executive by its number and first argument.
let private metricsExecCall (m: NtExecMetrics) (nr: int64) (op: int64) : unit =
    if nr = 0x70L then
        if op = 4L then m.ExecProbe <- m.ExecProbe + 1L
        elif op = 5L || op = 9L then m.ExecReload <- m.ExecReload + 1L
        else m.ExecControl <- m.ExecControl + 1L
    elif nr = 0x71L then m.ExecRender <- m.ExecRender + 1L
    elif nr = 0x72L then m.ExecTcp <- m.ExecTcp + 1L
    elif nr = 0x73L then m.ExecResource <- m.ExecResource + 1L
    else m.ExecOther <- m.ExecOther + 1L

// Add one render call's feedback. A nonzero root means that it presented.
// Returns whether that present is one to report: the 1st, 60th, 120th, ...
let private metricsAddRender (m: NtAppMetrics) (root: int64) (queued: int64) (waits: int64) (waitCycles: int64) : bool =
    m.MetricQueued <- m.MetricQueued + queued
    m.MetricWaits <- m.MetricWaits + waits
    m.MetricWaitCycles <- m.MetricWaitCycles + waitCycles
    if root = 0L then false
    else
        m.MetricRoot <- root
        m.MetricPresents <- m.MetricPresents + 1L
        m.MetricEngine.ExecPresents <- m.MetricEngine.ExecPresents + 1L
        m.MetricPresents = 1L || m.MetricPresents % 60L = 0L

let private metricsWaitUs (waitCycles: int64) (perUs: int) : int64 =
    if perUs > 0 then waitCycles / int64 perUs else 0L

let private metricsItem name (value: int64) = putS name; putdU value

let private metricsHead kind (m: NtAppMetrics) (pid: int64) (last: int64) (presents: int64) =
    putS "[NT-METRIC] "; putS kind
    metricsItem " pid=" pid
    metricsItem " id=" m.MetricId
    metricsItem " root=" m.MetricRoot
    metricsItem " end=" last
    metricsItem " presents=" presents

// The three records, always together and in this order. last is 1 only for the
// final report. The exec record covers the whole engine; its id and root only
// name the application that caused the report.
let private metricsReport (m: NtAppMetrics) (last: int64) =
    let pid = int64 (selfPid ())
    let exec = m.MetricEngine
    metricsHead "app" m pid last m.MetricPresents
    metricsItem " nt=" m.MetricNt
    metricsItem " gui=" m.MetricGui
    metricsItem " submit=" m.MetricSubmit
    metricsItem " readback=" m.MetricReadback
    metricsItem " bell=" m.MetricBell
    metricsItem " park=" m.MetricPark
    metricsItem " other=" m.MetricOther; nl ()
    metricsHead "gpu" m pid last m.MetricPresents
    metricsItem " queued=" m.MetricQueued
    metricsItem " waits=" m.MetricWaits
    metricsItem " wait_us=" (metricsWaitUs m.MetricWaitCycles tscPerUs); nl ()
    metricsHead "exec" m pid last exec.ExecPresents
    metricsItem " probe=" exec.ExecProbe
    metricsItem " reload=" exec.ExecReload
    metricsItem " control=" exec.ExecControl
    metricsItem " render=" exec.ExecRender
    metricsItem " tcp=" exec.ExecTcp
    metricsItem " resource=" exec.ExecResource
    metricsItem " other=" exec.ExecOther; nl ()

// Words of the staging page that no request uses. The pager sets the first
// before it launches the host, and never again. The host clears the others
// before each render call, and the pager fills them in while it serves it.
let private metricsEnabledOff = 80<bytes>
let private metricsRootOff = 88<bytes>       // root token, only if it presented
let private metricsQueuedOff = 96<bytes>     // 1 if the lane accepted the batch
let private metricsWaitsOff = 104<bytes>     // times it slept for a result, also an earlier batch's
let private metricsCyclesOff = 112<bytes>    // spent in those waits, together

let private metricsEnabled (staging: KPtr) =
    staging <> kptrNull && kRd64 staging metricsEnabledOff <> 0L

let private metricsClear (staging: KPtr) =
    kWr64 staging metricsRootOff 0L
    kWr64 staging metricsQueuedOff 0L
    kWr64 staging metricsWaitsOff 0L
    kWr64 staging metricsCyclesOff 0L

// Host side, once the pager has replied.
let private metricsCollect (m: NtAppMetrics) (staging: KPtr) =
    let due =
        metricsAddRender m (kRd64 staging metricsRootOff) (kRd64 staging metricsQueuedOff)
            (kRd64 staging metricsWaitsOff) (kRd64 staging metricsCyclesOff)
    metricsClear staging
    if due then metricsReport m 0L

// One application per delegated child root, private to the engine's host. Its
// threads share the root and the ring link. AppProcess owns AppRoot.
type private EngineApp =
    { AppProcess: UserProcess.DelegatedChild; AppChild: KPtr; AppSource: KPtr
      AppRoot: KPtr; AppDirectory: KPtr
      // The link's status page, or null if clients must ask for the time.
      AppClock: KPtr
      AppEnd: RingLink.End; EngineEnd: RingLink.End
      AppThreads: EngineThread option[]
      mutable AppMode: AppMode
      // Private page table for the service page; desktop only.
      mutable AppOverlay: KPtr
      mutable AppTurn: int64
      // The child's extended-table count when that range was last aliased.
      mutable AppExtended: int64
      AppMetrics: NtAppMetrics option }

// Without a supervisor there can be no application.
type private EngineApps =
    { AppSupervisor: UserProcess.DelegatedSupervisor option; AppTable: EngineApp option[]
      EngineMetrics: NtExecMetrics option }

let private windowIndex va =
    let offset = va - int64 umUserWindowBase
    if offset < 0L || offset >= 0x40000000L then -1 else int (offset >>> 21)

let private appAddress va =
    engineClient (windowIndex va) || NtSparse.contains va || NtSparse.containsLow va || pageFixedExeContains va

// Borrow the child's current page tables, or drop every alias.
// Returns true if any previously present PDE was overwritten or cleared.
let private appAliasRange (app: EngineApp) live first last =
    let mutable flushed = false
    for index = first to last do
        if engineClient index then
            let at = index * 8<bytes>
            let entry = if live then kRd64 app.AppSource at else 0L
            let wanted = if entry &&& 0x87L = 7L then entry ||| umLoan else 0L
            let prev = kRd64 app.AppDirectory at
            if prev <> wanted then
                kWr64 app.AppDirectory at wanted
                if prev <> 0L then flushed <- true
    flushed

// The child's immutable service code leaf, as a loan, or zero if unsuitable.
let private appServiceLeaf (app: EngineApp) =
    let table = kRd64 app.AppSource (appServiceIndex * 8<bytes>)
    if table &&& 0x87L <> 7L then 0L
    else
        let leaf = kRd64 (kvaOfPaddr (paddrOf (table &&& umPageAddressMask))) appServiceSource
        if leaf &&& (umNx ||| 7L) = 5L then leaf ||| umLoan else 0L

// Replace the borrowed table with a private copy of its current leaves. The
// child's own table is never written. Returns true if any present leaf changed.
let private appOverlay (app: EngineApp) =
    let at = appServiceIndex * 8<bytes>
    let service = appServiceLeaf app
    let mutable flushed = false
    if service = 0L then
        if kRd64 app.AppDirectory at <> 0L then
            kWr64 app.AppDirectory at 0L
            flushed <- true
    else
        let source = kvaOfPaddr (paddrOf (kRd64 app.AppSource at &&& umPageAddressMask))
        for i = 0 to 510 do
            let leaf = kRd64 source (i * 8<bytes>)
            let wanted = if leaf &&& 5L = 5L then leaf ||| umLoan else 0L
            let prev = kRd64 app.AppOverlay (i * 8<bytes>)
            if prev <> wanted then
                kWr64 app.AppOverlay (i * 8<bytes>) wanted
                if prev <> 0L then flushed <- true
        let prevSvc = kRd64 app.AppOverlay appServiceTarget
        if prevSvc <> service then
            kWr64 app.AppOverlay appServiceTarget service
            if prevSvc <> 0L then flushed <- true
        let wantedDir = int64 (paddrOfKva app.AppOverlay) ||| umLoan ||| 7L
        let prevDir = kRd64 app.AppDirectory at
        if prevDir <> wantedDir then
            kWr64 app.AppDirectory at wantedDir
            if prevDir <> 0L then flushed <- true
    flushed

let private appAlias (app: EngineApp) live =
    let mutable dirty = appAliasRange app live 10 95
    if live && app.AppMode = AppDesktop && appOverlay app then dirty <- true
    // Walk the large range only when it gained a table or must be dropped.
    let extended = if live then kRd64 app.AppChild engineExtendedOff else 0L
    if extended <> app.AppExtended then
        if appAliasRange app live 129 509 then dirty <- true
        app.AppExtended <- extended
    NtSparse.alias app.AppChild app.AppRoot live
    // PML4[0]: when low-VA windows are active, both roots own a private PDPT;
    // borrow only KUSER_SHARED_DATA (PDPT[1]) and the fixed-base EXE (PDPT[5]).
    // Otherwise borrow the child's whole KUSER_SHARED_DATA PML4[0] entry.
    let app0 = kRd64 app.AppRoot 0<bytes>
    let child0 = kRd64 app.AppChild 0<bytes>
    if pageLowWindowActive () && app0 &&& (0x87L ||| umLoan) = 7L && child0 &&& (0x87L ||| umLoan) = 7L then
        let appPdpt0 = kvaOfPaddr (paddrOf (app0 &&& umPageAddressMask))
        let childPdpt0 = kvaOfPaddr (paddrOf (child0 &&& umPageAddressMask))
        if live then
            let ksd = kRd64 childPdpt0 8<bytes>
            if ksd &&& 5L = 5L then
                let wanted = ksd ||| umLoan
                let prev = kRd64 appPdpt0 8<bytes>
                if prev <> wanted then
                    kWr64 appPdpt0 8<bytes> wanted
                    if prev <> 0L then dirty <- true
        else
            let kernel0 = kRd64 (kvaOfPaddr (addressSpaceCurrent ())) 0<bytes>
            if kernel0 &&& 1L <> 0L then
                let kp0 = kvaOfPaddr (paddrOf (kernel0 &&& umPageAddressMask))
                kWr64 appPdpt0 8<bytes> (kRd64 kp0 8<bytes> &&& ~~~4L)
                dirty <- true
        if pageFixedExeActive () then
            let old5 = kRd64 appPdpt0 40<bytes>
            if old5 = 0L || old5 &&& (umLoan ||| 5L) = (umLoan ||| 5L) then
                let src5 = if live then kRd64 childPdpt0 40<bytes> else 0L
                let wanted5 = if src5 &&& (0x87L ||| umLoan) = 7L then src5 ||| umLoan else 0L
                if old5 <> wanted5 then
                    kWr64 appPdpt0 40<bytes> wanted5
                    if old5 <> 0L then dirty <- true
    elif live then
        let wanted = child0 ||| umLoan
        if kRd64 app.AppRoot 0<bytes> <> wanted then
            kWr64 app.AppRoot 0<bytes> wanted
            dirty <- true
    // CR4.PCIDE loads AppRoot with NOFLUSH=1; flush AppRoot's PCID whenever
    // its borrowed tables, overlay leaves, sparse slots, or PML4[0] change.
    pcidFlushSpace app.AppRoot

let private appPrepare (app: EngineApp) turn =
    appAlias app true
    if app.AppTurn <> turn then
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) app.AppRoot
        app.AppTurn <- turn

let private appCloseLink child appEnd engineEnd =
    let first = RingLink.closeCounted appEnd
    let second = RingLink.closeCounted engineEnd
    UserProcess.accountDelegatedPages child 0 (first + second)

// The clock of a synchronous desktop client, in the link's status page. Both guest
// views of that page are read-only, and it lives as long as the link. probe_fast.S
// reads these words, and only this host writes them, while no client runs.
let private clockSequenceOff = 64<bytes>    // changes with every slice; never 0 once used
let private clockTsc0Off = 72<bytes>        // TSC at microsecond 0
let private clockRateOff = 80<bytes>        // TSC ticks per microsecond
let private clockSliceOff = 88<bytes>       // TSC at the start of the slice
let private clockVersionOff = 96<bytes>     // clockVersion, or 0 while the rest is unusable
let private clockFloorOff = 104<bytes>      // microseconds already reached
let private clockVersion = 0x31435051       // "QPC1"

// Null unless the bound page is exactly the read-only loan that the link maps.
let private appClockAt root : KPtr =
    let slot = umLeafSlot root (appLinkVa + 0x2000L<userva>)
    let leaf = if slot = kptrNull then 0L else kRd64 slot 0<bytes>
    if leaf &&& (umNx ||| umLoan ||| 7L) <> (umNx ||| umLoan ||| 5L) then kptrNull
    else kvaOfPaddr (paddrOf (leaf &&& umPageAddressMask))

let private appClockClose (clock: KPtr) : unit =
    if clock <> kptrNull then kWr32 clock clockVersionOff 0

// The caller masks interrupts until the slice ends. The client reads the TSC itself, so
// it must run on the CPU that calibrated it, and CR4.TSD must allow that.
let private appClockOpen (clock: KPtr) (floor: int64) : unit =
    if clock <> kptrNull then
        appClockClose clock
        let next = kRd64 clock clockSequenceOff + 1L
        kWr64 clock clockSequenceOff (if next = 0L then 1L else next)
        let rate = lyrTimeTscPerUs
        if rate > 0L && cpuIndex () = 0 && hwReadCr4 () &&& 4L = 0L then
            kWr64 clock clockTsc0Off lyrTimeTsc0
            kWr64 clock clockRateOff rate
            kWr64 clock clockFloorOff floor
            kWr64 clock clockSliceOff (int64 (cycles ()))
            // Last: it vouches for all the others.
            kWr32 clock clockVersionOff clockVersion

// Fails unless the child's owner has delegated exactly this address space.
let private appCreate supervisor child (metrics: NtExecMetrics option) =
    match UserProcess.spawnDelegatedChild supervisor child with
    | Error _ -> None
    | Ok (delegated: UserProcess.DelegatedChild) ->
        match RingLink.create () with
        | None ->
            UserProcess.revokeDelegatedChild delegated
            None
        | Some (appEnd, engineEnd) ->
            UserProcess.accountDelegatedPages delegated RingLink.backingPages 0
            let root = UserProcess.delegatedChildRoot delegated
            let directory = umTryNewPage ()
            let mutable ok = directory <> kptrNull
            if ok then
                // From here the root owns the directory page.
                let pdpt = kvaOfPaddr (paddrOf (kRd64 root 8<bytes> &&& umPageAddressMask))
                kWr64 pdpt 0<bytes> (int64 (paddrOfKva directory) ||| 7L)
                // Lend the shared RO kernel clock page table into PD[511] (0 owned pages).
                let clockPde = ClockPage.sharedClockPdeEntry ()
                if clockPde <> 0L then
                    kWr64 directory ((ClockPage.clockPagePdIndex * 8) * 1<bytes>) clockPde
                ok <- RingLink.bind appEnd root appLinkVa && RingLink.bind engineEnd child engineLinkVa
                // A failed bind can still have added the link's page table.
                let tables = if kRd64 directory (appLinkIndex * 8<bytes>) &&& 1L <> 0L then 1 else 0
                UserProcess.accountDelegatedPages delegated (1 + tables) 0
            if ok then
                pcidRegisterAlias child root
                Some { AppProcess = delegated; AppChild = child; AppSource = engineDirectory child
                       AppRoot = root; AppDirectory = directory; AppClock = appClockAt root
                       AppEnd = appEnd; EngineEnd = engineEnd
                       AppThreads = Array.create appThreadLimit None
                       AppMode = AppUnset; AppOverlay = kptrNull
                       AppTurn = 0L; AppExtended = 0L
                       AppMetrics =
                           match metrics with
                           | Some engine -> Some (metricsAppCreate engine (UserProcess.delegatedChildSerial delegated))
                           | None -> None }
            else
                appCloseLink delegated appEnd engineEnd
                UserProcess.revokeDelegatedChild delegated
                None

// End one execution and free its slot. The last one drops every alias.
let private appRetire (app: EngineApp) (thread: EngineThread) =
    app.AppThreads.[thread.ThreadSlot] <- None
    UserProcess.retireDelegatedThread thread.Execution
    let mutable live = false
    for i = 0 to app.AppThreads.Length - 1 do
        if Option.isSome app.AppThreads.[i] then live <- true
    if not live then appAlias app false

// Revoking the process frees its thread states and AppRoot, but no loan.
let private appDestroy (app: EngineApp) =
    match app.AppMetrics with
    | Some counts -> metricsReport counts 1L
    | None -> ()
    for i = 0 to app.AppThreads.Length - 1 do
        match app.AppThreads.[i] with
        | Some thread -> appRetire app thread
        | None -> ()
    appAlias app false
    pcidUnregisterAlias app.AppRoot
    appCloseLink app.AppProcess app.AppEnd app.EngineEnd
    if app.AppOverlay <> kptrNull && pageTryFreeK app.AppOverlay then
        UserProcess.accountDelegatedPages app.AppProcess 0 1
    UserProcess.revokeDelegatedChild app.AppProcess

// Destroy every application whose child the owner has withdrawn. The child's
// pages are still allocated: the owner frees them at the host's next request.
let private appSweep (apps: EngineApps) =
    for i = 0 to apps.AppTable.Length - 1 do
        match apps.AppTable.[i] with
        | Some app when not (UserProcess.delegatedChildLive app.AppProcess) ->
            appDestroy app
            apps.AppTable.[i] <- None
        | _ -> ()

let private appClose (apps: EngineApps) =
    for i = 0 to apps.AppTable.Length - 1 do
        match apps.AppTable.[i] with
        | Some app ->
            appDestroy app
            apps.AppTable.[i] <- None
        | None -> ()
    match apps.AppSupervisor with
    | Some supervisor -> UserProcess.closeDelegatedSupervisor supervisor
    | None -> ()

let private appFor (apps: EngineApps) (root: KPtr) create =
    match apps.AppSupervisor with
    | None -> None
    | Some supervisor ->
        let mutable found : EngineApp option = None
        let mutable vacant = -1
        for i = 0 to apps.AppTable.Length - 1 do
            match apps.AppTable.[i] with
            | Some app ->
                if app.AppChild = root && UserProcess.delegatedChildLive app.AppProcess then found <- apps.AppTable.[i]
            | None -> if vacant < 0 then vacant <- i
        if Option.isNone found && create && vacant >= 0 then
            found <- appCreate supervisor root apps.EngineMetrics
            apps.AppTable.[vacant] <- found
        found

// Resolve the exit record in the executive image's static writable data. Its
// leaf must be private: a loan could share backing with the application. The
// page-directory entry itself is borrowed from the executive root.
let private appFrameAt child va desktop =
    let index = windowIndex va
    let size = if desktop then desktopFrameSize else appFrameSize
    let unaligned = va &&& (if desktop then 15L else 7L)
    if index < 0 || index >= 10 || unaligned <> 0L || va &&& 4095L > 4096L - size then kptrNull
    else
        let slot = umLeafSlot child (va * 1L<userva>)
        let pte = if slot = kptrNull then 0L else kRd64 slot 0<bytes>
        if pte &&& (umNx ||| umLoan ||| 7L) <> (umNx ||| 7L) then kptrNull
        else kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) (int (va &&& 4095L) * 1<bytes>)

// Only a desktop application may demand image pages, and only for the root the
// host currently runs.
let private retryAppImage (h: UmHost) (app: EngineApp) (address: UserVa) err =
    match h.Slots with
    | Some { Call = Some port } when app.AppMode = AppDesktop && currentRoot h = app.AppChild ->
        retryImage app.AppChild port address err
    | _ -> false

// An absent desktop image page is demanded as a first touch would. A resident
// page that denies the access fails at once.
let private appProbe (h: UmHost) (app: EngineApp) va size write =
    if (write <> 0L && write <> 1L) || size <= 0L || size > 0x8000000L || not (appAddress va) then -22L
    else
        let need = if write = 1L then 7L else 5L
        let mutable at = va &&& ~~~4095L
        let mutable ok = true
        while ok && at < va + size do
            if not (appAddress at) then ok <- false
            else
                let slot = umLeafSlot app.AppChild (at * 1L<userva>)
                let pte = if slot = kptrNull then 0L else kRd64 slot 0<bytes>
                ok <- if pte &&& 1L = 0L then retryAppImage h app (at * 1L<userva>) (if write = 1L then 6L else 4L)
                      else pte &&& need = need
            at <- at + 4096L
        if ok then 0L else -14L

// The gate page is supervisor-only, zeroed once at boot and common to every
// host. Its last words make tickets unique across roots, engines and restarts.
// The serial is only a nonce: UserProcess decides what a ticket may answer.
let private appNextTicket (gate: Ring3Gate) =
    let lock = kAdd gate.Ring3State 4080<bytes>
    spinLockK lock
    let ticket = kRd64 gate.Ring3State 4088<bytes> + 1L
    kWr64 gate.Ring3State 4088<bytes> ticket
    spinUnlockK lock
    ticket

// Count the syscall a thread stopped in, whatever then becomes of it.
let private appCountStop (app: EngineApp) (thread: EngineThread) reason =
    match app.AppMetrics with
    | Some counts when reason = 1 ->
        let state = UserProcess.delegatedThreadState thread.Execution
        if state <> kptrNull then metricsAppCall counts (app.AppMode = AppDesktop) (kRd64 state 0<bytes>)
    | _ -> ()

// Publish a stopped application to its executive. A vanished record ends
// the execution: no ticket is issued, so nothing can resume it. stamp takes the
// place of the vector unless the thread faulted.
let private appStopped (gate: Ring3Gate) (app: EngineApp) (thread: EngineThread) reason (stamp: int64) =
    appCountStop app thread reason
    // Resolve again: the record must still be the private page validated when
    // this execution began.
    let desktop = app.AppMode = AppDesktop
    let frame = appFrameAt app.AppChild thread.ThreadFrame desktop
    let vanished = frame = kptrNull || frame <> thread.ThreadRecord
    // Zero also when the delegation was withdrawn while the application ran.
    let ticket =
        if vanished then 0L
        elif reason = UserProcess.asyncReasonInterrupted then
            UserProcess.trapDelegatedInterrupt thread.Execution (appNextTicket gate)
        else UserProcess.trapDelegatedThread thread.Execution (appNextTicket gate) (reason = 1)
    if ticket = 0L then
        appRetire app thread
        if vanished then -14L else -1L
    else
        let state = UserProcess.delegatedThreadState thread.Execution
        let vector = if reason = 3 then kRd64 state umNativeFaultOff else 0L
        let paging = vector = 14L
        kCopy frame state 144<bytes>
        if desktop then
            fpuSyncToMemory state
            kCopy (kAdd frame desktopFxOff) (kAdd state stateFxOff) 512<bytes>
        kWr64 frame 144<bytes> (int64 thread.ThreadGs)
        kWr64 frame 160<bytes> (int64 reason)
        kWr64 frame 168<bytes> (if reason = 3 then vector else stamp)
        kWr64 frame 176<bytes> (if paging then kRd64 state faultAddress else 0L)
        kWr64 frame 184<bytes> (if paging then kRd64 state faultError else 0L)
        // Last: a nonzero ticket names a complete record.
        kWr64 frame 152<bytes> ticket
        0L

// Both ends of this link belong to one host thread, so parking could never
// be woken. Each side polls its rings; the executive chooses park replies.
let private appLinkCall link op arg arg2 =
    if op = 1L then -11L else RingLink.call link op arg arg2

let private appByTicket (app: EngineApp) ticket =
    let mutable found : EngineThread option = None
    if ticket <> 0L then
        for i = 0 to app.AppThreads.Length - 1 do
            match app.AppThreads.[i] with
            | Some thread when UserProcess.delegatedTrapOpen thread.Execution ticket -> found <- app.AppThreads.[i]
            | _ -> ()
    found

// A stack may start at the exclusive end of its range.
let private appContextValid frame =
    appAddress (kRd64 frame 128<bytes>) && appAddress (kRd64 frame 56<bytes> - 1L) &&
    appAddress (kRd64 frame 144<bytes>)

// Load a validated record. A legacy entry keeps the initial flags; every
// other load takes the record's, which umSupervisedSlice sanitizes.
let private appLoad (gate: Ring3Gate) (app: EngineApp) (thread: EngineThread) frame entering =
    let state = UserProcess.delegatedThreadState thread.Execution
    let desktop = app.AppMode = AppDesktop
    kCopy state frame 128<bytes>
    kWr64 state 128<bytes> (kRd64 frame 128<bytes>)
    if desktop || not entering then kWr64 state 136<bytes> (kRd64 frame 136<bytes>)
    thread.ThreadGs <- kRd64 frame 144<bytes> * 1L<userva>
    if desktop then
        fpuDropOwner state
        kCopy (kAdd state stateFxOff) (kAdd frame desktopFxOff) 512<bytes>
        // FXRSTOR faults in the kernel on an unsupported MXCSR bit. The host
        // image saved by this gate holds the CPU's MXCSR_MASK; zero means the
        // architectural default, which excludes DAZ.
        let supported = kRd32 gate.Ring3State 716<bytes>
        let mask = if supported = 0 then 0xFFBF else supported &&& 0xFFFF
        kWr32 state 200<bytes> (kRd32 state 200<bytes> &&& mask)

// Start an execution in a vacant slot. A legacy application has one thread;
// a desktop application has one per record address.
let private appEnter (gate: Ring3Gate) (app: EngineApp) mode va frame : struct (int64 * EngineThread option) =
    let mutable vacant = -1
    let mutable busy = false
    for i = 0 to app.AppThreads.Length - 1 do
        match app.AppThreads.[i] with
        | Some thread -> if mode = AppLegacy || thread.ThreadFrame = va then busy <- true
        | None -> if vacant < 0 then vacant <- i
    if app.AppMode <> AppUnset && app.AppMode <> mode then struct (-22L, None)
    elif busy then struct (-16L, None)
    elif frame = kptrNull || (mode = AppDesktop && appServiceLeaf app = 0L) then struct (-14L, None)
    elif not (appContextValid frame) then struct (-22L, None)
    elif vacant < 0 then struct (-11L, None)
    else
        // The application owns the overlay even if this entry then fails.
        if mode = AppDesktop && app.AppOverlay = kptrNull then
            app.AppOverlay <- umTryNewPage ()
            if app.AppOverlay <> kptrNull then UserProcess.accountDelegatedPages app.AppProcess 1 0
        if mode = AppDesktop && app.AppOverlay = kptrNull then struct (-12L, None)
        else
            match UserProcess.spawnDelegatedThread app.AppProcess with
            | Error UserProcess.Revoked -> struct (-1L, None)
            | Error UserProcess.BudgetExceeded -> struct (-11L, None)
            | Error _ -> struct (-12L, None)
            | Ok (execution: UserProcess.DelegatedThread) ->
                let thread = { Execution = execution; ThreadSlot = vacant; ThreadFrame = va
                               ThreadRecord = frame; ThreadGs = 0L<userva> }
                app.AppMode <- mode
                app.AppThreads.[vacant] <- Some thread
                appLoad gate app thread frame true
                struct (0L, Some thread)

// Syscall 0x70: RDI = op, RSI = ticket, RDX = value, R8 = record address.
//   0 enter       1 resume a syscall with RAX = value   2 retire
//   3 retry       4 probe value, R9 bytes, R10 = write  5 load the record
//   6 link call   7 enter a desktop thread
//   8 as 7, and 9 as 5 for a desktop thread, but the caller submits the thread
//     7 to 9, and 5 for a desktop thread, take RDX = 0, or 1..1000000 us from now
//     until it is stopped with reason 2
//   10 collect   11 cancel     12 collect, waiting at most 500 us
// 10 to 12 name the submitted thread by record and never reach this function.
// Returns the executive's result and the thread to run next, if any.
let private appRequest (h: UmHost) (app: EngineApp) : struct (int64 * EngineThread option) =
    let gate = h.Gate
    let request = h.State
    let requested = kRd64 request 40<bytes>
    let op = match requested with 8L -> 7L | 9L -> 5L | _ -> requested
    let ticket = kRd64 request 32<bytes>
    let value = kRd64 request 24<bytes>
    let va = kRd64 request 64<bytes>
    let desktop = op = 7L || app.AppMode = AppDesktop
    let runs = op = 0L || op = 1L || op = 3L || op = 5L || op = 7L
    let frame = if runs then appFrameAt app.AppChild va desktop else kptrNull
    if op = 0L || op = 7L then
        if ticket <> 0L then struct (-22L, None)
        else appEnter gate app (if op = 7L then AppDesktop else AppLegacy) va frame
    elif requested = 9L && app.AppMode <> AppDesktop then struct (-22L, None)
    else
        match appByTicket app ticket with
        | None -> struct (-1L, None)
        // A legacy caller may move its record, and names it only to run.
        | Some thread when desktop && thread.ThreadFrame <> va -> struct (-1L, None)
        | Some _ when runs && (frame = kptrNull || (desktop && appServiceLeaf app = 0L)) -> struct (-14L, None)
        | Some thread ->
            let execution = thread.Execution
            let state = UserProcess.delegatedThreadState execution
            // Each guard below that names the ticket consumes it on success.
            let resume () : struct (int64 * EngineThread option) =
                thread.ThreadFrame <- va
                thread.ThreadRecord <- frame
                struct (0L, Some thread)
            match op with
            | 5L when appContextValid frame && UserProcess.reloadDelegatedThread execution ticket ->
                appLoad gate app thread frame false
                resume ()
            | 1L when UserProcess.replyDelegatedTrap execution ticket value -> resume ()
            | 3L when UserProcess.retryDelegatedFault execution ticket -> resume ()
            | 2L ->
                appRetire app thread
                struct (0L, None)
            | 4L -> struct (appProbe h app value (kRd64 request 72<bytes>) (kRd64 request 80<bytes>), None)
            | 6L when kRd64 state 0<bytes> = 0x10B0L && UserProcess.takeDelegatedService execution ticket ->
                // One service per stopped syscall. Its pointers resolve in the
                // application's root, so refresh that view first.
                appAlias app true
                struct (appLinkCall app.AppEnd (kRd64 state 40<bytes>) (kRd64 state 32<bytes>) (kRd64 state 24<bytes>), None)
            | _ -> struct (-22L, None)

// Claim a desktop thread's stopped service syscall. Returns its registers once
// per stop, or null. root must be the host's current root.
let private appServiceStop (apps: EngineApps) (root: KPtr) (ticket: int64) (expectedSyscall: int64) : KPtr =
    match appFor apps root false with
    | Some app when app.AppMode = AppDesktop ->
        match appByTicket app ticket with
        | Some thread ->
            let state = UserProcess.delegatedThreadState thread.Execution
            if kRd64 state 0<bytes> = expectedSyscall && UserProcess.takeDelegatedService thread.Execution ticket then state
            else kptrNull
        | None -> kptrNull
    | _ -> kptrNull

// Names the child to its owner on the staging page, which no guest can map.
let private appSerial (apps: EngineApps) (root: KPtr) =
    match appFor apps root false with
    | Some app -> UserProcess.delegatedChildSerial app.AppProcess
    | None -> 0L

let private appMetricsOf (apps: EngineApps) (root: KPtr) : NtAppMetrics option =
    match apps.EngineMetrics with
    | None -> None
    | Some _ ->
        match appFor apps root false with
        | Some app -> app.AppMetrics
        | None -> None

// Service a desktop thread's first touch of an admitted image page without
// stopping it. The caller must alias the root again before resuming.
let private appImageFault (h: UmHost) (app: EngineApp) (thread: EngineThread) =
    let state = UserProcess.delegatedThreadState thread.Execution
    kRd64 state umNativeFaultOff = 14L &&
    retryAppImage h app (kRd64 state faultAddress * 1L<userva>) (kRd64 state faultError)

// ---- synchronous supervision -------------------------------------------------
//
// The host runs one thread itself while its executive waits, in as many slices and
// turns as it takes. This is the state of that run, and the host's clock.
type private AppRun =
    { // The latest count that a client or the executive may have seen.
      mutable QpcFloorUs: int64
      // Set once per submission; neither a new turn nor an image fault moves it.
      mutable RunUntil: Deadline
      // Submitted by operation 5 or 7 for a desktop thread.
      mutable RunTimed: bool }

let private appRunCreate () : AppRun = { QpcFloorUs = 0L; RunUntil = deadlineNever; RunTimed = false }

// Syscall 0x66 with this word returns the monotonic count, in microseconds.
let private qpcRequest = 0x39000004L

let private qpcAdvance (run: AppRun) : int64 =
    let now = int64 (nowUs ())
    if now > run.QpcFloorUs then run.QpcFloorUs <- now
    run.QpcFloorUs

// The caller has validated the budget.
let private appDeadline (budget: int64) : Deadline =
    if budget = 0L then deadlineNever else deadlineInUs (budget * 1L<us>)

let private appRunBegin (run: AppRun) (app: EngineApp) (op: int64) (budget: int64) : unit =
    run.RunTimed <- app.AppMode = AppDesktop && (op = 5L || op = 7L)
    run.RunUntil <- if run.RunTimed then appDeadline budget else deadlineNever

// End the slice with the budget. One already spent, by a slow page or another proc's
// turn, still gets the rest of this turn: every submission makes progress.
let private appRunCycles (run: AppRun) (remaining: int64<tsc>) : int64<tsc> =
    let left = int64 (remainingUs run.RunUntil)
    if left <= 0L then remaining
    else min remaining (usToCycles (UserProcess.asyncWaitUs left * 1L<us>))

// Run one slice. The caller masks interrupts and has computed what remains of its turn.
let private appRunSlice (gate: Ring3Gate) (run: AppRun) (app: EngineApp) (thread: EngineThread) state root (remaining: int64<tsc>) : int =
    if app.AppMode <> AppDesktop then umSupervisedSlice gate state root thread.ThreadGs remaining
    else
        let slice = appRunCycles run remaining
        appClockOpen app.AppClock run.QpcFloorUs
        let reason = umSupervisedSlice gate state root thread.ThreadGs slice
        qpcAdvance run |> ignore
        reason

// After a slice. True if the run is over, with the executive's result in its RAX.
// Syscalls and faults belong to the stopped executive. The one exception is a desktop
// image page, which only the pager can supply.
let private appRunSettle (h: UmHost) (run: AppRun) (app: EngineApp) (thread: EngineThread) reason : bool =
    let over =
        match UserProcess.asyncSliceOutcome reason false (int64 (remainingUs run.RunUntil)) with
        | UserProcess.AsyncOutcome.Continue -> false
        | _ -> not (reason = 3 && appImageFault h app thread)
    if over then
        let stamp = if run.RunTimed then (run.QpcFloorUs / 1000L) &&& 0x3fffffffL else 0L
        kWr64 h.State 0<bytes> (appStopped h.Gate app thread reason stamp)
    over

// ---- asynchronous supervision ------------------------------------------------
//
// An executive can submit one desktop thread to a worker proc and keep running.
// The two then exchange messages through their ring link without the kernel.
// The host starts the worker on first use and joins it before it releases any
// application. The host keeps all authority: the worker has raw addresses that
// the host validated, for one job at a time, and issues no tickets.
//
// The host is pinned to the BSP. The worker is too, unless AP supervision is
// enabled and an AP has a gate for it; then both really run at once. They share
// one supervisor-only page. The worker touches a job's state page, root, link
// and delegation only between asyncClaim and asyncRelease. Masked interrupts
// bound that time, but only the claim excludes the host. Both sides exchange
// their own word and then read the other's, so either the worker sees that it
// is not wanted, or the host sees the claim and waits. Setting the wanted word to
// hold and then finding the phase word zero therefore excludes the worker until
// the host sets run again. The host does that before it changes any mapping.
// The gate has by then reloaded the kernel's CR3 (PCIDE is off), so the worker's
// CPU has no translation of the job's root left either.

// Written by the host.
let private asyncWantOff = 0<bytes>
let private asyncJobOff = 8<bytes>
let private asyncStateOff = 16<bytes>
let private asyncRootOff = 24<bytes>
let private asyncGsOff = 32<bytes>
let private asyncAppEndOff = 40<bytes>
let private asyncEngineEndOff = 48<bytes>
let private asyncHostParkedOff = 56<bytes>    // pid of the parked host, or 0
// Written by the worker.
let private asyncPhaseOff = 64<bytes>         // 1 while it may touch the job
let private asyncStoppedOff = 72<bytes>       // last job whose stop is published
let private asyncReasonOff = 80<bytes>
let private asyncWorkerParkedOff = 88<bytes>  // 1 while it waits for a reply; the host clears it to signal
// Written by the host with the job.
let private asyncBudgetOff = 96<bytes>        // absolute deadline of the caller's budget
let private asyncCellOff = 104<bytes>         // the delegation, which the worker tests itself
let private asyncSlotOff = 112<bytes>
let private asyncSerialOff = 120<bytes>
// Counters, each with one writer: the first two are the worker's.
let private asyncParkCalls = 128<bytes>
let private asyncTimerSlices = 136<bytes>
let private asyncJobs = 144<bytes>
let private asyncWorkerWakes = 152<bytes>
let private asyncExecutiveSlices = 160<bytes>
let private asyncPendingCollects = 168<bytes>
let private asyncScheduleStops = 176<bytes>
// Written by the worker, which reports once whether its CPU and gate match.
let private asyncStartOff = 184<bytes>
let private asyncCpuOff = 192<bytes>          // where it really runs
let private asyncPollJobOff = 200<bytes>      // the job of its wait for a reply

let private asyncBump page off = kWr64 page off (kRd64 page off + 1L)
let private asyncDeadline () = deadlineInUs (UserProcess.asyncParkUs * 1L<us>)
let private asyncBudgetLeft page = int64 (remainingUs (kRdDeadline page asyncBudgetOff))
let private asyncTurnEnd () = cycles () + int64 tscPerUs * UserProcess.asyncParkUs * 1L<tsc>
let private asyncReady page off = RingLink.ready (kRd64 page off * 1L<RingLink.ringend>) 1

// The host keeps its lease, and so the cell, until it has joined the worker.
let private asyncDelegated page =
    UserProcess.asyncDelegationCurrent (kRdPtr page asyncCellOff) (int (kRd64 page asyncSlotOff)) (kRd64 page asyncSerialOff)

// Worker side. The host retests its own condition, so an early signal is
// harmless. It clears its pid before it goes on, and outlives the worker.
let private asyncSignalParked page =
    let host = int (kRd64 page asyncHostParkedOff)
    if host > 0 then rtSignalWaiter host

// Leave the job, and wake a host that waits for that or for a stop. The host
// publishes its park before it tests the phase; this exchange comes before the
// test for a parked host. A refused claim ends here too: the host may have seen it.
let private asyncRelease page =
    kXchg64 page asyncPhaseOff 0L |> ignore
    if UserProcess.asyncHolderReleased (kRd64 page asyncWantOff) (kRd64 page asyncJobOff) (kRd64 page asyncStoppedOff) then
        asyncSignalParked page

// Caller masks interrupts until asyncRelease. The exchange orders the phase
// before the test, against a host that writes the wanted word first.
let private asyncClaim page job =
    kXchg64 page asyncPhaseOff 1L |> ignore
    let granted =
        UserProcess.asyncMayTouch (kRd64 page asyncWantOff) (kRd64 page asyncJobOff) (kRd64 page asyncStoppedOff) job
    if not granted then asyncRelease page
    granted

// The worker's last write for a job, inside its claim.
let private asyncPublish page job (reason: int) =
    kWr64 page asyncReasonOff (int64 reason)
    kXchg64 page asyncStoppedOff job |> ignore

let private asyncHostWakes page =
    UserProcess.asyncHolderWakes (kRd64 page asyncWantOff) (kRd64 page asyncJobOff)
        (kRd64 page asyncStoppedOff) (asyncReady page asyncEngineEndOff)

// The caller has claimed the job. Its application is stopped.
let private asyncBorrowedReady page off =
    RingLink.borrowedReadable (kRd64 page off * 1L<RingLink.ringend>)

// Worker side: readiness under a claim of its own, or refused without one.
let private asyncClaimedReady page job off refused =
    let wasEnabled = irqSaveDisable ()
    let mutable ready = refused
    if asyncClaim page job then
        ready <- asyncBorrowedReady page off
        asyncRelease page
    irqRestore wasEnabled
    ready

// Tell a parked host about a message. A refused claim has already told it that
// the job stopped or was taken back.
let private asyncSignalHost page job =
    if kRd64 page asyncHostParkedOff > 0L && asyncClaimedReady page job asyncEngineEndOff 0 <> 0 then
        asyncSignalParked page

// True when the worker's wait for a reply should be looked at again. Each test
// first asks the host for a signal, so one that came too early is not the last.
let private asyncReplyArrived page =
    kXchg64 page asyncWorkerParkedOff 1L |> ignore
    asyncClaimedReady page (kRd64 page asyncPollJobOff) asyncAppEndOff 1 <> 0

let private asyncWorkerParks page =
    match UserProcess.asyncWorkerStep (kRd64 page asyncWantOff) (kRd64 page asyncJobOff) (kRd64 page asyncStoppedOff) false with
    | UserProcess.AsyncStep.Park -> true
    | _ -> false

// Raw addresses only: this record is copied into the worker's heap.
type private AsyncWorkerRoot = { WorkerGate: Ring3Gate; WorkerPage: KPtr; WorkerCpu: int }

let private asyncWorkerServe (gate: Ring3Gate) page =
    let submitted = Signaled (fun () -> not (asyncWorkerParks page))
    let replied = Signaled (fun () -> asyncReplyArrived page)
    // The job whose thread is inside appParkCall, and when that call times out.
    let mutable pollJob = 0L
    let mutable pollUntil = deadlineNever
    // One turn is at most 500 us of the application, however often it traps.
    // Kernel mappings may change whenever this proc gives up the CPU.
    let mutable turnEnd = 0L<tsc>
    let mutable newTurn = true
    // On an AP the next job can follow a stop within the same turn.
    let mutable syncedJob = 0L
    let mutable serving = true
    while serving do
        let job = kRd64 page asyncJobOff
        match UserProcess.asyncWorkerStep (kRd64 page asyncWantOff) job (kRd64 page asyncStoppedOff) (pollJob = job) with
        | UserProcess.AsyncStep.Quit -> serving <- false
        | UserProcess.AsyncStep.Park ->
            // The host writes run or quit before it signals, and this wait is
            // published before it tests those words, so no signal is lost.
            let idle = UserProcess.asyncWorkerIdle (kRd64 page asyncWantOff) (kRd64 page asyncJobOff) (kRd64 page asyncStoppedOff)
            syncUntil submitted (if idle then deadlineNever else asyncDeadline ()) |> ignore
            newTurn <- true
        | UserProcess.AsyncStep.Poll ->
            let wasEnabled = irqSaveDisable ()
            let mutable settled = false
            if asyncClaim page job then
                let result = UserProcess.asyncPollResult (asyncBorrowedReady page asyncAppEndOff) (deadlinePassed pollUntil)
                if result <> UserProcess.asyncPending then
                    // As for any syscall, only RAX changes; RCX and R11 are the CPU's.
                    kWr64 (kRdPtr page asyncStateOff) 0<bytes> result
                    settled <- true
                asyncRelease page
            irqRestore wasEnabled
            if settled then pollJob <- 0L
            else
                asyncSignalHost page job
                kWr64 page asyncPollJobOff job
                syncUntil replied pollUntil |> ignore
                kWr64 page asyncWorkerParkedOff 0L
                newTurn <- true
        | UserProcess.AsyncStep.Execute ->
            let wasEnabled = irqSaveDisable ()
            if newTurn then turnEnd <- asyncTurnEnd ()
            // Stays 0 if the thread does not run.
            let mutable reason = 0
            let mutable outcome = UserProcess.AsyncOutcome.Continue
            if asyncClaim page job then
                let left = asyncBudgetLeft page
                outcome <- UserProcess.asyncBeforeSlice (asyncDelegated page) left
                let remaining = min (turnEnd - cycles ()) (usToCycles (UserProcess.asyncWaitUs left * 1L<us>))
                match outcome with
                | UserProcess.AsyncOutcome.Continue when remaining > 0L<tsc> ->
                    let state = kRdPtr page asyncStateOff
                    let appRoot = kRdPtr page asyncRootOff
                    if newTurn || syncedJob <> job then
                        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) appRoot
                        newTurn <- false
                        syncedJob <- job
                    reason <- umSupervisedSlice gate state appRoot (kRd64 page asyncGsOff * 1L<userva>) remaining
                    if reason < 1 || reason > 3 then kernelPanic "unexpected supervised exit"
                    let waits =
                        reason = 1 && kRd64 state 0<bytes> = appParkCall &&
                        kRd64 state 40<bytes> = 1L && kRd64 state 32<bytes> = 1L
                    outcome <- UserProcess.asyncSliceOutcome reason waits (asyncBudgetLeft page)
                | _ -> ()
                match outcome with
                | UserProcess.AsyncOutcome.Wait ->
                    // If the budget ends first, the wait times out with RAX = 0
                    // and the next pass interrupts the thread after its syscall.
                    pollJob <- job
                    pollUntil <- deadlineInUs (UserProcess.asyncWaitUs (asyncBudgetLeft page) * 1L<us>)
                    asyncBump page asyncParkCalls
                | UserProcess.AsyncOutcome.Stopped -> asyncPublish page job reason
                | UserProcess.AsyncOutcome.Interrupted -> asyncPublish page job UserProcess.asyncReasonInterrupted
                | UserProcess.AsyncOutcome.Withdrawn -> asyncPublish page job UserProcess.asyncReasonWithdrawn
                | UserProcess.AsyncOutcome.Continue -> if reason = 2 then asyncBump page asyncTimerSlices
                asyncRelease page
            irqRestore wasEnabled
            match outcome with
            | UserProcess.AsyncOutcome.Wait -> ()
            | UserProcess.AsyncOutcome.Continue ->
                // The timer fired, the turn ran out between traps, or the host
                // has taken the job back.
                if reason = 2 then asyncSignalHost page job
                yield_ ()
                newTurn <- true
            // Releasing the claim has told the host. The turn goes on, so that a
            // chain of short jobs still gives up the CPU when it ends.
            | _ -> ()

// Never enter a gate that belongs to another CPU: its scratch state, descriptor
// tables and system registers are that CPU's own.
let private asyncWorkerLoop (root: AsyncWorkerRoot) =
    let gate = root.WorkerGate
    let page = root.WorkerPage
    let cpu = cpuIndex ()
    let placed = UserProcess.asyncMayDispatch root.WorkerCpu cpu (fun () -> supervisionGateLocal gate)
    // The host does not wait for a worker on its own CPU.
    if not placed && root.WorkerCpu = 0 then kernelPanic "supervision worker off the BSP"
    kWr64 page asyncCpuOff (int64 cpu)
    kXchg64 page asyncStartOff (if placed then UserProcess.asyncStarted else UserProcess.asyncRefused) |> ignore
    asyncSignalParked page
    if placed then asyncWorkerServe gate page

// The host's side. AsyncApp and AsyncThread are both set exactly while a job is
// submitted and neither collected nor cancelled. AsyncPaused means that the host
// has only interrupted it, and must check and alias it again before it runs.
type private EngineAsync =
    { mutable AsyncPage: KPtr
      mutable AsyncWorker: ProcIdentity
      mutable AsyncApp: EngineApp option
      mutable AsyncThread: EngineThread option
      mutable AsyncPaused: bool
      // The worker's park count already attributed to an application.
      mutable AsyncParksSeen: int64
      // Allocated once, with the worker.
      mutable AsyncCollectable: Event
      mutable AsyncQuiescent: Event }

let private asyncCreate () : EngineAsync =
    { AsyncPage = kptrNull; AsyncWorker = 0L<procidentity>; AsyncApp = None; AsyncThread = None
      AsyncPaused = false; AsyncParksSeen = 0L; AsyncCollectable = Never; AsyncQuiescent = Never }

let private asyncActive (async: EngineAsync) = Option.isSome async.AsyncThread

let private asyncSignalWorker (async: EngineAsync) =
    rtSignalWaiter (int (procIdentityPid async.AsyncWorker))

let private asyncAccount supervisor charged freed =
    match supervisor with
    | Some holder -> UserProcess.accountSupervisionWorker holder charged freed
    | None -> ()

let private asyncHeap () = heapSize 1048576L<bytes>
let private asyncStackBytes = 131072L<bytes>

// Start the worker on the least loaded AP that has a gate for it, and wait until
// it has checked that gate there. Zero if there is none, or it cannot start.
let private asyncLaunchAp (gate: Ring3Gate) page : ProcIdentity =
    let allowed = UserProcess.asyncPlacement rtOnlineCpus (fun cpu -> Option.isSome (trySupervisionGate gate cpu))
    if allowed = 0 then 0L<procidentity>
    else
        // Admission has fixed the CPU by now, so take the gate of that one.
        let wire identity =
            let cpu = rtProcCpu (procIdentityPid identity)
            match trySupervisionGate gate cpu with
            | Some local -> Some { WorkerGate = local; WorkerPage = page; WorkerCpu = cpu }
            | None -> None
        let worker =
            spawnPlacedWithWiring "supervision" (allowed * 1<cpuplacement>) 2000L<us> (asyncHeap ()) asyncStackBytes
                wire asyncWorkerLoop ignore
        if int64 worker = 0L then worker
        else
            let reported = Signaled (fun () -> kRd64 page asyncStartOff <> UserProcess.asyncStarting)
            kXchg64 page asyncHostParkedOff (int64 (selfPid ())) |> ignore
            while kRd64 page asyncStartOff = UserProcess.asyncStarting do
                syncUntil reported (asyncDeadline ()) |> ignore
            kWr64 page asyncHostParkedOff 0L
            if kRd64 page asyncStartOff = UserProcess.asyncStarted then worker
            else
                // The next worker gets the same page, so join this one first.
                while not (waitRetired worker (asyncDeadline ())) do ()
                kWr64 page asyncStartOff UserProcess.asyncStarting
                0L<procidentity>

let private asyncLaunch (gate: Ring3Gate) (stopped: unit -> bool) supervisor (async: EngineAsync) =
    if async.AsyncPage <> kptrNull then true
    else
        let page = umTryNewPage ()
        if page = kptrNull then false
        else
            asyncAccount supervisor 1 0
            let remote = asyncLaunchAp gate page
            let worker =
                if int64 remote <> 0L then remote
                else
                    spawnWithIdentity "supervision" 0 (asyncHeap ()) asyncStackBytes
                        { WorkerGate = gate; WorkerPage = page; WorkerCpu = 0 } asyncWorkerLoop
            if int64 worker = 0L then
                if pageTryFreeK page then asyncAccount supervisor 0 1
                false
            else
                async.AsyncPage <- page
                async.AsyncWorker <- worker
                async.AsyncCollectable <- Signaled (fun () -> stopped () || asyncHostWakes page)
                async.AsyncQuiescent <- Signaled (fun () -> kRd64 page asyncPhaseOff = 0L)
                true

// Returns with the worker outside the job, and unable to enter it until the
// wanted word is run again. The job itself is intact. want is asyncSuspend if
// it may continue, and otherwise asyncHold, which lets the worker sleep.
let private asyncHoldWorker (async: EngineAsync) want =
    let page = async.AsyncPage
    kXchg64 page asyncWantOff want |> ignore
    while kRd64 page asyncPhaseOff <> 0L do
        kWr64 page asyncHostParkedOff (int64 (selfPid ()))
        asyncSignalWorker async
        syncUntil async.AsyncQuiescent (asyncDeadline ()) |> ignore
        kWr64 page asyncHostParkedOff 0L

let private asyncRunWorker (async: EngineAsync) =
    async.AsyncPaused <- false
    kXchg64 async.AsyncPage asyncWantOff UserProcess.asyncRun |> ignore
    asyncSignalWorker async

// Interrupt the job around a change to the child's pages.
let private asyncPause (async: EngineAsync) =
    if asyncActive async && not async.AsyncPaused then
        asyncHoldWorker async UserProcess.asyncSuspend
        async.AsyncPaused <- true

// Waits that the worker served never reach appStopped. Every job ends in
// asyncForget, with the worker held, so all new ones are this application's.
let private asyncCountParks (async: EngineAsync) =
    match async.AsyncApp with
    | Some { AppMetrics = Some counts } ->
        let parks = kRd64 async.AsyncPage asyncParkCalls
        counts.MetricPark <- counts.MetricPark + (parks - async.AsyncParksSeen)
        async.AsyncParksSeen <- parks
    | _ -> ()

let private asyncForget (async: EngineAsync) =
    asyncHoldWorker async UserProcess.asyncHold
    asyncCountParks async
    async.AsyncApp <- None
    async.AsyncThread <- None
    async.AsyncPaused <- false

// End the job for good. Its thread gets no ticket and never runs again.
let private asyncDiscard (async: EngineAsync) =
    match async.AsyncApp, async.AsyncThread with
    | Some app, Some thread ->
        asyncForget async
        // It may have stopped in a syscall that nobody will collect.
        let page = async.AsyncPage
        if kRd64 page asyncStoppedOff = kRd64 page asyncJobOff then
            appCountStop app thread (int (kRd64 page asyncReasonOff))
        appRetire app thread
    | _ -> ()

// Hand over a thread that appRequest made runnable. No job is active, so the
// worker is held or parked on a job that has stopped. budget is absolute.
let private asyncSubmit (async: EngineAsync) (app: EngineApp) (thread: EngineThread) turn (budget: Deadline) =
    asyncHoldWorker async UserProcess.asyncHold
    let struct (state, root) = UserProcess.delegatedExecution thread.Execution
    if state = kptrNull then
        appRetire app thread
        -1L
    else
        appPrepare app turn
        // The worker may be on another CPU, and does not publish the clock.
        appClockClose app.AppClock
        let page = async.AsyncPage
        kWrPtr page asyncStateOff state
        kWrPtr page asyncRootOff root
        kWr64 page asyncGsOff (int64 thread.ThreadGs)
        kWr64 page asyncAppEndOff (int64 app.AppEnd)
        kWr64 page asyncEngineEndOff (int64 app.EngineEnd)
        kWrDeadline page asyncBudgetOff budget
        let struct (cell, slot, serial) = UserProcess.delegatedThreadLease thread.Execution
        kWrPtr page asyncCellOff cell
        kWr64 page asyncSlotOff (int64 slot)
        kWr64 page asyncSerialOff serial
        kWr64 page asyncJobOff (kRd64 page asyncJobOff + 1L)
        async.AsyncApp <- Some app
        async.AsyncThread <- Some thread
        asyncRunWorker async
        0L

// Once per host turn: drop a withdrawn job, or continue an interrupted one.
let private asyncTurn (async: EngineAsync) resolving turn =
    match async.AsyncApp, async.AsyncThread with
    | Some app, Some thread ->
        if not (UserProcess.delegatedThreadRunnable thread.Execution) then asyncDiscard async
        elif async.AsyncPaused && not resolving then
            appPrepare app turn
            asyncRunWorker async
    | _ -> ()

// After each slice of the executive: it may have answered a waiting worker.
let private asyncAfterSlice (async: EngineAsync) =
    if asyncActive async && not async.AsyncPaused then
        let page = async.AsyncPage
        if kRd64 page asyncStoppedOff <> kRd64 page asyncJobOff then asyncBump page asyncExecutiveSlices
        // One signal per request for one. Leaving the executive reloaded CR3, which
        // makes its reply visible before this looks for a request. A worker that
        // asks later tests the link after asking.
        if kRd64 page asyncWorkerParkedOff <> 0L && asyncReady page asyncAppEndOff <> 0 &&
           kXchg64 page asyncWorkerParkedOff 0L <> 0L then
            asyncBump page asyncWorkerWakes
            asyncSignalWorker async

// Syscalls that cannot change a mapping, select a root or end anything the job
// uses, and do not sleep. An interrupted job allows its pager's resolver to
// work, but not to replace or withdraw a child.
let private asyncAllows (async: EngineAsync) (nr: int64) (arg: int64) =
    if not (asyncActive async) then true
    elif async.AsyncPaused then not (nr = 0x66L && (arg >>> 24 = 0x17L || arg >>> 24 = 0x18L))
    else
        match nr with
        | 0x60L | 0x62L | 0x65L | 0x6fL -> true
        // Answered by the host itself, without the pager.
        | 0x66L -> arg = qpcRequest
        | 0x70L -> arg >= 10L && arg <= 12L
        | 0x10B0L -> arg = 2L
        | _ -> false

// Sleep until there is something for the executive to do, for at most 500 us.
// Returns whether this proc gave up the CPU.
let private asyncAwait (async: EngineAsync) (stopped: unit -> bool) =
    let page = async.AsyncPage
    if stopped () || asyncHostWakes page then false
    else
        // Published before the wait tests its condition again.
        kXchg64 page asyncHostParkedOff (int64 (selfPid ())) |> ignore
        syncUntil async.AsyncCollectable (asyncDeadline ()) |> ignore
        kWr64 page asyncHostParkedOff 0L
        true

let private asyncCollect (h: UmHost) (async: EngineAsync) (app: EngineApp) (thread: EngineThread) turn =
    let page = async.AsyncPage
    let runnable = UserProcess.delegatedThreadRunnable thread.Execution
    let quiescent = kRd64 page asyncPhaseOff = 0L
    match UserProcess.asyncCollect runnable (kRd64 page asyncJobOff) (kRd64 page asyncStoppedOff) quiescent with
    | UserProcess.AsyncCollect.Revoked ->
        asyncDiscard async
        -1L
    | UserProcess.AsyncCollect.Pending ->
        asyncBump page asyncPendingCollects
        UserProcess.asyncPending
    | UserProcess.AsyncCollect.Stopped ->
        let reason = int (kRd64 page asyncReasonOff)
        asyncForget async
        if reason = UserProcess.asyncReasonWithdrawn then
            appRetire app thread
            -1L
        // The pager may add the page only now. Submitting checks the delegation
        // and aliases the child again. The first submission's budget still runs.
        elif reason = 3 && appImageFault h app thread then
            if asyncSubmit async app thread turn (kRdDeadline page asyncBudgetOff) = 0L then UserProcess.asyncPending else -1L
        elif appStopped h.Gate app thread reason 0L = 0L then
            if reason = UserProcess.asyncReasonInterrupted then asyncBump page asyncScheduleStops
            0L
        else -1L

// Operations 10 to 12. Returns the executive's result, and whether the host
// may have slept.
let private asyncRequest (h: UmHost) (async: EngineAsync) (child: EngineApp) stopped op turn : struct (int64 * bool) =
    let ticket = kRd64 h.State 32<bytes>
    let va = kRd64 h.State 64<bytes>
    match async.AsyncApp, async.AsyncThread with
    | Some app, Some thread when ticket = 0L && thread.ThreadFrame = va && app.AppChild = child.AppChild ->
        if op = 11L then
            asyncDiscard async
            struct (0L, false)
        else
            let slept = op = 12L && asyncAwait async stopped
            struct (asyncCollect h async app thread turn, slept)
    | _ -> struct (-1L, false)

// Join the worker. Only then may the host free what its last job used.
let private asyncClose supervisor (async: EngineAsync) =
    let page = async.AsyncPage
    if page <> kptrNull then
        asyncDiscard async
        kXchg64 page asyncWantOff UserProcess.asyncQuit |> ignore
        asyncSignalWorker async
        while not (waitRetired async.AsyncWorker (asyncDeadline ())) do asyncSignalWorker async
        putS "[SUPERVISION] worker="; putd (int (procIdentityPid async.AsyncWorker))
        putS " jobs="; putd (int (kRd64 page asyncJobs))
        putS " park-calls="; putd (int (kRd64 page asyncParkCalls))
        putS " worker-wakes="; putd (int (kRd64 page asyncWorkerWakes))
        putS " timer-slices="; putd (int (kRd64 page asyncTimerSlices))
        putS " schedule-stops="; putd (int (kRd64 page asyncScheduleStops))
        putS " executive-slices="; putd (int (kRd64 page asyncExecutiveSlices))
        putS " pending-collects="; putd (int (kRd64 page asyncPendingCollects))
        putS " cpu="; putd (int (kRd64 page asyncCpuOff)); nl ()
        async.AsyncPage <- kptrNull
        async.AsyncWorker <- 0L<procidentity>
        if pageTryFreeK page then asyncAccount supervisor 0 1

// Outside the guest exit range and the fault/invalid-exit statuses.
let private pagerStopped = 513

// Only the boot qualification host has an observer. Never use a slot in
// the CPU save area for this: it also holds page-fault metadata.
let mutable private latencyObserver = 0
let private signalLatencyObserver () =
    let pid = latencyObserver
    if pid > 0 then rtSignalWaiter pid

// Forward the GPU submission of one stopped application. The executive names
// the surface; the window and the commands come from the application's own
// saved registers. The pager resolves the command pointer, never this host.
let private renderCall port (apps: EngineApps) root (staging: KPtr) (state: KPtr) =
    // The syscall which the application is stopped in, never the executive,
    // decides whether there is an output.
    let plain = appServiceStop apps root (kRd64 state 40<bytes>) appRenderCall
    let readsBack = plain = kptrNull
    let app = if readsBack then appServiceStop apps root (kRd64 state 40<bytes>) appReadbackCall else plain
    if app = kptrNull then -1L
    else
        let surface = kRd64 state 32<bytes>
        let width = kRd64 state 24<bytes>
        let height = kRd64 state 64<bytes>
        let hwnd = kRd64 app 80<bytes>
        // A readback packs both lengths into R8: commands low, output high.
        let lengths = kRd64 app 64<bytes>
        // Otherwise one high bit may mark a deferred draw. Any other high bit
        // leaves a length that is out of range.
        let deferred = not readsBack && lengths &&& renderDeferredBit <> 0L
        let length =
            if readsBack then lengths &&& 0xffffffffL
            elif deferred then lengths ^^^ renderDeferredBit
            else lengths
        let outputBytes = if readsBack then lengths >>> 32 else 0L
        // All zero: a submission with no output.
        let noOutput = surface = 0L && width = 0L && height = 0L
        // R9 is the window whose generation the executive just checked.
        if hwnd = 0L || hwnd <> kRd64 state 72<bytes> || length < 28L || length > 4194304L || length &&& 3L <> 0L ||
           readsBack && (length > readbackMaxCommands || outputBytes < 4L || outputBytes > readbackMaxOutput ||
                         outputBytes &&& 3L <> 0L) ||
           not noOutput &&
           (surface < 1L || surface > 0xffffffffL ||
            width < 1L || width > 1600L || height < 1L || height > 900L) then -22L
        else
            kWr64 staging 0<bytes> (appSerial apps root)
            kWr64 staging 8<bytes> (kRd64 app 24<bytes>)
            kWr64 staging 16<bytes> length
            kWr64 staging 24<bytes> surface
            kWr64 staging 32<bytes> width
            kWr64 staging 40<bytes> height
            // Always written: a plain submission has no output, whatever its R9
            // holds or an earlier readback staged.
            kWr64 staging 48<bytes> (if readsBack then kRd64 app 72<bytes> else 0L)
            kWr64 staging 64<bytes> outputBytes
            // Always written too, and only from the application's own register.
            kWr64 staging 72<bytes> (if deferred then 1L else 0L)
            let metrics = appMetricsOf apps root
            if Option.isSome metrics then metricsClear staging
            // Syscall 0x66 refuses bit 30, so no component can send this word.
            let reply = umCall port 0x60000000L
            // A refused batch may still have been queued. Without a reply the
            // pager may still be writing, and this session is over.
            match metrics with
            | Some counts when reply >= 0L -> metricsCollect counts staging
            | _ -> ()
            if reply = 0L then 0L else -5L

// Forward one stopped application's private service. The executive supplies
// only the ticket; every argument comes from the application's own registers.
// The pager validates them and stages a signed result.
let private forwardCall service word denied port (apps: EngineApps) root (staging: KPtr) (state: KPtr) =
    let app = appServiceStop apps root (kRd64 state 40<bytes>) service
    if app = kptrNull then -1L
    else
        kWr64 staging 0<bytes> (appSerial apps root)
        kWr64 staging 8<bytes> (kRd64 app 24<bytes>)
        kWr64 staging 16<bytes> (kRd64 app 64<bytes>)
        kWr64 staging 24<bytes> (kRd64 app 80<bytes>)
        kWr64 staging 32<bytes> (kRd64 app 72<bytes>)
        kWr64 staging 56<bytes> denied
        // Like the render word, bit 30 makes this unforgeable by a component.
        if umCall port word = 0L then kRd64 staging 56<bytes> else denied

// Staged at 8, 16, 24, 32: buffer, length, operation, token.
let private tcpCall port apps root staging state =
    forwardCall appTcpCall 0x61000000L -10013L port apps root staging state

// Staged at 8, 16, 24, 32: operation, buffer, service, length.
let private resourceCall port apps root staging state =
    forwardCall appResourceCall 0x62000000L -1L port apps root staging state

// ---- desktop wait attribution (opt/fsc/nt-wait-profile, with nt-metrics) --------
//
// Where one engine host's time goes between a desktop application's syscall and the
// next synchronous application entry, of any thread. All times are wall time in TSC
// ticks. The categories never overlap, except that polls are part of the pager calls.
// Without a trace nothing here reads a clock, samples the scheduler or allocates.

// Offsets into one span. Yield, exec, probe, prep, rpc and poll are each a count
// followed by its ticks.
let private waitStart = 0
let private waitFinish = 1
let private waitSwitches = 2
let private waitRun = 3
let private waitYield = 4
let private waitExec = 6
let private waitTimers = 8
let private waitProbe = 9
let private waitPrep = 11
let private waitRpc = 13
let private waitPoll = 15
let private waitQpc = 17
let private waitFields = 18
// The most spans kept, in 72 KiB. A new one replaces the oldest.
let private waitCap = 512

// Printed by the application through its host, so it says nothing about waiting.
let private appDebugCall = 0x71000001L

type private NtWaitTrace =
    { WaitRing: int64[]
      // The open span. It enters the ring only when it is complete.
      WaitSpan: int64[]
      mutable WaitOpen: bool
      // Spans completed so far, which is also the last one's sequence number.
      mutable WaitClosed: int64
      // The host's scheduler counters when the open span began.
      mutable WaitDispatches: int64
      mutable WaitRunTicks: int64 }

let private waitCreate requested : NtWaitTrace option =
    if not requested then None
    else
        Some { WaitRing = Array.create (waitCap * waitFields) 0L; WaitSpan = Array.create waitFields 0L
               WaitOpen = false; WaitClosed = 0L; WaitDispatches = 0L; WaitRunTicks = 0L }

// The time if a span is open, and otherwise -1, which waitCharge ignores.
let private waitClock (trace: NtWaitTrace option) : int64<tsc> =
    match trace with
    | Some t when t.WaitOpen -> cycles ()
    | _ -> -1L<tsc>

let private waitCount (trace: NtWaitTrace option) at =
    match trace with
    | Some t when t.WaitOpen -> t.WaitSpan.[at] <- t.WaitSpan.[at] + 1L
    | _ -> ()

let private waitAdd (t: NtWaitTrace) at (elapsed: int64<tsc>) =
    t.WaitSpan.[at] <- t.WaitSpan.[at] + 1L
    t.WaitSpan.[at + 1] <- t.WaitSpan.[at + 1] + int64 elapsed

let private waitCharge (trace: NtWaitTrace option) at (began: int64<tsc>) =
    match trace with
    | Some t when began >= 0L<tsc> -> waitAdd t at (cycles () - began)
    | _ -> ()

// After a synchronous slice, with interrupts restored. state holds the stopped
// application's registers. The clock comes before the scheduler's counters here, and
// after them in waitSample and waitClose, so that run never exceeds the span.
let private waitBegin (trace: NtWaitTrace option) (mode: AppMode) reason (state: KPtr) =
    match trace with
    | Some t when reason = 1 && mode = AppDesktop && kRd64 state 0<bytes> <> appDebugCall ->
        let started = cycles ()
        for i = 0 to waitFields - 1 do t.WaitSpan.[i] <- 0L
        t.WaitSpan.[waitStart] <- int64 started
        let now = rtProcSchedSnapshot (selfPid ())
        t.WaitDispatches <- now.Dispatches
        t.WaitRunTicks <- int64 now.RunTicks
        t.WaitOpen <- true
    | _ -> ()

// Before an application may be entered, while interrupts are still enabled: the
// snapshot takes a lock. If the turn then ends first, the next one samples again.
let private waitSample (trace: NtWaitTrace option) (deadline: int64<tsc>) =
    match trace with
    | Some t when t.WaitOpen && cycles () < deadline ->
        let now = rtProcSchedSnapshot (selfPid ())
        t.WaitSpan.[waitSwitches] <- now.Dispatches - t.WaitDispatches
        t.WaitSpan.[waitRun] <- int64 now.RunTicks - t.WaitRunTicks
    | _ -> ()

// At the entry itself. The caller masks interrupts, so this only copies one span.
let private waitClose (trace: NtWaitTrace option) =
    match trace with
    | Some t when t.WaitOpen ->
        let slot = int (t.WaitClosed % int64 waitCap) * waitFields
        for i = 0 to waitFields - 1 do t.WaitRing.[slot + i] <- t.WaitSpan.[i]
        t.WaitClosed <- t.WaitClosed + 1L
        t.WaitOpen <- false
        // Last, so that the span covers its own bookkeeping.
        t.WaitRing.[slot + waitFinish] <- int64 (cycles ())
    | _ -> ()

let private waitSyncRoot trace root =
    let began = waitClock trace
    umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) root
    waitCharge trace waitPrep began

let private waitPrepareApp trace (app: EngineApp) turn =
    let began = waitClock trace
    appPrepare app turn
    waitCharge trace waitPrep began

// One slice of the executive. The caller masks interrupts.
let private waitResume trace (gate: Ring3Gate) state (teb: UserVa) (fs: UserVa) remaining =
    let began = waitClock trace
    let reason = umResumeWithTls gate state teb fs remaining
    waitCharge trace waitExec began
    if reason = 2 then waitCount trace waitTimers
    reason

// A call that syscall 0x66 forwards to the pager. Calls that the host makes for a
// probe, a submission or another service are not among these.
let private waitCall (trace: NtWaitTrace option) (port: UmCall) word =
    let began = waitClock trace
    let result = umCall port word
    match trace with
    | Some t when began >= 0L<tsc> ->
        let elapsed = cycles () - began
        waitAdd t waitRpc elapsed
        if word = 0x39000000L || word >>> 8 = 0x390001L then waitAdd t waitPoll elapsed
    | _ -> ()
    result

let private waitYieldTurn trace =
    let began = waitClock trace
    yield_ ()
    waitCharge trace waitYield began

// Once, when the host has left its loop. A span is one row of plain decimals:
//   [NT-WAIT] span pid seq start end switches run yield_n yield_t exec_n exec_t timers
//                  probe_n probe_t prep_n prep_t rpc_n rpc_t poll_n poll_t qpc_n
// start and end are raw TSC values; run and *_t are TSC ticks; the others are counts.
// After pid and seq this is the order of the ring. desktop_wait_trace.py reads it.
// Such a row fits a process's line buffer, so the console emits it whole. The yield
// after it lets the serial worker send; if output is dropped even so, the console
// marks the gap and the reader rejects the log.
let private waitReport (trace: NtWaitTrace option) =
    match trace with
    | None -> ()
    | Some t ->
        let pid = int64 (selfPid ())
        let kept = min t.WaitClosed (int64 waitCap)
        let dropped = t.WaitClosed - kept
        putS "[NT-WAIT] begin"
        metricsItem " pid=" pid
        metricsItem " per_us=" (int64 tscPerUs)
        metricsItem " kept=" kept
        metricsItem " dropped=" dropped
        metricsItem " unfinished=" (if t.WaitOpen then 1L else 0L); nl ()
        for i = 0 to int kept - 1 do
            let before = dropped + int64 i
            let slot = int (before % int64 waitCap) * waitFields
            putS "[NT-WAIT] span"
            metricsItem " " pid
            metricsItem " " (before + 1L)
            for field = 0 to waitFields - 1 do metricsItem " " t.WaitRing.[slot + field]
            nl ()
            yield_ ()
        putS "[NT-WAIT] end"
        metricsItem " pid=" pid
        metricsItem " kept=" kept
        metricsItem " dropped=" dropped; nl ()

let rec umNativeHostLoop (h: UmHost) =
    let mutable child = 0<pid>
    let mutable completion = 0L<recvendpoint>
    let native = match h.Slots with Some slots -> slots.Native | None -> None
    let hasTeb = Option.isSome native
    let pager = match h.Slots with Some { Pager = true; Sections = owner } -> owner | _ -> None
    let fs = if Option.isSome pager then umExchangeVa else 0L<userva>
    let stopped () = match pager with Some target -> UmSection.stopped target | None -> false
    let mutable gs = if hasTeb then NtSession.teb else fs
    let mutable resolving = false
    let csr = match native with Some view when view.Upstream -> Some (NtCsrEndpoint.create ()) | _ -> None
    let window =
        match h.Slots with
        | Some slots when gpuPortAvailable slots.Graphics ->
            bufCapStrict ()
            // Grow only while this thread is stopped. Retain the high-water
            // mark for subsequent resizes; the address space owns the frames.
            let grant (start: UserVa) pages =
                let frames = Array.create pages kptrNull
                let mutable mapped = 0
                let ensure count =
                    let mutable ready = count <= frames.Length
                    while ready && mapped < count do
                        let frame = umTryNewPage ()
                        let va = start + int64 (mapped * int pageBytes) * 1L<userva>
                        if frame = kptrNull then ready <- false
                        elif not (umTryMapUserPage h.Root va (paddrOfKva frame) (umNx ||| 7L)) then
                            pageFreeK frame
                            ready <- false
                        else
                            frames.[mapped] <- frame
                            mapped <- mapped + 1
                    ready
                struct (frames, ensure)
            let struct (frames, ensure) = grant WinSurface.grantBase WinSurface.grantPages
            // Called only for a launch that has a paste channel.
            let mailbox () = grant WinSurface.clipboardBase WinSurface.clipboardPages
            Some (WinSurface.create slots.Graphics slots.Renderer (int (selfPid ())) frames ensure mailbox)
        | _ -> None
    // Map canonical RO clock page and per-process RO status page into this Ring-3 root.
    if Option.isNone pager && ClockPage.isReady () then
        umMapClockPage h.Root |> ignore
    let procStatusPage =
        if Option.isNone pager && (Option.isSome window || Option.isSome native) then
            let sp = ClockPage.allocProcStatusPage (int64 (selfPid ()))
            if sp <> kptrNull && umMapProcStatusPage h.Root sp then sp
            else
                if sp <> kptrNull then ClockPage.freeProcStatusPage sp
                kptrNull
        else kptrNull
    match window with
    | Some session when procStatusPage <> kptrNull -> WinSurface.bindStatusPage session procStatusPage
    | _ -> ()
    // At most one application per child the owner delegates.
    let supervisor =
        match h.Slots with
        | Some { Supervision = Some lease } -> Some (UserProcess.openDelegatedSupervisor lease)
        | _ -> None
    let metrics =
        match h.Slots with
        | Some { Pager = true; Staging = staging } when metricsEnabled staging -> Some (metricsExecCreate ())
        | _ -> None
    let trace = waitCreate (ntWaitProfileRequested && Option.isSome metrics)
    let apps : EngineApps =
        { AppSupervisor = supervisor
          AppTable = Array.create (match supervisor with Some s -> UserProcess.delegatedChildLimit s | None -> 0) None
          EngineMetrics = metrics }
    // While set, the executive is stopped inside its supervision syscall.
    let mutable running : (EngineApp * EngineThread) option = None
    let run = appRunCreate ()
    // An application thread that runs beside the executive; never with running.
    let async = asyncCreate ()
    let mutable turn = 0L
    let mutable status = 0
    let mutable finished = false
    while not finished do
        ClockPage.refresh procTimerCounter
        match window with
        | Some session -> WinSurface.syncStatus session
        | None -> ()
        waitSyncRoot trace (currentRoot h)
        turn <- turn + 1L
        match running with
        | Some (app, _) -> waitPrepareApp trace app turn
        | None -> asyncTurn async resolving turn
        let mutable deadline = cycles () + int64 tscPerUs * 500L * 1L<tsc>
        let mutable doneTurn = false
        while not doneTurn do
            // A withdrawn, retired or still trapped thread yields no state, and
            // its executive resumes with an error instead.
            let struct (appState, appRoot) =
                match running with
                | Some (_, thread) -> UserProcess.delegatedExecution thread.Execution
                | None -> struct (kptrNull, kptrNull)
            match running with
            | Some (app, thread) when appState = kptrNull ->
                appRetire app thread
                kWr64 h.State 0<bytes> -1L
                running <- None
            | _ -> ()
            if Option.isSome running then waitSample trace deadline
            ring3BeforeDispatch (if Option.isSome running then appState else h.State)
            // Do not let the one-shot expire in kernel mode before IRET enters ring 3.
            let wasEnabled = irqSaveDisable ()
            let remaining = deadline - cycles ()
            // The owner can stop a running engine between timer slices, or
            // wake it by closing the reply lane while a syscall is blocked.
            if stopped () then
                irqRestore wasEnabled
                status <- pagerStopped
                finished <- true
                doneTurn <- true
            elif remaining <= 0L<tsc> then
                irqRestore wasEnabled
                doneTurn <- true
            else
                let reason =
                    match running with
                    | Some (app, thread) ->
                        waitClose trace
                        appRunSlice h.Gate run app thread appState appRoot remaining
                    | None -> waitResume trace h.Gate h.State gs fs remaining
                irqRestore wasEnabled
                asyncAfterSlice async
                match metrics with
                | Some counts when reason = 1 && Option.isNone running ->
                    metricsExecCall counts (kRd64 h.State 0<bytes>) (kRd64 h.State 40<bytes>)
                | _ -> ()
                if Option.isSome running then
                    if reason < 1 || reason > 3 then kernelPanic "unexpected supervised exit"
                    match running with
                    | Some (app, thread) ->
                        waitBegin trace app.AppMode reason appState
                        // An unfinished run goes on in the next turn, which
                        // aliases the application's pages again.
                        if appRunSettle h run app thread reason then running <- None
                        else doneTurn <- true
                    | None -> ()
                elif reason = 1 && resolving && kRd64 h.State 0<bytes> = 0x6eL then
                    let result = kRd64 h.State 40<bytes>
                    if result = 0L && mappedForFault h then
                        fpuDropOwner h.State
                        kCopy h.State (suspended h.State) 688<bytes>
                        resolving <- false
                    else
                        let frame = suspended h.State
                        putS "[PAGER] resolver denied status="; putxL result
                        putS " va="; putxL (kRd64 h.State faultAddress)
                        putS " rip="; putxL (kRd64 frame 128<bytes>)
                        putS " err="; putxL (kRd64 h.State faultError); nl ()
                        finished <- true
                        status <- 270
                    doneTurn <- true
                elif reason = 1 then
                    let nr = kRd64 h.State 0<bytes>
                    let arg = kRd64 h.State 40<bytes>
                    let mutable result = 0L
                    let probing = if nr = 0x70L && arg = 4L then waitClock trace else -1L<tsc>
                    match nr with
                    | _ when not (asyncAllows async nr arg) -> result <- -16L // EBUSY
                    | 0x1006cL ->
                        match csr, h.Slots with
                        | Some port, Some slots ->
                            result <- NtCsrEndpoint.nativeCall port slots.Exchange arg (kRd64 h.State 32<bytes>)
                        | _ -> result <- -1L
                    | _ when (match native with Some v -> v.Upstream | _ -> false) && nr <> 0x10062L && nr <> 0x1006bL ->
                        match native with
                        | Some view -> result <- ntUpstream h view nr false
                        | None -> result <- -1L
                    // Set local TLS inside this root. No pointer is dereferenced
                    // by the host and a client cannot select a supervisor base.
                    | 0x6fL when int64 fs <> 0L ->
                        if arg < int64 umUserWindowBase || arg > int64 umStackVa || arg &&& 4095L <> 0L then
                            result <- -22L
                        else gs <- arg * 1L<userva>
                    // Refused before a child is created or a ticket consumed.
                    | 0x70L when Option.isSome pager && (arg = 7L || arg = 8L || arg = 9L) && not (UserProcess.asyncBudgetValid (kRd64 h.State 24<bytes>)) ->
                        result <- -22L
                    | 0x70L when Option.isSome pager ->
                        match (if resolving then None else appFor apps (currentRoot h) (arg = 0L || arg = 7L || arg = 8L)) with
                        | Some app when arg >= 10L && arg <= 12L ->
                            let struct (reply, slept) = asyncRequest h async app stopped arg turn
                            result <- reply
                            // The worker has had the CPU: this is a new turn, but
                            // one that starts at once to serve what woke it.
                            if slept then
                                turn <- turn + 1L
                                waitSyncRoot trace (currentRoot h)
                                deadline <- cycles () + int64 tscPerUs * 500L * 1L<tsc>
                        // A legacy caller's RDX means nothing here.
                        | Some app when arg = 5L && app.AppMode = AppDesktop && not (UserProcess.asyncBudgetValid (kRd64 h.State 24<bytes>)) ->
                            result <- -22L
                        // Start the worker before the request consumes a ticket.
                        | Some _ when (arg = 8L || arg = 9L) && not (asyncLaunch h.Gate stopped supervisor async) -> result <- -12L
                        | Some app ->
                            let struct (reply, next) = appRequest h app
                            result <- reply
                            match next with
                            | Some thread when arg = 8L || arg = 9L ->
                                result <- asyncSubmit async app thread turn (appDeadline (kRd64 h.State 24<bytes>))
                                if result = 0L then asyncBump async.AsyncPage asyncJobs
                            | Some thread ->
                                appRunBegin run app arg (kRd64 h.State 24<bytes>)
                                waitPrepareApp trace app turn
                                running <- Some (app, thread)
                            | None -> ()
                        | None -> result <- -1L
                    | 0x71L when Option.isSome pager ->
                        match h.Slots with
                        | Some { Call = Some port; Staging = staging } when not resolving && staging <> kptrNull ->
                            result <- renderCall port apps (currentRoot h) staging h.State
                        | _ -> result <- -1L
                    | 0x72L when Option.isSome pager ->
                        match h.Slots with
                        | Some { Call = Some port; Staging = staging } when not resolving && staging <> kptrNull ->
                            result <- tcpCall port apps (currentRoot h) staging h.State
                        | _ -> result <- -1L
                    | 0x73L when Option.isSome pager ->
                        match h.Slots with
                        | Some { Call = Some port; Staging = staging } when not resolving && staging <> kptrNull ->
                            result <- resourceCall port apps (currentRoot h) staging h.State
                        | _ -> result <- -1L
                    | 0x10B0L when Option.isSome pager ->
                        match (if resolving then None else appFor apps (currentRoot h) true) with
                        | Some app ->
                            result <- appLinkCall app.EngineEnd arg (kRd64 h.State 32<bytes>) (kRd64 h.State 24<bytes>)
                        | None -> result <- -1L
                    | 0x66L ->
                        match h.Slots with
                        | Some { Pager = true } when arg >= 0x40000000L -> result <- -22L
                        | Some { Pager = true; Call = Some _; Native = None; Supervision = Some _ } when arg = qpcRequest ->
                            waitCount trace waitQpc
                            result <- qpcAdvance run
                        // The pager does not know this word.
                        | Some { Pager = true } when arg = qpcRequest -> result <- -1L
                        | Some { Pager = true; Call = Some port } when arg >>> 24 = 0x18L ->
                            // The owner alone decides whether to withdraw a child.
                            // A refused request leaves every application intact.
                            result <- waitCall trace port arg
                            appSweep apps
                        | Some { Pager = true; Call = Some port } when arg >>> 24 = 0x17L ->
                            if resolving then result <- -22L
                            else
                                result <- waitCall trace port arg
                                if result = 0L then
                                    let selected = currentRoot h
                                    umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) selected
                                    ring3SetCr3 h.State (paddrOfKva selected)
                        | Some { Call = Some port; Native = None } -> result <- waitCall trace port arg
                        | _ -> result <- -1L
                    | 0x67L ->
                        match h.Slots with
                        | Some { Call = Some port; Native = Some view; Exchange = page } ->
                            result <- NtSession.call view port.Send port.Receive page arg (kRd64 h.State 32<bytes>) (kAdd h.State 1344<bytes>)
                        | _ -> result <- -1L
                    | 0x64L when Option.isSome native ->
                        // SYS_FUTEX doorbell for userspace atomic sync fast-path:
                        // RDI=op (0=WAIT, 1=WAKE), RSI=uaddr, RDX=arg2, R10=timeoutNs.
                        let uaddr = kRd64 h.State 32<bytes>
                        let arg2 = kRd64 h.State 24<bytes>
                        let timeoutNs = kRd64 h.State 80<bytes>
                        if uaddr < int64 umUserWindowBase || uaddr >= int64 umStackVa + int64 pageBytes || (uaddr &&& 3L) <> 0L then
                            result <- -22L // EINVAL
                        elif arg = 0L then
                            let leaf = umLeafSlot h.Root (uaddr * 1L<userva>)
                            if leaf = kptrNull || kRd64 leaf 0<bytes> &&& 5L <> 5L then
                                result <- -14L // EFAULT
                            else
                                let frame = kvaOfPaddr (paddrOf (kRd64 leaf 0<bytes> &&& umPageAddressMask))
                                let cur = kRd32 frame (int (uaddr &&& 4095L) * 1<bytes>)
                                if cur <> int arg2 then
                                    result <- -11L // EAGAIN (value already changed)
                                else
                                    if timeoutNs > 0L then
                                        let us = max 1L ((timeoutNs + 999L) / 1000L)
                                        syncUntil Never (deadlineInUs (us * 1L<us>)) |> ignore
                                    else
                                        yield_ ()
                                    result <- 0L
                                    doneTurn <- true
                        elif arg = 1L then
                            result <- 0L
                        else
                            result <- -38L // ENOSYS
                    | 0x68L | 0x69L ->
                        match native with
                        | Some view -> result <- sectionView h view nr arg (kRd64 h.State 32<bytes>)
                        | _ -> result <- -1L
                    | 0x6bL | 0x1006bL ->
                        // The host owns the sole writable mapping of this process's
                        // exchange page while the calling thread is stopped.
                        match window, h.Slots with
                        | Some session, Some slots when arg = 0L && kRd64 h.State 32<bytes> = 32L ->
                            result <- WinSurface.request session slots.Exchange 32<bytes>
                        | _ -> result <- -1L
                    | 0x6aL ->
                        match native with
                        | Some view -> result <- ntVm h view arg
                        | _ -> result <- -1L
                    | _ when Option.isSome h.Slots && nr <> 0x65L && nr <> 0x62L && nr <> 0x10062L -> result <- -1L
                    | 0x55L ->
                        if h.Shared = kptrNull then result <- -1L else umNativeOutput h.Shared arg
                    | 0x65L ->
                        match h.Slots with
                        | Some slots -> result <- umEmit slots arg (kRd64 h.State 32<bytes>)
                        | None -> result <- -1L
                    | 0x60L ->
                        putFlushRing3 ()
                        doneTurn <- true
                    | 0x61L ->
                        putFlushRing3 ()
                        syncUntil Never (deadlineInUs (max 1L arg * 1L<us>)) |> ignore
                        doneTurn <- true
                    | 0x62L | 0x10062L ->
                        status <- if Option.isSome h.Slots && (arg < 0L || arg > 255L) then 512 else int (arg &&& 0xFFL)
                        finished <- true
                        doneTurn <- true
                    | 0x63L ->
                        if h.WorkerImage = kptrNull then result <- -1L // EPERM
                        elif arg <> 1L then result <- -2L            // ENOENT
                        elif int64 completion <> 0L then result <- -16L // EBUSY
                        else
                            let struct (p, rb) = umStartWorker h (kRd64 h.State 32<bytes>)
                            child <- p
                            completion <- rb
                            result <- if p = 0<pid> then -11L else int64 p // EAGAIN
                    | 0x64L ->
                        if int64 completion = 0L || arg <> int64 child then result <- -10L // ECHILD
                        else
                            putFlushRing3 ()
                            result <- int64 (syncUntil (endpointRecvEvent completion) deadlineNever)
                            endpointCloseRecv completion |> ignore
                            completion <- 0L<recvendpoint>
                            child <- 0<pid>
                            doneTurn <- true
                    | _ -> result <- -38L // ENOSYS
                    waitCharge trace waitProbe probing
                    kWr64 h.State 0<bytes> result
                elif reason = 2 then
                    ClockPage.refresh procTimerCounter
                    let n = kRd64 h.State umNativePreemptsOff + 1L
                    kWr64 h.State umNativePreemptsOff n
                    if n = 3L && h.WorkerImage <> kptrNull then signalLatencyObserver ()
                    // Regular scheduler telemetry must not scroll user output off screen.
                    // Keep the periodic count for the interrupt-storm progress check.
                    if n < 4L || (h.Storm <> 0 && n &&& 63L = 0L) then
                        putS "[SCHED] isolated proc preempted n="
                        putd (int n)
                        nl ()
                    doneTurn <- true
                elif reason = 3 && kRd64 h.State umNativeFaultOff = 14L && not resolving &&
                     // The pager edits tables that a submitted thread shares. The
                     // next turn that is not resolving a fault continues it.
                     (asyncPause async
                      let action = retryPage h
                      resolving <- action = 2
                      action <> 0 || stopped ()) then
                    doneTurn <- true
                elif reason = 3 && kRd64 h.State umNativeFaultOff = 13L &&
                     (match native with Some v -> v.Upstream | None -> false) && ntDebugPrint h then ()
                elif reason = 3 then
                    let vector = int (kRd64 h.State umNativeFaultOff)
                    match h.Slots with
                    | Some { Pager = true } when vector = 14 ->
                        putS "[PAGER] denied error="; putd (int (kRd64 h.State faultError))
                        putS " va="; putxL (kRd64 h.State faultAddress)
                        putS " vector="
                    | _ -> if hasTeb then putS "[NT] killed vector=" else putS "[RING3] killed vector="
                    putd vector
                    putS " pid="
                    putd (int (selfPid ()))
                    putS " rip="; putxL (kRd64 h.State 128<bytes>)
                    nl ()
                    status <- 256 + vector
                    finished <- true
                    doneTurn <- true
                else kernelPanic "unexpected ring-3 exit"
        if not finished then
            // Involuntary switches must not publish a partial line.
            kWr64 h.State umNativeTurnsOff (kRd64 h.State umNativeTurnsOff + 1L)
            waitYieldTurn trace

    putFlushRing3 ()
    waitReport trace
    asyncClose supervisor async
    // Child roots outlive this host; the pager frees them after joining it.
    appClose apps
    match csr with
    | Some port -> NtCsrEndpoint.retire port
    | None -> ()
    match window with
    | Some session -> WinSurface.retire session
    | None -> ()
    if procStatusPage <> kptrNull then
        ClockPage.freeProcStatusPage procStatusPage
    match h.Slots with
    | Some { Sections = Some target } ->
        // A pager retains the issuer's lease and reaps the whole root
        // family only after this exact host generation has retired.
        if Option.isNone pager then UmSection.retireTarget target
        UmSection.releaseTarget target
    | _ -> ()
    if h.WorkerImage <> kptrNull then umFreeImage h.WorkerImage workerElfLen
    if h.OwnsRoot || kRd64 h.State 1240<bytes> = 1L then
        if Option.isNone pager then umFreeUserTable h.Root 4
        fpuReleaseThread h.State
        pageFreeK h.State
    else
        // The latency observer still holds this baseline host's pages.
        kWr64 h.State 1240<bytes> 2L
        signalLatencyObserver ()

    if int64 completion <> 0L then endpointCloseRecv completion |> ignore
    if int64 h.Report <> 0L then endpointTrySend h.Report status |> ignore

and private umStartWorker (parent: UmHost) (arg: int64) : struct (Pid * RecvEndpoint) =
    let root = umTryCreateAddressSpace ()
    let mutable child = 0L<procidentity>
    let mutable reply = 0L<recvendpoint>
    if root <> kptrNull then
        let entry = umLoadElf root parent.WorkerImage (workerElfLen * 1<bytes>) parent.DataFlags
        let stack = if entry = 0L<userva> then kptrNull else umTryNewPage ()
        if stack <> kptrNull then
            if umTryMapUserPage root umStackVa (paddrOfKva stack) parent.DataFlags then
                let struct (ctl, tx, rx) = endpointCreate 2
                if int64 tx <> 0L then
                    child <- umTrySpawn "user-worker" parent.Gate root entry umStackTop arg 0L tx None parent.DataFlags
                    if int64 child = 0L then endpointRevoke ctl |> ignore else reply <- rx
            else pageFreeK stack
        if int64 child = 0L then umFreeUserTable root 4
    struct (procIdentityPid child, reply)

and private umTrySpawn name gate root entry sp arg second (report: SendEndpoint) (slots: UmSlots option) dataFlags =
    let state = umTryNewPage ()
    if state = kptrNull then 0L<procidentity>
    else
        umInitState state (paddrOfKva root) entry sp arg
        kWr64 state 32<bytes> second
        let wire child =
            let moved = if int64 report = 0L then report else endpointMoveSend report child false
            let mutable ok = int64 report = 0L || int64 moved <> 0L
            let bound =
                match slots with
                | None -> None
                | Some table ->
                    let bind tx =
                        let port = endpointMoveSend tx child false
                        if int64 port = 0L then ok <- false
                        port
                    let call =
                        match table.Call with
                        | None -> None
                        | Some peer ->
                            let send = bind peer.Send
                            let receive = endpointMoveRecv peer.Receive child false
                            if int64 receive = 0L then ok <- false
                            Some { Send = send; Receive = receive }
                    let graphics = gpuBindPort table.Graphics child
                    if gpuPortAvailable table.Graphics && not (gpuPortAvailable graphics) then ok <- false
                    Some { Exchange = table.Exchange; Outputs = Array.map bind table.Outputs; Call = call; Native = table.Native
                           Graphics = graphics; Renderer = Option.bind (Render.move child false) table.Renderer
                           Sections = table.Sections; Pager = table.Pager; Supervision = table.Supervision
                           Staging = table.Staging }
            if not ok then None
            else Some { State = state; Root = root; Shared = kptrNull; Gate = gate; OwnsRoot = true
                        WorkerImage = kptrNull; Report = moved; Slots = bound; DataFlags = dataFlags; Storm = 0 }
        let id = spawnWithEndpointWiring name 0 (heapSize 1048576L<bytes>) 131072L<bytes> wire umNativeHostLoop
        if int64 id = 0L then pageFreeK state
        id

let spawnIsolated gate (userPml4: PAddr) (entryVa: UserVa) (userStackVa: UserVa) dataFlags =
    umTrySpawn "user-divide" gate (kvaOfPaddr userPml4) entryVa (int64 userStackVa) 0L 0L 0L<sendendpoint> None dataFlags
    |> procIdentityPid

let usermodeStartIsolated (h: UmHost) =
    let pid = spawnWith "ring3-host" 0 (heapSize 1048576L<bytes>) 131072L<bytes> h umNativeHostLoop
    if int pid = 0 then kernelPanic "ring-3 host spawn failed"
    int pid

let umNativeLatencyRun ((h, storm): UmHost * int) =
    let samples : int64[] = Array.zeroCreate 20
    for i in 0 .. 19 do
        let start = nowUs ()
        syncUntil Never (deadlineInUs 200L<us>) |> ignore
        let late = int64 (nowUs () - start) - 200L
        samples.[i] <- max 0L late
    if storm = 0 then kWr8 h.Shared 120<bytes> 1
    for i in 1 .. 19 do
        let mutable j = i
        while j > 0 && samples.[j - 1] > samples.[j] do
            let x = samples.[j]
            samples.[j] <- samples.[j - 1]
            samples.[j - 1] <- x
            j <- j - 1
    let med = samples.[10]
    let p90 = samples.[18]
    let worst = samples.[19]
    putS "[LAT] wake under ring-3 load: cpu="
    putd (getLapicId ())
    putS " n=20 median-us="
    putd (int med)
    putS " p90-us="
    putd (int p90)
    putS " worst-us="
    putd (int worst)
    if med < 1000L && p90 < 5000L then putS " PASS\n" else putS " WARN\n"

let umNativeLatency ((h, storm): UmHost * int) =
    // A syscall or a voluntary yield is not evidence of user CPU load.
    // Let the busy loop start before sampling or releasing it via shared+120.
    latencyObserver <- int (selfPid ())
    waitUntil (fun () -> kRd64 h.State umNativePreemptsOff >= 3L || kRd64 h.State 1240<bytes> = 2L) deadlineNever |> ignore
    latencyObserver <- 0
    if kRd64 h.State 1240<bytes> <> 2L then umNativeLatencyRun (h, storm)
    if kRd64 h.State 1240<bytes> = 2L then
        umFreeUserTable h.Root 4
        fpuReleaseThread h.State
        pageFreeK h.State
    else
        kWr64 h.State 1240<bytes> 1L

let umLatStart (h: UmHost) =
    let pid = spawnWith "ring3-latency" 0 (heapSize 1048576L<bytes>) 65536L<bytes> (h, h.Storm) umNativeLatency
    if int pid = 0 then kernelPanic "ring-3 latency proc spawn failed"

// The image owner lives outside both user address spaces. Only its borrowed
// RX and R pages survive an individual host; writable sections are templates.
type private LoadedImage =
    { Layout: ComponentImages.Image; Frames: KPtr[] }

type private Instance =
    { Root: KPtr; Exchange: KPtr; Stack: KPtr
      // Not part of Root: the pager owns this supervisor-only page.
      RenderPage: KPtr }

let private fillPage (frame: KPtr) (p: ComponentImages.Page) =
    for i = 0 to p.Data.Length - 1 do
        kWr8 frame (p.Start + i * 1<bytes>) p.Data.[i]

let private prepareImage (layout: ComponentImages.Image) =
    let frames = Array.init layout.Pages.Length (fun i ->
        let p = layout.Pages.[i]
        if p.Kind = ComponentImages.PrivateData then kptrNull
        else
            let frame = umTryNewPage ()
            if frame <> kptrNull then fillPage frame p
            frame)
    { Layout = layout; Frames = frames }

let private privatePage root va =
    let frame = umTryNewPage ()
    if frame = kptrNull then kptrNull
    elif umTryMapUserPage root va (paddrOfKva frame) (umNx ||| 7L) then frame
    else
        pageFreeK frame
        kptrNull

// A desktop executive never maps the extended image range; engineImage admits
// and maps those pages lazily, only in the child root that loads them.
let private instantiatePages skipExtended (image: LoadedImage) =
    let root = umTryCreateAddressSpace ()
    if root = kptrNull then None
    else
        let exchange = privatePage root umExchangeVa
        let stack = privatePage root umStackVa
        let mutable ok = exchange <> kptrNull && stack <> kptrNull
        let mutable i = 0
        while ok && i < image.Frames.Length do
            let p = image.Layout.Pages.[i]
            let va = umUserWindowBase + int64 p.Rva * 1L<userva>
            match p.Kind with
            | _ when skipExtended && p.Rva >= 0x10200000<bytes> && p.Rva < 0x3fe00000<bytes> -> ()
            | ComponentImages.PrivateData ->
                let frame = privatePage root va
                if frame = kptrNull then ok <- false
                elif image.Frames.[i] = kptrNull then fillPage frame p
                else kCopy frame image.Frames.[i] pageBytes
            | kind ->
                let flags = if kind = ComponentImages.Code then 5L else 5L ||| umNx
                let frame = image.Frames.[i]
                ok <- frame <> kptrNull && umTryMapUserPage root va (paddrOfKva frame) (flags ||| umLoan)
            i <- i + 1
        if ok then
            if ClockPage.isReady () then umMapClockPage root |> ignore
            Some { Root = root; Exchange = exchange; Stack = stack; RenderPage = kptrNull }
        else
            umFreeUserTable root 4
            None

let private instantiate image = instantiatePages false image

// Walk the actual guest mappings before publishing either instance.
let private componentLeaf root (va: UserVa) =
    let slot = umLeafSlot root va
    if slot = kptrNull then 0L else kRd64 slot 0<bytes>

let private checkPair (image: LoadedImage) (a: Instance) (b: Instance) =
    let different va =
        let x = componentLeaf a.Root va
        let y = componentLeaf b.Root va
        let mask = umNx ||| umLoan ||| 7L
        x &&& mask = (umNx ||| 7L) && y &&& mask = (umNx ||| 7L) &&
        (x ^^^ y) &&& umPageAddressMask <> 0L
    let mutable valid = a.Root <> b.Root && different umStackVa && different umExchangeVa
    let mutable writable = false
    for i = 0 to image.Frames.Length - 1 do
        let p = image.Layout.Pages.[i]
        let va = umUserWindowBase + int64 p.Rva * 1L<userva>
        if p.Kind = ComponentImages.PrivateData then
            writable <- true
            valid <- valid && different va
        else
            let flags = if p.Kind = ComponentImages.Code then 5L else 5L ||| umNx
            let expected = int64 (paddrOfKva image.Frames.[i]) ||| flags ||| umLoan
            valid <- valid && componentLeaf a.Root va = expected && componentLeaf b.Root va = expected
    valid && writable

type private Running =
    { Host: ProcIdentity; Output: RecvEndpoint; Result: RecvEndpoint; Argument: int }

// A delegation makes this host the owner's one supervisor. The host releases
// the lease; the owner still decides which children it covers.
let private launchSupervisor delegation gate (image: LoadedImage) (instance: Instance) argument withOutput call native graphics renderer sections pager =
    let struct (doneCtl, report, result) = endpointCreate 2
    let struct (outCtl, tx, rx) =
        if withOutput then endpointCreate 4
        else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
    let mutable id = 0L<procidentity>
    if int64 report <> 0L && (not withOutput || int64 tx <> 0L) then
        let held = Option.map UmSection.retainTarget sections
        let lease = Option.bind UserProcess.leaseSupervision delegation
        let slots =
            { Exchange = instance.Exchange; Outputs = (if withOutput then [| tx |] else [||]); Call = call; Native = native
              Graphics = graphics; Renderer = renderer; Sections = held; Pager = pager
              Supervision = lease; Staging = instance.RenderPage }
        let entry = umUserWindowBase + 0x20040L<userva>
        let target = umUserWindowBase + int64 image.Layout.Entry * 1L<userva>
        id <- umTrySpawn "component" gate instance.Root entry umStackTop (int64 argument) (int64 target) report (Some slots) (umNx ||| 7L)
        if int64 id = 0L then
            Option.iter UmSection.releaseTarget held
            Option.iter UserProcess.releaseSupervisionLease lease
    if int64 id = 0L then
        endpointRevoke doneCtl |> ignore
        endpointRevoke outCtl |> ignore
        Option.iter UmSection.retireTarget sections
        umFreeUserTable instance.Root 4
    { Host = id; Output = rx; Result = result; Argument = argument }

let private launchBound gate image instance argument withOutput call native graphics renderer sections pager =
    launchSupervisor None gate image instance argument withOutput call native graphics renderer sections pager

let private launchInstance gate image instance arg withOutput call =
    launchBound gate image instance arg withOutput call None gpuNoPort None None false

let private joinInstanceEither (instance: Running) expect other =
    if int64 instance.Host = 0L then false
    else
        // Completion can precede the final scheduler switch. Never release
        // a loan on a timeout or merely because a process sent its status.
        waitRetired instance.Host deadlineNever |> ignore
        let serial = int (int64 instance.Host >>> 32)
        let mutable ok = endpointSenderForRecv instance.Result = serial
        let status = endpointTryRecv instance.Result
        ok <- ok && (status = expect || status = other) && endpointTryRecv instance.Result = ENDPOINT_CLOSED
        endpointCloseRecv instance.Result |> ignore
        if int64 instance.Output <> 0L then
            let port = instance.Output
            ok <- ok && endpointSenderForRecv port = serial &&
                  endpointTryRecv port = 100 + instance.Argument &&
                  endpointTryRecv port = 200 + instance.Argument && endpointTryRecv port = ENDPOINT_CLOSED
            endpointCloseRecv port |> ignore
        if not ok then
            putS "[COMP] failed argument="; putd instance.Argument; putS " status="; putd status; nl ()
        ok

let private joinInstance instance expect = joinInstanceEither instance expect expect

let private releaseImage (image: LoadedImage) =
    for i = 0 to image.Frames.Length - 1 do
        if image.Frames.[i] <> kptrNull then pageFreeK image.Frames.[i]

type UmClient = private {
    Image: LoadedImage; Client: Running; Sections: UmSection.Target option; mutable Joined: bool }

let private startClient gate layout (port: UmCall) prepare =
    let image = prepareImage layout
    match instantiate image with
    | None ->
        releaseImage image
        None
    | Some instance ->
        let struct (ready, sections) =
            match prepare with
            | None -> struct (true, None)
            | Some wire ->
                match UmSection.createTarget instance.Root with
                | None -> struct (false, None)
                | Some target -> struct (wire target, Some target)
        if not ready then
            Option.iter UmSection.retireTarget sections
            Option.iter UmSection.releaseTarget sections
            umFreeUserTable instance.Root 4
            releaseImage image
            None
        else
            let running = launchBound gate image instance 0 false (Some port) None gpuNoPort None sections false
            if int64 running.Host = 0L then
                Option.iter UmSection.releaseTarget sections
                releaseImage image
                None
            else Some { Image = image; Client = running; Sections = sections; Joined = false }

let umStartClient gate layout port = startClient gate layout port None

// The composer receives a target before the guest can run. Its lease lasts
// through join; the host independently retires the target before freeing CR3.
let umStartClientWithSections gate layout port prepare = startClient gate layout port (Some prepare)

let umJoinClient (client: UmClient) =
    if client.Joined then false
    else
        client.Joined <- true
        let ok = joinInstance client.Client 0
        Option.iter UmSection.releaseTarget client.Sections
        releaseImage client.Image
        ok

let private exerciseImage gate layout =
    let image = prepareImage layout
    let mutable ok = false
    match instantiate image, instantiate image with
    | Some first, Some second ->
        ok <- checkPair image first second
        let a = launchInstance gate image first 0 true None
        let b = launchInstance gate image second 1 true None
        let left = joinInstance a 0
        let right = joinInstance b 0
        ok <- ok && left && right
    | Some only, None | None, Some only -> umFreeUserTable only.Root 4
    | None, None -> ()
    // Missing binding, write to code, execute from data, then a fresh
    // successful invocation of the original image after both faults.
    for i = 2 to 5 do
        match instantiate image with
        | None -> ok <- false
        | Some next ->
            let running = launchInstance gate image next (if i = 5 then 0 else i) (i = 5) None
            ok <- joinInstance running (if i = 3 || i = 4 then 270 else 0) && ok
    releaseImage image
    ok

// ---- paired epoch ------------------------------------------------------------
//
// One slice of each of two threads, at once on the BSP and an AP. The page uses
// the asynchronous supervision offsets, but the wanted word is a one-shot GO:
// the host exchanges run into it, and the worker takes whatever it holds. So a
// GO is either taken once or withdrawn, and neither side enters on a late one.
let private pairHostPhaseOff = 208<bytes>     // the host's own claim, as asyncPhaseOff
let private pairSeenOff = 216<bytes>          // 1 if the worker's timer stop found the target withdrawn
let private pairTaken = 4L                    // wanted word: the worker takes no other GO
let private pairEntered = 3L                  // start word: the worker is about to dispatch
let private pairArmUs = 20000L<us>            // the host's wait for an armed worker
let private pairGoUs = 400L                   // the worker's masked wait for GO
let private pairEnterUs = 100L                // the host's masked wait for the worker to enter
let private pairSliceUs = 500L

let private pairCycles (us: int64) = int64 tscPerUs * us * 1L<tsc>

// The worker's interrupts stay masked from its claim until it has released it.
let private pairWorker (root: AsyncWorkerRoot) =
    let gate = root.WorkerGate
    let page = root.WorkerPage
    let cpu = cpuIndex ()
    let placed = cpu > 0 && UserProcess.asyncMayDispatch root.WorkerCpu cpu (fun () -> supervisionGateLocal gate)
    kWr64 page asyncCpuOff (int64 cpu)
    let mutable reason = 0
    ring3BeforeDispatch (kRdPtr page asyncStateOff)
    let wasEnabled = irqSaveDisable ()
    kXchg64 page asyncPhaseOff 1L |> ignore
    if placed && kRd64 page asyncWantOff = UserProcess.asyncHold && asyncDelegated page then
        let borrow = kRdPtr page asyncRootOff
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) borrow
        let until = cycles () + pairCycles pairGoUs
        kXchg64 page asyncStartOff UserProcess.asyncStarted |> ignore
        while kRd64 page asyncWantOff = UserProcess.asyncHold && cycles () < until do cpuRelax ()
        let go = kXchg64 page asyncWantOff pairTaken = UserProcess.asyncRun
        if go && cycles () < until && asyncDelegated page then
            kXchg64 page asyncStartOff pairEntered |> ignore
            reason <- umSupervisedSlice gate (kRdPtr page asyncStateOff) borrow 0L<userva> (pairCycles pairSliceUs)
            // Still inside the claim. Only the withdrawal fixture reads this.
            if reason = 2 && not (asyncDelegated page) then kXchg64 page pairSeenOff 1L |> ignore
    kWr64 page asyncReasonOff (int64 reason)
    if reason = 0 then kXchg64 page asyncStartOff UserProcess.asyncRefused |> ignore
    kXchg64 page asyncPhaseOff 0L |> ignore
    irqRestore wasEnabled

// The host's half, once the worker is armed. Returns 0 if its thread did not run.
let private pairHostSlice gate child first second page : int =
    let mutable reason = 0
    ring3BeforeDispatch (UserProcess.delegatedThreadState first)
    let wasEnabled = irqSaveDisable ()
    kXchg64 page pairHostPhaseOff 1L |> ignore
    if UserProcess.delegatedPairRunnable child first second && asyncDelegated page then
        let root = UserProcess.delegatedChildRoot child
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) root
        // Any other old value means that the worker has already given up.
        if kXchg64 page asyncWantOff UserProcess.asyncRun = UserProcess.asyncHold then
            let until = cycles () + pairCycles pairEnterUs
            while kRd64 page asyncStartOff = UserProcess.asyncStarted && cycles () < until do cpuRelax ()
            if kRd64 page asyncStartOff = pairEntered then
                reason <- umSupervisedSlice gate (UserProcess.delegatedThreadState first) root 0L<userva> (pairCycles pairSliceUs)
    kXchg64 page asyncWantOff UserProcess.asyncQuit |> ignore
    kXchg64 page pairHostPhaseOff 0L |> ignore
    irqRestore wasEnabled
    reason

// Run second on an AP in borrow, with host on the BSP once the worker is armed.
// The caller has authorized second and owns every resource. It has them all back
// when this returns, because the worker has retired. Returns host's result, the
// worker's exit reason and CPU, and whether both claims were released.
let private pairLaunch (gate: Ring3Gate) (child: UserProcess.DelegatedChild) (authorized: bool)
                       (second: UserProcess.DelegatedThread) (borrow: KPtr) (page: KPtr)
                       (host: unit -> int) : struct (int * int * int * bool) =
    let allowed =
        if cpuIndex () <> 0 || borrow = kptrNull || page = kptrNull || not authorized ||
           borrow = UserProcess.delegatedChildRoot child then 0
        else UserProcess.asyncPlacement rtOnlineCpus (fun cpu -> Option.isSome (trySupervisionGate gate cpu))
    if allowed = 0 then struct (0, 0, 0, false)
    else
        kZero page pageBytes
        let struct (cell, slot, serial) = UserProcess.delegatedThreadLease second
        kWrPtr page asyncStateOff (UserProcess.delegatedThreadState second)
        kWrPtr page asyncRootOff borrow
        kWrPtr page asyncCellOff cell
        kWr64 page asyncSlotOff (int64 slot)
        kWr64 page asyncSerialOff serial
        let wire identity =
            let cpu = rtProcCpu (procIdentityPid identity)
            match trySupervisionGate gate cpu with
            | Some local -> Some { WorkerGate = local; WorkerPage = page; WorkerCpu = cpu }
            | None -> None
        let worker =
            spawnPlacedWithWiring "pair-epoch" (allowed * 1<cpuplacement>) 2000L<us> (asyncHeap ()) asyncStackBytes
                wire pairWorker ignore
        if int64 worker = 0L then struct (0, 0, 0, false)
        else
            // Poll: an armed worker waits for less time than a wakeup may take.
            let until = deadlineInUs pairArmUs
            while kRd64 page asyncStartOff = UserProcess.asyncStarting && not (deadlinePassed until) do cpuRelax ()
            let result =
                if kRd64 page asyncStartOff = UserProcess.asyncStarted then host ()
                else
                    kXchg64 page asyncWantOff UserProcess.asyncQuit |> ignore
                    0
            while not (waitRetired worker (asyncDeadline ())) do ()
            let released =
                rtProcRetired worker && kRd64 page asyncPhaseOff = 0L && kRd64 page pairHostPhaseOff = 0L
            struct (result, int (kRd64 page asyncReasonOff), int (kRd64 page asyncCpuOff), released)

// Run first on the BSP in the child's root, and second on an AP in borrow.
// Returns both exit reasons (0 if not dispatched), the worker's CPU, and whether
// both threads ran and both claims were released.
let private pairEpoch (gate: Ring3Gate) (child: UserProcess.DelegatedChild) (first: UserProcess.DelegatedThread)
                      (second: UserProcess.DelegatedThread) (borrow: KPtr) (page: KPtr) : struct (int * int * int * bool) =
    let struct (left, right, cpu, released) =
        pairLaunch gate child (UserProcess.delegatedPairRunnable child first second) second borrow page
            (fun () -> pairHostSlice gate child first second page)
    struct (left, right, cpu, left <> 0 && right <> 0 && released)

// ---- paired supervision fixture (opt/fsc/supervision-pair) ---------------------
//
// One owner, one child and two threads run harness/probes/supervision_pair.S in
// four epochs. The target owns four pages under one page table: code, shared,
// and a stack for each lane.
let private pairCodeVa = umUserWindowBase + 0x1400000L<userva>
let private pairSharedVa = pairCodeVa + 0x1000L<userva>
let private pairStackVa = pairCodeVa + 0x2000L<userva>
let private pairSyscallRip = int64 pairCodeVa + 0x4cL   // after either lane's SYSCALL
let private pairFaultRip = int64 pairCodeVa + 0x57L     // lane 0's UD2 in mode 1

// The assembled .text of supervision_pair.S, 93 bytes.
let private pairCode () =
    [| 137; 250; 193; 226; 6; 137; 209; 131; 241; 64; 72; 1; 242; 72; 1; 241
       184; 1; 0; 0; 0; 135; 2; 243; 144; 131; 57; 1; 114; 249; 139; 134
       128; 0; 0; 0; 133; 192; 117; 38; 184; 2; 0; 0; 0; 135; 2; 243
       144; 131; 57; 2; 114; 249; 184; 3; 0; 0; 0; 135; 2; 243; 144; 131
       57; 3; 114; 249; 141; 135; 79; 73; 82; 80; 15; 5; 15; 11; 131; 248
       1; 117; 6; 133; 255; 117; 2; 15; 11; 243; 144; 235; 252 |]

type private PairFixture =
    { PairGate: Ring3Gate; PairChild: UserProcess.DelegatedChild
      PairFirst: UserProcess.DelegatedThread; PairSecond: UserProcess.DelegatedThread
      PairShared: KPtr; PairBorrow: KPtr; PairPage: KPtr }

// The target's root and its shared frame, or nulls with nothing allocated.
let private pairTargetCreate () : struct (KPtr * KPtr) =
    let root = umTryCreateAddressSpace ()
    let code = if root = kptrNull then kptrNull else umTryNewPage ()
    let mutable ok = code <> kptrNull
    let mutable shared = kptrNull
    if ok then
        let bytes = pairCode ()
        for i = 0 to bytes.Length - 1 do kWr8 code (i * 1<bytes>) bytes.[i]
        ok <- umTryMapUserPage root pairCodeVa (paddrOfKva code) 5L
        if not ok then pageFreeK code
    if ok then
        shared <- privatePage root pairSharedVa
        ok <- shared <> kptrNull && privatePage root pairStackVa <> kptrNull &&
              privatePage root (pairStackVa + 0x1000L<userva>) <> kptrNull
    if ok then struct (root, shared)
    else
        if root <> kptrNull then umFreeUserTable root 4
        struct (kptrNull, kptrNull)

// Fresh registers for a runnable, stopped thread.
let private pairLoad (f: PairFixture) (thread: UserProcess.DelegatedThread) (lane: int64) =
    let state = UserProcess.delegatedThreadState thread
    kZero state pageBytes
    umInitState state (paddrOfKva (UserProcess.delegatedChildRoot f.PairChild)) pairCodeVa
        (int64 pairStackVa + (lane + 1L) * 4096L - 8L) lane
    kWr64 state 32<bytes> (int64 pairSharedVa)

// The first thread alone, on the BSP. No AP takes part, so the only claim is this
// masked slice: it is released once the slice has run and returned.
let private pairSolo (f: PairFixture) : struct (int * int * int * bool) =
    let mutable reason = 0
    let wasEnabled = irqSaveDisable ()
    if UserProcess.delegatedPairRunnable f.PairChild f.PairFirst f.PairSecond then
        let root = UserProcess.delegatedChildRoot f.PairChild
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) root
        reason <- umSupervisedSlice f.PairGate (UserProcess.delegatedThreadState f.PairFirst) root 0L<userva> (usToCycles 500L<us>)
    irqRestore wasEnabled
    struct (reason, 0, 0, reason <> 0)

// Zero for a thread that did not run.
let private pairTicket gate (thread: UserProcess.DelegatedThread) reason : int64 =
    if reason = 2 then UserProcess.trapDelegatedInterrupt thread (appNextTicket gate)
    elif reason = 1 || reason = 3 then UserProcess.trapDelegatedThread thread (appNextTicket gate) (reason = 1)
    else 0L

// Service and answer one lane's canary syscall, exactly once.
let private pairAnswer (thread: UserProcess.DelegatedThread) ticket (lane: int64) =
    let state = UserProcess.delegatedThreadState thread
    kRd64 state 0<bytes> = 0x5052494fL + lane && kRd64 state 128<bytes> = pairSyscallRip &&
    UserProcess.takeDelegatedService thread ticket &&
    UserProcess.replyDelegatedTrap thread ticket 0L &&
    not (UserProcess.replyDelegatedTrap thread ticket 0L) &&
    not (UserProcess.delegatedTrapOpen thread ticket)

// Crossed tickets change nothing; the right ones then release both threads at once.
let private pairReload (f: PairFixture) firstTicket secondTicket =
    let wasEnabled = irqSaveDisable ()
    let crossed = UserProcess.reloadDelegatedPair f.PairChild f.PairFirst secondTicket f.PairSecond firstTicket
    let ok =
        not crossed &&
        UserProcess.delegatedTrapOpen f.PairFirst firstTicket &&
        UserProcess.delegatedTrapOpen f.PairSecond secondTicket &&
        UserProcess.reloadDelegatedPair f.PairChild f.PairFirst firstTicket f.PairSecond secondTicket
    irqRestore wasEnabled
    ok && not (UserProcess.delegatedTrapOpen f.PairFirst firstTicket) &&
    not (UserProcess.delegatedTrapOpen f.PairSecond secondTicket)

// Check the mode's own evidence and make both threads runnable again. Mode 1 is
// the last, and leaves its tickets outstanding.
let private pairSettle (f: PairFixture) mode firstTicket secondTicket =
    if mode = 3 then
        UserProcess.reloadDelegatedThread f.PairFirst firstTicket &&
        not (UserProcess.delegatedTrapOpen f.PairFirst firstTicket)
    elif mode = 2 then pairReload f firstTicket secondTicket
    elif mode = 0 then
        pairAnswer f.PairFirst firstTicket 0L && pairAnswer f.PairSecond secondTicket 1L
    else
        let state = UserProcess.delegatedThreadState f.PairFirst
        kRd64 state umNativeFaultOff = 6L && kRd64 state 128<bytes> = pairFaultRip

// Run and report one epoch. Returns its verdict and both tickets.
let private pairRun (f: PairFixture) (mode: int) (epoch: int) : struct (bool * int64 * int64) =
    let bsp = cpuIndex ()
    let struct (left, right, ap, released) =
        if bsp <> 0 || not (UserProcess.delegatedPairRunnable f.PairChild f.PairFirst f.PairSecond) then
            struct (0, 0, 0, false)
        else
            kZero f.PairShared pageBytes
            kWr32 f.PairShared 128<bytes> mode
            pairLoad f f.PairFirst 0L
            pairLoad f f.PairSecond 1L
            if mode = 3 then pairSolo f
            else pairEpoch f.PairGate f.PairChild f.PairFirst f.PairSecond f.PairBorrow f.PairPage
    // Neither thread is running from here on.
    let first = if released then pairTicket f.PairGate f.PairFirst left else 0L
    let second = if released then pairTicket f.PairGate f.PairSecond right else 0L
    let word0 = kRd32 f.PairShared 0<bytes>
    let word1 = kRd32 f.PairShared 64<bytes>
    let solo = mode = 3
    let phase = if mode = 0 then 3 else 1
    let wantLeft = if mode = 0 then 1 elif mode = 1 then 3 else 2
    let wantRight = if solo then 0 elif mode = 0 then 1 else 2
    let stopped =
        released && left = wantLeft && right = wantRight &&
        (if solo then ap = 0 else ap > 0) &&
        word0 = phase && word1 = (if solo then 0 else phase)
    let ticketed =
        first > 0L && UserProcess.delegatedTrapOpen f.PairFirst first &&
        not (UserProcess.delegatedTrapOpen f.PairSecond first) &&
        (if solo then second = 0L
         else
             second > 0L && second <> first && UserProcess.delegatedTrapOpen f.PairSecond second &&
             not (UserProcess.delegatedTrapOpen f.PairFirst second))
    let ok = stopped && ticketed && pairSettle f mode first second
    putS "[SUPERVISION-PAIR] mode="; putd mode
    putS " epoch="; putd epoch
    putS " bsp="; putd bsp
    putS " ap="; putd ap
    putS " serial="; putdU (UserProcess.delegatedChildSerial f.PairChild)
    putS " first="; putdU first
    putS " second="; putdU second
    putS " left="; putd left
    putS " right="; putd right
    putS " word0="; putd word0
    putS " word1="; putd word1
    putS " released="; putd (if released then 1 else 0)
    putS " ok="; putd (if ok then 1 else 0)
    putS "\n"
    struct (ok, first, second)

// Every epoch in order, up to the first failure. The owner then withdraws the
// child, which must kill the tickets that the last epoch left outstanding.
let private pairEpochs (f: PairFixture) (owner: UserProcess.SupervisionOwner) serial =
    let mutable ok = true
    let mutable first = 0L
    let mutable second = 0L
    let mutable epoch = 1
    while ok && epoch <= 4 do
        let mode = if epoch = 1 then 3 elif epoch = 2 then 2 elif epoch = 3 then 0 else 1
        let struct (passed, left, right) = pairRun f mode epoch
        ok <- passed
        first <- left
        second <- right
        epoch <- epoch + 1
    let withdrawn = UserProcess.withdrawChild owner serial
    ok && withdrawn &&
    not (UserProcess.delegatedTrapOpen f.PairFirst first) &&
    not (UserProcess.delegatedTrapOpen f.PairSecond second) &&
    not (UserProcess.reloadDelegatedThread f.PairFirst first) &&
    not (UserProcess.reloadDelegatedThread f.PairSecond second)

// ---- withdrawal under an active claim (opt/fsc/supervision-withdraw) -----------
//
// The same owner, child and threads, but the owner withdraws the target while the
// AP runs the second thread inside its claim. Every field is an observation.
type private PairWithdrawal =
    { mutable WdSerial: int64; mutable WdBsp: int; mutable WdAp: int
      mutable WdFirst: int64; mutable WdSecond: int64
      mutable WdActive: bool; mutable WdWord1: int; mutable WdRight: int
      mutable WdReleased: bool; mutable WdStale: bool
      mutable WdRetired: bool; mutable WdBalanced: bool }

// The first thread is stopped on its ticket, and only the second may run.
let private pairHeld (f: PairFixture) serial firstTicket =
    cpuIndex () = 0 && UserProcess.delegatedChildLive f.PairChild &&
    UserProcess.delegatedChildSerial f.PairChild = serial &&
    UserProcess.delegatedTrapOpen f.PairFirst firstTicket &&
    UserProcess.delegatedThreadRunnable f.PairSecond

// The host's half: runs no thread, but withdraws once the second one has written
// its word. Returns 1 only if the worker still had its claim after that.
let private pairHostWithdraw (f: PairFixture) (owner: UserProcess.SupervisionOwner) serial firstTicket : int =
    let page = f.PairPage
    let mutable active = 0
    let wasEnabled = irqSaveDisable ()
    kXchg64 page pairHostPhaseOff 1L |> ignore
    if pairHeld f serial firstTicket && asyncDelegated page &&
       kXchg64 page asyncWantOff UserProcess.asyncRun = UserProcess.asyncHold then
        let running () =
            kRd32 f.PairShared 64<bytes> = 1 && kRd64 page asyncStartOff = pairEntered && kRd64 page asyncPhaseOff = 1L
        let until = cycles () + pairCycles pairGoUs
        while not (running ()) && cycles () < until do cpuRelax ()
        if running () && UserProcess.withdrawChild owner serial then
            // Orders the withdrawal before the test of the worker's claim.
            kXchg64 page pairHostPhaseOff 1L |> ignore
            if kRd64 page asyncPhaseOff = 1L then active <- 1
    kXchg64 page asyncWantOff UserProcess.asyncQuit |> ignore
    kXchg64 page pairHostPhaseOff 0L |> ignore
    irqRestore wasEnabled
    active

// One ordinary epoch, then the withdrawal. A failure only skips later steps of the
// proof: the callers tear everything down in either case.
let private pairWithdraw (f: PairFixture) (owner: UserProcess.SupervisionOwner) serial (w: PairWithdrawal) =
    let child = f.PairChild
    let share () =
        kZero f.PairShared pageBytes
        kWr32 f.PairShared 128<bytes> 2
    w.WdBsp <- cpuIndex ()
    w.WdSerial <- UserProcess.delegatedChildSerial child
    let struct (left, right, ap, released) =
        if w.WdBsp <> 0 || w.WdSerial <> serial ||
           not (UserProcess.delegatedPairRunnable child f.PairFirst f.PairSecond) then struct (0, 0, 0, false)
        else
            share ()
            pairLoad f f.PairFirst 0L
            pairLoad f f.PairSecond 1L
            pairEpoch f.PairGate child f.PairFirst f.PairSecond f.PairBorrow f.PairPage
    if released && left = 2 && right = 2 && ap > 0 &&
       kRd32 f.PairShared 0<bytes> = 1 && kRd32 f.PairShared 64<bytes> = 1 &&
       UserProcess.delegatedChildLive child && UserProcess.delegatedChildSerial child = serial then
        w.WdFirst <- pairTicket f.PairGate f.PairFirst left
        w.WdSecond <- pairTicket f.PairGate f.PairSecond right
    let first = w.WdFirst
    let second = w.WdSecond
    // Answer only the second ticket. The first stays outstanding.
    let held =
        first > 0L && second > first &&
        UserProcess.delegatedTrapOpen f.PairFirst first && UserProcess.delegatedTrapOpen f.PairSecond second &&
        not (UserProcess.delegatedTrapOpen f.PairFirst second) &&
        not (UserProcess.delegatedTrapOpen f.PairSecond first) &&
        UserProcess.reloadDelegatedThread f.PairSecond second &&
        not (UserProcess.delegatedTrapOpen f.PairSecond second) &&
        pairHeld f serial first
    if held then
        share ()
        pairLoad f f.PairSecond 1L
        let struct (active, reason, cpu, quiet) =
            pairLaunch f.PairGate child (pairHeld f serial first) f.PairSecond f.PairBorrow f.PairPage
                (fun () -> pairHostWithdraw f owner serial first)
        // The worker has retired: nothing is running from here on.
        w.WdActive <- active = 1
        w.WdRight <- reason
        w.WdAp <- cpu
        w.WdWord1 <- kRd32 f.PairShared 64<bytes>
        w.WdReleased <- quiet && kRd64 f.PairPage pairSeenOff = 1L
        // The last test offers the AP's timer stop under a fresh, unused nonce.
        w.WdStale <-
            w.WdActive && not (UserProcess.delegatedChildLive child) &&
            not (UserProcess.delegatedTrapOpen f.PairFirst first) &&
            not (UserProcess.delegatedTrapOpen f.PairSecond second) &&
            not (UserProcess.reloadDelegatedThread f.PairFirst first) &&
            not (UserProcess.reloadDelegatedThread f.PairSecond second) &&
            not (UserProcess.delegatedPairRunnable child f.PairFirst f.PairSecond) &&
            not (UserProcess.delegatedThreadRunnable f.PairSecond) &&
            UserProcess.trapDelegatedInterrupt f.PairSecond (appNextTicket f.PairGate) = 0L
    w.WdActive && w.WdAp > 0 && w.WdRight = 2 && w.WdReleased && w.WdStale &&
    w.WdWord1 = 1 && kRd32 f.PairShared 0<bytes> = 0

// Lend the AP its root and job page. pairLaunch joins its worker before it
// returns, so both are idle again when they are freed.
let private pairWithWorker gate owner serial (holder: UserProcess.DelegatedSupervisor) (child: UserProcess.DelegatedChild)
                           (first: UserProcess.DelegatedThread) (second: UserProcess.DelegatedThread) shared
                           (withdrawal: PairWithdrawal option) =
    let borrow = umTryBorrowPairRoot (UserProcess.delegatedChildRoot child)
    if borrow = kptrNull then false
    else
        let borrowPages = umAddressSpacePages ()
        UserProcess.accountSupervisionWorker holder borrowPages 0
        let page = umTryNewPage ()
        let mutable ok = false
        if page <> kptrNull then
            UserProcess.accountSupervisionWorker holder 1 0
            let fixture =
                { PairGate = gate; PairChild = child; PairFirst = first; PairSecond = second
                  PairShared = shared; PairBorrow = borrow; PairPage = page }
            ok <-
                (match withdrawal with
                 | None -> pairEpochs fixture owner serial
                 | Some w -> pairWithdraw fixture owner serial w)
            if pageTryFreeK page then UserProcess.accountSupervisionWorker holder 0 1
        // Returns only if the allocator took all borrowed pages back.
        umReleasePairRoot borrow
        UserProcess.accountSupervisionWorker holder 0 borrowPages
        ok

// Give the child's root a directory of its own, holding only a loan of the
// target's page table. Revoking the child frees the directory and the threads.
let private pairWithChild gate owner serial holder (child: UserProcess.DelegatedChild) target shared withdrawal =
    let directory = umTryNewPage ()
    if directory = kptrNull then false
    else
        let root = UserProcess.delegatedChildRoot child
        let pdpt = kvaOfPaddr (paddrOf (kRd64 root 8<bytes> &&& umPageAddressMask))
        kWr64 pdpt 0<bytes> (int64 (paddrOfKva directory) ||| 7L)
        UserProcess.accountDelegatedPages child 1 0
        let at = windowIndex (int64 pairCodeVa) * 8<bytes>
        kWr64 directory at (kRd64 (engineDirectory target) at ||| umLoan)
        match UserProcess.spawnDelegatedThread child with
        | Error _ -> false
        | Ok (first: UserProcess.DelegatedThread) ->
            match UserProcess.spawnDelegatedThread child with
            | Error _ -> false
            | Ok (second: UserProcess.DelegatedThread) ->
                pairWithWorker gate owner serial holder child first second shared withdrawal

let private pairWithOwner gate (owner: UserProcess.SupervisionOwner) target shared (withdrawal: PairWithdrawal option) =
    match UserProcess.leaseSupervision owner with
    | None -> false
    | Some lease ->
        let holder = UserProcess.openDelegatedSupervisor lease
        let serial = UserProcess.delegateChild owner target 2
        let mutable ok = false
        if serial <> 0L then
            match UserProcess.spawnDelegatedChild holder target with
            | Error _ -> ()
            | Ok (child: UserProcess.DelegatedChild) ->
                ok <- pairWithChild gate owner serial holder child target shared withdrawal
                UserProcess.revokeDelegatedChild child
                match withdrawal with
                | None -> ()
                | Some w ->
                    let struct (used, _) = UserProcess.delegatedSupervisorPages holder
                    w.WdRetired <- ok && UserProcess.delegatedChildRoot child = kptrNull && used = 0
            // Already withdrawn if the epochs ran.
            UserProcess.withdrawChild owner serial |> ignore
        UserProcess.closeDelegatedSupervisor holder
        ok

let private pairNoAp (gate: Ring3Gate) =
    UserProcess.asyncPlacement rtOnlineCpus (fun cpu -> Option.isSome (trySupervisionGate gate cpu)) = 0

// Create, run and free the whole fixture. Without a withdrawal, run the epochs.
let private pairFixture gate (withdrawal: PairWithdrawal option) : bool =
    let struct (target, shared) = pairTargetCreate ()
    let mutable ok = false
    let mutable charged = false
    if target <> kptrNull then
        match UserProcess.createSupervisionOwner 1 2 with
        | None -> ()
        | Some owner ->
            let passed = pairWithOwner gate owner target shared withdrawal
            let account = UserProcess.retireSupervisionOwner owner
            ok <- UserProcess.supervisionBalanced account && passed
            charged <- account.WorkerCharged > 0L && account.RootsCharged > 0L
        // The target outlives everything that borrowed from it.
        let freed = releaseUserPages target 4
        match withdrawal with
        | None -> ()
        // Four frames, their page table and directory, plus the root's own tables.
        | Some w -> w.WdBalanced <- ok && charged && freed = 6 + umAddressSpacePages ()
    ok

let private supervisionPair (gate: Ring3Gate) =
    if pairNoAp gate then putS "[SUPERVISION-PAIR] DENIED no-ap\n"
    else
        let ok = pairFixture gate None
        putS (if ok then "[SUPERVISION-PAIR] PASS balanced=1\n" else "[SUPERVISION-PAIR] FAIL\n")

let private supervisionWithdraw (gate: Ring3Gate) =
    if pairNoAp gate then putS "[SUPERVISION-WITHDRAW] DENIED no-ap\n"
    else
        let w =
            { WdSerial = 0L; WdBsp = -1; WdAp = 0; WdFirst = 0L; WdSecond = 0L
              WdActive = false; WdWord1 = 0; WdRight = 0; WdReleased = false; WdStale = false
              WdRetired = false; WdBalanced = false }
        let passed = pairFixture gate (Some w)
        if not (passed && w.WdRetired && w.WdBalanced) then putS "[SUPERVISION-WITHDRAW] FAIL\n"
        else
            putS "[SUPERVISION-WITHDRAW] serial="; putdU w.WdSerial
            putS " bsp="; putd w.WdBsp
            putS " ap="; putd w.WdAp
            putS " first="; putdU w.WdFirst
            putS " second="; putdU w.WdSecond
            putS " active="; putd (if w.WdActive then 1 else 0)
            putS " word1="; putd w.WdWord1
            putS " right="; putd w.WdRight
            putS " released="; putd (if w.WdReleased then 1 else 0)
            putS " stale="; putd (if w.WdStale then 1 else 0)
            putS " retired="; putd (if w.WdRetired then 1 else 0)
            putS " balanced="; putd (if w.WdBalanced then 1 else 0)
            putS " PASS\n"

let private componentComposer gate =
    let unixOk = exerciseImage gate (ComponentImages.unix ())
    if unixOk then putS "[COMP] ELF SysV PASS\n"
    let winOk = exerciseImage gate (ComponentImages.windows ())
    if winOk then putS "[COMP] PE Win64 PASS\n"
    let ringLinkOk = RingLinkProbe.run gate umTryCreateAddressSpace umFreeUserTable umInitState
    if unixOk && winOk && ringLinkOk then putS "[COMP] isolation PASS\n" else putS "[COMP] isolation FAIL\n"
    if supervisionPairRequested && supervisionWithdrawRequested then
        putS "[SUPERVISION-PAIR] FAIL\n[SUPERVISION-WITHDRAW] FAIL\n"
    elif supervisionPairRequested then supervisionPair gate
    elif supervisionWithdrawRequested then supervisionWithdraw gate

let umComponentStart gate =
    let pid = spawnWith "component-owner" 0 (heapSize 1048576L<bytes>) 131072L<bytes> gate componentComposer
    if int pid = 0 then kernelPanic "component composer spawn failed"

// The fixed AMD64 KUSER_SHARED_DATA address is in the low supervisor
// identity map. Clone only this path, preserving every sibling as supervisor;
// bit 2 then also records exactly which page-table frames the host owns.
let private sharedAlias root (source: int64) =
    let mutable table = root
    let mutable ok = source &&& (umNx ||| umLoan ||| 7L) = (umNx ||| umLoan ||| 5L)
    for level = 0 to 2 do
        if ok then
            let shift = 39 - level*9
            let off = ((0x7ffe0000L >>> shift) &&& 511L) |> int
            let slot = kAdd table (off * 8<bytes>)
            let entry = kRd64 slot 0<bytes>
            let copy = umTryNewPage ()
            if copy = kptrNull then ok <- false
            else
                if entry &&& 1L <> 0L then
                    if entry &&& 128L <> 0L then
                        let stride = 1L <<< (shift - 9)
                        let flags = if level = 2 then (entry &&& ~~~0x1084L) ||| ((entry &&& 0x1000L) >>> 5) else entry &&& ~~~4L
                        for j = 0 to 511 do kWr64 copy (j * 8<bytes>) (flags + int64 j * stride)
                    else
                        let parent = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
                        for j = 0 to 511 do kWr64 copy (j * 8<bytes>) (kRd64 parent (j * 8<bytes>) &&& ~~~4L)
                kWr64 slot 0<bytes> (int64 (paddrOfKva copy) ||| 7L)
                table <- copy
    if ok then kWr64 table (480 * 8<bytes>) source
    ok

let private ntSharedData root =
    sharedAlias root (componentLeaf root (umUserWindowBase + 0xe00000L<userva>))

let private engineSharedData root =
    // The private clock page is owned by the original writable mapping.
    // The fixed client alias is borrowed, read-only and never freed twice.
    let source = componentLeaf root (umUserWindowBase + 0xe01000L<userva>)
    source &&& (umNx ||| umLoan ||| 7L) = (umNx ||| 7L) &&
    sharedAlias root ((source &&& ~~~2L) ||| umLoan)

// Each native process has a private startup block, a bounded stack and an
// unmapped guard. Its numeric process/thread IDs are local to this composition.
let private ntPrepareStack stackPages image identity =
    match instantiate image with
    | None -> None
    | Some instance ->
        let path = [| 97uy; 0uy; 46uy; 0uy; 101uy; 0uy; 120uy; 0uy; 101uy; 0uy |]
        let data = NtEnvironment.buildWithStack stackPages (int64 umUserWindowBase) (umStackTop + 8L) identity identity path path [||] 0<bytes>
        let mutable ok = data.Length = int NtEnvironment.environmentSize
        for i = 0 to data.Length / int pageBytes - 1 do
            if ok then
                let frame = privatePage instance.Root (NtSession.teb + int64 i * 4096L<userva>)
                if kIsNull frame then ok <- false
                else
                    for j = 0 to int pageBytes - 1 do kWr8 frame (j * 1<bytes>) (int data.[i * int pageBytes + j])
        for i = 1 to int stackPages - 1 do
            if ok then ok <- not (kIsNull (privatePage instance.Root (umStackVa - int64 i * 4096L<userva>)))
        if ok && componentLeaf instance.Root (umStackVa - int64 stackPages * 4096L<userva>) = 0L then Some instance
        else
            umFreeUserTable instance.Root 4
            None

let private ntPrepare image identity = ntPrepareStack 4<pages> image identity

// Only an RBC1 launch supplies this role and these sealed endpoint halves.
type private CallbackRole = CallbackKernel of int | CallbackChild

type private CallbackHost =
    { Gate: Ring3Gate; Instance: Instance; State: KPtr; Report: SendEndpoint
      Port: UmCall; Role: CallbackRole; Argument: int }

let private callbackRequestSize = 12<bytes>
let private callbackReplySize = 8<bytes>

let private callbackRequest argument page =
    kRd32 page 0<bytes> = (if argument = 1 then 12 else 1) &&
    kRd32 page 4<bytes> = 0 && kRd32 page 8<bytes> = 0x58

let private callbackStatus argument = if argument = 1 then 0 else int 0xc0000004L

let private callbackBound (port: UmCall) peer =
    peer > 0 && endpointSenderForRecv port.Receive = peer && endpointReceiverForSend port.Send = peer

let private callbackClose (port: UmCall) =
    endpointCloseRecv port.Receive |> ignore
    endpointCloseSend port.Send |> ignore

let private callbackHost (h: CallbackHost) =
    let limit = deadlineInMs 5000L<ms>
    let exchange = h.Instance.Exchange
    let scratch = kAdd h.State 1344<bytes>
    let expectedStatus = callbackStatus h.Argument
    let peer =
        match h.Role with
        | CallbackKernel serial -> serial
        | CallbackChild ->
            // The first ring-3 instruction runs only after the record has
            // arrived on the matching pair and passed validation.
            let length = syncUntil (endpointRecvEvent h.Port.Receive) limit
            let serial = endpointSenderForRecv h.Port.Receive
            if length = int callbackRequestSize && callbackBound h.Port serial &&
               endpointReadRecord h.Port.Receive exchange callbackRequestSize = 1 &&
               callbackRequest h.Argument exchange then serial
            else 0
    let mutable running = peer > 0
    let mutable submitted = false
    let mutable delivered = false
    let mutable status = 1
    while running && not (deadlinePassed limit) do
        if not submitted && not (callbackBound h.Port peer) then running <- false
        else
            umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) h.Instance.Root
            let wasEnabled = irqSaveDisable ()
            let reason = umResumeRing3 h.Gate h.State true (int64 tscPerUs * 500L * 1L<tsc>)
            irqRestore wasEnabled
            if reason = 1 then
                let nr = kRd64 h.State 0<bytes>
                match h.Role, nr with
                | CallbackKernel _, 0x1006dL ->
                    let result =
                        if submitted then -32L
                        else
                            submitted <- true
                            let valid =
                                kRd64 h.State 80<bytes> = 0L &&
                                kRd64 h.State 24<bytes> = int64 callbackRequestSize &&
                                callbackRequest h.Argument exchange
                            if valid && callbackBound h.Port peer &&
                               endpointTrySendBytesTo h.Port.Send peer exchange callbackRequestSize = 1 then
                                let length = syncUntil (endpointRecvEvent h.Port.Receive) limit
                                // A successful one-shot child may have closed
                                // its send half. The queued reply retains its author.
                                delivered <-
                                    length = int callbackReplySize && not (deadlinePassed limit) &&
                                    endpointSenderForRecv h.Port.Receive = peer &&
                                    endpointReadRecord h.Port.Receive scratch callbackReplySize = 1 &&
                                    kRd32 scratch 0<bytes> = expectedStatus && kRd32 scratch 4<bytes> = 0
                                if delivered then kCopy exchange scratch callbackReplySize
                            callbackClose h.Port
                            if delivered then 0L elif valid then -32L else -22L
                    kWr64 h.State 0<bytes> result
                | CallbackKernel _, 0x10062L ->
                    if delivered && kRd64 h.State 40<bytes> = 0L then status <- 0
                    running <- false
                | CallbackChild, 0x16L ->
                    // Genuine ZwCallbackReturn veneer: R10, EDX, R8D.
                    // No output buffer exists on this grant, and the veneer
                    // must never be resumed after successful completion.
                    if kRd64 h.State 80<bytes> = 0L && int (kRd64 h.State 24<bytes>) = 0 &&
                       int (kRd64 h.State 64<bytes>) = expectedStatus &&
                       not (deadlinePassed limit) && callbackBound h.Port peer then
                        kWr32 scratch 0<bytes> (int (kRd64 h.State 64<bytes>))
                        kWr32 scratch 4<bytes> 0
                        if endpointTrySendBytesTo h.Port.Send peer scratch callbackReplySize = 1 then status <- 0
                    running <- false
                | _ -> running <- false
            elif reason = 2 then yield_ ()
            elif reason = 3 then
                let vector = int (kRd64 h.State umNativeFaultOff)
                putS "[NT-CALLBACK] killed vector="; putd vector
                putS " argument="; putd h.Argument
                putS " rip="; putxL (kRd64 h.State 128<bytes>); nl ()
                status <- 256 + vector
                running <- false
            else kernelPanic "unexpected ring-3 exit"
    if not submitted then callbackClose h.Port
    umFreeUserTable h.Instance.Root 4
    fpuReleaseThread h.State
    pageFreeK h.State
    endpointTrySend h.Report status |> ignore

let private callbackLaunch gate (image: LoadedImage) instance argument role (port: UmCall) =
    let struct (ctl, tx, rx) = endpointCreate 2
    let state = if int64 tx = 0L then kptrNull else umTryNewPage ()
    let mutable host = 0L<procidentity>
    if state <> kptrNull then
        let entry = umUserWindowBase + 0x20040L<userva>
        umInitState state (paddrOfKva instance.Root) entry umStackTop (int64 argument)
        kWr64 state 32<bytes> (int64 umUserWindowBase + int64 image.Layout.Entry)
        let wire identity =
            let send = endpointMoveSend port.Send identity false
            let recv = endpointMoveRecv port.Receive identity false
            let report = endpointMoveSend tx identity false
            if int64 send = 0L || int64 recv = 0L || int64 report = 0L then None
            else
                Some { Gate = gate; Instance = instance; State = state; Report = report
                       Port = { Send = send; Receive = recv }; Role = role; Argument = argument }
        let name = match role with CallbackKernel _ -> "callback-kernel" | CallbackChild -> "callback-child"
        host <- spawnWithEndpointWiring name 0 (heapSize 1048576L<bytes>) 131072L<bytes> wire callbackHost
    if int64 host = 0L then
        endpointRevoke ctl |> ignore
        if state <> kptrNull then pageFreeK state
        umFreeUserTable instance.Root 4
    { Host = host; Output = 0L<recvendpoint>; Result = rx; Argument = argument }

let private callbackLaunchPair gate kernel child argument =
    match ntPrepare kernel argument, ntPrepare child argument with
    | Some kernelRoot, Some childRoot ->
        let struct (qc, tx, req) = endpointCreate 8
        let struct (rc, reply, rx) = endpointCreate 4
        let retire () =
            endpointRevoke qc |> ignore
            endpointRevoke rc |> ignore
        if int64 tx = 0L || int64 reply = 0L then
            retire ()
            umFreeUserTable kernelRoot.Root 4
            umFreeUserTable childRoot.Root 4
            None
        else
            let childHost = callbackLaunch gate child childRoot argument CallbackChild { Send = reply; Receive = req }
            let serial = int (int64 childHost.Host >>> 32)
            if serial = 0 then
                retire ()
                umFreeUserTable kernelRoot.Root 4
                None
            else
                let kernelHost = callbackLaunch gate kernel kernelRoot argument (CallbackKernel serial) { Send = tx; Receive = rx }
                if int64 kernelHost.Host <> 0L then Some (struct (kernelHost, childHost))
                else
                    retire ()
                    joinInstance childHost 0 |> ignore
                    None
    | Some only, None | None, Some only ->
        umFreeUserTable only.Root 4
        None
    | _ -> None

let private callbackJoinPair pair =
    match pair with
    | Some (struct (kernel, child)) ->
        let a = joinInstance kernel 0
        let b = joinInstance child 0
        if a && b then
            putS "[NT-CALLBACK] argument="; putd kernel.Argument
            putS " status="; putxL (u32ToI64 (callbackStatus kernel.Argument)); putS " PASS\n"
        a && b
    | None -> false

let private ntLaunch gate image instance role session frame =
    let struct (qc, tx, requests) = endpointCreate 32
    let struct (rc, replies, rx) = endpointCreate 8
    let port : UmCall = { Send = tx; Receive = rx }
    let view : NtSession.View = { Frame = frame; Open = false; Arena = NtPrivate.newArena (); Upstream = false }
    let child = launchBound gate image instance role false (Some port) (Some view) gpuNoPort None None false
    let serial = int (int64 child.Host >>> 32)
    let peer = NtSession.bind session requests replies serial (not (kIsNull frame))
    if serial = 0 then
        endpointRevoke qc |> ignore
        endpointRevoke rc |> ignore
        NtSession.retire peer
    struct (child, peer)

// Process both sides of a state transition before parking: a request on
// one lane can satisfy a pending wait on the other without another packet.
let private ntAwaitPair (left: NtSession.Peer) (right: NtSession.Peer) scratch limit =
    if left.Pending <> 0<NtStatus.handle> then NtSession.pump left scratch
    if right.Pending <> 0<NtStatus.handle> then NtSession.pump right scratch
    if not (left.Closed && right.Closed) then
        let until = NtSession.nextWake left (NtSession.nextWake right limit)
        syncUntil (Choose (NtSession.input left, NtSession.input right)) until |> ignore

let private ntHandoff gate image scratch frame =
    let directory = NtObjects.newDirectory 4
    let local = NtObjects.newSession true directory 2 NtStatus.eventRights
    let go = NtObjects.createEvent local [|71uy;0uy;111uy;0uy|] NtStatus.modify true false false
    let mutable passed = false
    match ntPrepare image 1, ntPrepare image 2 with
    | Some first, Some second ->
        let pair = checkPair image first second
        let session () = NtObjects.newSession true directory 8 NtStatus.eventRights
        let struct (a, left) = ntLaunch gate image first 0 (session ()) frame
        let struct (b, right) = ntLaunch gate image second 1 (session ()) frame
        let limit = deadlineInMs 5000L<ms>
        let mutable released = false
        while not (left.Closed && right.Closed) && not (deadlinePassed limit) do
            NtSession.pump left scratch
            NtSession.pump right scratch
            if not released && left.Pending <> 0<NtStatus.handle> && right.Pending <> 0<NtStatus.handle> then
                released <- NtObjects.setEvent local go.Handle = NtStatus.success
            ntAwaitPair left right scratch limit
        let complete = left.Closed && right.Closed
        NtSession.retire left
        NtSession.retire right
        let aOk = joinInstance a 0
        let bOk = joinInstance b 0
        passed <- complete && pair && released && aOk && bOk && left.Sets = 1 &&
                  left.WaitCount = 1 && right.WaitCount = 2 && left.SectionIssued && right.SectionIssued &&
                  kRd32 frame 0<bytes> = 0x12345678
        if not passed then
            putS "[NT] waits="; putd left.WaitCount; putc 47; putd right.WaitCount
            putS " sets="; putd left.Sets; putS " released="; putd (if released then 1 else 0); nl ()
    | Some only, None | None, Some only -> umFreeUserTable only.Root 4
    | _ -> ()
    NtObjects.rundown local
    passed

// Identical local PIDs and names, unrelated namespace roots and grants. The
// reader stays blocked while the writer exits; neither can select its root.
let private ntIsolatedRoots gate image scratch =
    match ntPrepare image 1, ntPrepare image 1 with
    | Some first, Some second ->
        let pair = checkPair image first second
        let name = [| 71uy; 0uy; 111uy; 0uy |]
        let start instance role rights =
            let root = NtObjects.newDirectory 2
            let owner = NtObjects.newSession true root 2 NtStatus.eventRights
            let go = NtObjects.createEvent owner name NtStatus.eventRights true false false
            let session = NtObjects.newSession true root 2 rights
            let struct (child, peer) = ntLaunch gate image instance role session kptrNull
            struct (owner, go.Handle, child, peer)
        let struct (a, goA, writer, left) = start first 10 NtStatus.eventRights
        let struct (b, goB, reader, right) = start second 11 NtStatus.synchronize
        let limit = deadlineInMs 5000L<ms>
        let mutable sent = false
        let mutable isolated = false
        while not (left.Closed && right.Closed) && not (deadlinePassed limit) do
            NtSession.pump left scratch
            NtSession.pump right scratch
            if not sent && left.Pending <> 0<NtStatus.handle> && right.Pending <> 0<NtStatus.handle> then
                sent <- NtObjects.setEvent a goA = NtStatus.success
            if sent && left.Closed && not isolated && right.Pending <> 0<NtStatus.handle> then
                isolated <- NtObjects.closeHandle a goA = NtStatus.success &&
                            (NtObjects.openEvent a name NtStatus.synchronize).Status = NtStatus.nameNotFound &&
                            NtObjects.pollEvent b goB = NtStatus.timeout &&
                            NtObjects.setEvent b goB = NtStatus.success
            ntAwaitPair left right scratch limit
        let complete = left.Closed && right.Closed
        NtSession.retire left
        NtSession.retire right
        let okA = joinInstance writer 0
        let okB = joinInstance reader 0
        NtObjects.rundown a
        NtObjects.rundown b
        pair && complete && isolated && okA && okB && left.Sets = 1 && right.Denied = 1
    | Some only, None | None, Some only ->
        umFreeUserTable only.Root 4
        false
    | _ -> false

let private ntRunCase gate image scratch role =
    match ntPrepare image (role+1) with
    | None -> false
    | Some instance ->
        let directory = NtObjects.newDirectory 2
        let session = NtObjects.newSession (role <> 2) directory 8 NtStatus.eventRights
        let struct (child, peer) = ntLaunch gate image instance role session kptrNull
        let limit = deadlineInMs 3000L<ms>
        let expire = deadlineInMs 50L<ms>
        while not peer.Closed && not (deadlinePassed limit) do
            NtSession.pump peer scratch
            if role = 5 && deadlinePassed expire then NtSession.expire peer scratch
            if not peer.Closed then
                let until = if role = 5 && not (deadlinePassed expire) then expire else limit
                syncUntil (NtSession.input peer) (NtSession.nextWake peer until) |> ignore
        let complete = peer.Closed
        NtSession.retire peer
        let ok = joinInstance child (if role = 3 || role = 7 || role = 8 then 270 else 0)
        complete && ok && (if role = 2 then peer.Denied = 1 elif role = 5 then peer.WaitCount = 1 else true)

// Exercise a truncated counted name at the end of a page, then a legitimate
// odd-word-size request. No trailing bytes from a preceding frame may leak.
let private ntRecordProbe scratch =
    let struct (qc, tx, requests) = endpointCreate 32
    let struct (rc, replies, rx) = endpointCreate 8
    let directory = NtObjects.newDirectory 1
    let session = NtObjects.newSession true directory 1 NtStatus.eventRights
    let serial = bufMe ()
    let peer = NtSession.bind session requests replies serial false
    let send size =
        let src = kAdd scratch (pageBytes - size)
        kWr32 src 0<bytes> 0x00020001
        kWr32 src 4<bytes> 0
        kWr32 src 8<bytes> (int NtStatus.synchronize)
        if size = 14<bytes> then kWr16 src 12<bytes> 65
        endpointTrySendBytesTo tx serial src size = 1
    let check code =
        NtSession.pump peer scratch
        endpointTryRecv rx = 8 && endpointReadRecord rx scratch 8<bytes> = 1 &&
        sx32 (int64 (kRd32 scratch 0<bytes>)) = int code
    let mutable ok = send 12<bytes> && check NtStatus.invalidParameter && send 14<bytes> && check NtStatus.success
    let token = kRd32 scratch 4<bytes>
    kWr32 scratch 0<bytes> 7
    kWr32 scratch 4<bytes> token
    kWr32 scratch 8<bytes> 0
    ok <- ok && endpointTrySendBytesTo tx serial scratch 12<bytes> = 1
    NtSession.pump peer scratch
    ok <- ok && peer.Pending <> 0<NtStatus.handle>
    endpointCloseSend tx |> ignore
    NtSession.pump peer scratch
    let witness = NtObjects.newSession false directory 1 NtStatus.synchronize
    let missing = NtObjects.openEvent witness [|65uy;0uy|] NtStatus.synchronize
    NtObjects.rundown witness
    endpointRevoke qc |> ignore
    endpointRevoke rc |> ignore
    ok && peer.Closed && missing.Status = NtStatus.nameNotFound

// RBP4 uses two header pages like RBP3, but precedes the tag stream with
// a u16 grant count and one u16 page count per grant. The rest is padding.
let private ntReadGrants count scratch =
    let sizes = Array.zeroCreate count
    let mutable remaining = 0x4000000<bytes>
    let mutable ok = true
    let mutable i = 0
    while ok && i < count do
        let size = kRd16 scratch (10<bytes> + i * 2<bytes>) * pageBytes
        ok <- size > 0<bytes> && size <= UmSection.maxSize && size <= remaining / 2
        if ok then
            sizes.[i] <- size
            remaining <- remaining - 2 * size
            i <- i + 1
    if ok then Some sizes else None

let private ntGrantPadding media start scratch used limit =
    // Scratch holds the header page containing the final tag.
    let mutable at = used
    let mutable ok = true
    while ok && at < limit do
        let index = at % pageBytes
        if index = 0<bytes> then ok <- bufFrozenCopyOut media (start + at) scratch pageBytes
        ok <- ok && kRd16 scratch index = 0
        at <- at + 2<bytes>
    ok

let private ntReadPageHeader media start size scratch =
    size >= pageBytes && size % pageBytes = 0<bytes> &&
    bufFrozenCopyOut media start scratch pageBytes

// One 16-bit page-number/permission tag per image frame, in ascending order.
// The first header page is already in scratch; start is the image's base
// within the boot grant. Low tag bits encode R, RX or RW.
// RBP7 is RBP6 with 32-bit tags (RVA ||| permission), which can also name the
// extended image range. Raw file pages keep permission zero. Tags start at
// the next 4-byte boundary after the grants; the header is always 128 pages.
let private ntDecodePages allowGrants engine media start (size: int<bytes>) scratch =
    let magic = kRd32 scratch 0<bytes>
    let wide = engine && magic = 0x37504252
    let large = wide || (engine && magic = 0x36504252)
    let withGrants = allowGrants && (large || magic = 0x34504252)
    let grantCount = if withGrants then kRd16 scratch 8<bytes> else 0
    let tagSize = if wide then 4<bytes> else 2<bytes>
    let tagStart =
        if withGrants && wide then 12<bytes> + (grantCount / 2) * 4<bytes>
        elif withGrants then 10<bytes> + grantCount * 2<bytes>
        else 8<bytes>
    let header =
        match magic with
        | 0x32504252 -> 1
        | 0x33504252 -> 2
        | _ when withGrants ->
            if wide then 128 elif large then 8 else 2
        | _ -> 0
    let count = size / pageBytes - header
    // Each grant takes two target view slots; bound descriptors independently.
    if header = 0 || count < 1 || count > (header * pageBytes - tagStart) / tagSize || count > 131068 ||
       (withGrants && (grantCount < 1 || grantCount > 16)) then None
    else
        let grants = if withGrants then ntReadGrants grantCount scratch else None
        if withGrants && Option.isNone grants then None
        else
            let entry = kRd32 scratch 4<bytes>
            let pages : ComponentImages.Page[] = Array.zeroCreate count
            let frames : KPtr[] = Array.zeroCreate count
            let mutable last = -1
            let mutable bridge = false
            let mutable target = false
            // An even grant count leaves one u16 of padding before u32 tags.
            let mutable ok = not wide || grantCount % 2 = 1 || kRd16 scratch (tagStart - 2<bytes>) = 0
            let mutable i = 0
            while ok && i < count do
                let at = tagStart + i * tagSize
                let index = at % pageBytes
                if index = 0<bytes> then ok <- bufFrozenCopyOut media (start + at) scratch pageBytes
                let tag = if wide then kRd32 scratch index else kRd16 scratch index
                let file = large && tag &&& 3 = 0
                let rva =
                    if wide then tag &&& ~~~3
                    else (tag >>> 2) * int pageBytes + (if file then 0xc000000 else 0)
                let mode = if file then 1 else tag &&& 3
                let raw = withGrants && mode = 1 && rva >= 0x3000000 && rva < 0x4000000
                let limit = if large then 0x4000000 else 0x2000000
                let extended = wide && rva >= 0x10200000 && rva < 0x3fe00000
                ok <- ok && rva > last && rva &&& 4095 = 0 &&
                      (if file then rva >= 0xc000000 && rva < 0x10000000
                       else raw || extended || rva <= 0x20000 || (rva >= 0xe00000 && rva < limit)) &&
                      mode >= 1 && mode <= 3
                if ok then
                    if rva = 0x20000 && mode = 2 then bridge <- true
                    if rva < 0x20000 && mode = 2 && entry >= rva && entry < rva + int pageBytes then target <- true
                    let kind =
                        if mode = 2 then ComponentImages.Code
                        elif mode = 3 then ComponentImages.PrivateData
                        else ComponentImages.Constant
                    pages.[i] <- { Rva = rva * 1<bytes>; Kind = kind; Start = 0<bytes>; Data = [||] }
                    let frame = umTryNewPage ()
                    frames.[i] <- frame
                    ok <- frame <> kptrNull && bufFrozenCopyOut media (start + (i+header) * pageBytes) frame pageBytes
                    last <- rva
                i <- i + 1
            let image = { Layout = { Entry = entry * 1<bytes>; Pages = pages }; Frames = frames }
            if ok && bridge && target && (not withGrants || ntGrantPadding media start scratch (tagStart + count * tagSize) (header * pageBytes)) then
                Some (struct (image, grants))
            else
                putS "[PAGER] invalid page directory at "; putd i; putS " last="; putx last; nl ()
                releaseImage image
                None

let private ntLoadPages allowGrants engine media size scratch =
    if ntReadPageHeader media 0<bytes> size scratch then
        ntDecodePages allowGrants engine media 0<bytes> size scratch
    else None

let private ntMapGrants (sizes: int<bytes>[]) root client =
    let ready = UmSection.createTarget root
    match ready with
    | None -> None
    | Some target ->
        let mutable va = UmSection.apertureBase
        let mutable ok = true
        let mutable i = 0
        while ok && i < sizes.Length do
            let size = sizes.[i]
            let span = int64 size * 1L<userva>
            let alias = va + span
            match UmSection.create target size true with
            | Some section ->
                ok <- UmSection.map section target va 0<bytes> size UmSection.OwnerWrite &&
                      UmSection.map section target alias 0<bytes> size UmSection.ReadOnly
                // Only the USER heap and GDI handle-table aliases are
                // delegated, never the executive pools or display backing.
                match client with
                | Some reader when ok && (i = 2 || i = 3) ->
                    ok <- UmSection.map section reader alias 0<bytes> size UmSection.ReadOnly
                | _ -> ()
            | None -> ok <- false
            va <- alias + span
            i <- i + 1
        if ok then ready
        else
            UmSection.releaseTarget target
            None

// The network half is a grant and its private transfer buffer.
type private EngineLaunch = NtResources.Launch<TcpGrant.Grant * byte[]>

// One DLL of the file volume, built by this process for one view in one child
// root. Nothing else ever maps its frames, and the guest names it only by unit.
// The kinds say how a page may be mapped: 0 not at all, 1 constant, 2 code or 3
// private data. A frame is null while its page is all zero, and once a private
// page has gone to the child's own leaf.
// Demand-paged read-only PE32+ image backed directly by contiguous sectors on
// the G: (RBTGAME1) NVMe installation volume (eliminates the engine.pages cap).
type private PeSectionMap =
    { SecRva: int; SecRawOff: int; SecRawSize: int; SecVirtEnd: int }

type private GameImageBacking =
    { BaseLba: int64
      FileSize: int64
      Delta: int64
      ImageBase: int64
      OptOffset: int
      HeaderBytes: int
      Sections: PeSectionMap[]
      RelocData: byte[]
      // Byte offset into RelocData of the first IMAGE_BASE_RELOCATION block for
      // page index `p` (or -1 if page `p` has no relocations).
      RelocPageOffset: int[]
      ScratchPage: KPtr }

type private FileImage =
    { FileUnit: int
      FilePages: int
      FileKinds: byte[]
      FileFrames: KPtr[]
      GameBacking: GameImageBacking option }

let private freeFrames (frames: KPtr[]) =
    for i = 0 to frames.Length - 1 do
        if frames.[i] <> kptrNull then
            pageFreeK frames.[i]
            frames.[i] <- kptrNull

let private freeLoadedImage (loaded: FileImage) =
    freeFrames loaded.FileFrames
    match loaded.GameBacking with
    | Some b when b.ScratchPage <> kptrNull -> pageFreeK b.ScratchPage
    | _ -> ()

// A subordinate process shares the issuer's executive, guard stacks, clock
// and I/O aperture. Client data and the user VAD range are private. The
// coordinator owns the immutable image template until every process exits.
type private EngineSpace =
    { Token: int; Tables: KPtr; Views: UmSection.Target
      // Serial of the supervision delegated for Tables, checked on requests
      // the host stages for this child.
      Delegation: int64
      // Per-root admission: start (64 KiB allocation units) -> end page.
      Images: int[]
      // The admitted images that came from the file volume, not the package.
      mutable Loaded: FileImage list
      // Unit of the one external executable this root may run, negated once that
      // image is released. Zero until one is admitted.
      mutable Executable: int
      // Namespace group, nonzero only while attached.
      mutable Group: int
      mutable Launch: EngineLaunch option
      Sparse: NtSparse.Space
      LowSparse: NtSparse.Space }

let private engineChild delegation directory sharedData counter (image: LoadedImage) token =
    let tables = umTryCreateAddressSpace ()
    if tables = kptrNull then None
    else
        let mutable ok = true
        let mutable hasClient = false
        let mutable i = 0
        while ok && i < image.Frames.Length do
            let page = image.Layout.Pages.[i]
            // Only the boot NTDLL and initial native executable are eager.
            if page.Rva >= 0x1400000<bytes> && page.Rva < 0x1900000<bytes> then
                hasClient <- true
                let va = umUserWindowBase + int64 page.Rva * 1L<userva>
                let frame = image.Frames.[i]
                if page.Kind = ComponentImages.PrivateData then
                    let copy = privatePage tables va
                    ok <- copy <> kptrNull && frame <> kptrNull
                    if ok then kCopy copy frame pageBytes
                else
                    let flags = if page.Kind = ComponentImages.Code then 5L else umNx ||| 5L
                    ok <- frame <> kptrNull && umTryMapUserPage tables va (paddrOfKva frame) (flags ||| umLoan)
            i <- i + 1
        ok <- ok && hasClient
        if ok then
            // Borrow the low KUSER_SHARED_DATA subtree. When PML4[0] is private,
            // borrow only PDPT[1] so PDPT[2] (low-VA VADs) and PDPT[5] (fixed EXE)
            // stay owned by this child root. Preallocate session/kernel-stack PTs.
            let t0 = kRd64 tables 0<bytes>
            if pageLowWindowActive () && t0 &&& (0x87L ||| umLoan) = 7L && sharedData &&& 5L = 5L then
                let childPdpt0 = kvaOfPaddr (paddrOf (t0 &&& umPageAddressMask))
                let execPdpt0 = kvaOfPaddr (paddrOf (sharedData &&& umPageAddressMask))
                let ksd = kRd64 execPdpt0 8<bytes>
                if ksd &&& 5L = 5L then kWr64 childPdpt0 8<bytes> (ksd ||| umLoan)
                else ok <- false
            else
                kWr64 tables 0<bytes> (sharedData ||| umLoan)
            let child = engineDirectory tables
            for index = 0 to 511 do
                if engineShared index then
                    let at = index * 8<bytes>
                    if index >= 40 && index < 52 && kRd64 directory at = 0L then
                        let pt = umTryNewPage ()
                        if pt = kptrNull then ok <- false
                        else kWr64 directory at (int64 (paddrOfKva pt) ||| 7L)
                    let entry = kRd64 directory at
                    if entry &&& 7L = 7L then kWr64 child at (entry ||| umLoan)
        match (if ok then UmSection.createTarget tables else None) with
        | Some views ->
            // The host may run one application for exactly this root, until the
            // owner withdraws it. The token itself carries no authority.
            let serial = UserProcess.delegateChild delegation tables appThreadLimit
            if serial = 0L then
                UmSection.releaseTarget views
                umFreeUserTable tables 4
                None
            else
                Some { Token = token; Tables = tables; Views = views; Delegation = serial; Images = Array.zeroCreate fixedExeUnitEnd
                       Loaded = []; Executable = 0; Group = 0; Launch = None
                       Sparse = NtSparse.create tables counter
                       LowSparse = NtSparse.createLow tables counter }
        | None ->
            umFreeUserTable tables 4
            None

// The host must hold no application of this child: either it has been joined, or
// it has made another request since the delegation was withdrawn.
let private retireEngineSpace (space: EngineSpace) =
    pcidUnregisterAlias space.Tables
    let freed = UmSection.releaseCounted space.Views
    // Sparse tables and frames stay owned by the root, which frees them.
    NtSparse.retire space.Sparse
    NtSparse.retire space.LowSparse
    let released = freed + releaseUserPages space.Tables 4
    // The root only borrowed these, so its account does not count them.
    for loaded in space.Loaded do freeLoadedImage loaded
    space.Loaded <- []
    released

let private drainWithdrawn (withdrawn: EngineSpace option[]) =
    for i = 0 to withdrawn.Length - 1 do
        match withdrawn.[i] with
        | Some space ->
            withdrawn.[i] <- None
            retireEngineSpace space |> ignore
        | None -> ()

// Count this generation, not a global free-page delta affected by its
// live peer. Revoke all projections while their destination roots exist.
// Immutable image frames and the worker's persistent disk are not charged.
let private reapEngine mode host window root target (spaces: EngineSpace option[]) forced =
    let struct (backing, sections, views) = UmSection.ownership target
    let mutable privatePages = ntOwnedPages root 4
    let mutable roots = 1
    let mutable released = UmSection.releaseCounted target
    for space in spaces do
        match space with
        | Some child ->
            roots <- roots + 1
            privatePages <- privatePages + ntOwnedPages child.Tables 4
            released <- released + retireEngineSpace child
        | None -> ()
    released <- released + releaseUserPages root 4
    // Each child owns one view target cell but no section directory.
    let charged = privatePages + backing + roots - 1
    putS "[PAGER] reap mode="; putd mode; putS " host="; putd (int (int64 host >>> 32))
    putS " forced="; putd (if forced then 1 else 0)
    putS " roots="; putd roots; putS " private="; putd privatePages
    putS " sections="; putd sections; putS " views="; putd views
    putS " backing="; putd backing; putS " released="; putd released
    putS " host-pages="; putd window; nl ()
    released = charged

let private interrupted (screen: DesktopScreen option) =
    match screen with
    | Some display -> display.Exit = ForceRestart || display.Exit = DisplayLost
    | None -> false

// The decoded template is sorted and remains owned by the composer until
// all roots retire. Sparse PE gaps never acquire a synthetic zero page.
let private enginePage (image: LoadedImage) page =
    let mutable lo = 0
    let mutable hi = image.Frames.Length
    while lo < hi do
        let mid = (lo + hi) / 2
        if image.Layout.Pages.[mid].Rva < page * pageBytes then lo <- mid + 1
        else hi <- mid
    if lo < image.Frames.Length && image.Layout.Pages.[lo].Rva = page * pageBytes then lo else -1

// First admission unit of the image interval containing this page.
let private engineImageUnit page =
    if page < 0x4000 then 0x190
    elif page < 0x3fc00 then 0x1020
    else fixedExeUnitStart

let private externalUnit unit = unit >= 0x1020 && unit < fixedExeUnitEnd

// SizeOfImage and file characteristics of the sealed PE whose headers start
// this unit. The size is zero if there is none.
let private sealedImage (image: LoadedImage) unit =
    let index = enginePage image (unit * 16)
    if index < 0 || image.Layout.Pages.[index].Kind <> ComponentImages.Constant then struct (0, 0)
    else
        let header = image.Frames.[index]
        let pe = kRd32 header 60<bytes>
        if kRd16 header 0<bytes> <> 0x5a4d || pe < 64 || pe > 4012 || kRd32 header (pe * 1<bytes>) <> 0x4550 then struct (0, 0)
        else struct (kRd32 header ((pe + 80) * 1<bytes>), kRd16 header ((pe + 22) * 1<bytes>))

let private sealedImageBase (image: LoadedImage) unit =
    let index = enginePage image (unit * 16)
    if index < 0 || image.Layout.Pages.[index].Kind <> ComponentImages.Constant then 0L
    else
        let header = image.Frames.[index]
        let pe = kRd32 header 60<bytes>
        if kRd16 header 0<bytes> <> 0x5a4d || pe < 64 || pe > 4012 || kRd32 header (pe * 1<bytes>) <> 0x4550 then 0L
        else kRd64 header ((pe + 48) * 1<bytes>)

let private isExecutable flags = flags &&& 0x2000 = 0 // not IMAGE_FILE_DLL

let private engineCommit (image: LoadedImage) (space: EngineSpace) unit pages =
    let ranges = space.Images
    let first = unit * 16
    let last = first + pages
    let mutable valid = engineImagePage (int64 first) && engineImagePage (int64 last - 1L) &&
                        engineImageUnit first = engineImageUnit (last - 1)
    let mutable i = engineImageUnit first
    while valid && i * 16 < last do
        valid <- ranges.[i] <= first
        i <- i + 1
    if valid then
        let struct (size, flags) = sealedImage image unit
        let executable = externalUnit unit && isExecutable flags
        let fixedOk =
            unit < fixedExeUnitStart ||
            (pageFixedExeActive () && executable &&
             sealedImageBase image unit = pageFixedExeBase + int64 (unit - fixedExeUnitStart) * 65536L)
        valid <- fixedOk && size = pages * int pageBytes &&
                 (not executable || space.Executable = 0 || space.Executable = unit || space.Executable = -unit)
        if valid then
            ranges.[unit] <- last
            if executable && space.Executable = 0 then space.Executable <- unit
    valid

let private loadedImage (space: EngineSpace) unit =
    List.tryFind (fun (loaded: FileImage) -> loaded.FileUnit = unit) space.Loaded

// Read `length` bytes at `fileOffset` from the G: installation extent `(baseLba, fileSize)`
// into `dst` (zero-filling any bytes past `fileSize`). Uses `scratch` (1 page) for unaligned edges.
let private gameReadBytes (disk: DesktopEnvironment) (baseLba: int64) (fileSize: int64)
                          (scratch: KPtr) (fileOffset: int64) (dst: KPtr) (length: int) : bool =
    if length <= 0 then true
    elif fileOffset < 0L || fileOffset >= fileSize then
        kZero dst (length * 1<bytes>)
        true
    else
        let avail = int (min (int64 length) (fileSize - fileOffset))
        if avail < length then kZero (kAdd dst (avail * 1<bytes>)) ((length - avail) * 1<bytes>)
        let mutable pos = 0
        let mutable ok = true
        while ok && pos < avail do
            let cur = fileOffset + int64 pos
            let sec = cur / 512L
            let inSec = int (cur &&& 511L)
            let rem = avail - pos
            // Fast path: sector-aligned full-sector run directly into dst
            if inSec = 0 && rem >= 512 then
                let secs = min (rem / 512) 64
                ok <- desktopInstallReadDirect disk (baseLba + sec) secs (kAdd dst (pos * 1<bytes>))
                pos <- pos + secs * 512
            else
                let take = min rem (512 - inSec)
                ok <- desktopInstallReadDirect disk (baseLba + sec) 1 scratch
                if ok then kCopy (kAdd dst (pos * 1<bytes>)) (kAdd scratch (inSec * 1<bytes>)) (take * 1<bytes>)
                pos <- pos + take
        ok

let private relocU16 (buf: byte[]) (at: int) =
    int buf.[at] ||| (int buf.[at + 1] <<< 8)

let private relocU32 (buf: byte[]) (at: int) =
    int buf.[at] ||| (int buf.[at + 1] <<< 8) ||| (int buf.[at + 2] <<< 16) ||| (int buf.[at + 3] <<< 24)

// Map one page of a demand-paged G: PE32+ image: read only this 4 KiB page from NVMe
// and apply exact DIR64 relocations (including any straddling the page boundary).
let private populateGamePage (disk: DesktopEnvironment) (b: GameImageBacking) (index: int) (frame: KPtr) : bool =
    let pageRva = index * 4096
    kZero frame 4096<bytes>
    let mutable ok = true
    if pageRva < b.HeaderBytes then
        let take = min 4096 (b.HeaderBytes - pageRva)
        ok <- gameReadBytes disk b.BaseLba b.FileSize b.ScratchPage (int64 pageRva) frame take
        if ok && pageRva = 0 && b.OptOffset + 32 <= 4096 then
            kWr64 frame ((b.OptOffset + 24) * 1<bytes>) b.ImageBase
    else
        let mutable found = -1
        let mutable si = 0
        while found < 0 && si < b.Sections.Length do
            let s = b.Sections.[si]
            if pageRva >= s.SecRva && pageRva < s.SecVirtEnd then found <- si
            si <- si + 1
        if found >= 0 then
            let s = b.Sections.[found]
            let inSec = pageRva - s.SecRva
            if inSec < s.SecRawSize then
                let take = min 4096 (s.SecRawSize - inSec)
                ok <- gameReadBytes disk b.BaseLba b.FileSize b.ScratchPage (int64 s.SecRawOff + int64 inSec) frame take
    // Helper: read an 8-byte raw value at `rva` across section/file (for straddling relocs only)
    let readRaw64 (rva: int) : struct (bool * int64) =
        let mutable sFound = -1
        let mutable si = 0
        while sFound < 0 && si < b.Sections.Length do
            let s = b.Sections.[si]
            if rva >= s.SecRva && rva < s.SecVirtEnd then sFound <- si
            si <- si + 1
        if sFound < 0 then
            if rva < b.HeaderBytes then
                let tmp = b.ScratchPage
                // Use upper half of ScratchPage (+2048) as 8-byte staging while lower half does sector I/O
                let dst8 = kAdd tmp 2048<bytes>
                if gameReadBytes disk b.BaseLba b.FileSize tmp (int64 rva) dst8 8 then
                    struct (true, kRd64 dst8 0<bytes>)
                else struct (false, 0L)
            else struct (true, 0L)
        else
            let s = b.Sections.[sFound]
            let inSec = rva - s.SecRva
            if inSec >= s.SecRawSize then struct (true, 0L)
            else
                let dst8 = kAdd b.ScratchPage 2048<bytes>
                let take = min 8 (s.SecRawSize - inSec)
                kZero dst8 8<bytes>
                if gameReadBytes disk b.BaseLba b.FileSize b.ScratchPage (int64 s.SecRawOff + int64 inSec) dst8 take then
                    struct (true, kRd64 dst8 0<bytes>)
                else struct (false, 0L)
    // Apply DIR64 relocations inside this page (and any straddling from page `index - 1`).
    if ok && b.Delta <> 0L && b.RelocData.Length > 0 then
        // 1. Check previous page for any DIR64 reloc at off in 4089..4095 straddling into this page
        if index > 0 && b.RelocPageOffset.[index - 1] >= 0 then
            let mutable pos = b.RelocPageOffset.[index - 1]
            let prevRva = (index - 1) * 4096
            while ok && pos + 8 <= b.RelocData.Length && relocU32 b.RelocData pos = prevRva do
                let blen = relocU32 b.RelocData (pos + 4)
                if blen < 8 || pos + blen > b.RelocData.Length then ok <- false
                else
                    let mutable e = pos + 8
                    while ok && e + 2 <= pos + blen do
                        let v = relocU16 b.RelocData e
                        let ty = v >>> 12
                        let off = v &&& 4095
                        if ty = 10 && off > 4088 then
                            let struct (rok, raw64) = readRaw64 (prevRva + off)
                            if not rok then ok <- false
                            else
                                let relocated = raw64 + b.Delta
                                let firstPart = 4096 - off
                                for k = firstPart to 7 do
                                    let bval = int ((relocated >>> (8 * k)) &&& 255L)
                                    kWr8 frame ((k - firstPart) * 1<bytes>) bval
                        e <- e + 2
                    pos <- pos + blen
        // 2. Apply this page's own relocations
        if ok && b.RelocPageOffset.[index] >= 0 then
            let mutable pos = b.RelocPageOffset.[index]
            while ok && pos + 8 <= b.RelocData.Length && relocU32 b.RelocData pos = pageRva do
                let blen = relocU32 b.RelocData (pos + 4)
                if blen < 8 || pos + blen > b.RelocData.Length then ok <- false
                else
                    let mutable e = pos + 8
                    while ok && e + 2 <= pos + blen do
                        let v = relocU16 b.RelocData e
                        let ty = v >>> 12
                        let off = v &&& 4095
                        if ty = 10 then
                            if off <= 4088 then
                                kWr64 frame (off * 1<bytes>) (kRd64 frame (off * 1<bytes>) + b.Delta)
                            else
                                let struct (rok, raw64) = readRaw64 (pageRva + off)
                                if not rok then ok <- false
                                else
                                    let relocated = raw64 + b.Delta
                                    let firstPart = 4096 - off
                                    for k = 0 to firstPart - 1 do
                                        let bval = int ((relocated >>> (8 * k)) &&& 255L)
                                        kWr8 frame ((off + k) * 1<bytes>) bval
                        e <- e + 2
                    pos <- pos + blen
    ok

// Map one page of an image from the file volume. Code is never writable and data
// never executable. Constants and code stay the image's own frames; a private
// page belongs to the child's root from here on, like any other private leaf.
let private loadedPage (disk: DesktopEnvironment) (space: EngineSpace) (loaded: FileImage) page err =
    let index = page - loaded.FileUnit * 16
    let kind = int loaded.FileKinds.[index]
    let slot = umLeafSlot space.Tables (umUserWindowBase + int64 page * 4096L<userva>)
    if kind = 0 || (err = 20 && kind <> 2) || (err = 6 && kind <> 3) then false
    // A resident page that denied the access must not be replaced.
    elif slot <> kptrNull && kRd64 slot 0<bytes> &&& 1L <> 0L then false
    else
        let mutable ok = true
        if loaded.FileFrames.[index] = kptrNull then
            let fresh = umTryNewPage ()
            if fresh = kptrNull then ok <- false
            else
                match loaded.GameBacking with
                | Some b ->
                    if populateGamePage disk b index fresh then
                        loaded.FileFrames.[index] <- fresh
                    else
                        pageFreeK fresh
                        ok <- false
                | None ->
                    loaded.FileFrames.[index] <- fresh
        let frame = if ok then loaded.FileFrames.[index] else kptrNull
        let flags = if kind = 2 then 5L ||| umLoan elif kind = 3 then umNx ||| 7L else umNx ||| 5L ||| umLoan
        let mapped =
            ok && frame <> kptrNull &&
            umTryMapUserPage space.Tables (umUserWindowBase + int64 page * 4096L<userva>) (paddrOfKva frame) flags
        if mapped && kind = 3 then loaded.FileFrames.[index] <- kptrNull
        mapped

let private engineImage (disk: DesktopEnvironment) (image: LoadedImage) (space: EngineSpace) word =
    let op = word >>> 24
    let ranges = space.Images
    let va page = engineImageVa (int64 page)
    // The legacy one-word form can only name the low interval.
    if op = 0x3e then engineCommit image space ((word >>> 14) &&& 1023) ((word &&& 0x3fff) + 1)
    elif op = 0x3f then
        let unit = word &&& 0xffffff
        if unit >= ranges.Length || ranges.[unit] = 0 then false
        else
            let startVa = int64 (va (unit * 16))
            let pageCount = ranges.[unit] - unit * 16
            for page = unit * 16 to ranges.[unit] - 1 do
                let slot = umLeafSlot space.Tables (va page)
                if slot <> kptrNull then
                    let entry = kRd64 slot 0<bytes>
                    kWr64 slot 0<bytes> 0L
                    if entry &&& (umLoan ||| 5L) = 5L then
                        pageFreeK (kvaOfPaddr (paddrOf (entry &&& umPageAddressMask)))
            pcidFlushSpaceRange space.Tables startVa pageCount
            ranges.[unit] <- 0
            // No leaf borrows these frames any more.
            match loadedImage space unit with
            | Some loaded ->
                space.Loaded <- List.filter (fun (other: FileImage) -> other.FileUnit <> unit) space.Loaded
                freeLoadedImage loaded
            | None -> ()
            if space.Executable = unit then space.Executable <- -unit
            true
    else
        let page = word &&& 0x3ffff
        let err = (word >>> 18) &&& 63
        let mutable unit = page / 16
        if not (engineImagePage (int64 page)) || (err <> 4 && err <> 6 && err <> 20) then false
        else
            let lowest = engineImageUnit page
            while unit >= lowest && ranges.[unit] = 0 do unit <- unit - 1
            // A first touch may add a page table. Tell the application's alias,
            // which otherwise skips the extended range.
            let announce () =
                if engineExtended (page >>> 9) &&
                   kRd64 (engineDirectory space.Tables) ((page >>> 9) * 8<bytes>) &&& 1L = 0L then
                    kWr64 space.Tables engineExtendedOff (kRd64 space.Tables engineExtendedOff + 2L)
            let loaded = if ranges.[unit] > page then loadedImage space unit else None
            let index = if ranges.[unit] > page && Option.isNone loaded then enginePage image page else -1
            if Option.isSome loaded then
                announce ()
                loadedPage disk space (Option.get loaded) page err
            elif index < 0 then false
            else
                announce ()
                let kind = image.Layout.Pages.[index].Kind
                let frame = image.Frames.[index]
                if err = 20 && kind <> ComponentImages.Code then false
                elif err = 6 && kind <> ComponentImages.PrivateData then false
                elif kind = ComponentImages.PrivateData then
                    let copy = privatePage space.Tables (va page)
                    if copy <> kptrNull then kCopy copy frame pageBytes
                    copy <> kptrNull
                else
                    let flags = if kind = ComponentImages.Code then 5L else umNx ||| 5L
                    umTryMapUserPage space.Tables (va page) (paddrOfKva frame) (flags ||| umLoan)

// ---- Images from the file volume ----
//
// DLLs, and executables as mere images: loading one starts nothing, and it never
// becomes the root's Executable, which only engineCommit sets for a sealed image.
//
// Only a launch with execute granted on W: gets here (ImageExec below). The guest
// reads the file through its ring as always, with paging reads of an image pin. The
// file service performs those only for a handle opened for execution. For each one
// this process rings the doorbell itself, and copies the answer out before the
// guest runs again. So a stage holds what the service returned, and nothing that
// the guest wrote. The pin forbids every write to the file. If a stage begins and
// ends under one unbroken pin, it is therefore one version of one file.
//
// The commit parses the stage, never trusting the guest's own parser, and builds
// the image in new frames, already relocated. Its address is chosen here too.

// Most bytes of a file, and most pages of all such images in one engine.
let private fileImageBytes = 0x20000000L
let private fileImagePages = 131072

type private FileStage =
    { StageToken: int; StageHandle: int64; StageSize: int; StageFrames: KPtr[]; mutable StageNext: int }

// The ring layout of NtFileWire: submissions, then their answers at the same
// index, because the service answers every call and in order.
let private ringEntry (window: KPtr) ring index = kAdd window ((ring + (index &&& 31) * 128) * 1<bytes>)
let private ringSubmitted (rings: NtFileWire.Rings) =
    let struct (window, _) = NtFileWire.ringMemory rings
    kRd32 window 64<bytes>

// Whether calls first to last - 1 leave alone the pin of this handle: unpin,
// cleanup and close all name it. Indices wrap, and only 32 calls fit.
let private pinUndisturbed (rings: NtFileWire.Rings) handle first last =
    let struct (window, _) = NtFileWire.ringMemory rings
    let count = last - first
    let mutable quiet = count >= 0 && count <= 32
    if quiet then
        for i = 0 to count - 1 do
            let request = ringEntry window 4096 (first + i)
            let op = kRd32 request 4<bytes>
            if (op = 41 || op = 12 || op = 13) && kRd64 request 8<bytes> = handle && kRd32 request 100<bytes> = 0 then
                quiet <- false
    quiet

// Serve the ring, whose last call must be the next read of an image, and add what
// it returned to the stage. served is the submission index at the last doorbell.
// Returns whether the service is alive, and the stage if it is intact. The caller
// frees the old stage if this returns none.
let private stageFile (rings: NtFileWire.Rings) token served (old: FileStage option) : struct (bool * FileStage option) =
    let struct (window, bytes) = NtFileWire.ringMemory rings
    let tail = kRd32 window 64<bytes>
    let request = ringEntry window 4096 (tail - 1)
    let reply = ringEntry window 8192 (tail - 1)
    let handle = kRd64 request 8<bytes>
    let offset = kRd64 request 88<bytes>
    let length = kRd32 request 96<bytes>
    let bulk = kRd32 request 104<bytes>
    let room = kRd32 request 108<bytes>
    let cookie = kRd64 request 112<bytes>
    let proper =
        tail <> served &&
        kRd32 request 0<bytes> = int NtFileWire.Magic && kRd32 request 4<bytes> = 42 &&
        kRd32 request 24<bytes> = 0 && kRd32 request 28<bytes> = 0 &&
        kRd32 request 32<bytes> = 2 && kRd32 request 100<bytes> = 0 &&
        length >= 4096 && length &&& 4095 = 0 && room >= length &&
        bulk >= NtFileWire.BulkStart && bulk <= int bytes - length &&
        offset >= 0L && offset < fileImageBytes
    let continues =
        match old with
        | Some stage ->
            stage.StageToken = token && stage.StageHandle = handle && offset = int64 stage.StageNext &&
            pinUndisturbed rings handle served (tail - 1)
        | None -> offset = 0L
    // Nothing left in this slot can pass for the answer.
    if proper then kZero reply 128<bytes>
    if NtFileWire.doorbell rings <> 0 then struct (false, None)
    else
        let size = kRd64 reply 32<bytes>
        let count = kRd32 reply 92<bytes>
        let answered =
            proper && continues &&
            kRd32 reply 0<bytes> = int NtFileWire.Magic && kRd32 reply 4<bytes> = 0 && kRd64 reply 112<bytes> = cookie &&
            size > offset && size <= fileImageBytes && int64 count = min (int64 length) (size - offset)
        let stage =
            if not answered then None
            else
                match old with
                | Some stage when int64 stage.StageSize = size -> old
                | Some _ -> None
                | None ->
                    Some { StageToken = token; StageHandle = handle; StageSize = int size
                           StageFrames = Array.create ((int size + 4095) / 4096) kptrNull; StageNext = 0 }
        match stage with
        | None -> struct (true, None)
        | Some current ->
            let mutable copied = 0
            let mutable ok = true
            while ok && copied < count do
                let frame = umTryNewPage ()
                if frame = kptrNull then ok <- false
                else
                    let part = min 4096 (count - copied)
                    current.StageFrames.[(int offset + copied) / 4096] <- frame
                    kCopy frame (kAdd window ((bulk + copied) * 1<bytes>)) (part * 1<bytes>)
                    copied <- copied + part
            if ok then
                current.StageNext <- int offset + count
                struct (true, stage)
            else
                freeFrames current.StageFrames
                struct (true, None)

// Little endian fields at any offset of a run of frames. The caller checks bounds.
let private frameByte (frames: KPtr[]) at = kRd8 frames.[at / 4096] ((at &&& 4095) * 1<bytes>)
let private frame16 frames at = frameByte frames at ||| (frameByte frames (at + 1) <<< 8)
let private frame32 (frames: KPtr[]) at =
    if at &&& 4095 <= 4092 then kRd32 frames.[at / 4096] ((at &&& 4095) * 1<bytes>)
    else frame16 frames at ||| (frame16 frames (at + 2) <<< 16)
let private frame64 frames at =
    (int64 (frame32 frames at) &&& 0xffffffffL) ||| (int64 (frame32 frames (at + 4)) <<< 32)
let private setFrame64 (frames: KPtr[]) at (value: int64) =
    if at &&& 4095 <= 4088 then kWr64 frames.[at / 4096] ((at &&& 4095) * 1<bytes>) value
    else
        for i = 0 to 7 do
            let to_ = at + i
            kWr8 frames.[to_ / 4096] ((to_ &&& 4095) * 1<bytes>) (int ((value >>> (8 * i)) &&& 255L))

// Give every one of these pages of an image a frame. False if one is in a gap.
let private imageFrames (kinds: byte[]) (frames: KPtr[]) at length =
    let mutable ok = at >= 0 && length > 0 && int64 at + int64 length <= int64 kinds.Length * 4096L
    if ok then
        let last = (at + length - 1) / 4096
        let mutable page = at / 4096
        while ok && page <= last do
            if kinds.[page] = 0uy then ok <- false
            else
                if frames.[page] = kptrNull then frames.[page] <- umTryNewPage ()
                ok <- frames.[page] <> kptrNull
            page <- page + 1
    ok

// Copy file bytes to an image, whose pages all have frames.
let private copyFrames (source: KPtr[]) from (target: KPtr[]) at length =
    let mutable moved = 0
    while moved < length do
        let a = from + moved
        let b = at + moved
        let part = min (length - moved) (4096 - max (a &&& 4095) (b &&& 4095))
        kCopy (kAdd target.[b / 4096] ((b &&& 4095) * 1<bytes>)) (kAdd source.[a / 4096] ((a &&& 4095) * 1<bytes>)) (part * 1<bytes>)
        moved <- moved + part

// Apply the base relocations of a PE32+ image: only DIR64 ones, and padding.
let private relocateFrames (kinds: byte[]) (frames: KPtr[]) table (size: int) (delta: int64) =
    let finish = table + size
    let mutable ok = imageFrames kinds frames table size
    let mutable block = table
    while ok && finish - block >= 8 do
        let page = frame32 frames block
        let length = frame32 frames (block + 4)
        if page = 0 && length = 0 then block <- finish // padding to the end
        elif length < 8 || length &&& 1 <> 0 || length > finish - block || page < 0 || page > kinds.Length * 4096 then ok <- false
        else
            let mutable entry = block + 8
            while ok && entry < block + length do
                let value = frame16 frames entry
                let at = page + (value &&& 4095)
                match value >>> 12 with
                | 0 -> ()
                | 10 when imageFrames kinds frames at 8 -> setFrame64 frames at (frame64 frames at + delta)
                | _ -> ok <- false
                entry <- entry + 2
            block <- block + length
    ok

// The units of the external window that belong to packaged images, loaded or not.
let private packagedUnits (image: LoadedImage) : bool[] =
    let used = Array.create 0x3fc0 false
    for i = 0 to image.Layout.Pages.Length - 1 do
        let unit = int image.Layout.Pages.[i].Rva / 65536
        if externalUnit unit then used.[unit] <- true
    for unit = 0x1020 to 0x3fbf do
        if used.[unit] then
            let struct (size, _) = sealedImage image unit
            if size > 0 then
                for covered = unit to min 0x3fbf (unit + (size - 1) / 65536) do used.[covered] <- true
    used

// The lowest units where an image of this size meets no packaged image and no
// range already admitted to this root, or 0.
let private vacantUnits (packaged: bool[]) (space: EngineSpace) pages =
    let need = (pages + 15) / 16
    let mutable start = 0x1020
    let mutable unit = 0x1020
    while unit < 0x3fc0 && unit - start < need do
        if space.Images.[unit] <> 0 then
            // Skip the whole image, whose end is a page.
            unit <- max (unit + 1) ((space.Images.[unit] + 15) / 16)
            start <- unit
        else
            if packaged.[unit] then start <- unit + 1
            unit <- unit + 1
    if start + need <= 0x3fc0 && unit - start >= need then start else 0

// Build the staged file's image for this root. Returns its unit, or 0 with nothing
// kept. A section may be code or writable, never both, and none is shared.
let private commitFile (packaged: bool[]) (space: EngineSpace) (stage: FileStage) budget =
    let file = stage.StageFrames
    let size = stage.StageSize
    let pe = if size >= 512 && frame16 file 0 = 0x5a4d then frame32 file 60 else 0
    let opt = pe + 24
    if pe < 64 || pe &&& 3 <> 0 || pe > size - 264 || frame32 file pe <> 0x4550 then 0
    else
        let sections = frame16 file (pe + 6)
        let flags = frame16 file (pe + 22)
        let table = opt + frame16 file (pe + 20)
        let tableEnd = table + sections * 40
        let alignment = frame32 file (opt + 32)
        let extent = frame32 file (opt + 56)
        let headers = frame32 file (opt + 60)
        let valid =
            frame16 file (pe + 4) = 0x8664 && frame16 file opt = 0x20b && sections >= 1 && sections <= 96 &&
            // EXECUTABLE_IMAGE, which a DLL has too, without RELOCS_STRIPPED.
            flags &&& 3 = 2 && table >= opt + 240 &&
            alignment >= 4096 && alignment <= 65536 && alignment &&& (alignment - 1) = 0 &&
            extent > 0 && int64 extent <= fileImageBytes &&
            headers >= tableEnd && headers <= size && headers <= extent
        let pages = if valid then (extent + 4095) / 4096 else 0
        let unit = if valid && pages <= budget then vacantUnits packaged space pages else 0
        if unit = 0 then 0
        else
            let kinds = Array.create pages 0uy
            let frames = Array.create pages kptrNull
            let headerPages = (headers + 4095) / 4096
            for i = 0 to headerPages - 1 do kinds.[i] <- 1uy
            let mutable ok = imageFrames kinds frames 0 headers
            if ok then copyFrames file 0 frames 0 headers
            let mutable free = headerPages // the first page that no section has yet
            let mutable i = 0
            while ok && i < sections do
                let at = table + i * 40
                let virtualSize = frame32 file (at + 8)
                let rva = frame32 file (at + 12)
                let raw = frame32 file (at + 16)
                let from = frame32 file (at + 20)
                let rights = frame32 file (at + 36)
                let code = rights &&& 0x20000000 <> 0
                let writes = rights < 0 // bit 31, IMAGE_SCN_MEM_WRITE
                let length = if virtualSize <> 0 then virtualSize else raw
                let inside = length > 0 && rva > 0 && rva &&& (alignment - 1) = 0 && length <= pages * 4096 && rva <= pages * 4096 - length
                if not inside || rva / 4096 < free || raw < 0 || from < 0 ||
                   (code && writes) || (writes && rights &&& 0x10000000 <> 0) then ok <- false
                else
                    let count = (length + 4095) / 4096
                    for page = rva / 4096 to rva / 4096 + count - 1 do
                        kinds.[page] <- if code then 2uy elif writes then 3uy else 1uy
                    free <- rva / 4096 + count
                    let bytes = min raw (count * 4096)
                    if bytes > 0 then
                        ok <- from &&& 511 = 0 && from <= size - bytes && imageFrames kinds frames rva bytes
                        if ok then copyFrames file from frames rva bytes
                i <- i + 1
            let start = int64 umUserWindowBase + int64 unit * 65536L
            // An image without a relocation table has nothing to relocate.
            if ok && frame32 file (opt + 108) > 5 && frame32 file (opt + 156) <> 0 then
                ok <- relocateFrames kinds frames (frame32 file (opt + 152)) (frame32 file (opt + 156))
                                     (start - frame64 file (opt + 24))
            // The guest may later open the import addresses for writing. Those of an
            // executable must be data pages of its sections, never code or headers.
            // Read the final headers, which the relocations can reach.
            if ok && isExecutable flags then
                let iat = frame32 frames (opt + 208)
                let iatSize = frame32 frames (opt + 212)
                if iatSize <> 0 then
                    ok <- iat >= headerPages * 4096 && iatSize > 0 && iatSize <= pages * 4096 - iat
                    if ok then
                        for page = iat / 4096 to (iat + iatSize - 1) / 4096 do
                            if kinds.[page] <> 1uy && kinds.[page] <> 3uy then ok <- false
            if ok then
                setFrame64 frames (opt + 24) start
                space.Images.[unit] <- unit * 16 + pages
                space.Loaded <- { FileUnit = unit; FilePages = pages; FileKinds = kinds; FileFrames = frames; GameBacking = None } :: space.Loaded
                unit
            else
                freeFrames frames
                0

// Commit a demand-paged PE32+ image directly from the read-only G: (RBTGAME1)
// NVMe installation volume. Reads only the 4 KiB PE header and the .reloc directory
// up front; all code/data/rodata pages are faulted in lazily on demand with strict W^X.
let private commitGameImage (disk: DesktopEnvironment) (packaged: bool[]) (space: EngineSpace)
                            (baseLba: int64) (fileSize: int64) : int =
    let cap = desktopInstallCapacity disk
    let fileSectors = (fileSize + 511L) / 512L
    if fileSize < 512L || fileSize > 0x28000000L || baseLba < 0L || baseLba + fileSectors > cap then 0
    else
        let hdr = umTryNewPage ()
        let scratch = umTryNewPage ()
        if hdr = kptrNull || scratch = kptrNull then
            if hdr <> kptrNull then pageFreeK hdr
            if scratch <> kptrNull then pageFreeK scratch
            0
        else
            let hdrOk = gameReadBytes disk baseLba fileSize scratch 0L hdr (int (min 4096L fileSize))
            let pe = if hdrOk && kRd16 hdr 0<bytes> = 0x5a4d then kRd32 hdr 60<bytes> else 0
            let opt = pe + 24
            if not hdrOk || pe < 64 || pe &&& 3 <> 0 || pe > 4096 - 264 || kRd32 hdr (pe * 1<bytes>) <> 0x4550 then
                pageFreeK hdr
                pageFreeK scratch
                0
            else
                let sections = kRd16 hdr ((pe + 6) * 1<bytes>)
                let flags = kRd16 hdr ((pe + 22) * 1<bytes>)
                let table = opt + kRd16 hdr ((pe + 20) * 1<bytes>)
                let tableEnd = table + sections * 40
                let alignment = kRd32 hdr ((opt + 32) * 1<bytes>)
                let extent = kRd32 hdr ((opt + 56) * 1<bytes>)
                let headers = kRd32 hdr ((opt + 60) * 1<bytes>)
                let numDirs = kRd32 hdr ((opt + 108) * 1<bytes>)
                let relocRva = if numDirs > 5 then kRd32 hdr ((opt + 152) * 1<bytes>) else 0
                let relocSize = if numDirs > 5 then kRd32 hdr ((opt + 156) * 1<bytes>) else 0
                let prefBase = kRd64 hdr ((opt + 24) * 1<bytes>)
                let valid =
                    kRd16 hdr ((pe + 4) * 1<bytes>) = 0x8664 && kRd16 hdr (opt * 1<bytes>) = 0x20b &&
                    sections >= 1 && sections <= 96 && flags &&& 3 = 2 &&
                    table >= opt + 240 && tableEnd <= 4096 &&
                    alignment >= 4096 && alignment <= 65536 && alignment &&& (alignment - 1) = 0 &&
                    extent > 0 && int64 extent <= 0x28000000L &&
                    headers >= tableEnd && int64 headers <= fileSize && headers <= extent
                let pages = if valid then (extent + 4095) / 4096 else 0
                let unit = if valid then vacantUnits packaged space pages else 0
                if unit = 0 then
                    pageFreeK hdr
                    pageFreeK scratch
                    0
                else
                    let kinds = Array.create pages 0uy
                    let headerPages = (headers + 4095) / 4096
                    for p = 0 to headerPages - 1 do kinds.[p] <- 1uy
                    let secList = ResizeArray<PeSectionMap>(sections)
                    let mutable free = headerPages
                    let mutable ok = true
                    let mutable relocFileOff = -1L
                    let mutable si = 0
                    while ok && si < sections do
                        let at = table + si * 40
                        let virtualSize = kRd32 hdr ((at + 8) * 1<bytes>)
                        let rva = kRd32 hdr ((at + 12) * 1<bytes>)
                        let raw = kRd32 hdr ((at + 16) * 1<bytes>)
                        let from = kRd32 hdr ((at + 20) * 1<bytes>)
                        let rights = kRd32 hdr ((at + 36) * 1<bytes>)
                        let code = rights &&& 0x20000000 <> 0
                        let writes = rights < 0
                        let length = if virtualSize <> 0 then virtualSize else raw
                        let inside = length > 0 && rva > 0 && rva &&& (alignment - 1) = 0 && length <= pages * 4096 && rva <= pages * 4096 - length
                        if not inside || rva / 4096 < free || raw < 0 || from < 0 ||
                           (code && writes) || (writes && rights &&& 0x10000000 <> 0) then ok <- false
                        else
                            let count = (length + 4095) / 4096
                            let k = if code then 2uy elif writes then 3uy else 1uy
                            for p = rva / 4096 to rva / 4096 + count - 1 do kinds.[p] <- k
                            free <- rva / 4096 + count
                            let rawClamped = min raw (count * 4096)
                            if rawClamped > 0 && (int64 from + int64 rawClamped > fileSize) then ok <- false
                            secList.Add({ SecRva = rva; SecRawOff = from; SecRawSize = rawClamped; SecVirtEnd = rva + count * 4096 })
                            if relocSize > 0 && relocRva >= rva && relocRva + relocSize <= rva + raw then
                                relocFileOff <- int64 from + int64 (relocRva - rva)
                        si <- si + 1
                    // Load and index .reloc if present (only ~2.7 MiB for 365 MiB msedge.dll!)
                    let mutable relocBuf : byte[] = [||]
                    let relocPageOff = Array.create pages -1
                    if ok && relocSize > 0 then
                        if relocFileOff < 0L || relocSize > 16 * 1024 * 1024 then ok <- false
                        else
                            relocBuf <- Array.zeroCreate<byte> relocSize
                            let mutable rpos = 0
                            while ok && rpos < relocSize do
                                let take = min 4096 (relocSize - rpos)
                                if gameReadBytes disk baseLba fileSize scratch (relocFileOff + int64 rpos) hdr take then
                                    for b = 0 to take - 1 do
                                        relocBuf.[rpos + b] <- byte (kRd8 hdr (b * 1<bytes>) &&& 0xff)
                                    rpos <- rpos + take
                                else ok <- false
                            if ok then
                                let mutable pos = 0
                                while ok && relocSize - pos >= 8 do
                                    let prva = relocU32 relocBuf pos
                                    let blen = relocU32 relocBuf (pos + 4)
                                    if prva = 0 && blen = 0 then pos <- relocSize
                                    elif blen < 8 || blen &&& 1 <> 0 || blen > relocSize - pos || prva < 0 || prva &&& 4095 <> 0 || prva / 4096 >= pages then ok <- false
                                    else
                                        let pg = prva / 4096
                                        if relocPageOff.[pg] < 0 then relocPageOff.[pg] <- pos
                                        // Validate reloc types (only 0=pad and 10=DIR64)
                                        let mutable e = pos + 8
                                        while ok && e + 2 <= pos + blen do
                                            let ty = (relocU16 relocBuf e) >>> 12
                                            if ty <> 0 && ty <> 10 then ok <- false
                                            e <- e + 2
                                        pos <- pos + blen
                    pageFreeK hdr
                    if ok then
                        let start = int64 umUserWindowBase + int64 unit * 65536L
                        let backing =
                            { BaseLba = baseLba
                              FileSize = fileSize
                              Delta = start - prefBase
                              ImageBase = start
                              OptOffset = opt
                              HeaderBytes = headers
                              Sections = secList.ToArray()
                              RelocData = relocBuf
                              RelocPageOffset = relocPageOff
                              ScratchPage = scratch }
                        let frames = Array.create pages kptrNull
                        space.Images.[unit] <- unit * 16 + pages
                        space.Loaded <- { FileUnit = unit; FilePages = pages; FileKinds = kinds; FileFrames = frames; GameBacking = Some backing } :: space.Loaded
                        putS "[PAGER] demand-mapped G: PE unit="; putx unit; putS " pages="; putd pages
                        putS " relocB="; putd relocSize; nl ()
                        unit
                    else
                        pageFreeK scratch
                        0

let private engineDiskSectors = 32769L
let private engineHiveSectors = 1024L

// The exact size of an application's disk: system volume, then registry hive.
let umApplicationSectors : int64 = engineDiskSectors + engineHiveSectors

// The one endpoint an application's creator keeps: revoking it, closing it or
// retiring its creator all read as a stop. Requested latches the first one seen.
type private ApplicationStop = { Signal: RecvEndpoint; mutable Requested: bool }

// Client windows, their render lanes and one PCM pipe for the primary desktop.
// Clients and Lanes are parallel; entries below NextLane have been handed out.
type private DesktopServices =
    { Clients: GpuPort[]
      Lanes: Render.Port[]
      Wave: PcmClientPipe option
      // An application's connection to its launcher's file service.
      Files: NtFileWire.Port option
      // Whether its engine may load DLLs from W:. Only scopedInstance sets it, with
      // the grant of the very port that it made.
      ImageExec: bool
      // Grants sealed to executable images. This process owns each one until
      // it is retired, whether or not a root was ever admitted to it.
      mutable Entries: EngineLaunch[]
      // SharedGroup of each entry; empty when every namespace is private.
      Groups: int[]
      // Present only for an application, which never restarts.
      Stop: ApplicationStop option
      mutable NextLane: int }

let private noDesktopServices () : DesktopServices =
    { Clients = [||]; Lanes = [||]; Wave = None; Files = None; ImageExec = false; Entries = [||]; Groups = [||]; Stop = None; NextLane = 0 }

let private stopRequested (services: DesktopServices) =
    match services.Stop with
    | Some stop -> stop.Requested
    | None -> false

// Only an application has a stop endpoint, so it also selects production
// behavior. Boot configuration affects the harness alone.
let private isApplication (services: DesktopServices) = Option.isSome services.Stop

let private rootlessDesktop services = isApplication services || fwcfgFind "opt/fsc/engine-rootless" <> 0

// Any word or EOF is a stop. The result makes the pager recheck its state.
let private stopEvent (stop: ApplicationStop) =
    Wrap (endpointRecvEvent stop.Signal, fun _ ->
        stop.Requested <- true
        desktopInputReady)

// A guest's input wait can be indefinite, so it must also wake for a stop.
let private serviceWait (display: DesktopScreen) (services: DesktopServices) deadline =
    match services.Stop with
    | Some stop when display.Count = 0 ->
        syncUntil (Choose (stopEvent stop, RawSurface.inputReady display.Client)) deadline |> ignore
        // Input is either ready now or the deadline has passed.
        if stop.Requested then 0 else desktopWait display (deadlineInMs 0L<ms>)
    | _ -> desktopWait display deadline

// Completion and even EOF are only the guest's word: neither proves that its
// host is exiting. Before the unbounded join, wait for retirement or a stop,
// and force the host out on a stop or after ten seconds.
let private settleApplication host target (services: DesktopServices) =
    match services.Stop with
    | Some stop ->
        syncUntil (Choose (stopEvent stop, Retired host)) (deadlineInMs 10000L<ms>) |> ignore
        if not (rtProcRetired host) then UmSection.stopTarget target
    | None -> ()

let private closeUnclaimedGrants (services: DesktopServices) =
    let entries = services.Entries
    services.Entries <- [||]
    for entry in entries do NtResources.retire entry

// Move every endpoint exactly once. Any failure rejects the whole set, and the
// caller's failed spawn retires whatever had already moved.
let private transferServices (movePort: GpuPort -> GpuPort) (moveLane: Render.Port -> Render.Port option)
                             (moveWave: PcmClientPipe option -> PcmClientPipe option)
                             (clients: GpuPort[]) (lanes: Render.Port[]) (wave: PcmClientPipe option) : DesktopServices option =
    if clients.Length <> lanes.Length || clients.Length > 8 then None
    else
        let ports = Array.map movePort clients
        let moved = Array.map moveLane lanes
        let pipe = moveWave wave
        let wired =
            match pipe with
            | Some q -> q.Submit <> 0L<sendendpoint> && q.Complete <> 0L<recvendpoint>
            | None -> Option.isNone wave
        if not wired || Array.exists (fun port -> not (gpuPortAvailable port)) ports || Array.exists Option.isNone moved then None
        else Some { Clients = ports; Lanes = Array.map Option.get moved; Wave = pipe; Files = None; ImageExec = false; Entries = [||]; Groups = [||]; Stop = None; NextLane = 0 }

// Kernel address of the child page holding one buffer byte, or null. The
// service page is refused: there the child's leaf is not what its application
// sees, but a page of the executive's.
let private childPage (tables: KPtr) at write =
    let page = at &&& ~~~4095L
    let need = if write then 7L else 5L
    let pte =
        if appAddress at && page <> int64 umUserWindowBase + 0x17ff000L then componentLeaf tables (page * 1L<userva>)
        else 0L
    if pte &&& need = need then kvaOfPaddr (paddrOf (pte &&& umPageAddressMask)) else kptrNull

// At most one page of bytes, so the first and last bytes name every page. The
// first check bounds va below the canonical limit, so the sum cannot wrap.
let private childBufferValid tables va (length: int) write =
    childPage tables va write <> kptrNull && childPage tables (va + int64 length - 1L) write <> kptrNull

// The same for a writable range of any positive length.
let private childRangeWritable tables va (length: int) =
    let last = va + int64 length - 1L
    let mutable ok = childPage tables va true <> kptrNull
    let mutable page = (va &&& ~~~4095L) + 4096L
    while ok && page <= last do
        ok <- childPage tables page true <> kptrNull
        page <- page + 4096L
    ok

// Snapshot commands through the child root's own user leaves. The application
// and its executive are both stopped, and no alias of a guest page survives.
let private renderSnapshot (tables: KPtr) va length requireNoOutput readsBack =
    let handle = bufAllocTry length
    let mutable offset = 0
    let mutable ok = handle <> 0
    while ok && offset < length do
        // The first page bounds va below the canonical limit, so this cannot wrap.
        let at = va + int64 offset
        let pte = if appAddress at then componentLeaf tables ((at &&& ~~~4095L) * 1L<userva>) else 0L
        let within = int (at &&& 4095L)
        let count = min (min (length - offset) (4096 - within)) (bufSpan handle offset)
        let dst = if pte &&& 5L = 5L && count > 0 then bufAtK (bufH handle) offset count else kptrNull
        ok <- dst <> kptrNull
        if ok then
            let src = kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) (within * 1<bytes>)
            kCopy dst src (count * 1<bytes>)
            offset <- offset + count
    if ok && requireNoOutput then
        // Render/1 magic, export bit clear, nothing to present.
        let header = bufAtK (bufH handle) 0 16
        ok <- header <> kptrNull && kRd32 header 0<bytes> = 0x31444e52 &&
              kRd32 header 8<bytes> >= 0 && kRd32 header 12<bytes> = 0 &&
              // A readback has no grants: just its padded commands.
              (not readsBack ||
               kRd32 header 8<bytes> = 0 && (kRd32 header 4<bytes> + 3) &&& ~~~3 = length - 16)
        if ok && readsBack then
            // The worker ends the session, and so the lane, over nonzero padding.
            // The 0 to 3 padding bytes are the high bytes of the last word.
            let padding = length - 16 - kRd32 header 4<bytes>
            let last = bufAtK (bufH handle) (length - 4) 4
            ok <- last <> kptrNull && kRd32 last 0<bytes> &&& (-256 <<< (24 - 8 * padding)) = 0
    let commands = if ok then bufFreeze handle else noFrozenBuf
    if handle <> 0 && commands = noFrozenBuf then bufRelease handle
    commands

// Sleep until a pending result may be ready. feedback is the staging page while
// measuring, and otherwise null; one call may add several waits to it.
let private renderPause (lane: Render.Port) (deadline: Deadline) (feedback: KPtr) : unit =
    if feedback = kptrNull then syncUntil (Render.ready lane) deadline |> ignore
    else
        let start = cycles ()
        syncUntil (Render.ready lane) deadline |> ignore
        let spent = max 0L (int64 (cycles () - start))
        kWr64 feedback metricsWaitsOff (kRd64 feedback metricsWaitsOff + 1L)
        kWr64 feedback metricsCyclesOff (kRd64 feedback metricsCyclesOff + spent)

// Collect earlier deferred draws until a batch of this length is admitted, which
// for the whole budget means all of them. False if one failed or the deadline
// passed. The lane is then retired, and stays spent until the child retires.
// Room that a wait finds only at the deadline is too late: nothing more is sent.
let private renderDrain (queue: Render.Deferred) (length: int) (deadline: Deadline) (feedback: KPtr) : bool =
    let charge = Render.deferredCharge length
    let mutable ok = Render.reap queue
    // Without a wait, the clock is not read.
    while ok && not (Render.admitsCharge queue charge) do
        renderPause queue.Lane deadline feedback
        ok <- Render.reap queue && not (deadlinePassed deadline)
    if not ok then Render.retire queue
    ok

// Queue one draw that returns nothing, for which renderDrain has made room. The
// worker gets a private snapshot, so the child may reuse its memory at once.
let private renderDefer (queue: Render.Deferred) tables va length (feedback: KPtr) : bool =
    let commands = renderSnapshot tables va length true false
    // An empty grant is refused with serial 0, and costs no earlier draw.
    let serial = Render.defer queue commands
    bufFrozenRelease commands
    if feedback <> kptrNull && serial <> 0 then kWr64 feedback metricsQueuedOff 1L
    serial <> 0

// Submit one batch, and release the commands. Returns its kind and a buffer
// that the caller owns, or 0. The deadline is the whole render call's, so that
// the call and whatever follows this wait end within umCall's reply deadline.
let private renderRun (lane: Render.Port) commands (deadline: Deadline) (feedback: KPtr) : struct (int * int) =
    // An empty grant, like any invalid submission, has serial 0 and fails.
    let serial = Render.submit lane commands
    bufFrozenRelease commands
    if feedback <> kptrNull && serial <> 0 then kWr64 feedback metricsQueuedOff 1L
    let struct (firstKind, firstResult) = Render.tryWait lane serial
    let mutable kind = firstKind
    let mutable result = firstResult
    while kind = Render.pending && not (deadlinePassed deadline) do
        renderPause lane deadline feedback
        let struct (nextKind, nextResult) = Render.tryWait lane serial
        kind <- nextKind
        result <- nextResult
    // Nobody will collect a late result. Closing the lane releases it, and
    // the binding stays spent until the child retires.
    if kind = Render.pending then Render.close lane
    struct (kind, result)

// Submit one frame and present what it produced.
let private renderPresent (display: DesktopScreen) (lane: Render.Port) tables root va length sid width height (deadline: Deadline) (feedback: KPtr) =
    let struct (kind, result) = renderRun lane (renderSnapshot tables va length (sid = 0) false) deadline feedback
    if kind = Render.pending then false
    elif kind = Render.completed then true // accepted, with no frame to present
    else
        let fits =
            if sid = 0 then false
            elif kind = Render.readback then Render.readbackFits result width height
            else kind = Render.image && vgpuImageFits result width height
        let presented = fits && RawSurface.presentChild display.Client root sid width height result
        if result > 0 then bufRelease result
        if presented then
            if feedback <> kptrNull then kWr64 feedback metricsRootOff (int64 root)
            // A surface ID with the high bit set may print as negative.
            putS "[NT-GPU] presented root="; putd root; putS " surface="; putd sid
            putS " w="; putd width; putS " h="; putd height; nl ()
        presented

// Copy a whole result to the stopped child, or nothing. The first pass finds
// every source span and destination page, the second repeats it and copies;
// neither can wait, so nothing changes in between.
let private readbackPublish tables va (length: int) result =
    let pass write =
        let mutable offset = 0
        let mutable ok = true
        while ok && offset < length do
            // The first page bounds va, so this cannot wrap.
            let at = va + int64 offset
            let within = int (at &&& 4095L)
            let count = min (min (length - offset) (4096 - within)) (bufSpan result offset)
            let page = childPage tables at true
            let src = if count > 0 then bufAtK (bufH result) offset count else kptrNull
            ok <- page <> kptrNull && src <> kptrNull
            if ok then
                if write then kCopy (kAdd page (within * 1<bytes>)) src (count * 1<bytes>)
                offset <- offset + count
        ok
    pass false && pass true

// Run one batch that presents nothing and give the child what it read back. Both
// ranges are checked before the worker sees anything. Only a generic readback
// of exactly the requested length is accepted: presented pixels carry their
// extent in the metadata. live tells whether the child is still the same one.
let private renderReadback (lane: Render.Port) (live: unit -> bool) tables va length output outputBytes (deadline: Deadline) (feedback: KPtr) =
    // At most a page of commands, so childBufferValid names every page.
    let commands =
        if childBufferValid tables va length false && childRangeWritable tables output outputBytes then
            renderSnapshot tables va length true true
        else noFrozenBuf
    if commands = noFrozenBuf then false
    else
        let struct (kind, result) = renderRun lane commands deadline feedback
        let published =
            kind = Render.readback && result > 0 && bufLen result = outputBytes &&
            bufMetaGet result 0 = 0 && bufMetaGet result 1 = 0 &&
            live () && readbackPublish tables output outputBytes result
        if result > 0 then bufRelease result
        published

let private tcpLimit = 1460

// Copy between a stopped child's buffer and scratch; write means to the child.
let private tcpCopy tables va (scratch: byte[]) (length: int) write =
    if not (childBufferValid tables va length write) then false
    else
        let first = childPage tables va write
        let last = childPage tables (va + int64 length - 1L) write
        let start = int (va &&& 4095L)
        for i = 0 to length - 1 do
            let page = if start + i < 4096 then first else last
            let at = ((start + i) &&& 4095) * 1<bytes>
            if write then kWr8 page at (int scratch.[i])
            else scratch.[i] <- byte (kRd8 page at)
        true

// Ops: 1 connect (6 bytes), 2 send, 3 receive, 4 poll, 5 close, 6 DNS resolve (hostname -> 4-byte IPv4).
// Received bytes reach the child only if it is still live once the call returns.
let private tcpRequest grant (scratch: byte[]) (live: unit -> bool) tables op va length token : int64 =
    let shaped =
        match op with
        | 1L -> length = 6L
        | 2L | 3L -> length >= 1L && length <= int64 tcpLimit
        | 4L | 5L -> length = 0L
        | 6L -> length >= 1L && length <= 253L && token = 0L
        | _ -> false
    if not shaped then -10022L
    elif op = 4L || op = 5L then TcpGrant.call grant op scratch 0L token
    elif op = 6L then
        let outLen = if length < 4L then 4 else int length
        if not (childBufferValid tables va outLen true) then -10014L
        elif not (tcpCopy tables va scratch (int length) false) then -10014L
        else
            let result = TcpGrant.call grant op scratch length 0L
            if result = 4L then
                if not (live ()) then -10013L
                elif not (tcpCopy tables va scratch 4 true) then -10014L
                else 4L
            else result
    elif op = 3L then
        if not (childBufferValid tables va (int length) true) then -10014L
        else
            let result = TcpGrant.call grant op scratch length token
            if result > length then -10022L
            elif not (live ()) then -10013L
            elif result > 0L && not (tcpCopy tables va scratch (int result) true) then -10014L
            else result
    elif not (tcpCopy tables va scratch (int length) false) then -10014L
    else TcpGrant.call grant op scratch length token

// Copy 1 to 4096 bytes between a stopped child's buffer and a private page.
// Every child page must be writable in both directions, since a request's
// buffer also takes its reply. No alias of a child page survives the copy.
let private resourceCopy tables va (page: KPtr) (length: int) publish =
    if length < 1 || length > 4096 || not (childBufferValid tables va length true) then false
    else
        let start = int (va &&& 4095L)
        let head = min length (4096 - start)
        let copy (child: KPtr) (own: KPtr) count =
            if publish then kCopy child own (count * 1<bytes>) else kCopy own child (count * 1<bytes>)
        copy (kAdd (childPage tables va true) (start * 1<bytes>)) page head
        if head < length then
            copy (childPage tables (va + int64 head) true) (kAdd page (head * 1<bytes>)) (length - head)
        true

// Section numbers are local to this one connection. A reservation is a
// two-word record: slot, access and VA page, then backing offset and count.
// No half record survives an error or can be completed by another caller.
// Image admission is likewise two words: 0x35 selects a unit, 0x36 commits.

// What one engine may spend, in pages. serveEngine enforces exactly these values,
// and the engine learns them from its launch record.
type private EngineBudget =
    { // Section backings and copy-on-write pages.
      SectionPages: int
      // Commitment of all children together. Zero without the sparse window.
      SparsePages: int }

let private engineBudget () : EngineBudget =
    // As NtSparse.reserve: the whole window must be active, and NX enabled.
    let mutable sparse = hwReadMsr 0xC0000080 &&& 0x800L <> 0L
    for index = 4 to 259 do
        if not (pageSparsePdpt index) then sparse <- false
    // Raise section budget to 256 MiB (65,536 pages) so multi-page Chromium
    // shared-memory tile rasters never exhaust sections, and raise sparse budget
    // to 368,640 pages (~1.4 GiB) to accommodate Crysis + Edge workloads.
    { SectionPages = 65536
      SparsePages = if sparse then 368640 else 0 }

// BUDGET_GRANT in harness/nt-host/engine/memory_budget.h: magic, version, size and
// both limits. RbtBoot consumes it before its PCR takes the page, and stops if
// anything differs. The frame is new, zeroed and private to this instance.
let private writeEngineBudget (frame: KPtr) (budget: EngineBudget) =
    kWr64 frame 0<bytes> 0x3147445542544252L // "RBTBUDG1"
    kWr32 frame 8<bytes> 1
    kWr32 frame 12<bytes> 24
    kWr32 frame 16<bytes> budget.SectionPages
    kWr32 frame 20<bytes> budget.SparsePages

let private serveEngine (budget: EngineBudget) delegation (host: int) (withdrawn: EngineSpace option[]) root target requests replies mode (peer: UmCall option) (screen: DesktopScreen option) image (spaces: EngineSpace option[]) disk diskPage wavePage (fileRings: NtFileWire.Rings option) renderPage (services: DesktopServices) =
    let mutable active = 0
    let mutable next = 1
    let mutable current = target
    let mutable imageFaults = 0
    let mutable imageCloses = 0
    // One sparse commitment budget for every child of this engine.
    let counter = NtSparse.budget budget.SparsePages
    let allocate () =
        let mutable slot = 0
        while slot < spaces.Length && Option.isSome spaces.[slot] do slot <- slot + 1
        if slot = spaces.Length || next > 4095 then 0
        else
            match engineChild delegation (engineDirectory root) (kRd64 root 0<bytes>) counter image next with
            | None -> 0
            | Some space ->
                pcidRegisterAlias root space.Tables
                spaces.[slot] <- Some space
                next <- next + 1
                space.Token
    let find token =
        let mutable i = 0
        while i < spaces.Length && (match spaces.[i] with Some s -> s.Token <> token | None -> true) do
            i <- i + 1
        i
    // Tokens start at one, so the executive's own root selects no child.
    let activeSpace () =
        let index = find active
        if index = spaces.Length then None else spaces.[index]
    let select token =
        let index = find token
        let selected = if token = 0 then Some target elif index = spaces.Length then None else Option.map (fun s -> s.Views) spaces.[index]
        match selected with
        | Some views when UmSection.selectRoot target views ->
            current <- views
            active <- token
            true
        | _ -> false
    // Render lanes, parallel to spaces. A lane pair serves one child only.
    // Deferred draws and their failure belong to the lane, and end with it.
    let renders : Render.Deferred option[] = Array.create spaces.Length None
    // Token of the last exited process in each slot. Tokens are never reused,
    // so a new child in the same slot is unaffected.
    let exited : int[] = Array.zeroCreate spaces.Length
    let attachRender () =
        let index = find active
        match screen with
        | Some display when mode = 10 && index < spaces.Length && Option.isNone renders.[index] &&
                            exited.[index] <> active && services.NextLane < services.Clients.Length ->
            let lane = services.NextLane
            services.NextLane <- lane + 1
            // This consumes the window port, also on failure.
            let bound = RawSurface.attachChild display.Client active services.Clients.[lane]
            if bound then renders.[index] <- Some (Render.createDeferred services.Lanes.[lane])
            else Render.close services.Lanes.[lane]
            bound
        | _ -> false
    let detachRender index =
        match screen, spaces.[index], renders.[index] with
        | Some display, Some space, Some queue ->
            renders.[index] <- None
            Render.retire queue
            RawSurface.detachChild display.Client space.Token
        | _ -> ()
    // The live child whose exact tables are active, if it has not exited.
    let liveSpace () =
        let index = find active
        if index = spaces.Length || exited.[index] = active then None
        else
            match spaces.[index] with
            | Some space when UmSection.activeRoot target = space.Tables -> Some space
            | _ -> None
    // Attach the active root once, while its external executable is admitted. It
    // gets the unspent entry sealed to that image, if any, and a namespace:
    // its own never reused token (1..4095), or 4096 plus a granted shared group.
    let attachLaunch () =
        match liveSpace () with
        | Some space when space.Group = 0 && space.Executable > 0 && space.Images.[space.Executable] <> 0 ->
            let unit = space.Executable
            let owner = space.Token
            space.Group <- owner
            let foreground () =
                match screen with
                | Some display -> RawSurface.focusEpoch display.Client owner
                | None -> 0L
            match NtResources.admit services.Entries unit owner space.Delegation foreground with
            | Some launch ->
                space.Launch <- Some launch
                for i = 0 to services.Groups.Length - 1 do
                    if services.Groups.[i] > 0 && NtResources.launchUnit services.Entries.[i] = unit then
                        space.Group <- 4096 + services.Groups.[i]
                putS "[PAGER] grant bind unit="; putd unit; putS " root="; putd owner
                putS " tcp="; putd (if NtResources.hasNetwork launch then 1 else 0)
                putS " resources="; putd (if NtResources.hasResources launch then 1 else 0)
                putS " host="; putd host; nl ()
            | None -> ()
            true
        | _ -> false
    let detachLaunch (space: EngineSpace) =
        space.Group <- 0
        match space.Launch with
        | Some launch ->
            space.Launch <- None
            NtResources.retire launch
            putS "[PAGER] grant revoke unit="; putd (NtResources.launchUnit launch)
            putS " root="; putd space.Token
            putS " host="; putd host; nl ()
        | None -> ()
    // Whether the child a call began with is still the active one, and attached.
    let stillAttached (space: EngineSpace) =
        match liveSpace () with
        | Some live -> live.Token = space.Token && live.Delegation = space.Delegation && Option.isSome live.Launch
        | None -> false
    // The host staged this request while both guest contexts were stopped.
    // Take its serial, and return the child only if the request is its own.
    let stagedSpace () =
        let serial = kRd64 renderPage 0<bytes>
        kWr64 renderPage 0<bytes> 0L
        match liveSpace () with
        | Some space when space.Delegation = serial -> Some space
        | _ -> None
    let submitTcp () : int64 =
        match stagedSpace () with
        | Some ({ Launch = Some launch } as space) ->
            NtResources.routeNetwork launch space.Token space.Delegation (fun (grant, scratch) ->
                tcpRequest grant scratch (fun () -> stillAttached space && NtResources.hasNetwork launch) space.Tables
                           (kRd64 renderPage 24<bytes>) (kRd64 renderPage 8<bytes>)
                           (kRd64 renderPage 16<bytes>) (kRd64 renderPage 32<bytes>))
        | _ -> -10013L
    let submitResources () : int64 =
        match stagedSpace () with
        | Some ({ Launch = Some launch } as space) ->
            let op = kRd64 renderPage 8<bytes>
            let va = kRd64 renderPage 16<bytes>
            let service = kRd64 renderPage 24<bytes>
            let length = kRd64 renderPage 32<bytes>
            // Dispatch bounds length to one page before either copy runs. Each
            // copy finds the child and its pages again, for the same root.
            let copy page (count: int64) publish =
                stillAttached space && count <= length && resourceCopy space.Tables va page (int count) publish
            NtResources.routeResources launch space.Token space.Delegation service op length
                (fun page -> copy page length false) (fun page count -> copy page count true)
        | _ -> -1L
    // The active process has exited, with or without a renderer. Its root stays
    // until 0x18, but can no longer be granted a lane, the network or resources.
    let exitRender () =
        let index = find active
        if index = spaces.Length then false
        else
            exited.[index] <- active
            Option.iter detachLaunch spaces.[index]
            detachRender index
            true
    // The host staged this request while both guest contexts were stopped.
    let submitRender () =
        let index = find active
        let serial = kRd64 renderPage 0<bytes>
        kWr64 renderPage 0<bytes> 0L
        match screen with
        | Some display when index < spaces.Length ->
            match spaces.[index], renders.[index] with
            | Some space, Some queue when space.Delegation = serial && UmSection.activeRoot target = space.Tables ->
                let sid = kRd32 renderPage 24<bytes>
                let width = kRd32 renderPage 32<bytes>
                let height = kRd32 renderPage 40<bytes>
                let va = kRd64 renderPage 8<bytes>
                let length = kRd32 renderPage 16<bytes>
                let outputBytes = kRd32 renderPage 64<bytes>
                let deferred = kRd64 renderPage 72<bytes> <> 0L
                let feedback = if metricsEnabled renderPage then renderPage else kptrNull
                // One deadline for every wait of this call, for earlier draws too.
                let deadline = deadlineInMs 10000L<ms>
                (if sid = 0 then width = 0 && height = 0
                 else RawSurface.childReady display.Client active sid width height) &&
                // Room comes before the snapshot, which would exceed the budget.
                renderDrain queue (if deferred then length else Render.deferredBudget) deadline feedback &&
                (if deferred then renderDefer queue space.Tables va length feedback
                 elif outputBytes = 0 then
                     renderPresent display queue.Lane space.Tables active va length sid width height deadline feedback
                 else
                     let live () =
                         match liveSpace () with
                         | Some now -> now.Token = space.Token && now.Delegation = space.Delegation
                         | None -> false
                     renderReadback queue.Lane live space.Tables va length (kRd64 renderPage 48<bytes>) outputBytes deadline feedback)
            | _ -> false
        | _ -> false
    // Relative motion for the active render child; every denial is 0.
    //   0x3200HHHH, 0x3201LLLL: stage, then acquire surface HHHHLLLL
    //   0x32020000: poll    0x32030000: release
    let mutable pointerHigh = -1
    let mutable pointerRoot = 0
    let relativePointer word =
        let high = pointerHigh
        pointerHigh <- -1
        let index = find active
        match screen with
        | Some display when mode = 10 && active > 0 && index < spaces.Length && exited.[index] <> active ->
            match spaces.[index], renders.[index] with
            | Some space, Some _ when UmSection.activeRoot target = space.Tables ->
                let value = word &&& 0xffff
                match (word >>> 16) &&& 255 with
                | 0 ->
                    pointerHigh <- value
                    pointerRoot <- active
                    1
                | 1 when high >= 0 && pointerRoot = active ->
                    RawSurface.acquirePointer display.Client active ((high <<< 16) ||| value)
                | 2 when value = 0 -> RawSurface.pollPointer display.Client active
                | 3 when value = 0 -> RawSurface.releasePointer display.Client active
                | _ -> 0
            | _ -> 0
        | _ -> 0
    let destination index = if index >= 0x2800 then current else target
    let sections : (UmSection.Section * int) option[] = Array.create 1024 None
    let mutable slotHi = 0
    let mutable pendingSlot = 0
    let epoch = nowMs ()
    let diagnostic = Array.zeroCreate<byte> 512
    let mutable used = 0
    let mutable expected = 0
    let mutable remaining = budget.SectionPages
    // The DLL being read from the file volume, the submission index at the last
    // doorbell, and the units of packaged images once they are needed.
    let mutable stage : FileStage option = None
    let mutable served = 0
    let mutable packaged : bool[] = [||]
    let dropStage () =
        match stage with
        | Some old ->
            stage <- None
            freeFrames old.StageFrames
        | None -> ()
    // The child that may load a DLL from W: now: the active one, while the external
    // executable it was admitted with is still mapped.
    let imageSpace () =
        if not services.ImageExec || mode <> 10 then None
        else
            match liveSpace () with
            | Some space when space.Executable > 0 && space.Images.[space.Executable] <> 0 -> Some space
            | _ -> None
    // Complete every call in the ring. 0 unless the service is gone.
    let ringFiles (rings: NtFileWire.Rings) =
        let tail = ringSubmitted rings
        match stage with
        | Some old when not (pinUndisturbed rings old.StageHandle served tail) -> dropStage ()
        | _ -> ()
        served <- tail
        NtFileWire.doorbell rings
    // The same, and stage what the last call reads. 0 if that was staged, 2 if the
    // calls were only served, 1 if the service is gone.
    let fetchImage (rings: NtFileWire.Rings) =
        match imageSpace () with
        | None ->
            dropStage ()
            if ringFiles rings = 0 then 2 else 1
        | Some space ->
            let tail = ringSubmitted rings
            let struct (window, _) = NtFileWire.ringMemory rings
            // A read from the start begins another image.
            if kRd64 (ringEntry window 4096 (tail - 1)) 88<bytes> = 0L then dropStage ()
            let struct (alive, next) = stageFile rings space.Token served stage
            served <- tail
            // Frames that stageFile has freed already are null.
            if Option.isNone next then dropStage ()
            stage <- next
            if not alive then 1 elif Option.isSome next then 0 else 2
    // Map the complete stage into the active child, and answer its unit, or 0. The
    // stage is gone in any case, so this also abandons an incomplete one.
    let commitImage () =
        let unit =
            match imageSpace (), stage with
            | Some space, Some whole when whole.StageToken = space.Token && whole.StageNext = whole.StageSize ->
                if packaged.Length = 0 then packaged <- packagedUnits image
                let mutable budget = fileImagePages
                for other in spaces do
                    match other with
                    | Some child ->
                        for loaded in child.Loaded do budget <- budget - loaded.FilePages
                    | None -> ()
                commitFile packaged space whole budget
            | _ -> 0
        dropStage ()
        unit
    let mutable pending = -1
    let mutable joined = false
    let mutable complete = false
    let mutable ok = true
    let mutable serving = true
    let address i = UmSection.apertureBase + int64 i * int64 pageBytes * 1L<userva>
    let request word =
        let op = word >>> 24
        let hi = slotHi
        if op <> 0x1b && op <> 0x1a && op <> 0x40 && op <> 0x50 && not (op = 0x25 || (op >= 0x29 && op <= 0x2b)) then slotHi <- 0
        let slot = (hi <<< 8) ||| ((word >>> 16) &&& 255)
        let idx = word &&& 0x7fff
        let offset = ((word >>> 12) &&& 4095) * pageBytes
        let length = ((word &&& 4095) + 1) * pageBytes
        let first = pending
        let firstSlot = pendingSlot
        pending <- -1
        if complete then false
        elif op = 0x1b && word &&& 0xfffffc = 0 then
            slotHi <- word &&& 3
            true
        elif first >= 0 && first >>> 24 = 0x35 then
            let index = find active
            op = 0x36 && word &&& 0xfc0000 = 0 && index < spaces.Length &&
            (match spaces.[index] with
             | Some space -> engineCommit image space (first &&& 0xffffff) ((word &&& 0x3ffff) + 1)
             | None -> false)
        elif first >= 0 then
            match sections.[firstSlot] with
            | Some (section, _) when op = 0x11 ->
                if first >>> 24 = 0x15 then UmSection.populate section offset length
                else
                    let access =
                        if first >>> 24 = 0x19 then UmSection.CopyOnWrite
                        elif first &&& 0x8000 <> 0 then UmSection.OwnerWrite
                        else UmSection.ReadOnly
                    let index = first &&& 0x7fff
                    let limit = if index < 0x2800 then 0x2800 else 0x8000
                    length <= (limit - index) * pageBytes &&
                    UmSection.reserveInto section target (destination index) (address index) offset length access
            | _ -> false
        elif expected <> 0 then
            let count = min 3 (expected - used)
            if op <> 0x3b || (word &&& 0xffffff) >>> (8 * count) <> 0 then false
            else
                for i = 0 to count - 1 do diagnostic.[used+i] <- byte (word >>> (8*i))
                used <- used + count
                if used = expected then
                    putS "[COMP-LOG] "; putd mode; putS ": "
                    for i = 0 to used - 1 do
                        let ch = int diagnostic.[i]
                        if ch >= 32 && ch < 127 then putc ch
                    nl ()
                    expected <- 0
                true
        elif op = 0x3e || op = 0x3f || op = 0x50 then
            let index = find active
            let accepted =
                index < spaces.Length &&
                (match spaces.[index] with
                 | Some space ->
                     let accepted = engineImage disk image space word
                     // Its grants end with the executable's own image.
                     if space.Executable < 0 then detachLaunch space
                     accepted
                 | None -> false)
            if accepted && op = 0x50 then imageFaults <- imageFaults + 1
            if accepted && op = 0x3f then imageCloses <- imageCloses + 1
            accepted
        elif op = 0x35 && engineImagePage (int64 (word &&& 0xffffff) * 16L) then
            pending <- word
            true
        elif op = 0x31 && word &&& 0x00cc0000 = 0 then
            let root = UmSection.activeRoot target
            let page = int64 (word &&& 0x3ffff)
            let perm = (word >>> 20) &&& 3
            let client at = (at >= 0x1400L && at < 0x1900L) || engineImagePage at
            client page && ntSetImagePageAccess root (engineImageVa page) perm
        elif op = 0x3c && word &&& 0x3c0000 = 0 then
            // Only loaned constants in the client image apertures may be
            // privatized. No executable, executive, or section grants here.
            let root = UmSection.activeRoot target
            let page = int64 (word &&& 0x3ffff)
            let span = if word &&& 0x400000 <> 0 then 8192L else 4096L
            let va = int64 (engineImageVa page)
            let writable = word &&& 0x800000 <> 0
            // The boot NTDLL and executable precede the low demand interval.
            // The intervals are not adjacent, so a valid pair cannot cross.
            let client at = (at >= 0x1400L && at < 0x1900L) || engineImagePage at
            let change first =
                let pte = componentLeaf root (first * 1L<userva>)
                pte &&& (umNx ||| 7L) = (umNx ||| (if writable then 5L else 7L))
            client page && client (page + span / 4096L - 1L) &&
            (span = 4096L || (page >= fixedExePageStart) = (page + 1L >= fixedExePageStart)) &&
            change va &&
            (span = 4096L || change (va + 4096L)) &&
            ntSetDataAccess root va span writable = 0
        elif op = 0x38 && slot < sections.Length && word &&& 0xffff = 0 then
            match screen, sections.[slot] with
            | Some display, Some (section, _) -> RawSurface.present display.Client section
            | _ -> false
        elif op = 0x3a && word &&& 0xffffff <= diagnostic.Length then
            expected <- word &&& 0xffffff
            used <- 0
            true
        elif op = 0x17 then
            ((word >>> 12) &&& 4095) = active && select (word &&& 4095)
        elif op = 0x18 && word &&& 0xfff000 = 0 && idx <> active then
            let index = find idx
            if index = spaces.Length then false
            else
                match spaces.[index] with
                // Withdraw now, but free the pages only once the host has torn
                // down: it still unmaps its ring link from this root.
                | Some space when Option.isNone withdrawn.[0] && UserProcess.withdrawChild delegation space.Delegation ->
                    detachLaunch space
                    detachRender index
                    withdrawn.[0] <- Some space
                    spaces.[index] <- None
                    true
                | _ -> false
        elif word = 0x34000000 then attachRender ()
        elif word = 0x34000001 then exitRender ()
        elif word = 0x34000002 then attachLaunch ()
        // Only renderCall can send this word.
        elif word = 0x60000000 then submitRender ()
        elif word = 0x0d000000 && not joined then
            match peer with
            | Some port ->
                joined <- umCall port (int64 mode) = int64 (mode ^^^ 1)
                joined
            | None ->
                // A replacement has no dependency on its already-running peer.
                joined <- Option.isSome screen
                joined
        elif word = 0x0f000000 + mode && joined then
            complete <- true
            true
        elif op = 12 then
            putS "[PAGER] report mode="; putd mode; putS " word="; putx word; nl ()
            true
        elif slot >= sections.Length then false
        else
            match op, sections.[slot] with
            | 0x15, Some _ when word &&& 0xffff = 0 ->
                pending <- word
                pendingSlot <- slot
                true
            | 0x10, Some _ when idx >= 4096 ->
                pending <- word
                pendingSlot <- slot
                true
            // The same for a copy-on-write view, which only a child can have.
            | 0x19, Some _ when word &&& 0x8000 = 0 && idx >= 0x2800 ->
                pending <- word
                pendingSlot <- slot
                true
            | 0x12, None when word &&& 0xffff > 0 &&
                              word &&& 0xffff <= remaining - UmSection.privatePages target ->
                let pages = word &&& 0xffff
                match UmSection.create target (pages * pageBytes) true with
                | Some section ->
                    sections.[slot] <- Some (section, pages)
                    remaining <- remaining - pages
                    true
                | None -> false
            | 0x13, Some (section, _) when word &&& 0x8000 = 0 && idx >= 4096 ->
                UmSection.unmap section (destination idx) (address idx)
            | 0x14, Some (section, pages) when word &&& 0xffff = 0 && UmSection.revoke section ->
                sections.[slot] <- None
                remaining <- remaining + pages
                true
            | _ -> false
    let audio = Pcm.desktopWaveOpen services.Wave
    let requested = endpointRecvEvent requests
    // A stop takes priority over a guest that never stops calling.
    let calls =
        match services.Stop with
        | Some stop -> Choose (stopEvent stop, requested)
        | None -> requested
    let halted () = interrupted screen || stopRequested services
    // Rebuilt whenever a child window joins, leaves or is lost.
    let mutable events = calls
    let mutable routes = -1
    // An application that has completed gets one fixed deadline to exit, which
    // further requests do not extend.
    let mutable exiting = false
    let mutable exitBy = deadlineNever
    while serving do
        match screen with
        | Some display -> RawSurface.settlePointers display.Client
        | None -> ()
        match screen with
        | Some display when RawSurface.routeEpoch display.Client <> routes ->
            routes <- RawSurface.routeEpoch display.Client
            events <- desktopRequests display calls
        | _ -> ()
        let watch = joined && not complete && (match screen with Some display -> desktopWatching display | None -> false)
        if complete && not exiting && isApplication services then
            exiting <- true
            exitBy <- deadlineInMs 10000L<ms>
        // A stop still counts after completion: the guest may never exit.
        let word =
            if exiting && deadlinePassed exitBy then NOT_READY
            else syncUntil (if watch then events else calls) (if exiting then exitBy else deadlineInMs 10000L<ms>)
        // The host sends nothing more until it has acted on the last reply.
        if word >= 0 then drainWithdrawn withdrawn
        let sparse = word >= 0x20000000 && word < 0x32000000
        let kind = word >>> 24
        let isSparseFault = kind = 0x25 || (kind >= 0x29 && kind <= 0x2b)
        // Any other component command abandons a partial sparse request,
        // including a root switch. Bit 30 marks a kernel retry, which can
        // interrupt a multiword request and must leave it intact.
        if word >= 0 && word < 0x40000000 && not sparse && kind <> 0x1a then
            match activeSpace () with
            | Some space ->
                NtSparse.cancel space.Sparse
                NtSparse.cancel space.LowSparse
            | None -> ()
        // Page faults (0x1a, 0x25/0x29..0x2b, 0x40, 0x50) may split a staged pointer acquire;
        // any other request abandons it.
        if word >= 0 && kind <> 0x32 && kind <> 0x1a && not isSparseFault && kind <> 0x40 && kind <> 0x50 then pointerHigh <- -1
        if word = desktopInputReady then serving <- not (halted ())
        elif word = ENDPOINT_CLOSED then serving <- false
        elif word < 0 then
            ok <- false
            serving <- false
        elif sparse && not complete && (isSparseFault || (pending < 0 && expected = 0)) then
            // A sparse fault (0x25 / 0x29..0x2b) may arrive between the words of a section
            // or diagnostic record; answer it without consuming that record.
            // Bit 23 (0x00800000) selects the sub-4 GiB PML4[0] low-VA space on bank-0
            // single/first words, while high-window banks 1..3 (0x29..0x31) and second
            // words of an open high transaction (16x coarse-count bit) stay on space.Sparse.
            let response =
                match activeSpace () with
                | Some space ->
                    let highBank = kind >= 0x29 && kind <= 0x31
                    let lowPending = not isSparseFault && NtSparse.hasPending space.LowSparse
                    let highPending = not isSparseFault && NtSparse.hasPending space.Sparse
                    let low =
                        if highBank || highPending then false
                        elif lowPending then true
                        else (word &&& 0x00800000 <> 0) && (word &&& 0x007fffff) < 0x3f000 && pageLowActive ()
                    let decoded = if low then word &&& ~~~0x00800000 else word
                    if not isSparseFault then
                        if low then NtSparse.cancel space.Sparse else NtSparse.cancel space.LowSparse
                    NtSparse.call (if low then space.LowSparse else space.Sparse) decoded
                | None -> 1
            if response < 0 || endpointTrySend replies response <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete && word = 0x16000000 then
            if endpointTrySend replies (allocate ()) <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete &&
             ((word >= 0x39000000 && word <= 0x39000003) || (word >>> 8) = 0x390001) then
            // 0x39000004, the clock in microseconds, never leaves the engine's host.
            let response =
                if word = 0x39000003 then
                    if rootlessDesktop services then 1 else 0
                else
                    match screen with
                    | Some display ->
                        if word = 0x39000001 then 1
                        elif word = 0x39000002 then int (nowMs () - epoch) &&& 0x3fffffff
                        elif word = 0x39000000 then serviceWait display services deadlineNever
                        else serviceWait display services (deadlineInMs (int64 (word &&& 255) * 1L<ms>))
                    | None -> if word = 0x39000001 then 0 else -1
            if halted () then serving <- false
            elif response < 0 || endpointTrySend replies response <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete && (word = 0x61000000 || word = 0x62000000) then
            // Only forwardCall can send these words. The signed result is
            // staged; the reply only acknowledges it.
            let result = if word = 0x61000000 then submitTcp () else submitResources ()
            kWr64 renderPage 56<bytes> result
            if endpointTrySend replies 0 <> 1 then
                ok <- false
                serving <- false
        elif word = 0x34000003 then
            // Like 0x32 below, never fall through: 1 would name a group.
            let group =
                match (if pending < 0 && expected = 0 && not complete then liveSpace () else None) with
                | Some space -> space.Group
                | None -> 0
            if endpointTrySend replies group <> 1 then
                ok <- false
                serving <- false
        elif kind = 0x32 then
            // Never fall through to request: its failure reply, 1, would read
            // as success here. A partial record of another kind stays intact.
            let response = if pending < 0 && expected = 0 && not complete then relativePointer word else 0
            if endpointTrySend replies response <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete && word >>> 24 = 0x33 then
            if endpointTrySend replies (Pcm.desktopWaveRequest audio wavePage word) <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete && word = 0x3da00006 then
            // Demand-paged G: (RBTGAME1) installation PE32+ image commit.
            // diskPage holds u32 lba at +0 and u64 fileSize at +8.
            let unit =
                match liveSpace () with
                | Some space when mode = 10 && space.Executable > 0 && space.Images.[space.Executable] <> 0 && not (kIsNull diskPage) ->
                    if packaged.Length = 0 then packaged <- packagedUnits image
                    let lba = int64 (uint32 (kRd32 diskPage 0<bytes>))
                    let size = kRd64 diskPage 8<bytes>
                    commitGameImage disk packaged space lba size
                | _ -> 0
            if endpointTrySend replies unit <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete && word >= 0x3da00000 && word <= 0x3da00005 then
            // File service: 0x3da00002 probes it (0 = present), 0x3da00003
            // completes every call in the file window's submission ring. The two
            // words before them belonged to a one-page exchange, and are refused.
            // An isolated application can do neither: its root does not map the
            // window, and its own syscalls stop in the executive. Trusted clients
            // in the image share the executive's address space, so this cannot
            // exclude them.
            // 0x3da00004 is a doorbell whose last call reads the next part of a DLL,
            // and 0x3da00005 maps the DLL. Both need the grant to execute from W:.
            let response =
                match fileRings with
                | Some _ when word = 0x3da00002 -> 0
                | Some rings when word = 0x3da00003 -> ringFiles rings
                | Some rings when word = 0x3da00004 -> fetchImage rings
                | Some _ when word = 0x3da00005 -> commitImage ()
                | _ -> if word = 0x3da00005 then 0 else 1 // 0 is no unit
            if endpointTrySend replies response <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete && (word >>> 24 = 0x3d || word >>> 24 = 0x37) then
            // The caller is stopped. Only the staging grant crosses the
            // provider boundary; the exchange frame belongs to this root.
            if endpointTrySend replies (desktopDiskRequest disk diskPage word) <> 1 then
                ok <- false
                serving <- false
        elif kind = 0x1a then
            // A write fault in the active child needs its own copy of one page.
            // Like the fault itself, this leaves a partial record intact.
            let response =
                if complete || word &&& 0xff8000 <> 0 || word &&& 0x7fff < 0x2800 then 1
                else UmSection.privatize current (address (word &&& 0x7fff)) (UmSection.privatePages target < remaining)
            if endpointTrySend replies response <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && not complete && word &&& 0x7ffd8000 = 0x40000000 && word &&& 0x7fff >= 0x2800 then
            // Only retryPage can send bit 30. The stopped component must
            // populate the exact faulting leaf before its state is restored.
            if endpointTrySend replies 2 <> 1 then
                ok <- false
                serving <- false
        elif endpointTrySend replies (if request word then 0 else 1) <> 1 then
            ok <- false
            serving <- false
    // Every exit, forced or not, leaves the loop above.
    dropStage ()
    for space in spaces do Option.iter detachLaunch space
    for index = 0 to spaces.Length - 1 do detachRender index
    Pcm.desktopWaveClose audio
    if imageFaults > 0 then
        putS "[PAGER] image mode="; putd mode
        putS " faults="; putd imageFaults; putS " unmaps="; putd imageCloses; nl ()
    // Unlike a restart, a stop may arrive before the guest has joined.
    ok && (stopRequested services || (joined && (interrupted screen || (complete && pending < 0 && expected = 0))))

// One connection, one bounded data grant. The wire carries page ordinals
// within that grant, never physical addresses. No executable authority.
type private PagePlan = { Offset: int<bytes>; Access: UmSection.Access; Pending: bool }

let private servePages target section requests replies mode frames (peer: UmCall option) =
    let mutable joined = false
    let local = mode >= 4
    let mutable armed = false
    let mutable callbacks = 0
    let slots : PagePlan option[] = Array.create 300 None
    let address index = UmSection.apertureBase + int64 index * int64 pageBytes * 1L<userva>
    let install index plan =
        let ok = UmSection.map section target (address index) plan.Offset pageBytes plan.Access
        if ok then slots.[index] <- Some { plan with Pending = false }
        ok
    let drop index =
        match slots.[index] with
        | None -> false
        | Some old ->
            let ok = old.Pending || UmSection.unmap section target (address index)
            if ok then slots.[index] <- None
            ok
    let mutable faults = 0
    let mutable denied = 0
    let mutable complete = false
    let mutable ok = true
    let mutable serving = true
    while serving do
        let word = syncUntil (endpointRecvEvent requests) (deadlineInMs 10000L<ms>)
        if word = ENDPOINT_CLOSED then serving <- false
        elif word < 0 then
            ok <- false
            serving <- false
        else
            let mutable callback = false
            let accepted =
                if word = 0x0d000000 && armed && not joined && not complete && callbacks > 0 then
                    match peer with
                    | None -> false
                    | Some port ->
                        // Both components must be live after touching private pages.
                        joined <- umCall port (int64 mode) = int64 (mode ^^^ 1)
                        joined
                elif word >>> 24 = 12 then
                    putS "[PAGER] report mode="; putd mode; putS " word="; putx word; nl ()
                    true
                elif word = 0x0e000000 && local && not armed && not complete then
                    armed <- true
                    true
                elif word &&& 0x40000000 <> 0 then
                    let i = word &&& 0xFFFF
                    let write = word &&& 0x20000 <> 0
                    if i >= slots.Length then false
                    elif armed && Option.isNone slots.[i] then
                        callbacks <- callbacks + 1
                        callback <- true
                        true
                    else
                        match slots.[i] with
                        | Some plan when plan.Pending && (not write || plan.Access = UmSection.OwnerWrite) ->
                            if install i plan then
                                faults <- faults ||| (if write then 2 else 1)
                                true
                            else false
                        | _ ->
                            denied <- denied + 1
                            false
                elif word = 0x0F000000 + mode && not complete then
                    complete <- true
                    true
                elif complete then false
                else
                    let op = word >>> 24
                    let i = word &&& 4095
                    let n = (word >>> 12) &&& 4095
                    if i >= slots.Length then false
                    elif op = 2 then
                        let mutable valid = n > 0 && n <= slots.Length - i
                        let mutable j = i
                        while valid && j < i + n do
                            valid <- Option.isSome slots.[j]
                            j <- j + 1
                        if valid then
                            for k = i to i + n - 1 do
                                if not (drop k) then valid <- false
                        valid
                    elif n < 1 || n > frames || (op <> 1 && op <> 3 && op <> 9 && op <> 11) then false
                    else
                        let plan = { Offset = (n - 1) * pageBytes
                                     Access = if op &&& 2 = 0 then UmSection.ReadOnly else UmSection.OwnerWrite
                                     Pending = op >= 8 }
                        if Option.isSome slots.[i] && not (drop i) then false
                        elif plan.Pending then
                            slots.[i] <- Some plan
                            true
                        else install i plan
            if endpointTrySend replies (if callback then 2 elif accepted then 0 else 1) <> 1 then
                ok <- false
                serving <- false
    if local then
        putS "[PAGER] local mode="; putd mode; putS " callbacks="; putd callbacks; nl ()
        ok && complete && armed && callbacks > 0 && joined = Option.isSome peer
    else ok && complete && faults = 3 && denied = (if mode = 1 then 1 else 0)


// One line for the owner's finished account. Pages exclude the worker's page.
let private supervisionReport mode (account: UserProcess.SupervisionAccount) =
    let balanced = UserProcess.supervisionBalanced account
    let item name charged freed =
        putS name; putS "-charged="; putd (int charged)
        putS name; putS "-freed="; putd (int freed)
        putS name; putS "-outstanding="; putd (int (charged - freed))
    putS "[SUPERVISION] balance mode="; putd mode
    item " roots" account.RootsCharged account.RootsFreed
    item " pages" account.PagesCharged account.PagesFreed
    item " worker" account.WorkerCharged account.WorkerFreed
    putS (if balanced then " PASS\n" else " FAIL\n")
    balanced

// Lend the file window to an executive root, before it runs or has any child. The
// leaves are loans: the root's release leaves the window to its reference holders.
let private mapFileWindow root (rings: NtFileWire.Rings) =
    let struct (start, length) = NtFileWire.ringMemory rings
    let mutable at = 0<bytes>
    let mutable ok = length <= NtFileWire.MaxWindowBytes * 1<bytes>
    while ok && at < length do
        ok <- umTryMapUserPage root (engineFileVa + int64 at * 1L<userva>) (paddrOfKva (kAdd start at)) (umNx ||| umLoan ||| 7L)
        at <- at + pageBytes
    ok

let private pageInstance gate image mode peer (grants: int<bytes>[] option) screen disk (services: DesktopServices) =
    match instantiatePages (mode >= 10) image with
    | None -> false
    | Some instance ->
        let frames = if mode >= 4 then 32 else 3
        let budget = engineBudget ()
        let mutable ready = true
        if mode >= 8 then
            ready <- if mode >= 10 then engineSharedData instance.Root else ntSharedData instance.Root
            for page = 1 to (if mode >= 10 then 4 else 1) do
                if ready then
                    let frame = privatePage instance.Root (umExchangeVa + int64 page * 4096L<userva>)
                    ready <- not (kIsNull frame)
                    // Only an engine has a page 4, its last one.
                    if ready && page = 4 then writeEngineBudget frame budget
            for page = 1 to 15 do
                if ready then ready <- not (kIsNull (privatePage instance.Root (umStackVa - int64 page * 4096L<userva>)))
        if mode >= 4 && ready then
            ready <- not (kIsNull (privatePage instance.Root (faultStackEnd - 4096L<userva>))) &&
                     not (kIsNull (privatePage instance.Root (faultStackEnd - 8192L<userva>)))
        let diskPage =
            if mode >= 10 && ready then
                // Engine subroots borrow the same executive page tables.
                let frame = privatePage instance.Root engineDiskVa
                ready <- frame <> kptrNull
                frame
            else kptrNull
        let wavePage =
            if mode >= 10 && ready && Option.isSome services.Wave then
                let frame = privatePage instance.Root engineWaveVa
                ready <- frame <> kptrNull
                frame
            else kptrNull
        let fileRings =
            match services.Files with
            | Some port when mode >= 10 && ready ->
                // Below every client range, so no application root aliases it.
                let rings = NtFileWire.openRings port
                ready <- (match rings with Some window -> mapFileWindow instance.Root window | None -> false)
                rings
            | _ -> None
        let renderPage =
            if mode >= 10 && ready then
                // Supervisor-only: no root maps this page or frees it.
                let frame = umTryNewPage ()
                ready <- frame <> kptrNull
                if ready && ntMetricsRequested then kWr64 frame metricsEnabledOff 1L
                frame
            else kptrNull
        let instance = { instance with RenderPage = renderPage }
        // Only an engine supervises children, within these budgets.
        let delegation =
            if mode >= 10 && ready then
                let owner = UserProcess.createSupervisionOwner engineChildLimit (engineChildLimit * appThreadLimit)
                ready <- Option.isSome owner
                owner
            else None
        let target =
            if not ready then None
            elif mode < 10 then UmSection.createTarget instance.Root
            else
                match grants with
                | Some sizes when sizes.Length = 2 && sizes.[0] = 4194304<bytes> && sizes.[1] = 4194304<bytes> ->
                    ntMapGrants sizes instance.Root None
                | _ -> None
        let mutable ok = false
        let mutable launched = false
        match target with
        | Some t ->
            let section = if mode >= 10 then None else UmSection.create t (frames * pageBytes) true
            if mode >= 10 || Option.isSome section then
                let struct (qc, tx, requests) = endpointCreate 4
                let struct (rc, replies, rx) = endpointCreate 4
                if int64 tx <> 0L && int64 replies <> 0L then
                    let port : UmCall = { Send = tx; Receive = rx }
                    let job = launchSupervisor delegation gate image instance mode false (Some port) None gpuNoPort None target true
                    launched <- true
                    if int64 job.Host = 0L then UmSection.releaseTarget t
                    else
                        // Sample the scheduler-owned heap/stack before the
                        // first call. Retirement is fenced by joinInstance,
                        // not inferred from a later lookup of this PID.
                        let window = if mode >= 10 then rtProcWindowPages job.Host else 0
                        let spaces = Array.create (if mode >= 10 then engineChildLimit else 0) None
                        // A child between withdrawal and the host's teardown.
                        let withdrawn : EngineSpace option[] = Array.create 1 None
                        // The host maps the file window, so it needs its own
                        // reference in case this process fails before joining it.
                        let pinned =
                            match fileRings with
                            | Some rings -> NtFileWire.pinRings rings job.Host
                            | None -> true
                        let protocol =
                            match section, delegation with
                            | _ when not pinned -> false
                            | Some pages, _ -> servePages t pages requests replies mode frames peer
                            | None, None -> false
                            | None, Some owner -> serveEngine budget owner (int (int64 job.Host >>> 32)) withdrawn instance.Root t requests replies mode peer screen image spaces disk diskPage wavePage fileRings renderPage services
                        let forced = interrupted screen || stopRequested services
                        if forced || not protocol then
                            Option.iter UserProcess.revokeSupervision delegation
                            UmSection.stopTarget t
                        endpointCloseSend replies |> ignore
                        endpointCloseRecv requests |> ignore
                        if protocol && not forced then settleApplication job.Host t services
                        // A stop can race with an ordinary exit; accept either.
                        let cancelled = stopRequested services
                        let forced = forced || cancelled
                        let expect = if forced then pagerStopped elif mode = 0 || mode = 4 || mode >= 8 then 0 else 270
                        let retired = joinInstanceEither job expect (if cancelled then 0 else expect)
                        drainWithdrawn withdrawn
                        let reclaimed =
                            if mode >= 10 then reapEngine mode job.Host window instance.Root t spaces forced
                            else
                                UmSection.releaseTarget t
                                umFreeUserTable instance.Root 4
                                true
                        ok <- protocol && retired && reclaimed
                endpointRevoke qc |> ignore
                endpointRevoke rc |> ignore
            if not launched then UmSection.releaseTarget t
        | None -> ()
        if not launched then umFreeUserTable instance.Root 4
        // Here the host was either never created or has been joined.
        match delegation with
        | Some owner ->
            let account = UserProcess.retireSupervisionOwner owner
            // Diagnostic only. The harness asks for it, and an imbalance fails the run.
            if fwcfgFind "opt/fsc/supervision-account" <> 0 && not (supervisionReport mode account) then ok <- false
        | None -> ()
        if renderPage <> kptrNull then pageFreeK renderPage
        // Every root that mapped the window has been freed.
        Option.iter NtFileWire.closeRings fileRings
        ok

// The only external executable sealed in this image, or 0 if there is not
// exactly one. Whatever lies inside another image's extent is not a candidate.
let private soleExecutable (image: LoadedImage) =
    let mutable found = 0
    let mutable count = 0
    let mutable unit = 0x1020
    while externalUnit unit do
        let struct (size, flags) = sealedImage image unit
        if size > 0 then
            if isExecutable flags then
                found <- unit
                count <- count + 1
            unit <- unit + (size - 1) / 65536 + 1
        else unit <- unit + 1
    if count = 1 then found else 0

// Harness only: let a direct desktop's program load DLLs from W:. Only a file holding "1", with at most one trailing NUL, asks for it.
let private sampleCowExec () : bool =
    if fwcfgPresent () = 0 then false
    else
        fwcfgSel 0x19
        let count = fwcfgBE 4
        let mutable key = 0
        let mutable length = 0
        let mutable i = 0
        while i < count && i < 4096 && key = 0 do
            let size = fwcfgBE 4
            let sel = fwcfgBE 2
            let _ = fwcfgBE 2
            if fwcfgNameIs "opt/fsc/nt-cow-exec" = 1 then
                key <- sel
                length <- size
            i <- i + 1
        if key = 0 || length < 1 || length > 2 then false
        else
            fwcfgSel key
            let first = fwcfgByte ()
            first = 0x31 && (length = 1 || fwcfgByte () = 0)

// Sampled once, before the scheduler starts: fw_cfg has a shared selector, and
// the paired desktop workers run concurrently.
let private desktopCowExec = sampleCowExec ()

// Milliseconds from the NT epoch, 1601, to the Unix epoch, 1970.
let private ntUnixEpochMs = 11644473600000L

// NT time: 100 ns ticks since 1601. Reads the RTC once, here.
let private desktopClock () : unit -> uint64 =
    let boot = ntUnixEpochMs + Rtc.bootClock (ioPortOf 0x70)
    fun () -> uint64 ((boot + int64 (nowMs ())) * 10000L)

// Only a direct engine desktop mounts volumes of its own. An application has
// its launcher's file port instead, and the probes below mode 10 have no files.
let private mountsFiles mode (services: DesktopServices) =
    mode >= 10 && not (isApplication services) && Option.isNone services.Files

// The request is honored only for the primary direct desktop, and only if its image
// seals exactly one external executable. A paired secondary, a split launch and an
// application never qualify. Ask before the first engine: it uses up Entries.
let private cowExecAllowed (image: LoadedImage) mode (services: DesktopServices) =
    desktopCowExec && mode = 10 && mountsFiles mode services &&
    services.Entries.Length <= 1 && soleExecutable image <> 0

// Each mounted volume with the bytes that go with it, as mountDesktop returns them.
type private DesktopVolumes = (NtFileService.Volume * byte[])[]

// Run one engine. With volumes, it gets a file port of its own, revoked once the
// engine has been joined, so a restart inherits no client or open handle.
let private scopedInstance gate image mode peer grants screen disk (volumes: DesktopVolumes option) allowWExecute (services: DesktopServices) =
    match volumes with
    | None -> pageInstance gate image mode peer grants screen disk services
    | Some mounted ->
        match NtFileWire.localPort allowWExecute mounted with
        | None ->
            putS "[PAGER] no file port mode="; putd mode; nl ()
            false
        | Some (files, revoke) ->
            let scoped = { services with Files = Some files; ImageExec = allowWExecute }
            let ok = pageInstance gate image mode peer grants screen disk scoped
            revoke ()
            // The copy has its own mutable fields. Keep what the engine used up.
            services.NextLane <- scoped.NextLane
            services.Entries <- scoped.Entries
            ok

let private runPageWorker gate image mode peer grants port disk (volumes: DesktopVolumes option) (services: DesktopServices) =
    let rootless = rootlessDesktop services
    let allowWExecute = cowExecAllowed image mode services
    let screen =
        if not (gpuPortAvailable port) then None
        elif rootless && mode = 10 then RawSurface.openRootlessClient port 100 80 1024 768
        elif rootless then RawSurface.openRootlessClient port 1060 80 800 600
        elif mode = 10 then RawSurface.openClient port 1024 768
        else RawSurface.openClient port 800 600
    match screen with
    | None ->
        // Only the harness may run without a window.
        not (isApplication services) && not (gpuPortAvailable port) && scopedInstance gate image mode peer grants None disk volumes allowWExecute services
    | Some client ->
        let mutable next = peer
        let mutable current = services
        let mutable running = true
        let mutable ok = true
        while running do
            let display = desktopScreen (Option.isSome peer && Option.isNone services.Stop) client
            ok <- scopedInstance gate image mode next grants (Some display) disk volumes allowWExecute current
            desktopDiskReset disk
            // The owner's cursor only advances: a replacement continues with
            // unused lanes, and the wave pipe closed with its first engine.
            services.NextLane <- current.NextLane
            // A replacement never inherits network or resource authority.
            closeUnclaimedGrants current
            current <- { current with Wave = None }
            // An application gets one execution root; its creator starts another.
            let restart = ok && Option.isNone services.Stop &&
                          (display.Exit = ForceRestart || display.Exit = GracefulRestart)
            let snapshots = RawSurface.snapshotPages client
            if restart then
                // Retain the supervisor's bound GPU lane and disk, but no
                // old input, surface, snapshot buffers or peer rendezvous.
                next <- None
                ok <- RawSurface.reset client
                if ok then putS "[PAGER] retired desktop mode="; putd mode; nl ()
            if not (restart && ok) then RawSurface.retire client
            let remaining = RawSurface.snapshotPages client
            putS "[PAGER] snapshots mode="; putd mode; putS " pages="; putd snapshots
            putS " held="; putd remaining; nl ()
            ok <- ok && remaining = 0
            running <- restart && ok
        ok

// Slice an open disk and run on it. sectors is the part the slices may use.
let private runDiskDesktop gate image mode peer grants port (diskPort: HvDiskPort) (sectors: int64)
                           (volumes: DesktopVolumes option) (services: DesktopServices) =
    // The primary desktop may also carry a profile and install volume.
    let extra = sectors - engineDiskSectors - engineHiveSectors
    let media = mode = 10 && extra > 262144L && extra <= 0x7fffffffL
    let stage = if media then desktopMediaStage () elif extra = 0L then bufAllocTry (int HV_DISK_SECTOR) else 0
    let buffer = if stage <> 0 then bufAddrPtr stage else kptrNull
    let ran =
        if buffer = kptrNull then
            gpuClosePort port
            false
        else
            let disk = desktopBlockSlice diskPort 0L engineDiskSectors
            let hive = desktopBlockSlice diskPort engineDiskSectors engineHiveSectors
            let env = desktopDiskBind (desktopEnvironment disk hive) stage
            let env =
                if media then
                    let start = engineDiskSectors + engineHiveSectors
                    let profile = desktopBlockSlice diskPort start 262144L
                    let install = desktopInstallSlice diskPort (start + 262144L) (extra - 262144L)
                    desktopAttachMedia env profile install
                else env
            runPageWorker gate image mode peer grants port env volumes services
    struct (ran, stage)

let private mountFailed mode port =
    putS "[PAGER] file volume mount failed mode="; putd mode; nl ()
    gpuClosePort port
    false

// The workers share only the immutable image, not their disk providers or
// file volumes.
let private runDesktop gate image mode peer grants port (diskGrant: HvDiskGrant option) (services: DesktopServices) =
    let mounts = mountsFiles mode services
    match diskGrant with
    | None ->
        let env = desktopEnvironment None None
        if not mounts then runPageWorker gate image mode peer grants port env None services
        else
            // Without a disk the volumes are volatile.
            match NtFileVolume.mountDesktop None (desktopClock ()) with
            | None -> mountFailed mode port
            | Some (volumes, _, cleanup) ->
                let ran = runPageWorker gate image mode peer grants port env (Some volumes) services
                cleanup ()
                ran
    | Some grant ->
        bufCapStrict ()
        match hvDiskOpen grant with
        | None ->
            gpuClosePort port
            false
        | Some lease ->
            let diskPort = hvDiskForChild lease
            let struct (ran, stage) =
                if not mounts then
                    runDiskDesktop gate image mode peer grants port diskPort (hvDiskCapacity diskPort) None services
                else
                    match NtFileVolume.mountDesktop (Some diskPort) (desktopClock ()) with
                    | None -> struct (mountFailed mode port, 0)
                    | Some (volumes, sectors, cleanup) ->
                        // sectors leaves out the file partition at the disk's end.
                        let result = runDiskDesktop gate image mode peer grants port diskPort sectors (Some volumes) services
                        // Closing the volumes still needs the disk.
                        cleanup ()
                        result
            let closed = hvDiskClose lease
            // The disk provider may hold a grant on the stage until it retires.
            if stage <> 0 then bufRelease stage
            ran && closed

// Close whatever no engine claimed. Repeating this is harmless.
let private closeDesktopServices (services: DesktopServices) =
    // Still present only if no engine ever ran.
    closeUnclaimedGrants services
    // Lanes below NextLane belonged to a child and were retired with it.
    for i = services.NextLane to services.Clients.Length - 1 do
        gpuClosePort services.Clients.[i]
        Render.close services.Lanes.[i]
    services.NextLane <- services.Clients.Length

// The caller must own every endpoint passed here.
let private runPairedDesktop gate image mode (peer: UmCall) grants port diskGrant (services: DesktopServices) =
    let ok = runDesktop gate image mode (Some peer) grants port diskGrant services
    closeDesktopServices services
    ok

let private pageWorker (gate, image, mode, peer, result, grants, port, diskGrant, services: DesktopServices) =
    let ok = runPairedDesktop gate image mode peer grants port diskGrant services
    endpointTrySend result (if ok then mode else 0) |> ignore

/// What one executable image of an application may use. Endpoints must already
/// belong to the worker, which closes any that no root claims.
type UmLaunchGrant =
    { ImageUnit: int                                 // sealed ImageRva >>> 16
      Tcp: (NetEndpoint * uint32 * int) option       // the one IPv4 address and port
      Resources: ((unit -> int64) -> NtResources.Grant) option
      SharedGroup: int }                             // 0 private, or 1..4095

let private launchGrantValid (grant: UmLaunchGrant) =
    externalUnit grant.ImageUnit && grant.SharedGroup >= 0 && grant.SharedGroup <= 4095

// Takes ownership of the endpoint.
let private engineLaunch unit (tcp: (NetEndpoint * uint32 * int) option)
                         (resources: ((unit -> int64) -> NtResources.Grant) option) : EngineLaunch =
    let network =
        match tcp with
        | Some (endpoint, ip, port) when netEndpointValid endpoint ->
            Some (TcpGrant.create endpoint ip port, Array.zeroCreate<byte> tcpLimit)
        | _ -> None
    NtResources.launch unit network (fun (grant, _) -> TcpGrant.revoke grant) resources

// The frozen pages hold the executive, the application and its launch request;
// the executive alone reads that request. Decode only in the new worker's heap.
// The worker holds its window, its disk grant, its file port, the stop endpoint
// and the grants its launcher named, no more.
let private applicationWorker (gate, media, port, disk, files: NtFileWire.Port, signal: RecvEndpoint, grants: UmLaunchGrant[]) =
    bufCapStrict ()
    let none = noDesktopServices ()
    let services =
        { none with Stop = Some { Signal = signal; Requested = false }
                    Files = Some files
                    Entries = Array.map (fun (grant: UmLaunchGrant) -> engineLaunch grant.ImageUnit grant.Tcp grant.Resources) grants
                    Groups = Array.map (fun (grant: UmLaunchGrant) -> grant.SharedGroup) grants }
    let valid = not (Array.exists (fun grant -> not (launchGrantValid grant)) grants)
    let mutable ok = false
    // runDesktop consumes the port. Every other path must close it.
    let mutable owned = true
    if bufFrozenTake media then
        let scratch = umTryNewPage ()
        let loaded =
            if scratch = kptrNull then None
            else
                let image = ntLoadPages true true media (bufFrozenLength media * 1<bytes>) scratch
                pageFreeK scratch
                image
        bufFrozenRelease media
        match loaded with
        | Some (struct (image, sizes)) ->
            // Decoding takes a while; do not open a window for a stopped launch.
            if endpointTryRecv signal <> NOT_READY then ok <- true
            elif valid then
                owned <- false
                ok <- runDesktop gate image 10 None sizes port disk services
            releaseImage image
        | None -> ()
    closeDesktopServices services
    if owned then gpuClosePort port
    putS (if ok then "[PAGER] application released mode=10\n" else "[PAGER] application failed mode=10\n")

// Each page needs a layout record and frame pointer; each child root needs an
// admission table spanning both image intervals.
let private desktopHeapBytes pages = 4194304L + int64 pages * 256L
let private desktopHeap pages = heapSize (desktopHeapBytes pages * 1L<bytes>)

// For a desktop which may mount its volumes itself, and then serves its guest's file
// calls on its own heap. A heap is two semispaces, and each needs the room.
let private fileDesktopHeap pages =
    heapSize ((desktopHeapBytes pages + 2L * int64 NtFileWire.ServiceHeapBytes) * 1L<bytes>)

// Only the launching process can use this: the control right never moves.
type UmApplication = private { Worker: ProcIdentity; Control: EndpointCtl }

let umApplicationIdentity (app: UmApplication) : ProcIdentity = app.Worker

// Asynchronous and repeatable. Poll umApplicationAlive for the retirement.
let umApplicationStop (app: UmApplication) : unit = endpointRevoke app.Control |> ignore

// False only once the worker has joined its host, reaped every root and
// retired. Its endpoints, including the stop endpoint, retire with it.
let umApplicationAlive (app: UmApplication) : bool = not (rtProcRetired app.Worker)

// The caller keeps its media reference. On None the caller still closes its
// port; a second close of anything the failed launch retired is harmless.
// wireGrants runs at most once, here, after all other wiring has succeeded. The
// worker receives only its result, whose endpoints must be bound to that worker.
let umLaunchApplication (gate: Ring3Gate) (media: FrozenBuf) (port: GpuPort) (disk: HvDiskGrant option)
                        (files: NtFileWire.Grant) (wireGrants: ProcIdentity -> UmLaunchGrant[]) : UmApplication option =
    if not (gpuPortAvailable port) || media = noFrozenBuf || bufFrozenLength media <= 0 then None
    else
        // Nothing is ever sent. The send half stays here so that only a stop,
        // or this process retiring, ends the connection.
        let struct (control, _, signal) = endpointCreate 2
        if int64 control = 0L then None
        else
            let wire child =
                let stop = endpointMoveRecv signal child false
                let display = gpuBindPort port child
                if int64 stop <> 0L && gpuPortAvailable display && bufFrozenShare media child then
                    match NtFileWire.move files child with
                    | None -> None
                    | Some service ->
                        match disk with
                        | None -> Some (gate, media, display, None, service, stop, wireGrants child)
                        | Some grant ->
                            // The last step that can fail, so nothing can strand the
                            // moved grant. The child gets only the grant bound to it.
                            match hvDiskGrantMove grant child with
                            | Some moved -> Some (gate, media, display, Some moved, service, stop, wireGrants child)
                            | None -> None
                else None
            let abort child =
                bufFrozenReclaim media child
                endpointAbort child
            let pages = bufFrozenLength media / int pageBytes
            let id = spawnWithWiring "nt-app" 0 (desktopHeap pages) 131072L<bytes> wire applicationWorker abort
            if int64 id = 0L then
                endpointRevoke control |> ignore
                None
            else Some { Worker = id; Control = control }

// Network and resource endpoints are bound to this process for life, so with any
// present the primary supervisor runs here. Its guest host is a separate process
// either way.
let private pagePair gate (image: LoadedImage) profile grants displayA displayB (disks: HvBootDisks) (services: DesktopServices) =
    let struct (ab, a, b) = endpointCreate 4
    let struct (ba, c, d) = endpointCreate 4
    let start mode tx rx graphics disk =
        let struct (ctl, send, recv) = endpointCreate 4
        let wire child =
            let peer : UmCall = { Send = endpointMoveSend tx child false; Receive = endpointMoveRecv rx child false }
            let result = endpointMoveSend send child false
            if int64 result = 0L || int64 peer.Send = 0L || int64 peer.Receive = 0L then None
            else
                let display = gpuBindPort graphics child
                // Only the primary desktop receives the shared services.
                let bound =
                    if mode <> 10 then Some (noDesktopServices ())
                    else
                        transferServices (fun port -> gpuBindPort port child) (Render.move child false)
                            (Option.map (fun q -> pcmClientMove q child)) services.Clients services.Lanes services.Wave
                match bound with
                | Some services when not (gpuPortAvailable graphics) || gpuPortAvailable display ->
                    Some (gate, image, mode, peer, result, grants, display, disk, services)
                | _ -> None
        let heap = if profile = 10 then fileDesktopHeap image.Frames.Length else heapSize 1048576L<bytes>
        let id = spawnWithEndpointWiring "page-pair" 0 heap 131072L<bytes> wire pageWorker
        if int64 id = 0L then putS "[PAGER] page worker launch failed\n"
        struct (ctl, recv, id)
    let join mode (struct (ctl, recv, id)) =
        if int64 id <> 0L then
            waitRetired id deadlineNever |> ignore
        let ok = int64 id <> 0L && endpointTryRecv recv = mode
        endpointRevoke ctl |> ignore
        ok
    let ok =
        if profile = 10 && services.Entries.Length > 0 then
            let right = start 11 c b displayB disks.Second
            let struct (_, _, id) = right
            if int64 id = 0L then
                // Halves that never moved would leave the primary waiting.
                endpointCloseSend c |> ignore
                endpointCloseRecv b |> ignore
            let peer : UmCall = { Send = a; Receive = d }
            let first = runPairedDesktop gate image 10 peer grants displayA disks.First services
            // The secondary may still be waiting on these. Close them before
            // joining it, or a failed primary could hold up its exit.
            endpointCloseSend a |> ignore
            endpointCloseRecv d |> ignore
            let second = join 11 right
            first && second
        else
            let left = start profile a d displayA disks.First
            let right = start (profile + 1) c b displayB disks.Second
            let first = join profile left
            let second = join (profile + 1) right
            first && second
    endpointRevoke ab |> ignore
    endpointRevoke ba |> ignore
    ok

let private closeBootTcp (tcp: (NetEndpoint * uint32 * int) option) =
    match tcp with
    | Some (endpoint, _, _) -> netCloseEndpoint endpoint
    | None -> ()

// Harness only: seal the boot endpoints to images, or close them. A configured
// pair of units splits them, and gets entries even with nothing to grant.
let private bootEntries image (units: (struct (int * int)) option) (tcp: (NetEndpoint * uint32 * int) option)
                        (resources: ((unit -> int64) -> NtResources.Grant) option) : EngineLaunch[] =
    let refuse () : EngineLaunch[] =
        closeBootTcp tcp
        [||]
    match units with
    | Some (struct (first, second)) ->
        if externalUnit first && externalUnit second && first <> second then
            [| engineLaunch first tcp None; engineLaunch second None resources |]
        else refuse ()
    | None ->
        let unit = if Option.isSome tcp || Option.isSome resources then soleExecutable image else 0
        if unit = 0 then refuse ()
        else
            match tcp with
            | Some (_, ip, port) ->
                putS "[NT-TCP] boot grant unit="; putd unit
                putS (if ip = 0u && port = 0 then " mode=egress-any\n" else " mode=pinned\n")
            | None -> ()
            [| engineLaunch unit tcp resources |]

let private pagerComposer (gate, media, size, profile, left, right, diskBoot, services: DesktopServices,
                           units: (struct (int * int)) option,
                           tcp: (NetEndpoint * uint32 * int) option,
                           resources: ((unit -> int64) -> NtResources.Grant) option) =
    let mutable unsealed = tcp
    let disks =
        match diskBoot with
        | None -> Some { First = None; Second = None }
        | Some (labels, scan) ->
            match hvDiskResolveBoot labels scan with
            | Some ({ First = Some _; Second = Some _ } as pair) -> Some pair
            | _ -> None
    let mutable ok = false
    if bufFrozenTake media then
        let loaded =
            if Option.isNone disks then None
            else
                let scratch = umNewTable ()
                let image = ntLoadPages (profile = 10) (profile = 10) media size scratch
                pageFreeK scratch
                image
        bufFrozenRelease media
        match loaded, disks with
        | Some (struct (image, grants)), Some pair ->
            if profile >= 8 then
                if profile = 10 then
                    unsealed <- None
                    services.Entries <- bootEntries image units tcp resources
                ok <- pagePair gate image profile grants left right pair services
            else
                ok <- true
                for i = 0 to 4 do
                    let mode = profile + i % 4
                    if not (pageInstance gate image mode None None None (desktopEnvironment None None) (noDesktopServices ())) then
                        putS "[PAGER] failed mode="; putd mode; nl ()
                        ok <- false
            releaseImage image
        | _ -> putS "[PAGER] no valid boot media or disk grants\n"
    // Loading may have failed before any desktop took these. Otherwise they are
    // already closed, or moved to a worker and no longer closable from here.
    closeBootTcp unsealed
    closeDesktopServices services
    if ok && profile = 10 then putS "[PAGER] concurrent executive namespaces PASS\n"
    elif ok && profile = 8 then putS "[PAGER] concurrent private images PASS\n"
    elif ok && profile = 4 then putS "[PAGER] local resolution and retry PASS\n"
    elif ok then putS "[PAGER] first-touch, remap, revoke, RO and NX PASS\n"
    else putS "[PAGER] FAIL\n"

let umPagerStart gate media (size: int<bytes>) profile left right (diskBoot: ((int * int * int) * RecvEndpoint) option)
                 (clients: GpuPort[]) (lanes: Render.Port[]) (wave: PcmClientPipe option)
                 (tcp: (WebFactory * uint32 * int) option)
                 (bootResources: (struct (int * int)) option * (ProcIdentity -> ((unit -> int64) -> NtResources.Grant) option)) =
    let (units, wireResources) = bootResources
    let wire child =
        // Runs last, once nothing else can fail. The child gets one endpoint it
        // cannot transfer, never the factory. Without one it has no network.
        let grantTcp () =
            match tcp with
            | Some (factory, ip, port) when profile = 10 ->
                let endpoint = netWebDelegate factory child
                if netEndpointValid endpoint then Some (endpoint, ip, port) else None
            | _ -> None
        // Likewise last. Whatever this moved retires with the child, even if the
        // spawn fails or no application ever claims the factory.
        let grantResources () = if profile = 10 then wireResources child else None
        let a = gpuMovePort left child
        let b = gpuMovePort right child
        let services =
            if profile <> 10 then Some (noDesktopServices ())
            else
                transferServices (fun port -> gpuMovePort port child) (Render.move child true)
                    (fun pipe -> Pcm.desktopWaveMove pipe child) clients lanes wave
        match services with
        | None -> None
        | Some _ when gpuPortAvailable left <> gpuPortAvailable a || gpuPortAvailable right <> gpuPortAvailable b -> None
        | Some _ when not (bufFrozenShare media child) -> None
        | Some services ->
            match diskBoot with
            | Some (labels, scan) ->
                let moved = endpointMoveRecv scan child false
                if moved = 0L<recvendpoint> then None
                else Some (gate, media, size, profile, a, b, Some (labels, moved), services, units, grantTcp (), grantResources ())
            | None -> Some (gate, media, size, profile, a, b, None, services, units, grantTcp (), grantResources ())
    let heap = if profile = 10 then fileDesktopHeap (size / pageBytes) else heapSize 1048576L<bytes>
    let id = spawnWithEndpointWiring "page-owner" 0 heap 131072L<bytes> wire pagerComposer
    bufFrozenRelease media
    if int64 id = 0L then
        match diskBoot with
        | Some (labels, scan) ->
            endpointCloseRecv scan |> ignore
            hvDiskReleaseLabels labels
        | None -> ()
        kernelPanic "pager composer spawn failed"

// RBC1: LE page counts at bytes 4 and 8; the rest of the first page is
// zero. The two complete RBP2/3 images follow in kernel, child order.
let private ntCallbackModules gate media size scratch =
    let kernelPages = kRd32 scratch 4<bytes>
    let childPages = kRd32 scratch 8<bytes>
    let count = size / pageBytes - 1
    let mutable offset = 12<bytes>
    let mutable valid = kernelPages >= 2 && kernelPages <= count - 2 && childPages = count - kernelPages
    while valid && offset < pageBytes do
        valid <- kRd32 scratch offset = 0
        offset <- offset + 4<bytes>
    if not valid then false
    else
        let load start length =
            if ntReadPageHeader media start length scratch then
                match ntDecodePages false false media start length scratch with
                | Some (struct (image, _)) -> Some image
                | None -> None
            else None
        let kernelSize = kernelPages * pageBytes
        match load pageBytes kernelSize with
        | None -> false
        | Some kernel ->
            let ok =
                match load (pageBytes + kernelSize) (childPages * pageBytes) with
                | None -> false
                | Some child ->
                    let first = callbackLaunchPair gate kernel child 1
                    let second = callbackLaunchPair gate kernel child 2
                    let a = callbackJoinPair first
                    let b = callbackJoinPair second
                    releaseImage child
                    a && b
            releaseImage kernel
            ok

let private ntTwinModules gate media size scratch =
    match ntDecodePages true false media 0<bytes> size scratch with
    | None -> false
    | Some (struct (image, grants)) ->
        let mutable pass = false
        let prepare pid =
            match ntPrepare image pid with
            | Some instance when ntSharedData instance.Root -> Some instance
            | Some instance ->
                umFreeUserTable instance.Root 4
                None
            | None -> None
        let instances : Instance option[] = Array.create 8 None
        let mutable elapsed = 0L<tsc>
        let mutable physical = image.Frames.Length
        let mutable isolated = true
        for i = 0 to 7 do
            let beginAt = cycles ()
            let instance = prepare (i+1)
            elapsed <- elapsed + (cycles () - beginAt)
            instances.[i] <- instance
            match instance, instances.[0] with
            | Some current, Some first ->
                if i > 0 then isolated <- isolated && checkPair image first current
                physical <- physical + ntOwnedPages current.Root 4
                if (i &&& (i+1)) = 0 then
                    putS "[NT-PERF] prepared="; putd (i+1)
                    putS " owned-pages="; putd physical
                    putS " elapsed-us="; putd (int (int64 elapsed / int64 tscPerUs)); nl ()
            | _ -> isolated <- false
        for i = 2 to 7 do
            match instances.[i] with
            | Some current -> umFreeUserTable current.Root 4
            | None -> ()
        match instances.[0], instances.[1] with
        | Some first, Some second ->
            let start instance role sections =
                let view : NtSession.View = { Frame = kptrNull; Open = false; Arena = NtPrivate.newArena (); Upstream = true }
                launchBound gate image instance role false None (Some view) gpuNoPort None sections false
            let run firstTarget secondTarget =
                let left = start first 1 firstTarget
                let right = start second 2 secondTarget
                let a = joinInstance left 0
                let b = joinInstance right 0
                isolated && a && b
            match grants with
            | None -> pass <- run None None
            | Some sizes ->
                // Wire both execution roots before publishing either. The six
                // benchmark-only roots never allocate section backing.
                let left = ntMapGrants sizes first.Root None
                let right = if Option.isSome left then ntMapGrants sizes second.Root None else None
                match left, right with
                | Some a, Some b ->
                    pass <- run left right
                    UmSection.releaseTarget a
                    UmSection.releaseTarget b
                | _ ->
                    Option.iter UmSection.releaseTarget left
                    umFreeUserTable first.Root 4
                    umFreeUserTable second.Root 4
        | Some only, None | None, Some only -> umFreeUserTable only.Root 4
        | _ -> ()
        releaseImage image
        pass

// RCS1 contains a loader-initialized producer, the NT executive and an
// independent CSRSS address space. Only one root can execute at a time.
let private csrVa offset = umUserWindowBase + int64 offset * 1L<userva>

let private csrExecutable root pc =
    pc >= int64 umUserWindowBase && pc < int64 umUserWindowBase + 0x2000000L &&
    componentLeaf root (pc * 1L<userva>) &&& (umNx ||| 7L) = 5L

// The kernel sees original image bytes, never a writable client mapping.
let private csrDependency offset =
    (offset >= 0xf30000 && offset < 0x1492000) || (offset >= 0x1500000 && offset < 0x152b000)

let private csrDependencyMap root value length =
    if value < int64 (csrVa 0xf30000) || value >= int64 (csrVa 0x152b000) ||
       value &&& 65535L <> 0L || length <= 0L || length &&& 4095L <> 0L ||
       length > int64 (csrVa 0x152b000) - value ||
       not (csrDependency (int (value - int64 umUserWindowBase))) then false
    else
        let pte = componentLeaf root (value * 1L<userva>)
        if pte &&& (umNx ||| umLoan ||| 7L) <> (umNx ||| umLoan ||| 5L) then false
        else
            let header = kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))
            let nt = kRd32 header 60<bytes>
            // Bind the returned extent to SizeOfImage in the immutable PE32+ template.
            kRd16 header 0<bytes> = 0x5a4d && nt >= 64 && nt <= 4096 - 84 &&
            kRd32 header (nt * 1<bytes>) = 0x4550 && kRd16 header ((nt+24) * 1<bytes>) = 0x20b &&
            kRd64 header ((nt+48) * 1<bytes>) = value && int64 (kRd32 header ((nt+80) * 1<bytes>)) = length

let private csrMirrors (image: LoadedImage) kernel =
    let mutable ok = true
    for i = 0 to image.Frames.Length - 1 do
        let offset = int image.Layout.Pages.[i].Rva
        if ok && csrDependency offset then
            let va = csrVa offset
            let frame = image.Frames.[i]
            ok <- not (kIsNull frame) && componentLeaf kernel va = 0L &&
                  umTryMapUserPage kernel va (paddrOfKva frame) (umNx ||| umLoan ||| 5L)
    ok

let private csrWire producer kernel peer =
    // Move ownership of the launch stack and environment to the child.
    // The kernel retains an NX loan only until the child is retired. The
    // producer receives just the parameter and environment output pages.
    let mutable ok = componentLeaf peer (csrVa 0x1950000) = 0L
    let share offset =
        if ok then
            let va = csrVa offset
            let pte = componentLeaf kernel va
            let frame = paddrOf (pte &&& umPageAddressMask)
            ok <- pte &&& (umLoan ||| umNx ||| 7L) = (umNx ||| 7L) &&
                  umTryMapUserPage peer va frame (umNx ||| 7L)
            if ok then
                kWr64 (umLeafSlot kernel va) 0<bytes> (pte ||| umLoan)
                if offset >= 0x19c3000 && offset < 0x19c5000 then
                    ok <- umTryMapUserPage producer va frame (umNx ||| umLoan ||| 7L)
    for i = 0 to 95 do share (0x1951000 + 4096*i)
    for i = 0 to 8 do share (0x19c0000 + 4096*i)
    let lend first count =
        for i = 0 to count-1 do
            if ok then
                let va = csrVa (first + 4096*i)
                let pte = componentLeaf producer va
                ok <- pte &&& (umLoan ||| umNx ||| 7L) = (umNx ||| umLoan ||| 5L) &&
                      umTryMapUserPage peer va (paddrOf (pte &&& umPageAddressMask)) (umNx ||| umLoan ||| 5L)
    lend 0xe10000 17
    lend 0xe30000 17
    lend 0xe50000 2
    lend 0xe60000 195
    lend 0x1a00000 830
    lend 0x1e00000 15
    lend 0x1e10000 17
    ok

// Read one bounded field from the stopped client, including an image
// constant. No supervisor mapping or writable alias is returned to the peer.
let private csrField root address length =
    let offset = int (address &&& 4095L) * 1<bytes>
    if address < int64 umUserWindowBase || address >= int64 umStackVa + int64 pageBytes ||
       length <= 0<bytes> || length > pageBytes - offset then kptrNull
    else
        let pte = componentLeaf root (address * 1L<userva>)
        if pte &&& (umNx ||| 5L) <> (umNx ||| 5L) then kptrNull
        else kAdd (kvaOfPaddr (paddrOf (pte &&& umPageAddressMask))) offset

let internal umResumeSlice gate root state gs =
    umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) root
    let wasEnabled = irqSaveDisable ()
    let reason = umResumeWithTls gate state gs 0L<userva> (int64 tscPerUs * 500L * 1L<tsc>)
    irqRestore wasEnabled
    reason

let private csrRequest gate (system: Instance) kernelState nr limit =
    kWr64 kernelState 0<bytes> nr
    let mutable reason = 2
    while reason = 2 && not (deadlinePassed limit) do
        reason <- umResumeSlice gate system.Root kernelState NtSession.teb
        if reason = 2 then yield_ ()
    let response = kRd64 kernelState 0<bytes>
    if reason <> 1 || (response <> 0x10072L && response <> 0x10074L &&
                       not ((nr = 281L || nr = 214L) && response = 0x10073L)) then
        putS "[NT-CSR] host stop="; putd reason; putS " pc="; putxL (kRd64 kernelState 128<bytes>); nl ()
        -1L
    else kRd64 kernelState 40<bytes>

let private csrDacl root address exchange =
    let sd = ntArg root address 40<bytes>
    if kIsNull sd || kRd8 sd 0<bytes> <> 1 || kRd16 sd 2<bytes> <> 4 ||
       kRd64 sd 8<bytes> <> 0L || kRd64 sd 16<bytes> <> 0L || kRd64 sd 24<bytes> <> 0L then false
    else
        let ptr = kRd64 sd 32<bytes>
        let header = ntArg root ptr 8<bytes>
        if kIsNull header then false
        else
            let length = kRd16 header 2<bytes>
            let acl = ntArg root ptr (length * 1<bytes>)
            if length < 8 || length > 1024 || kIsNull acl then false
            else
                kWr32 exchange 1060<bytes> length
                kCopy (kAdd exchange 1064<bytes>) acl (length * 1<bytes>)
                true

let private csrLinkTarget root address exchange =
    let target = csrField root address 16<bytes>
    if kIsNull target then false
    else
        let size = kRd16 target 2<bytes>
        let text = csrField root (kRd64 target 8<bytes>) (size * 1<bytes>)
        if size > 1024 || size <> kRd16 target 0<bytes> + 2 || kIsNull text then false
        else
            kWr32 exchange 2088<bytes> size
            kCopy (kAdd exchange 2092<bytes>) text (size * 1<bytes>)
            true

let private csrRelay gate (system: Instance) kernelState root state nr limit =
    let first = kRd64 state 80<bytes>
    let second = kRd64 state 24<bytes>
    let third = kRd64 state 64<bytes>
    let exchange = system.Exchange
    kZero exchange 32<bytes>
    kWr64 exchange 1056<bytes> 0L
    kWr64 exchange 8<bytes> first
    let mutable output = kptrNull
    let mutable data = kptrNull
    let mutable valid = false
    if nr = 27L then valid <- true
    elif nr = 129L then
        output <- ntArg root third 8<bytes>
        kWr32 exchange 4<bytes> (int second)
        valid <- not (kIsNull output)
    elif nr = 163L then
        let length = int (kRd64 state 72<bytes>)
        let arg = ntArg root (kRd64 state 56<bytes> + 40L) 8<bytes>
        if int second = 1 && length >= 0 && length <= 1024 && not (kIsNull arg) then
            output <- ntArg root (kRd64 arg 0<bytes>) 4<bytes>
            if length > 0 then data <- ntArg root third (length * 1<bytes>)
            kWr32 exchange 0<bytes> length
            valid <- not (kIsNull output) && (if length = 0 then third = 0L else not (kIsNull data))
    elif nr = 246L then
        kWr32 exchange 4<bytes> (int second)
        valid <- csrDacl root third exchange
    elif nr = 178L then
        output <- ntArg root second 16<bytes>
        if not (kIsNull output) && third = 0L then
            let capacity = kRd16 output 2<bytes>
            if capacity > 0 && capacity <= 1024 then
                data <- ntArg root (kRd64 output 8<bytes>) (capacity * 1<bytes>)
                kWr32 exchange 0<bytes> capacity
                valid <- not (kIsNull data)
    elif nr = 52L then
        let size = ntArg root (kRd64 state 72<bytes>) 8<bytes>
        let args = ntArg root (kRd64 state 56<bytes> + 40L) 24<bytes>
        output <- ntArg root first 8<bytes>
        kWr32 exchange 4<bytes> (int second)
        kWr64 exchange 8<bytes> 0L
        valid <- not (kIsNull output || kIsNull size || kIsNull args) &&
                 kRd64 size 0<bytes> = 0xc00000L && third = 0L && kRd32 args 0<bytes> = 0x40 &&
                 kRd32 args 8<bytes> = 0x4200000 && kRd64 args 16<bytes> = 0L
    elif nr = 113L then
        let args = ntArg root (kRd64 state 56<bytes> + 40L) 48<bytes>
        output <- ntArg root third 8<bytes>
        if not (kIsNull args) && not (kIsNull output) then
            data <- ntArg root (kRd64 args 16<bytes>) 8<bytes>
            let inheritMode = kRd32 args 24<bytes>
            let flags = kRd32 args 32<bytes>
            let protection = kRd32 args 40<bytes>
            kWr32 exchange 1056<bytes> inheritMode
            valid <- second = -1L && kRd64 state 72<bytes> = 0L &&
                     not (kIsNull data) && kRd64 output 0<bytes> = 0L && kRd64 data 0<bytes> = 0L &&
                     kRd64 args 0<bytes> = 0L && kRd64 args 8<bytes> = 0L &&
                     ((inheritMode = 1 && flags = 0 && protection = 4) ||
                      (inheritMode = 2 && flags = 0x100000 && protection = 0x40))
    else
        output <- ntArg root first 8<bytes>
        let attrs = ntArg root (if nr = 48L then second else third) 48<bytes>
        if not (kIsNull output || kIsNull attrs) && kRd32 attrs 0<bytes> = 48 &&
           (nr = 36L || nr = 54L || kRd32 attrs 24<bytes> = (if nr = 48L then 0 else 64)) &&
           (nr = 36L || nr = 54L || nr = 48L || kRd64 attrs 32<bytes> = 0L) && kRd64 attrs 40<bytes> = 0L then
            let name = csrField root (kRd64 attrs 16<bytes>) 16<bytes>
            if not (kIsNull name) then
                let count = kRd16 name 0<bytes>
                let text = csrField root (kRd64 name 8<bytes>) (count * 1<bytes>)
                if count <= 1024 && count <= kRd16 name 2<bytes> && count % 2 = 0 && not (kIsNull text) then
                    kWr32 exchange 0<bytes> count
                    kWr32 exchange 4<bytes> (int second)
                    kWr64 exchange 8<bytes> (kRd64 attrs 8<bytes>)
                    kCopy (kAdd exchange 32<bytes>) text (count * 1<bytes>)
                    kWr32 exchange 1056<bytes> (kRd32 attrs 24<bytes>)
                    let sd = kRd64 attrs 32<bytes>
                    valid <- (sd = 0L || csrDacl root sd exchange) &&
                             (nr <> 54L || csrLinkTarget root (kRd64 state 72<bytes>) exchange)
                    if valid && nr = 48L then
                        let pool = ntArg root (kRd64 state 56<bytes> + 40L) 4<bytes>
                        valid <- not (kIsNull pool)
                        if valid then
                            kWr32 exchange 4<bytes> (int third)
                            kWr32 exchange 2092<bytes> (int (kRd64 state 72<bytes>))
                            kWr32 exchange 2088<bytes> (kRd32 pool 0<bytes>)
    let mutable status = if valid then csrRequest gate system kernelState nr limit else -1L
    if nr = 163L && (status = 0L || status = 0xc0000023L) then
        let length = kRd64 exchange 24<bytes>
        if length < 24L || length > 1024L then status <- -1L
        elif status = 0L && (kIsNull data || length > int64 (int (kRd64 state 72<bytes>))) then status <- -1L
        else
            if status = 0L then
                kCopy data (kAdd exchange 32<bytes>) (int length * 1<bytes>)
                kWr64 data 0<bytes> (third + 16L)
            kWr32 output 0<bytes> (int length)
    elif status = 0L || ((nr = 36L || nr = 54L) && status = 0x40000000L) then
        let value = kRd64 exchange 16<bytes>
        if nr = 178L then
            let length = kRd32 exchange 0<bytes>
            if length < 0 || length % 2 <> 0 || length > kRd16 output 2<bytes> then status <- -1L
            else
                kCopy data (kAdd exchange 32<bytes>) (length * 1<bytes>)
                kWr16 output 0<bytes> length
        elif nr = 113L then
            let length = kRd64 exchange 24<bytes>
            let shared = kRd32 exchange 1056<bytes> = 2
            let matches =
                if shared then value = int64 (csrVa 0x7400000) && length = 0xc00000L
                else (value = int64 (csrVa 0x1800000) && length = 0x11000L) ||
                     (value = int64 (csrVa 0x1820000) && length = 0xf000L) ||
                     (value = int64 (csrVa 0x14a0000) && length = 0x52000L) ||
                     csrDependencyMap system.Root value length
            if not matches then
                putS "[NT-CSR] unexpected map="; putxL value; putS " bytes="; putxL length; nl ()
                status <- -1L
            else
                kWr64 output 0<bytes> value
                kWr64 data 0<bytes> length
        elif nr <> 27L && nr <> 246L then
            if value = 0L then status <- -1L
            else kWr64 output 0<bytes> value
    putS "[NT-CSR] service="; putd (int nr); putS " status="; putxL status; nl ()
    kWr64 state 0<bytes> status
    status

// The pinned CSRSS import and CSRSRV's 72 NTDLL thunks must change in
// the client only. Both IATs must be read-only again after snapping.
let private csrSnapped root =
    let restored offset =
        componentLeaf root (csrVa offset) &&& (umNx ||| 7L) = (umNx ||| 5L)
    let server = csrField root (int64 (csrVa 0x150e0)) 8<bytes>
    let imports = csrField root (int64 (csrVa 0x180e270)) (72 * 8<bytes>)
    let mutable valid = restored 0x15000 && restored 0x180e000 &&
                        not (kIsNull server || kIsNull imports) &&
                        kRd64 server 0<bytes> = int64 (csrVa 0x180337e)
    for i = 0 to 71 do
        if valid then
            let target = kRd64 imports (i * 8<bytes>)
            valid <- target >= int64 (csrVa 0x1f00000) && target < int64 (csrVa 0x2000000)
    valid

// Accept only the original launch continuation. The peer never supplies
// selectors, control flags, CR3, or an arbitrary floating-point control word.
let private csrContinue root state sp start stackTop parameter =
    let frame = ntArg root sp 256<bytes>
    if kIsNull frame || kRd64 frame 248<bytes> <> start || not (csrExecutable root start) ||
       kRd64 frame 152<bytes> <> stackTop - 40L ||
       kRd64 frame 128<bytes> <> parameter then false
    else
        kZero state 688<bytes>
        umInitState state (paddrOfKva root) (start * 1L<userva>) (kRd64 frame 152<bytes>) (kRd64 frame 176<bytes>)
        kWr64 state 0<bytes> (kRd64 frame 120<bytes>)
        kWr64 state 8<bytes> (kRd64 frame 144<bytes>)
        kWr64 state 16<bytes> (kRd64 frame 128<bytes>)
        kWr64 state 24<bytes> (kRd64 frame 136<bytes>)
        kWr64 state 32<bytes> (kRd64 frame 168<bytes>)
        kWr64 state 48<bytes> (kRd64 frame 160<bytes>)
        kCopy (kAdd state 64<bytes>) (kAdd frame 184<bytes>) 64<bytes>
        true

let private csrCaller root state first last =
    let stack = ntArg root (kRd64 state 56<bytes>) 8<bytes>
    if kIsNull stack then false
    else
        let pc = kRd64 stack 0<bytes>
        pc >= int64 (csrVa first) && pc < int64 (csrVa last) && csrExecutable root pc

let private csrHeapBase = csrVa 0x7400000

let private csrHeapAddress (host: UmHost) =
    let address = ntArg host.Root (kRd64 host.State 24<bytes>) 8<bytes>
    if kIsNull address then false
    else
        let baseVa = kRd64 address 0<bytes>
        baseVa >= int64 csrHeapBase && baseVa < int64 csrHeapBase + 0xc00000L

let private csrCommit gate (system: Instance) kernelState owner mirror (host: UmHost) limit =
    let state = host.State
    let addr = ntArg host.Root (kRd64 state 24<bytes>) 8<bytes>
    let size = ntArg host.Root (kRd64 state 72<bytes>) 8<bytes>
    let args = ntArg host.Root (kRd64 state 56<bytes> + 40L) 16<bytes>
    let start = if kIsNull addr then 0L else kRd64 addr 0<bytes>
    let length = if kIsNull size then 0L else kRd64 size 0<bytes>
    if kIsNull args || kRd64 state 80<bytes> <> -1L || kRd64 state 64<bytes> <> 0L ||
       start < int64 csrHeapBase || start >= int64 csrHeapBase + 0xc00000L ||
       length <= 0L || length > int64 csrHeapBase + 0xc00000L - start ||
       (start ||| length) &&& 4095L <> 0L || kRd32 args 0<bytes> <> 0x1000 ||
       kRd32 args 8<bytes> <> 4 then false
    else
        let va = start * 1L<userva>
        let bytes = int length * 1<bytes>
        match UmSection.create owner bytes true with
        | None -> false
        | Some section ->
            let exchange = system.Exchange
            kZero exchange 32<bytes>
            kWr32 exchange 4<bytes> (int length)
            kWr64 exchange 8<bytes> start
            let ok = UmSection.map section owner va 0<bytes> bytes UmSection.OwnerWrite &&
                     UmSection.map section mirror va 0<bytes> bytes UmSection.ReadOnly &&
                     csrRequest gate system kernelState 18L limit = 0L &&
                     kRd64 exchange 16<bytes> = start && kRd64 exchange 24<bytes> = length
            if ok then kWr64 state 0<bytes> 0L
            else UmSection.revoke section |> ignore
            ok

let private csrHeapReady root mirror published =
    let baseVa = int64 csrHeapBase
    let peb = csrField root (int64 (csrVa 0x19c0000)) 160<bytes>
    let heap = csrField root baseVa pageBytes
    let a = componentLeaf root csrHeapBase
    let b = componentLeaf mirror csrHeapBase
    if kIsNull peb || kIsNull heap || (a &&& umPageAddressMask) <> (b &&& umPageAddressMask) ||
       a &&& (umNx ||| 7L) <> (umNx ||| 7L) || b &&& (umNx ||| 7L) <> (umNx ||| 5L) then false
    else
        let array = kRd64 peb 152<bytes>
        let mutable ok = kRd64 peb 136<bytes> = baseVa && kRd64 peb 144<bytes> = baseVa &&
                         array >= baseVa + 176L && array <= baseVa + 4096L - 32L &&
                         kRd32 heap 16<bytes> = 0xffeeffee && kRd32 heap 160<bytes> = 0x0eefeeff &&
                         kRd32 heap 56<bytes> = 3072 && kRd64 heap 48<bytes> = baseVa &&
                         (componentLeaf root (csrHeapBase + 4096L<userva>) <> 0L) = published
        for i = 0 to 3 do
            if ok then
                let ptr = kRd64 heap ((int (array - baseVa) + 8*i) * 1<bytes>)
                if published && i = 1 then
                    let data = csrField root ptr 48<bytes>
                    ok <- ptr >= array + 32L && ptr <= baseVa + 0xc00000L - 48L && not (kIsNull data)
                    for j = 0 to 2 do
                        if ok then
                            let length = kRd16 data (16*j * 1<bytes>)
                            let text = kRd64 data ((16*j + 8) * 1<bytes>)
                            ok <- length > 0 && length % 2 = 0 && text >= baseVa &&
                                  text <= baseVa + 0xc00000L - int64 length &&
                                  not (kIsNull (csrField root text (length * 1<bytes>)))
                else ok <- ptr = 0L
        ok

// Validate the native SM connection record before crossing into a separate
// session manager. Read individual UTF-16 fields even across page boundaries.
let private csrSmConnect root state =
    let wide address (text: string) =
        let mutable ok = true
        for i = 0 to text.Length-1 do
            let p = csrField root (address + int64 i * 2L) 2<bytes>
            ok <- ok && not (kIsNull p) && kRd16 p 0<bytes> = int text.[i]
        ok
    let name = csrField root (kRd64 state 24<bytes>) 16<bytes>
    let qos = ntArg root (kRd64 state 64<bytes>) 10<bytes>
    let args = ntArg root (kRd64 state 56<bytes> + 40L) 32<bytes>
    if kIsNull name || kIsNull qos || kIsNull args then false
    else
        let data = kRd64 args 16<bytes>
        let length = ntArg root (kRd64 args 24<bytes>) 4<bytes>
        let kind = ntArg root data 4<bytes>
        not (kIsNull length || kIsNull kind) && kRd32 length 0<bytes> = 244 &&
        kRd32 kind 0<bytes> = 2 && kRd16 name 0<bytes> = 20 && kRd16 name 2<bytes> >= 20 &&
        kRd32 qos 4<bytes> = 1 && kRd8 qos 8<bytes> = 1 && kRd8 qos 9<bytes> = 1 &&
        kRd64 state 72<bytes> = 0L && kRd64 args 0<bytes> = 0L && kRd64 args 8<bytes> = 0L &&
        wide (kRd64 name 8<bytes>) "\\SmApiPort" && wide (data + 4L) "\\Windows\\SbApiPort\000"

let private csrRun gate (instance: Instance) role entry sp system kernelState owner mirror =
    let initial = if role = 1 then kernelState else umNewTable ()
    let mutable worker = kptrNull
    let mutable apiWaiter = kptrNull
    let mutable state = initial
    let initialHost =
        { Gate = gate; Root = instance.Root; State = initial; OwnsRoot = false
          WorkerImage = kptrNull; Report = 0L<sendendpoint>; Shared = instance.Exchange
          Slots = None; DataFlags = umNx ||| 7L; Storm = 0 }
    let mutable host = initialHost
    let view : NtSession.View =
        { Frame = kptrNull; Open = false; Arena = NtPrivate.desktopArena (); Upstream = true }
    let peer = role = 2
    let mutable gs = if peer then csrVa 0x19c1000 else NtSession.teb
    let start = if peer then entry * 1L<userva> else csrVa 0x20040
    umInitState state (paddrOfKva instance.Root) start sp (if peer then 0L else 3L)
    if not peer then kWr64 state 32<bytes> entry
    let limit = deadlineInMs 5000L<ms>
    let mutable running = true
    let mutable result = -1L
    let mutable registry = false
    let mutable directory = false
    let mutable mapped = false
    let mutable continued = false
    let mutable main = false
    let mutable server = false
    let mutable secured = false
    let mutable objects = 0
    let mutable reserved = false
    let mutable sharedView = false
    let mutable queried = false
    let mutable committed = false
    let mutable baseOpened = false
    let mutable baseMapped = false
    let mutable winOpened = false
    let mutable winMapped = false
    let mutable snapped = false
    let mutable nlsDirectory = false
    let mutable connected = false
    let mutable registered = false
    let mutable power = 0L
    let mutable media = 0L
    let mutable initialized = false
    let mutable port = 0L
    let mutable readyEvent = 0L
    let mutable stackReserved = false
    let mutable stackCommitted = false
    let mutable guarded = false
    let mutable apiThread = 0L
    let mutable apiEntry = 0L
    let mutable apiFrame = 0L
    let mutable resumed = false
    let mutable apiRunning = false
    let mutable awakened = false
    let mutable listening = false
    let mutable subsystem = false
    let mutable stackTop = 0x3a00000
    let mutable workerTeb = csrVa 0x19c5000
    let mutable timeRead = false
    let mutable basicRead = false
    let mutable baseDir = 0L
    let mutable sessionSet = false
    let mutable luidRead = false
    let mutable links = 0
    let startPc = if peer then kRd64 (ntArg instance.Root sp 256<bytes>) 248<bytes> else 0L
    while running && not (deadlinePassed limit) do
        let reason = umResumeSlice gate instance.Root state gs
        if reason = 2 then yield_ ()
        elif reason = 3 && kRd64 state umNativeFaultOff = 13L && ntDebugPrint host then ()
        elif reason <> 1 then
            putS "[NT-CSR] fault role="; putd role; putS " vector="; putd (int (kRd64 state umNativeFaultOff))
            putS " rip="; putxL (kRd64 state 128<bytes>); nl ()
            running <- false
        else
            let nr = kRd64 state 0<bytes>
            if subsystem && listening && nr = 33L then
                running <- false
                if csrCaller instance.Root state 0x1800000 0x1811000 && csrSmConnect instance.Root state then
                    result <- 0L
            elif awakened && not subsystem && not listening && nr = 27L then
                kZero system.Exchange 32<bytes>
                kWr64 system.Exchange 8<bytes> readyEvent
                running <- kRd64 state 80<bytes> = readyEvent && csrCaller instance.Root state 0x1800000 0x1811000 &&
                           csrRequest gate system kernelState nr limit = 0L && kRd64 kernelState 0<bytes> = 0x10074L
                if running then
                    state <- worker
                    host <- { initialHost with State = worker }
                    gs <- csrVa 0x19c5000
                    kWr64 state 0<bytes> 0L
            elif (awakened || (subsystem && apiRunning)) && state = worker && nr = 203L then
                kZero system.Exchange 32<bytes>
                kWr32 system.Exchange 0<bytes> 16
                kWr64 system.Exchange 8<bytes> port
                kWr64 system.Exchange 32<bytes> (kRd64 state 24<bytes>)
                kWr64 system.Exchange 40<bytes> (kRd64 state 72<bytes>)
                listening <- kRd64 state 80<bytes> = port && kRd64 state 64<bytes> = 0L &&
                             csrCaller instance.Root state 0x1800000 0x1811000 &&
                             csrRequest gate system kernelState nr limit = 0L &&
                             kRd64 kernelState 0<bytes> = 0x10072L
                running <- listening
                if running then
                    putS "[NT-CSR] API thread waiting in native LPC\n"
                    state <- initial
                    host <- initialHost
                    gs <- csrVa 0x19c1000
                    kWr64 state 0<bytes> 0L
            elif listening && not subsystem && nr = 48L then
                running <- csrCaller instance.Root state 0x1800000 0x1811000 &&
                           csrRelay gate system kernelState instance.Root state nr limit = 0L &&
                           kRd64 system.Exchange 16<bytes> <> port
                if running then
                    // Keep the blocked API receiver's register file alive while
                    // CSRSRV starts its independent Session Manager receiver.
                    apiWaiter <- worker
                    worker <- kptrNull
                    subsystem <- true
                    port <- kRd64 system.Exchange 16<bytes>
                    workerTeb <- csrVa 0x19c7000
                    stackTop <- 0x3c00000
                    readyEvent <- 0L
                    stackReserved <- false
                    stackCommitted <- false
                    guarded <- false
                    apiThread <- 0L
                    apiFrame <- 0L
                    resumed <- false
                    awakened <- false
                    listening <- false
            elif apiFrame <> 0L && state = worker && nr = 268L then
                kZero system.Exchange 32<bytes>
                let status = csrRequest gate system kernelState nr limit
                running <- status = 0L && kRd64 kernelState 0<bytes> = 0x10074L
                kWr64 state 0<bytes> status
            elif not subsystem && apiThread <> 0L && not resumed && nr = 214L then
                kZero system.Exchange 32<bytes>
                kWr64 system.Exchange 8<bytes> apiThread
                resumed <- kRd64 state 80<bytes> = apiThread && kRd64 state 24<bytes> = 0L &&
                           csrRequest gate system kernelState nr limit = 0L
                running <- resumed
                if running then kWr64 state 0<bytes> 0L
            elif apiFrame = 0L && ((subsystem && apiThread <> 0L && nr = 214L) || (resumed && nr = 281L)) then
                running <- false
                let handle = if subsystem then apiThread else readyEvent
                if kRd64 state 80<bytes> = handle && kRd64 state 24<bytes> = 0L &&
                   (subsystem || kRd64 state 64<bytes> = 0L) then
                    kZero system.Exchange 32<bytes>
                    kWr64 system.Exchange 8<bytes> handle
                    let pc = csrRequest gate system kernelState nr limit
                    let frame = kRd64 kernelState 32<bytes>
                    if pc = entry && kRd64 kernelState 0<bytes> = 0x10073L &&
                       frame >= int64 (csrVa (stackTop - 0x10000)) && frame <= int64 (csrVa stackTop) - 1280L &&
                       frame &&& 15L = 0L then
                        apiFrame <- frame
                        gs <- workerTeb
                        // The parent is still blocked in the executive. Preserve
                        // both its register file and its own GS/TEB binding.
                        worker <- umNewTable ()
                        state <- worker
                        host <- { initialHost with State = worker }
                        umInitState state (paddrOfKva instance.Root) start frame 0L
                        running <- true
            elif apiFrame <> 0L && nr = 34L then
                apiRunning <- not apiRunning && kRd64 state 80<bytes> = apiFrame &&
                              kRd64 state 24<bytes> &&& 255L = 1L &&
                              csrContinue instance.Root state apiFrame apiEntry (int64 (csrVa stackTop)) readyEvent
                running <- apiRunning
            elif apiRunning && not subsystem && nr = 228L then
                running <- false
                if kRd64 state 80<bytes> = readyEvent && kRd64 state 24<bytes> = 0L &&
                   csrCaller instance.Root state 0x1800000 0x1811000 then
                    kZero system.Exchange 32<bytes>
                    kWr64 system.Exchange 8<bytes> readyEvent
                    let status = csrRequest gate system kernelState nr limit
                    // The native dispatcher switched inside NtSetEvent. This
                    // reply belongs to the waiting parent, not the worker.
                    if status = 0L && kRd64 kernelState 0<bytes> = 0x10072L then
                        state <- initial
                        host <- initialHost
                        gs <- csrVa 0x19c1000
                        kWr64 state 0<bytes> status
                        awakened <- true
                        apiRunning <- false
                        running <- true
            elif snapped && nr = 181L && int (kRd64 state 80<bytes>) = 50 then
                let data = ntArg instance.Root (kRd64 state 24<bytes>) 8<bytes>
                kZero system.Exchange 32<bytes>
                kWr32 system.Exchange 0<bytes> 8
                kWr32 system.Exchange 4<bytes> 50
                running <- not (kIsNull data) && int (kRd64 state 64<bytes>) = 8 &&
                           kRd64 state 72<bytes> = 0L && csrCaller instance.Root state 0x1000000 0x122f000 &&
                           csrRequest gate system kernelState nr limit = 0L
                if running then
                    kWr64 data 0<bytes> (kRd64 system.Exchange 32<bytes>)
                    kWr64 state 0<bytes> 0L
            elif snapped && nr = 36L && not nlsDirectory then
                nlsDirectory <- csrCaller instance.Root state 0x1000000 0x122f000 &&
                                int (kRd64 state 24<bytes>) = 6 &&
                                csrRelay gate system kernelState instance.Root state nr limit = 0L
                running <- nlsDirectory
            elif connected && nr = 0x125bL && not registered then
                let user = int64 (csrVa 0x13a0000)
                let stop = int64 (csrVa 0x1492000)
                let capture source offset count =
                    let mutable valid = source >= user && source <= stop - int64 count * 8L && source &&& 7L = 0L
                    for i = 0 to count-1 do
                        if valid then
                            let field = csrField instance.Root (source + int64 i * 8L) 8<bytes>
                            let fn = if kIsNull field then 0L else kRd64 field 0<bytes>
                            valid <- fn >= user && fn < stop && csrExecutable instance.Root fn
                            if valid then kWr64 system.Exchange (32<bytes> + (offset+i) * 8<bytes>) fn
                    valid
                kZero system.Exchange 32<bytes>
                kWr32 system.Exchange 0<bytes> (57 * 8)
                kWr64 system.Exchange 8<bytes> user
                registered <- kRd64 state 72<bytes> = user && csrCaller instance.Root state 0x13a0000 0x1492000 &&
                              capture (kRd64 state 80<bytes>) 0 23 && capture (kRd64 state 24<bytes>) 23 23 &&
                              capture (kRd64 state 64<bytes>) 46 11 &&
                              csrRequest gate system kernelState nr limit = 0L
                running <- registered
                if registered then
                    kWr64 state 0<bytes> 0L
                    putS "[NT-CSR] USER32 client PFNs registered\n"
            elif registered && nr = 0x11e0L then
                kZero system.Exchange 32<bytes>
                let status = csrRequest gate system kernelState nr limit
                kWr64 state 0<bytes> status
                running <- status = 1L
            elif initialized && nr = 48L && port = 0L then
                running <- csrCaller instance.Root state 0x1800000 0x1811000 &&
                           csrRelay gate system kernelState instance.Root state nr limit = 0L
                if running then port <- kRd64 system.Exchange 16<bytes>
            elif registered && nr = 37L && (media = 0L || port <> 0L) then
                let initial = ntArg instance.Root (kRd64 state 56<bytes> + 40L) 8<bytes>
                let address = kRd64 state 80<bytes>
                let output = ntArg instance.Root address 8<bytes>
                kZero system.Exchange 32<bytes>
                kWr32 system.Exchange 4<bytes> 0x1f0003
                running <- not (kIsNull initial || kIsNull output) && address &&& 7L = 0L &&
                           (if port <> 0L then csrCaller instance.Root state 0x1800000 0x1811000
                            else csrCaller instance.Root state 0x14a0000 0x14f2000 &&
                                 address >= int64 (csrVa 0x14a0000) && address <= int64 (csrVa 0x14f2000) - 8L) &&
                           kRd8 initial 0<bytes> = 0 && int (kRd64 state 24<bytes>) = 0x1f0003 &&
                           kRd64 state 64<bytes> = 0L && int (kRd64 state 72<bytes>) = 1 &&
                           csrRequest gate system kernelState nr limit = 0L
                if running then
                    let handle = kRd64 system.Exchange 16<bytes>
                    running <- handle <> 0L && handle <> power
                    if running then
                        kWr64 output 0<bytes> handle
                        kWr64 state 0<bytes> 0L
                        if power = 0L then power <- handle
                        elif media = 0L then media <- handle
                        else
                            running <- handle <> port && handle <> media
                            if running then readyEvent <- handle
            elif (readyEvent <> 0L || subsystem) && nr = 18L && not stackCommitted then
                let address = ntArg instance.Root (kRd64 state 24<bytes>) 8<bytes>
                let length = ntArg instance.Root (kRd64 state 72<bytes>) 8<bytes>
                let args = ntArg instance.Root (kRd64 state 56<bytes> + 40L) 16<bytes>
                running <- kRd64 state 80<bytes> = -1L && kRd64 state 64<bytes> = 0L &&
                           not (kIsNull address || kIsNull length || kIsNull args) && kRd32 args 8<bytes> = 4
                if running && not stackReserved then
                    running <- kRd64 address 0<bytes> = 0L && kRd64 length 0<bytes> = 0x200000L &&
                               kRd32 args 0<bytes> = 0x2000
                    if running then
                        // This window is outside the general private arena, between
                        // the immutable image grants and the section aperture.
                        kWr64 address 0<bytes> (int64 (csrVa (stackTop - 0x200000)))
                        stackReserved <- true
                elif running then
                    running <- kRd64 address 0<bytes> = int64 (csrVa (stackTop - 0x11000)) &&
                               kRd64 length 0<bytes> = 0x11000L && kRd32 args 0<bytes> = 0x1000
                    for i = 0 to 16 do
                        if running then
                            let va = csrVa (stackTop - 0x11000 + 4096*i)
                            let frame = umTryNewPage ()
                            if kIsNull frame then running <- false
                            elif not (umTryMapUserPage instance.Root va (paddrOfKva frame) (umNx ||| 7L)) then
                                pageFreeK frame
                                running <- false
                            elif i <> 0 then
                                running <- umTryMapUserPage system.Root va (paddrOfKva frame) (umNx ||| umLoan ||| 7L)
                    stackCommitted <- running
                if running then kWr64 state 0<bytes> 0L
            elif stackCommitted && not guarded && nr = 143L then
                let address = ntArg instance.Root (kRd64 state 24<bytes>) 8<bytes>
                let length = ntArg instance.Root (kRd64 state 64<bytes>) 8<bytes>
                let arg = ntArg instance.Root (kRd64 state 56<bytes> + 40L) 8<bytes>
                let old = if kIsNull arg then kptrNull else ntArg instance.Root (kRd64 arg 0<bytes>) 4<bytes>
                running <- kRd64 state 80<bytes> = -1L && int (kRd64 state 72<bytes>) = 0x104 &&
                           not (kIsNull address || kIsNull length || kIsNull old) &&
                           kRd64 address 0<bytes> = int64 (csrVa (stackTop - 0x11000)) && kRd64 length 0<bytes> = 4096L
                if running then
                    ntChangePage instance.Root (csrVa (stackTop - 0x11000)) 0
                    kWr32 old 0<bytes> 4
                    kWr64 state 0<bytes> 0L
                    guarded <- true
            elif guarded && nr = 55L then
                running <- false
                let attrs = ntArg instance.Root (kRd64 state 64<bytes>) 48<bytes>
                let args = ntArg instance.Root (kRd64 state 56<bytes> + 40L) 32<bytes>
                if not (kIsNull args || kIsNull attrs) && kRd64 state 72<bytes> = -1L &&
                   kRd32 attrs 0<bytes> = 48 && kRd64 attrs 8<bytes> = 0L && kRd64 attrs 16<bytes> = 0L &&
                   kRd32 attrs 24<bytes> = 0 && kRd64 attrs 32<bytes> = 0L && kRd64 attrs 40<bytes> = 0L &&
                   kRd8 args 24<bytes> = 1 then
                    let context = kRd64 args 8<bytes>
                    let rip = ntArg instance.Root (context + 248L) 8<bytes>
                    if not (kIsNull rip) && csrExecutable instance.Root (kRd64 rip 0<bytes>) then
                        kZero system.Exchange 32<bytes>
                        kWr32 system.Exchange 0<bytes> 32
                        kWr32 system.Exchange 4<bytes> (int (kRd64 state 24<bytes>))
                        kWr64 system.Exchange 32<bytes> (kRd64 state 80<bytes>)
                        kCopy (kAdd system.Exchange 40<bytes>) args 24<bytes>
                        apiEntry <- kRd64 rip 0<bytes>
                        let status = csrRequest gate system kernelState nr limit
                        putS "[NT-CSR] suspended NtCreateThread="; putxL status; nl ()
                        let handle = ntArg instance.Root (kRd64 state 80<bytes>) 8<bytes>
                        if status = 0L && not (kIsNull handle) then
                            apiThread <- kRd64 handle 0<bytes>
                            kWr64 state 0<bytes> status
                            running <- apiThread <> 0L
            elif media <> 0L && not initialized && nr = 0x125aL then
                running <- false
                if int (kRd64 state 80<bytes>) = 0x50000 && kRd64 state 24<bytes> = power &&
                   kRd64 state 64<bytes> = media && csrCaller instance.Root state 0x14a0000 0x14f2000 then
                    putS "[NT-CSR] WinSrv power and media events to NtUserInitialize\n"
                    kZero system.Exchange 32<bytes>
                    kWr32 system.Exchange 0<bytes> 8
                    kWr32 system.Exchange 4<bytes> 0x50000
                    kWr64 system.Exchange 8<bytes> power
                    kWr64 system.Exchange 32<bytes> media
                    let status = csrRequest gate system kernelState nr limit
                    putS "[NT-CSR] NtUserInitialize="; putxL status; nl ()
                    initialized <- status = 0L
                    running <- initialized
                    kWr64 state 0<bytes> status
            elif nlsDirectory && not connected && nr = 0x10faL then
                // USER32 publishes the callback vector before its first GUI trap.
                let data = kRd64 state 24<bytes>
                let header = ntArg instance.Root data 12<bytes>
                let peb = csrField instance.Root (int64 (csrVa 0x19c0000)) 96<bytes>
                let table = if kIsNull peb then 0L else kRd64 peb 88<bytes>
                let callback = csrField instance.Root table 8<bytes>
                if kRd64 state 80<bytes> = -1L && int (kRd64 state 64<bytes>) = 0x240 &&
                   data >= int64 (csrVa 0x1951000) && data <= int64 (csrVa 0x19b1000) - 0x240L &&
                   not (kIsNull header || kIsNull callback) && kRd32 header 0<bytes> = 0x50000 &&
                   kRd32 header 4<bytes> = 0 && kRd32 header 8<bytes> = 0 &&
                   table >= int64 (csrVa 0x13a0000) && table < int64 (csrVa 0x1492000) &&
                   csrExecutable instance.Root (kRd64 callback 0<bytes>) &&
                   csrCaller instance.Root state 0x13a0000 0x1492000 && data &&& 7L = 0L then
                    kZero system.Exchange 32<bytes>
                    kWr32 system.Exchange 0<bytes> 0x240
                    kWr64 system.Exchange 8<bytes> data
                    let status = csrRequest gate system kernelState nr limit
                    putS "[NT-CSR] NtUserProcessConnect="; putxL status; nl ()
                    let alias ptr =
                        let va = ptr * 1L<userva>
                        let client = componentLeaf instance.Root va
                        let server = componentLeaf system.Root va
                        client &&& (umNx ||| umLoan ||| 7L) = (umNx ||| umLoan ||| 5L) &&
                        (client ^^^ server) &&& umPageAddressMask = 0L
                    let valid off =
                        let field = ntArg instance.Root (data + off) 8<bytes>
                        let ptr = if kIsNull field then 0L else kRd64 field 0<bytes>
                        ptr >= int64 (csrVa 0x5100000) && ptr < int64 (csrVa 0x5200000) && alias ptr
                    if status = 0L && valid 16L && valid 24L && alias (int64 (csrVa 0x5400000)) &&
                       componentLeaf instance.Root (csrVa 0x5000000) = 0L &&
                       componentLeaf instance.Root (csrVa 0x5200000) = 0L then
                        connected <- true
                        kWr64 state 0<bytes> status
                running <- connected
            elif role = 0 && nr = 0x10062L then
                result <- kRd64 state 40<bytes>
                running <- false
            elif role = 1 && nr = 0x10071L then
                result <- kRd64 state 40<bytes>
                running <- false
            elif baseMapped && nr = 181L && csrCaller instance.Root state 0x1820000 0x182f000 then
                let cls = int (kRd64 state 80<bytes>)
                let data = kRd64 state 24<bytes>
                let length = int (kRd64 state 64<bytes>)
                // The time field straddles two independent heap frames. Validate
                // both owner mappings before committing any of the reply.
                let output va =
                    let leaf = componentLeaf instance.Root (va * 1L<userva>)
                    let loan = componentLeaf system.Root (va * 1L<userva>)
                    if leaf &&& (umNx ||| 7L) <> (umNx ||| 7L) ||
                       loan &&& (umNx ||| 7L) <> (umNx ||| 5L) ||
                       (leaf ^^^ loan) &&& umPageAddressMask <> 0L then kptrNull
                    else csrField instance.Root va 1<bytes>
                running <- false
                if ((cls = 3 && not timeRead && length = 48) || (cls = 0 && timeRead && not basicRead && length = 64)) &&
                   componentLeaf instance.Root (csrVa 0x182c000) &&& (umNx ||| 7L) = (umNx ||| 5L) &&
                   data >= int64 csrHeapBase && data <= int64 csrHeapBase + 0xc00000L - int64 length &&
                   data &&& 3L = 0L && kRd64 state 72<bytes> = 0L then
                    let first = min length (4096 - int (data &&& 4095L))
                    let a = output data
                    let b = if first = length then a else output (data + int64 first)
                    if not (kIsNull a || kIsNull b) then
                        let exchange = system.Exchange
                        let payload = kAdd exchange 32<bytes>
                        kZero exchange 32<bytes>
                        if cls = 3 then
                            kWr32 exchange 0<bytes> length
                            kWr32 exchange 4<bytes> cls
                            timeRead <- csrRequest gate system kernelState nr limit = 0L
                            running <- timeRead
                        else
                            ntBasicInfo view payload
                            basicRead <- true
                            running <- true
                        if running then
                            kCopy a payload (first * 1<bytes>)
                            if first < length then kCopy b (kAdd payload (first * 1<bytes>)) ((length-first) * 1<bytes>)
                            kWr64 state 0<bytes> 0L
                            putS "[NT-CSR] BaseSrv system information="; putd cls; nl ()
            elif basicRead && nr = 36L && baseDir = 0L && csrCaller instance.Root state 0x1820000 0x182f000 then
                let status = csrRelay gate system kernelState instance.Root state nr limit
                baseDir <- kRd64 system.Exchange 16<bytes>
                running <- (status = 0L || status = 0x40000000L) && baseDir <> 0L
            elif baseDir <> 0L && not sessionSet && nr = 236L then
                if csrCaller instance.Root state 0x1820000 0x182f000 && kRd64 state 80<bytes> = baseDir &&
                   kRd64 state 64<bytes> = 0L && int (kRd64 state 72<bytes>) = 0 then
                    kZero system.Exchange 32<bytes>
                    kWr32 system.Exchange 4<bytes> (int (kRd64 state 24<bytes>))
                    kWr64 system.Exchange 8<bytes> baseDir
                    sessionSet <- csrRequest gate system kernelState nr limit = 0L
                    if sessionSet then kWr64 state 0<bytes> 0L
                running <- sessionSet
            elif sessionSet && nr = 161L && int (kRd64 state 24<bytes>) = 28 then
                let output = ntArg instance.Root (kRd64 state 64<bytes>) 4<bytes>
                let arg = ntArg instance.Root (kRd64 state 56<bytes> + 40L) 8<bytes>
                if not luidRead && csrCaller instance.Root state 0x1820000 0x182f000 &&
                   kRd64 state 80<bytes> = -1L && int (kRd64 state 72<bytes>) = 4 &&
                   not (kIsNull output || kIsNull arg) && kRd64 arg 0<bytes> = 0L then
                    kZero system.Exchange 32<bytes>
                    kWr32 system.Exchange 4<bytes> 28
                    kWr64 system.Exchange 8<bytes> -1L
                    luidRead <- csrRequest gate system kernelState nr limit = 0L
                    if luidRead then
                        kWr32 output 0<bytes> (kRd32 system.Exchange 32<bytes>)
                        kWr64 state 0<bytes> 0L
                else luidRead <- false
                running <- luidRead
            elif luidRead && (nr = 54L || nr = 36L) then
                running <- links < 4 && (nr = 54L) = (links < 3) &&
                           csrCaller instance.Root state 0x1820000 0x182f000
                if running then
                    let status = csrRelay gate system kernelState instance.Root state nr limit
                    running <- status = 0L && kRd64 system.Exchange 8<bytes> = baseDir
                    if running then links <- links + 1
            elif winMapped && nr = 143L && kRd64 state 80<bytes> = -1L then
                let code = ntUpstream host view nr true
                kWr64 state 0<bytes> code
                let addr = ntArg instance.Root (kRd64 state 24<bytes>) 8<bytes>
                if code <> 0L then
                    putS "[NT-CSR] protect failed="; putxL code
                    if not (kIsNull addr) then putS " address="; putxL (kRd64 addr 0<bytes>)
                    nl ()
                    running <- false
                elif int (kRd64 state 72<bytes>) = 2 && kRd64 addr 0<bytes> = int64 (csrVa 0x14d9000) then
                    let iat = csrField instance.Root (int64 (csrVa 0x14d9808)) 0x778<bytes>
                    let original = csrField system.Root (int64 (csrVa 0x14d9808)) 0x778<bytes>
                    let mutable resolved = 0
                    if not (kIsNull iat || kIsNull original) then
                        for i = 0 to 238 do
                            let off = i * 8<bytes>
                            let target = kRd64 iat off
                            if kRd64 original off <> 0L && target >= int64 (csrVa 0xf30000) &&
                               target < int64 (csrVa 0x2000000) &&
                               componentLeaf instance.Root (target * 1L<userva>) &&& 5L = 5L then
                                resolved <- resolved + 1
                    putS "[NT-CSR] WinSrv imports="; putd resolved; nl ()
                    if resolved = 233 && componentLeaf instance.Root (csrVa 0x14d9000) &&& (umNx ||| 7L) = (umNx ||| 5L) then
                        snapped <- true
            elif committed && not winMapped && nr = 131L then
                running <- false
                let attrs = ntArg instance.Root (kRd64 state 64<bytes>) 48<bytes>
                if not (kIsNull attrs) && kRd32 attrs 0<bytes> = 48 && kRd64 attrs 8<bytes> <> 0L &&
                   int (kRd64 state 24<bytes>) = 14 && csrHeapReady instance.Root system.Root baseOpened then
                    let name = csrField instance.Root (kRd64 attrs 16<bytes>) 16<bytes>
                    let expected = if baseOpened then "winsrv.dll" else "basesrv.dll"
                    let bytes = strByteLen expected * 2
                    if not (kIsNull name) && kRd16 name 0<bytes> = int bytes && kRd16 name 2<bytes> >= int bytes then
                        let text = csrField instance.Root (kRd64 name 8<bytes>) bytes
                        let mutable same = not (kIsNull text)
                        for i = 0 to int bytes / 2 - 1 do
                            if same then
                                let c = kRd16 text (i * 2<bytes>)
                                let lower = if c >= 65 && c <= 90 then c + 32 else c
                                same <- lower = int expected.[i]
                        if same && links = 4 && baseMapped && not winOpened then
                            winOpened <- csrRelay gate system kernelState instance.Root state nr limit = 0L
                            running <- winOpened
                        elif same && not baseOpened then
                            baseOpened <- csrRelay gate system kernelState instance.Root state nr limit = 0L
                            running <- baseOpened
            elif peer && nr = 125L && int (kRd64 state 24<bytes>) <> 8 &&
                 not (secured && int (kRd64 state 24<bytes>) = 0x20019) then
                // Only launch options and session-manager policy are delegated.
                kWr64 state 0<bytes> (u32ToI64 (int NtStatus.accessDenied))
            elif peer && (nr = 125L || nr = 119L || nr = 133L || nr = 178L ||
                          nr = 131L || nr = 113L || (directory && nr = 27L)) then
                let site = kRd64 state 128<bytes>
                if site < int64 (csrVa 0x1f00000) || site >= int64 (csrVa 0x2000000) ||
                   not (csrExecutable instance.Root site) then running <- false
                else
                    let code = csrRelay gate system kernelState instance.Root state nr limit
                    running <- code >= 0L && code <= 0xffffffffL
                    if nr = 125L && (code = 0xc0000034L || code = 0xc000003aL) then registry <- true
                    if nr = 119L && code = 0L then directory <- true
                    if nr = 113L && code = 0L then
                        if reserved && kRd32 system.Exchange 1056<bytes> = 2 then sharedView <- true
                        elif winMapped then
                            putS "[NT-CSR] dependency="; putxL (kRd64 system.Exchange 16<bytes>); nl ()
                        elif winOpened then winMapped <- kRd64 system.Exchange 16<bytes> = int64 (csrVa 0x14a0000)
                        elif baseOpened then baseMapped <- kRd64 system.Exchange 16<bytes> = int64 (csrVa 0x1820000)
                        else mapped <- true
            elif peer && nr = 34L then
                putS "[NT-CSR] continuation="; putxL (kRd64 state 80<bytes>); putS " frame="; putxL sp; nl ()
                continued <- not continued && registry && directory && mapped &&
                             kRd64 state 24<bytes> &&& 255L = 1L && kRd64 state 80<bytes> = sp &&
                             csrSnapped instance.Root &&
                             csrContinue instance.Root state sp startPc (int64 (csrVa 0x19b1000)) (int64 (csrVa 0x19c0000))
                running <- continued
            elif continued && nr = 237L && int (kRd64 state 24<bytes>) = 5 &&
                 csrCaller instance.Root state 0x10000 0x20000 then
                main <- true
                // The native program requests a priority boost; the enclosing
                // scheduler has not delegated priority control.
                kWr64 state 0<bytes> (u32ToI64 (int NtStatus.accessDenied))
            elif main && nr = 181L && int (kRd64 state 80<bytes>) = 0 &&
                 csrCaller instance.Root state 0x1800000 0x1811000 then
                let code = ntUpstream host view nr true
                server <- code = 0L
                kWr64 state 0<bytes> code
            elif server && nr = 52L then
                reserved <- objects = 5 && not reserved && csrCaller instance.Root state 0x1800000 0x1811000 &&
                            csrRelay gate system kernelState instance.Root state nr limit = 0L
                running <- reserved
            elif sharedView && nr = 186L then
                let output = ntArg instance.Root (kRd64 state 72<bytes>) 48<bytes>
                let args = ntArg instance.Root (kRd64 state 56<bytes> + 40L) 16<bytes>
                kZero system.Exchange 32<bytes>
                kWr64 system.Exchange 8<bytes> (int64 csrHeapBase)
                let info = kAdd system.Exchange 32<bytes>
                queried <- not queried && not (kIsNull output || kIsNull args) &&
                           kRd64 state 80<bytes> = -1L && kRd64 state 24<bytes> = int64 csrHeapBase &&
                           int (kRd64 state 64<bytes>) = 0 && kRd64 args 0<bytes> = 48L &&
                           kRd64 args 8<bytes> = 0L && componentLeaf instance.Root csrHeapBase = 0L &&
                           csrRequest gate system kernelState nr limit = 0L &&
                           kRd64 info 0<bytes> = int64 csrHeapBase && kRd64 info 24<bytes> = 0xc00000L &&
                           kRd32 info 32<bytes> = 0x2000
                if queried then
                    putS "[NT-CSR] native reservation query PASS\n"
                    kCopy output info 48<bytes>
                    kWr64 state 0<bytes> 0L
                else running <- false
            elif queried && nr = 18L && csrHeapAddress host then
                committed <- csrCommit gate system kernelState owner mirror host limit
                if committed then putS "[NT-CSR] shared heap commit PASS\n"
                running <- committed
            elif server && (nr = 129L || nr = 163L || nr = 246L || nr = 36L || nr = 54L) then
                if not (csrCaller instance.Root state 0x1800000 0x1811000) then running <- false
                else
                    let code = csrRelay gate system kernelState instance.Root state nr limit
                    running <- code = 0L || (nr = 163L && code = 0xc0000023L)
                    if nr = 246L then secured <- code = 0L
                    if nr = 36L || nr = 54L then
                        let flags = kRd32 system.Exchange 1056<bytes>
                        let expected = if objects = 4 then 0xd0 elif objects = 3 then 0x40 else 0xc0
                        running <- secured && (code = 0L || code = 0x40000000L) &&
                                   (nr = 54L) = (objects = 1) && flags = expected
                        if running then objects <- objects + 1
            elif role <> 1 && nr >= 0L && nr < 0x10000L then
                kWr64 state 0<bytes> (ntUpstream host view nr peer)
            else
                putS "[NT-CSR] unexpected role="; putd role; putS " service="; putxL nr
                putS " arg="; putxL (kRd64 state 40<bytes>); nl ()
                running <- false
    let aux = kRd64 state 32<bytes>
    if apiWaiter <> kptrNull then pageFreeK apiWaiter
    if worker <> kptrNull then pageFreeK worker
    if role <> 1 then pageFreeK initial
    struct (result, aux)

let private csrStart gate producer kernel peer (grants: int<bytes>[]) dispatcher thunk entry =
    let exec (image: LoadedImage) = int64 umUserWindowBase + int64 image.Layout.Entry
    let mutable ok = false
    let p = ntPrepare producer 3
    let k = ntPrepare kernel 3
    let c = instantiate peer
    match p, k, c with
    | Some source, Some system, Some client ->
        if ntSharedData source.Root && ntSharedData system.Root && ntSharedData client.Root &&
           csrMirrors peer system.Root && csrWire source.Root system.Root client.Root &&
           exec peer = entry && csrExecutable client.Root dispatcher &&
           csrExecutable client.Root thunk && csrExecutable client.Root entry then
            let reader = UmSection.createTarget client.Root
            let expected = grants.Length = 6 && grants.[0] = 0x400000<bytes> && grants.[1] = 0x400000<bytes> &&
                           grants.[2] = 0x100000<bytes> && grants.[3] = 0x200000<bytes>
            let systemGrants = if Option.isSome reader && expected then ntMapGrants grants system.Root reader else None
            match systemGrants, reader with
            | None, owner -> Option.iter UmSection.releaseTarget owner
            | Some target, None -> UmSection.releaseTarget target
            | Some target, Some owner ->
                let kernelState = umNewTable ()
                let struct (made, _) = csrRun gate source 0 (exec producer) umStackTop system kernelState owner target
                if made = 0L then
                    let struct (rip, rsp) = csrRun gate system 1 (exec kernel) umStackTop system kernelState owner target
                    let frame = ntArg client.Root rsp 256<bytes>
                    if rip = dispatcher && rsp >= int64 (csrVa 0x1951000) &&
                       rsp <= int64 (csrVa 0x19b1000) - 1280L && rsp &&& 15L = 0L &&
                       not (kIsNull frame) && kRd64 frame 24<bytes> = thunk &&
                       kRd64 frame 8<bytes> = int64 (csrVa 0x1f00000) &&
                       kRd64 frame 128<bytes> = int64 (csrVa 0x19c0000) &&
                       kRd64 frame 248<bytes> = entry then
                        let struct (status, _) = csrRun gate client 2 rip rsp system kernelState owner target
                        ok <- status = 0L
                fpuReleaseThread kernelState
                pageFreeK kernelState
                UmSection.releaseTarget owner
                UmSection.releaseTarget target
    | _ -> ()
    // Free loan holders before the owner, even after partial wiring.
    let retire (x: Instance) = umFreeUserTable x.Root 4
    Option.iter retire p
    Option.iter retire k
    Option.iter retire c
    ok

let private csrModules gate media size scratch =
    let producer = kRd32 scratch 4<bytes>
    let kernel = kRd32 scratch 8<bytes>
    let peer = kRd32 scratch 12<bytes>
    let dispatcher = kRd64 scratch 16<bytes>
    let thunk = kRd64 scratch 24<bytes>
    let entry = kRd64 scratch 32<bytes>
    let total = size / pageBytes - 1
    let mutable valid = producer >= 2 && producer <= total - 4 && kernel >= 2 &&
                        kernel <= total - producer - 2 && peer = total - producer - kernel
    for i = 10 to 1023 do
        if kRd32 scratch (i * 4<bytes>) <> 0 then valid <- false
    let load start count grants =
        if ntReadPageHeader media (start * pageBytes) (count * pageBytes) scratch then
            ntDecodePages grants false media (start * pageBytes) (count * pageBytes) scratch
        else None
    if not valid then false
    else
        let a = load 1 producer false
        let b = load (1+producer) kernel true
        let c = load (1+producer+kernel) peer false
        let ok =
            match a, b, c with
            | Some (struct (source, None)), Some (struct (system, Some grants)), Some (struct (client, None)) ->
                csrStart gate source system client grants dispatcher thunk entry
            | _ -> false
        let release (struct (image, _)) = releaseImage image
        Option.iter release a
        Option.iter release b
        Option.iter release c
        if ok then putS "[NT-CSR] two native LPC receivers and SmConnectToSm request PASS\n"
        ok

let private ntModules gate media size scratch =
    if not (ntReadPageHeader media 0<bytes> size scratch) then false
    elif kRd32 scratch 0<bytes> = 0x31434252 then ntCallbackModules gate media size scratch
    elif kRd32 scratch 0<bytes> = 0x31534352 then csrModules gate media size scratch
    else
        let ok = ntTwinModules gate media size scratch
        if ok then putS "[NT] isolated twin PE PASS\n"
        ok

// Exercise actual private roots and backing frames without a personality or
// a guest ABI; the host gate counts this alongside its existing checks.
let private checkHostSections scratch =
    let ownerRoot = umTryCreateAddressSpace ()
    let firstRoot = umTryCreateAddressSpace ()
    let secondRoot = umTryCreateAddressSpace ()
    let owner = UmSection.createTarget ownerRoot
    let first = UmSection.createTarget firstRoot
    let second = UmSection.createTarget secondRoot
    let mutable pass = false
    match owner, first, second with
    | Some writer, Some readerA, Some readerB ->
        let rw = UmSection.apertureBase
        let userSize = 0x100000<bytes>
        let finish = rw + int64 userSize * 1L<userva>
        let next = rw + int64 pageBytes * 1L<userva>
        let mask = umNx ||| umLoan ||| 7L
        let roFlags = umNx ||| umLoan ||| 5L
        let rwFlags = umNx ||| umLoan ||| 7L
        let frame leaf = kvaOfPaddr (paddrOf (leaf &&& umPageAddressMask))
        let desktopVa = rw + 0x200000L<userva>
        let desktopSize = 0x1400000<bytes>
        let desktopEnd = desktopVa + int64 desktopSize * 1L<userva>
        let desktopLast = desktopEnd - int64 pageBytes * 1L<userva>
        let desktop =
            match UmSection.create writer desktopSize true with
            | Some section when UmSection.map section writer desktopVa 0<bytes> desktopSize UmSection.OwnerWrite &&
                                UmSection.map section readerB desktopVa (desktopSize - pageBytes) pageBytes UmSection.ReadOnly ->
                let head = componentLeaf ownerRoot desktopVa
                let last = componentLeaf ownerRoot desktopLast
                let tailAlias = componentLeaf secondRoot desktopVa
                head &&& mask = rwFlags && last &&& mask = rwFlags && tailAlias &&& mask = roFlags &&
                frame last = frame tailAlias && frame head <> frame last && componentLeaf ownerRoot desktopEnd = 0L
            | _ -> false
        match UmSection.create writer userSize true with
        | Some section ->
            let mapped =
                UmSection.map section writer rw 0<bytes> userSize UmSection.OwnerWrite &&
                UmSection.map section writer finish pageBytes pageBytes UmSection.ReadOnly &&
                UmSection.map section readerA next pageBytes pageBytes UmSection.ReadOnly &&
                UmSection.map section readerB rw pageBytes pageBytes UmSection.ReadOnly &&
                not (UmSection.map section readerA rw 0<bytes> (2 * pageBytes) UmSection.ReadOnly) &&
                not (UmSection.map section readerA rw 0<bytes> pageBytes UmSection.OwnerWrite) &&
                not (UmSection.map section readerA rw 1<bytes> pageBytes UmSection.ReadOnly) &&
                not (UmSection.map section readerA rw userSize pageBytes UmSection.ReadOnly) &&
                not (UmSection.map section readerA (rw - 1L<userva>) 0<bytes> pageBytes UmSection.ReadOnly)
            if mapped then
                let writable = componentLeaf ownerRoot next
                let alias = componentLeaf ownerRoot finish
                let readA = componentLeaf firstRoot next
                let readB = componentLeaf secondRoot rw
                let backing = frame writable
                let same = backing <> kptrNull && backing = frame alias && backing = frame readA && backing = frame readB
                let rights =
                    writable &&& mask = rwFlags && alias &&& mask = roFlags &&
                    readA &&& mask = roFlags && readB &&& mask = roFlags &&
                    componentLeaf firstRoot rw = 0L && componentLeaf secondRoot next = 0L
                if same && rights && kRd32 backing 0<bytes> = 0 then
                    kWr32 scratch 0<bytes> 0x13572468
                    let initialized = UmSection.copyIn section (pageBytes - 2<bytes>) scratch 4<bytes>
                    let shared =
                        initialized && kRd16 (frame (componentLeaf ownerRoot rw)) (pageBytes - 2<bytes>) = 0x2468 &&
                        kRd16 (frame alias) 0<bytes> = 0x1357 && kRd16 (frame readB) 0<bytes> = 0x1357
                    kWr16 backing 0<bytes> 0x7986
                    let reported = UmSection.copyOut section pageBytes scratch 2<bytes> && kRd16 scratch 0<bytes> = 0x7986
                    let unmapped = UmSection.unmap section writer finish && componentLeaf ownerRoot finish = 0L
                    UmSection.retireTarget readerA
                    let surviving = componentLeaf firstRoot next = 0L &&
                                    componentLeaf ownerRoot next = writable && componentLeaf secondRoot rw = readB
                    let revoked = UmSection.revoke section && componentLeaf ownerRoot rw = 0L &&
                                  componentLeaf ownerRoot next = 0L && componentLeaf secondRoot rw = 0L
                    match UmSection.create writer pageBytes false with
                    | Some fresh ->
                        let reused =
                            not (UmSection.revoke section) &&
                            not (UmSection.map section readerB rw 0<bytes> pageBytes UmSection.ReadOnly) &&
                            not (UmSection.map fresh writer rw 0<bytes> pageBytes UmSection.OwnerWrite) &&
                            UmSection.map fresh readerB rw 0<bytes> pageBytes UmSection.ReadOnly
                        UmSection.retireTarget writer
                        pass <- desktop && shared && reported && unmapped && surviving && revoked && reused &&
                                componentLeaf secondRoot rw = 0L && componentLeaf secondRoot desktopVa = 0L &&
                                componentLeaf ownerRoot desktopVa = 0L && componentLeaf ownerRoot desktopLast = 0L
                    | None -> ()
        | None -> ()
    | _ -> ()
    Option.iter UmSection.releaseTarget owner
    Option.iter UmSection.releaseTarget first
    Option.iter UmSection.releaseTarget second
    if ownerRoot <> kptrNull then umFreeUserTable ownerRoot 4
    if firstRoot <> kptrNull then umFreeUserTable firstRoot 4
    if secondRoot <> kptrNull then umFreeUserTable secondRoot 4
    pass

let private ntComposer (gate, media, size, client, clientSize) =
    let scratch = umNewTable ()
    let sections = checkHostSections scratch
    if sections then putS "[NT] host section aliases and rundown PASS\n"
    let loaded =
        if clientSize = 0<bytes> then
            putS "[NT] opt/fsc/nt-client missing\n"
            None
        elif not (bufFrozenTake client) then None
        else
            let res = ntLoadPages false false client clientSize scratch
            bufFrozenRelease client
            res
    let section = umNewTable ()
    let modules =
        if size = 0<bytes> then true
        elif not (bufFrozenTake media) then false
        else
            let ok = ntModules gate media size scratch
            bufFrozenRelease media
            ok
    let records = ntRecordProbe scratch
    if records then putS "[NT] record bounds and waiting peer disconnect PASS\n"
    let mutable denied = false
    let mutable fault = false
    let mutable isolated = false
    let mutable memory = false
    let mutable dispatch = false
    let mutable roots = false
    let mutable pair = false
    match loaded with
    | Some (struct (image, _)) ->
        denied <- ntRunCase gate image scratch 2
        fault <- ntRunCase gate image scratch 3
        isolated <- ntRunCase gate image scratch 5
        if denied && fault && isolated then putS "[NT] denial fault isolated-wait PASS\n"
        memory <- ntRunCase gate image scratch 6 && ntRunCase gate image scratch 7 && ntRunCase gate image scratch 8
        if memory then putS "[NT] private pages protect release PASS\n"
        dispatch <- ntRunCase gate image scratch 9
        if dispatch then putS "[NT] native handles dispatcher RTL PASS\n"
        roots <- ntIsolatedRoots gate image scratch
        if roots then putS "[NT] isolated roots grants and rundown PASS\n"
        pair <- ntHandoff gate image scratch section
        if pair then putS "[NT] shared RX private data native Go section Done PASS\n"
        releaseImage image
    | None -> ()
    pageFreeK section
    pageFreeK scratch
    if Option.isSome loaded && sections && modules && records && denied && fault && isolated && memory && dispatch && roots && pair then putS "[NT] executive PASS\n"
    else putS "[NT] executive FAIL\n"

let umNtStart gate media size client clientSize =
    let wire child =
        if bufFrozenShare media child && bufFrozenShare client child then Some (gate, media, size, client, clientSize)
        else
            if media <> noFrozenBuf then bufFrozenReclaim media child
            if client <> noFrozenBuf then bufFrozenReclaim client child
            None
    let id = spawnWithEndpointWiring "nt-owner" 0 (heapSize 2097152L<bytes>) 131072L<bytes> wire ntComposer
    bufFrozenRelease media
    bufFrozenRelease client
    if int64 id = 0L then kernelPanic "NT composer spawn failed"

// Each owner receives only its own executable bundle and compositor port.
// Keep the backing image alive until the last borrowed mapping is retired.
let private winAppOwner (gate, graphics, media, size, epoch: int64<ms>, identity) =
    let mutable ok = false
    if bufFrozenTake media then
        let scratch = umNewTable ()
        let loaded = ntLoadPages true false media size scratch
        pageFreeK scratch
        bufFrozenRelease media
        match loaded with
        | None -> gpuClosePort graphics
        | Some (struct (image, grants)) ->
            // Desktop tools may put complete Unicode mapping tables on the stack.
            match ntPrepareStack 96<pages> image identity with
            | None -> gpuClosePort graphics
            | Some instance ->
                // The first 32 bytes are reserved for window requests.
                kWr64 instance.Exchange 64<bytes> (int64 epoch)
                let ready = ntSharedData instance.Root
                // Anonymous boot grants are mapped only into this owner's instance.
                let sections =
                    match grants with
                    | Some sizes when ready -> ntMapGrants sizes instance.Root None
                    | _ -> None
                if ready && (Option.isNone grants || Option.isSome sections) then
                    let view : NtSession.View = { Frame = kptrNull; Open = false; Arena = NtPrivate.desktopArena (); Upstream = true }
                    let app = launchBound gate image instance identity false None (Some view) graphics None sections false
                    ok <- joinInstance app 0
                    Option.iter UmSection.releaseTarget sections
                else
                    umFreeUserTable instance.Root 4
                    gpuClosePort graphics
            releaseImage image
    else gpuClosePort graphics
    putS "[WIN-APP] client="; putd identity
    if ok then putS " exited PASS\n" else putS " failed\n"

let umWinAppStart gate graphics media size epoch identity =
    let wire child =
        if not (bufFrozenShare media child) then None
        else
            let port = gpuMovePort graphics child
            if gpuPortAvailable port then Some (gate, port, media, size, epoch, identity) else None
    let owner = spawnWithEndpointWiring "win-app-owner" 0 (heapSize 2097152L<bytes>) 131072L<bytes> wire winAppOwner
    bufFrozenRelease media
    if int64 owner = 0L then kernelPanic "Windows app owner spawn failed"

// The application and USER32 share immutable pages across both instances.
// No compositor ID, host address or transferable right enters either image.
let private winComposer (gate, left, right, client, clientSize, renderLeft, renderRight) =
    let scratch = umNewTable ()
    let loaded =
        if clientSize = 0<bytes> then
            putS "[WIN] opt/fsc/win-client missing\n"
            None
        elif not (bufFrozenTake client) then None
        else
            let res = ntLoadPages false false client clientSize scratch
            bufFrozenRelease client
            res
    pageFreeK scratch
    let mutable ok = false
    match loaded with
    | Some (struct (image, _)) ->
        match instantiate image, instantiate image with
        | Some a, Some b ->
            if checkPair image a b && WinSurface.checkOffscreen () then
                putS "[WIN] offscreen and private mappings PASS\n"
                let first = launchBound gate image a 0 false None None left renderLeft None false
                let second = launchBound gate image b 1 false None None right renderRight None false
                let firstOk = joinInstance first 0
                let secondOk = joinInstance second 0
                ok <- firstOk && secondOk
            else
                umFreeUserTable a.Root 4
                umFreeUserTable b.Root 4
                gpuClosePort left
                gpuClosePort right
        | Some only, None | None, Some only ->
            umFreeUserTable only.Root 4
            gpuClosePort left
            gpuClosePort right
        | _ ->
            gpuClosePort left
            gpuClosePort right
        releaseImage image
    | None ->
        gpuClosePort left
        gpuClosePort right
    if ok then putS "[WIN] executive PASS\n" else putS "[WIN] executive FAIL\n"

let umWinStart gate left right client clientSize renderLeft renderRight =
    let wire child =
        if not (bufFrozenShare client child) then None
        else
            let a = gpuMovePort left child
            let b = gpuMovePort right child
            if gpuPortAvailable a && gpuPortAvailable b then
                let move = Option.bind (Render.move child true)
                Some (gate, a, b, client, clientSize, move renderLeft, move renderRight)
            else None
    let owner = spawnWithEndpointWiring "win-owner" 0 (heapSize 2097152L<bytes>) 131072L<bytes> wire winComposer
    bufFrozenRelease client
    if int64 owner = 0L then kernelPanic "Win32 composer spawn failed"
