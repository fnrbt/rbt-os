[<AutoOpen>]
module Usermode

open UmSection

let umNewTable () : KPtr =
    let page = umTryNewPage ()
    if page = kptrNull then kernelPanic "ring-3 page allocation failed"
    page

let umMapUserPage (root: KPtr) (va: UserVa) (page: PAddr) (flags: int64) : unit =
    if not (umTryMapUserPage root va page flags) then kernelPanic "ring-3 page mapping failed"

// Copy only supervisor mappings. PML4[1] remains private, so its user
// entries can coexist with kernel mappings in the rest of that PDPT.
// Fixed-address images can also own previously vacant PML4 slots. Never
// discard a private subtree (or expose a supervisor tree to user mode).
let umSyncSupervisorMappings (kernel: KPtr) (user: KPtr) : unit =
    for i in 2 .. 255 do
        let off = (i * 8) * 1<bytes>
        let supervisor = kRd64 kernel off &&& ~~~4L
        if kRd64 user off &&& 4L = 0L then kWr64 user off supervisor
        elif supervisor &&& 1L <> 0L then kernelPanic "ring-3 mapping conflicts with supervisor"
    let ke = kRd64 kernel 8<bytes>
    let ue = kRd64 user 8<bytes>
    if ke &&& 1L <> 0L && ue &&& 1L <> 0L then
        let kp = kvaOfPaddr (paddrOf (ke &&& umPageAddressMask))
        let up = kvaOfPaddr (paddrOf (ue &&& umPageAddressMask))
        for i in 1 .. 511 do
            let off = (i * 8) * 1<bytes>
            if kRd64 up off &&& 4L = 0L then
                kWr64 up off (kRd64 kp off &&& ~~~4L)

let internal umTryCreateAddressSpace () : KPtr =
    let root = umTryNewPage ()
    if root = kptrNull then kptrNull
    else
        let pdpt = umTryNewPage ()
        if pdpt = kptrNull then
            pageFreeK root
            kptrNull
        else
            let kernel = kvaOfPaddr (addressSpaceCurrent ())
            kWr64 root 0<bytes> (kRd64 kernel 0<bytes> &&& ~~~4L)
            kWr64 root 8<bytes> (int64 (paddrOfKva pdpt) ||| 7L)
            umSyncSupervisorMappings kernel root
            root

let umCreateAddressSpace () : KPtr =
    let root = umTryCreateAddressSpace ()
    if root = kptrNull then kernelPanic "ring-3 address space allocation failed"
    root

let private umStackVa = umUserWindowBase + 0x3FF00000L<userva>
let private faultStackEnd = umStackVa - 65536L<userva>
let private umSharedVa = umUserWindowBase + 0x10000L<userva>
let private umExchangeVa = umUserWindowBase + 0x30000L<userva>
let private engineDiskVa = umUserWindowBase + 0x35000L<userva>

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
    Graphics: GpuPort; Sections: UmSection.Target option; Pager: bool }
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

// 0: fatal, 1: owner installed a mapping, 2: run a local resolver.
// Image faults are resolved only by the external owner; the component
// cannot manufacture the high-bit fault records or grant itself execute.
let private retryPage (h: UmHost) =
    match h.Slots with
    | Some { Pager = true; Call = Some port; Sections = Some _ } ->
        let err = kRd64 h.State faultError
        let address = kRd64 h.State faultAddress * 1L<userva>
        let delta = address - UmSection.apertureBase
        if address >= umUserWindowBase + 0x1900000L<userva> &&
           address < umUserWindowBase + 0x4000000L<userva> &&
           (err = 4L || err = 6L || err = 20L) then
            let page = int64 (address - umUserWindowBase) / int64 pageBytes
            if umCall port (0x50000000L ||| (err <<< 16) ||| page) <> 0L then 0
            else
                let leaf = umLeafSlot (currentRoot h) address
                let pte = if leaf = kptrNull then 0L else kRd64 leaf 0<bytes>
                let need = 5L ||| (err &&& 2L)
                if pte &&& need = need && (err <> 20L || pte &&& (umNx ||| 2L) = 0L) then 1 else 0
        elif (err <> 4L && err <> 6L) || address < UmSection.apertureBase ||
           delta >= int64 UmSection.apertureSize * 1L<userva> then 0
        else
            let page = int64 delta / int64 pageBytes
            let request = 0x40000000L ||| ((err &&& 2L) <<< 16) ||| page
            match umCall port request with
            | 0L when mappedForFault h -> 1
            | 2L ->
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

let internal umInitState (state: KPtr) (root: PAddr) (entry: UserVa) (sp: int64) (arg: int64) =
    kWr64 state 40<bytes> arg // initial RDI, SysV first argument
    kWr64 state 56<bytes> sp
    kWr64 state 128<bytes> (int64 entry)
    kWr64 state 136<bytes> 0x202L
    kWr64 state 144<bytes> 0x23L
    kWr64 state 152<bytes> 0x1BL
    kWr16 state 176<bytes> 0x037F
    kWr32 state 200<bytes> 0x1F80
    ring3SetCr3 state root

// Simulate the SysV function-entry alignment, with a zero return slot.
let private umStackTop = int64 umStackVa + int64 pageBytes - 8L

// Call after procInit has installed the timer gate and before starting APs.
let usermodeInit requireNx storm qualify =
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
    idtSetIst 8<vector> 1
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

// A borrowed leaf or subtree belongs to the issuing address space.
let rec internal releaseUserPages (table: KPtr) (level: int) =
    let mutable freed = 0
    for i in 0 .. 511 do
        let entry = kRd64 table ((i * 8) * 1<bytes>)
        if entry &&& (umLoan ||| 5L) = 5L then
            let child = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
            if level > 1 then
                if entry &&& 0x80L <> 0L then kernelPanic "ring-3 large page ownership"
                freed <- freed + releaseUserPages child (level - 1)
            else
                pageFreeK child
                freed <- freed + 1
    pageFreeK table
    freed + 1

let umFreeUserTable table level = releaseUserPages table level |> ignore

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
        pageFreeK (kvaOfPaddr (paddrOf (entry &&& umPageAddressMask)))
    else
        kWr64 slot 0<bytes> (if protection = NtPrivate.pageReadWrite then entry ||| 2L else entry &&& ~~~2L)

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
            0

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
            0L

// Caller masks interrupts before computing the remaining slice. The BSP
// transition scratch is CPU-local; durable registers belong to each host.
let private umResumeWithTls (gate: Ring3Gate) state (teb: UserVa) (fs: UserVa) remaining =
    let hasTeb = int64 teb <> 0L
    kCopy gate.Ring3State state 688<bytes>
    let savedFs = if int64 fs <> 0L then hwReadMsr 0xC0000100 else 0L
    if int64 fs <> 0L then hwWriteMsr 0xC0000100 (int64 fs)
    let savedGs = if hasTeb then hwReadMsr 0xC0000101 else 0L
    if hasTeb then hwWriteMsr 0xC0000101 (int64 teb)
    procTimerArm remaining
    let reason = ring3Dispatch gate
    procTimerStop ()
    if hasTeb then hwWriteMsr 0xC0000101 savedGs
    if int64 fs <> 0L then hwWriteMsr 0xC0000100 savedFs
    kCopy state gate.Ring3State 688<bytes>
    if reason = 3 then
        kWr64 state umNativeFaultOff (kRd64 gate.Ring3State umNativeFaultOff)
        if kRd64 state umNativeFaultOff = 14L then
            kWr64 state faultAddress (kRd64 gate.Ring3State faultAddress)
            kWr64 state faultError (kRd64 gate.Ring3State faultError)
    reason

let private umResumeRing3 gate state hasTeb remaining =
    umResumeWithTls gate state (if hasTeb then NtSession.teb else 0L<userva>) 0L<userva> remaining

// Outside the guest exit range and the fault/invalid-exit statuses.
let private pagerStopped = 513

// Only the boot qualification host has an observer. Never use a slot in
// the CPU save area for this: it also holds page-fault metadata.
let mutable private latencyObserver = 0
let private signalLatencyObserver () =
    let pid = latencyObserver
    if pid > 0 then rtSignalWaiter pid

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
            let frames = Array.create WinSurface.grantPages kptrNull
            // Grow only while this thread is stopped. Retain the high-water
            // mark for subsequent resizes; the address space owns the frames.
            let mutable mapped = 0
            let ensure count =
                let mutable ready = count <= frames.Length
                while ready && mapped < count do
                    let frame = umTryNewPage ()
                    let va = WinSurface.grantBase + int64 (mapped * int pageBytes) * 1L<userva>
                    if frame = kptrNull then ready <- false
                    elif not (umTryMapUserPage h.Root va (paddrOfKva frame) (umNx ||| 7L)) then
                        pageFreeK frame
                        ready <- false
                    else
                        frames.[mapped] <- frame
                        mapped <- mapped + 1
                ready
            Some (WinSurface.create slots.Graphics (int (selfPid ())) frames ensure)
        | _ -> None
    let mutable status = 0
    let mutable finished = false
    while not finished do
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) (currentRoot h)
        let deadline = cycles () + int64 tscPerUs * 500L * 1L<tsc>
        let mutable doneTurn = false
        while not doneTurn do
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
                let reason = umResumeWithTls h.Gate h.State gs fs remaining
                irqRestore wasEnabled
                if reason = 1 && resolving && kRd64 h.State 0<bytes> = 0x6eL then
                    let result = kRd64 h.State 40<bytes>
                    if result = 0L && mappedForFault h then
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
                    match nr with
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
                    | 0x66L ->
                        match h.Slots with
                        | Some { Pager = true } when arg >= 0x40000000L -> result <- -22L
                        | Some { Pager = true; Call = Some port } when arg >>> 24 = 0x17L ->
                            if resolving then result <- -22L
                            else
                                result <- umCall port arg
                                if result = 0L then
                                    let selected = currentRoot h
                                    umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) selected
                                    ring3SetCr3 h.State (paddrOfKva selected)
                        | Some { Call = Some port; Native = None } -> result <- umCall port arg
                        | _ -> result <- -1L
                    | 0x67L ->
                        match h.Slots with
                        | Some { Call = Some port; Native = Some view; Exchange = page } ->
                            result <- NtSession.call view port.Send port.Receive page arg (kRd64 h.State 32<bytes>) (kAdd h.State 1344<bytes>)
                        | _ -> result <- -1L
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
                    kWr64 h.State 0<bytes> result
                elif reason = 2 then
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
                     (let action = retryPage h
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
            yield_ ()

    putFlushRing3 ()
    match csr with
    | Some port -> NtCsrEndpoint.retire port
    | None -> ()
    match window with
    | Some session -> WinSurface.retire session
    | None -> ()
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
                           Graphics = graphics; Sections = table.Sections; Pager = table.Pager }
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
    { Root: KPtr; Exchange: KPtr; Stack: KPtr }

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

let private instantiate (image: LoadedImage) =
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
        if ok then Some { Root = root; Exchange = exchange; Stack = stack }
        else
            umFreeUserTable root 4
            None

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

let private launchBound gate (image: LoadedImage) (instance: Instance) argument withOutput call native graphics sections pager =
    let struct (doneCtl, report, result) = endpointCreate 2
    let struct (outCtl, tx, rx) =
        if withOutput then endpointCreate 4
        else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
    let mutable id = 0L<procidentity>
    if int64 report <> 0L && (not withOutput || int64 tx <> 0L) then
        let held = Option.map UmSection.retainTarget sections
        let slots =
            { Exchange = instance.Exchange; Outputs = (if withOutput then [| tx |] else [||]); Call = call; Native = native
              Graphics = graphics; Sections = held; Pager = pager }
        let entry = umUserWindowBase + 0x20040L<userva>
        let target = umUserWindowBase + int64 image.Layout.Entry * 1L<userva>
        id <- umTrySpawn "component" gate instance.Root entry umStackTop (int64 argument) (int64 target) report (Some slots) (umNx ||| 7L)
        if int64 id = 0L then Option.iter UmSection.releaseTarget held
    if int64 id = 0L then
        endpointRevoke doneCtl |> ignore
        endpointRevoke outCtl |> ignore
        Option.iter UmSection.retireTarget sections
        umFreeUserTable instance.Root 4
    { Host = id; Output = rx; Result = result; Argument = argument }

let private launchInstance gate image instance arg withOutput call =
    launchBound gate image instance arg withOutput call None gpuNoPort None false

let private joinInstance (instance: Running) expect =
    if int64 instance.Host = 0L then false
    else
        // Completion can precede the final scheduler switch. Never release
        // a loan on a timeout or merely because a process sent its status.
        waitRetired instance.Host deadlineNever |> ignore
        let serial = int (int64 instance.Host >>> 32)
        let mutable ok = endpointSenderForRecv instance.Result = serial
        let status = endpointTryRecv instance.Result
        ok <- ok && status = expect && endpointTryRecv instance.Result = ENDPOINT_CLOSED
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
            let running = launchBound gate image instance 0 false (Some port) None gpuNoPort sections false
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

let private componentComposer gate =
    let unixOk = exerciseImage gate (ComponentImages.unix ())
    if unixOk then putS "[COMP] ELF SysV PASS\n"
    let winOk = exerciseImage gate (ComponentImages.windows ())
    if winOk then putS "[COMP] PE Win64 PASS\n"
    if unixOk && winOk then putS "[COMP] isolation PASS\n" else putS "[COMP] isolation FAIL\n"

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
    let child = launchBound gate image instance role false (Some port) (Some view) gpuNoPort None false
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
let private ntDecodePages allowGrants engine media start (size: int<bytes>) scratch =
    let magic = kRd32 scratch 0<bytes>
    let large = engine && magic = 0x36504252
    let withGrants = allowGrants && (large || magic = 0x34504252)
    let header =
        match magic with
        | 0x32504252 -> 1
        | 0x33504252 -> 2
        | _ when withGrants -> if large then 8 else 2
        | _ -> 0
    let grantCount = if withGrants then kRd16 scratch 8<bytes> else 0
    let tagStart = if withGrants then 10<bytes> + grantCount * 2<bytes> else 8<bytes>
    let count = size / pageBytes - header
    // Each grant takes two target view slots; bound descriptors independently.
    if header = 0 || count < 1 || count > (header * pageBytes - tagStart) / 2<bytes> ||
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
            let mutable ok = true
            let mutable i = 0
            while ok && i < count do
                let at = tagStart + i * 2<bytes>
                let index = at % pageBytes
                if index = 0<bytes> then ok <- bufFrozenCopyOut media (start + at) scratch pageBytes
                let tag = kRd16 scratch index
                let file = large && tag &&& 3 = 0
                let rva = (tag >>> 2) * int pageBytes + (if file then 0xc000000 else 0)
                let mode = if file then 1 else tag &&& 3
                let raw = file || (withGrants && mode = 1 && rva >= 0x3000000 && rva < 0x4000000)
                let limit = if large then 0x4000000 else 0x2000000
                ok <- ok && rva > last && (raw || rva <= 0x20000 || (rva >= 0xe00000 && rva < limit)) &&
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
            if ok && bridge && target && (not withGrants || ntGrantPadding media start scratch (tagStart + count * 2<bytes>) (header * pageBytes)) then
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

// A subordinate process shares the issuer's executive, guard stacks, clock
// and I/O aperture. Client data and the user VAD range are private. The
// coordinator owns the immutable image template until every process exits.
type private EngineSpace =
    { Token: int; Tables: KPtr; Views: UmSection.Target
      // Per-root admission: start (64 KiB allocation units) -> end page.
      Images: int[] }

let private engineDirectory root =
    let pdpt = kvaOfPaddr (paddrOf (kRd64 root 8<bytes> &&& umPageAddressMask))
    kvaOfPaddr (paddrOf (kRd64 pdpt 0<bytes> &&& umPageAddressMask))

let private engineChild directory sharedData (image: LoadedImage) token =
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
            // Borrow the low KUSER_SHARED_DATA subtree. Preallocate the
            // session and kernel-stack PTs so later mappings reach every root.
            kWr64 tables 0<bytes> (sharedData ||| umLoan)
            let child = engineDirectory tables
            for index = 0 to 511 do
                if index < 10 || (index >= 32 && index < 52) || (index >= 96 && index < 128) || index = 511 then
                    let at = index * 8<bytes>
                    if index >= 40 && index < 52 && kRd64 directory at = 0L then
                        let pt = umTryNewPage ()
                        if pt = kptrNull then ok <- false
                        else kWr64 directory at (int64 (paddrOfKva pt) ||| 7L)
                    let entry = kRd64 directory at
                    if entry &&& 7L = 7L then kWr64 child at (entry ||| umLoan)
        match (if ok then UmSection.createTarget tables else None) with
        | Some views -> Some { Token = token; Tables = tables; Views = views; Images = Array.zeroCreate 0x400 }
        | None ->
            umFreeUserTable tables 4
            None

let private retireEngineSpace (space: EngineSpace) =
    let freed = UmSection.releaseCounted space.Views
    freed + releaseUserPages space.Tables 4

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

let private engineImage (image: LoadedImage) (space: EngineSpace) word =
    let op = word >>> 24
    let ranges = space.Images
    let va page = umUserWindowBase + int64 page * 4096L<userva>
    if op = 0x3e then
        let unit = (word >>> 14) &&& 1023
        let first = unit * 16
        let last = first + (word &&& 0x3fff) + 1
        let mutable valid = first >= 0x1900 && last <= 0x4000
        let mutable i = 0x190
        while valid && i * 16 < last do
            valid <- ranges.[i] <= first
            i <- i + 1
        if valid then
            let index = enginePage image first
            valid <- index >= 0 && image.Layout.Pages.[index].Kind = ComponentImages.Constant
            if valid then
                let header = image.Frames.[index]
                let pe = kRd32 header 60<bytes>
                valid <- kRd16 header 0<bytes> = 0x5a4d && pe >= 64 && pe <= 4012 &&
                         kRd32 header (pe * 1<bytes>) = 0x4550 &&
                         kRd32 header ((pe + 80) * 1<bytes>) = (last - first) * int pageBytes
        if valid then ranges.[unit] <- last
        valid
    elif op = 0x3f then
        let unit = word &&& 0xffffff
        if unit >= ranges.Length || ranges.[unit] = 0 then false
        else
            for page = unit * 16 to ranges.[unit] - 1 do
                let slot = umLeafSlot space.Tables (va page)
                if slot <> kptrNull then
                    let entry = kRd64 slot 0<bytes>
                    kWr64 slot 0<bytes> 0L
                    if entry &&& (umLoan ||| 5L) = 5L then
                        pageFreeK (kvaOfPaddr (paddrOf (entry &&& umPageAddressMask)))
            ranges.[unit] <- 0
            true
    else
        let page = word &&& 0xffff
        let err = (word >>> 16) &&& 255
        let mutable unit = page / 16
        if page < 0x1900 || page >= 0x4000 then false
        else
            while unit >= 0x190 && ranges.[unit] = 0 do unit <- unit - 1
            let index = if ranges.[unit] > page then enginePage image page else -1
            if index < 0 then false
            else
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

let private engineDiskSectors = 32769L
let private engineHiveSectors = 1024L

// Section numbers are local to this one connection. A reservation is a
// two-word record: slot, access and VA page, then backing offset and count.
// No half record survives an error or can be completed by another caller.

let private serveEngine root target requests replies mode (peer: UmCall option) (screen: DesktopScreen option) image (spaces: EngineSpace option[]) disk diskPage =
    let mutable active = 0
    let mutable next = 1
    let mutable current = target
    let mutable imageFaults = 0
    let mutable imageCloses = 0
    let allocate () =
        let mutable slot = 0
        while slot < spaces.Length && Option.isSome spaces.[slot] do slot <- slot + 1
        if slot = spaces.Length || next > 4095 then 0
        else
            match engineChild (engineDirectory root) (kRd64 root 0<bytes>) image next with
            | None -> 0
            | Some space ->
                spaces.[slot] <- Some space
                next <- next + 1
                space.Token
    let find token =
        let mutable i = 0
        while i < spaces.Length && (match spaces.[i] with Some s -> s.Token <> token | None -> true) do
            i <- i + 1
        i
    let select token =
        let index = find token
        let selected = if token = 0 then Some target elif index = spaces.Length then None else Option.map (fun s -> s.Views) spaces.[index]
        match selected with
        | Some views when UmSection.selectRoot target views ->
            current <- views
            active <- token
            true
        | _ -> false
    let destination index = if index >= 0x2800 then current else target
    let sections : (UmSection.Section * int) option[] = Array.create 192 None
    let epoch = nowMs ()
    let diagnostic = Array.zeroCreate<byte> 512
    let mutable used = 0
    let mutable expected = 0
    // One bounded aperture per engine, including the CSR based heap.
    let mutable remaining = UmSection.apertureSize / pageBytes - 4096
    let mutable pending = -1
    let mutable joined = false
    let mutable complete = false
    let mutable ok = true
    let mutable serving = true
    let address i = UmSection.apertureBase + int64 i * int64 pageBytes * 1L<userva>
    let request word =
        let op = word >>> 24
        let slot = (word >>> 16) &&& 255
        let idx = word &&& (if op = 0x3c then 0x3fff else 0x7fff)
        let offset = ((word >>> 12) &&& 4095) * pageBytes
        let length = ((word &&& 4095) + 1) * pageBytes
        let first = pending
        pending <- -1
        if complete then false
        elif first >= 0 then
            match sections.[(first >>> 16) &&& 255] with
            | Some (section, _) when op = 0x11 ->
                if first >>> 24 = 0x15 then UmSection.populate section offset length
                else
                    let access = if first &&& 0x8000 <> 0 then UmSection.OwnerWrite else UmSection.ReadOnly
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
                 | Some space -> engineImage image space word
                 | None -> false)
            if accepted && op = 0x50 then imageFaults <- imageFaults + 1
            if accepted && op = 0x3f then imageCloses <- imageCloses + 1
            accepted
        elif op = 0x3c && word &&& 0xff0000 = 0 && idx >= 0x1400 then
            // Only loaned constants in the client image aperture may be
            // privatized. No executable, executive, or section grants here.
            let root = UmSection.activeRoot target
            let span = if word &&& 0x4000 <> 0 then 8192L else 4096L
            let va = int64 umUserWindowBase + int64 idx * 4096L
            let writable = word &&& 0x8000 <> 0
            let change first =
                let pte = componentLeaf root (first * 1L<userva>)
                pte &&& (umNx ||| 7L) = (umNx ||| (if writable then 5L else 7L))
            va + span <= int64 umUserWindowBase + 0x4000000L && change va &&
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
                | Some space ->
                    retireEngineSpace space |> ignore
                    spaces.[index] <- None
                    true
                | None -> false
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
                true
            | 0x10, Some _ when idx >= 4096 ->
                pending <- word
                true
            | 0x12, None when word &&& 0xffff > 0 && word &&& 0xffff <= remaining ->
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
    let calls = endpointRecvEvent requests
    let events = match screen with Some display -> desktopRequests display calls | None -> calls
    while serving do
        let watch = joined && not complete && (match screen with Some display -> desktopWatching display | None -> false)
        let word = syncUntil (if watch then events else calls) (deadlineInMs 10000L<ms>)
        if word = desktopInputReady then serving <- not (interrupted screen)
        elif word = ENDPOINT_CLOSED then serving <- false
        elif word < 0 then
            ok <- false
            serving <- false
        elif pending < 0 && expected = 0 && not complete && word = 0x16000000 then
            if endpointTrySend replies (allocate ()) <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete &&
             ((word >= 0x39000000 && word <= 0x39000003) || (word >>> 8) = 0x390001) then
            let response =
                if word = 0x39000003 then
                    if fwcfgFind "opt/fsc/engine-rootless" <> 0 then 1 else 0
                else
                    match screen with
                    | Some display ->
                        if word = 0x39000001 then 1
                        elif word = 0x39000002 then int (nowMs () - epoch) &&& 0x3fffffff
                        elif word = 0x39000000 then desktopWait display deadlineNever
                        else desktopWait display (deadlineInMs (int64 (word &&& 255) * 1L<ms>))
                    | None -> if word = 0x39000001 then 0 else -1
            if interrupted screen then serving <- false
            elif response < 0 || endpointTrySend replies response <> 1 then
                ok <- false
                serving <- false
        elif pending < 0 && expected = 0 && not complete && (word >>> 24 = 0x3d || word >>> 24 = 0x37) then
            // The caller is stopped. Only the staging grant crosses the
            // provider boundary; the exchange frame belongs to this root.
            if endpointTrySend replies (desktopDiskRequest disk diskPage word) <> 1 then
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
    if imageFaults > 0 then
        putS "[PAGER] image mode="; putd mode
        putS " faults="; putd imageFaults; putS " unmaps="; putd imageCloses; nl ()
    ok && joined && (interrupted screen || (complete && pending < 0 && expected = 0))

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

let private pageInstance gate image mode peer (grants: int<bytes>[] option) screen disk =
    match instantiate image with
    | None -> false
    | Some instance ->
        let frames = if mode >= 4 then 32 else 3
        let mutable ready = true
        if mode >= 8 then
            ready <- if mode >= 10 then engineSharedData instance.Root else ntSharedData instance.Root
            for page = 1 to (if mode >= 10 then 4 else 1) do
                if ready then ready <- not (kIsNull (privatePage instance.Root (umExchangeVa + int64 page * 4096L<userva>)))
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
                    let job = launchBound gate image instance mode false (Some port) None gpuNoPort target true
                    launched <- true
                    if int64 job.Host = 0L then UmSection.releaseTarget t
                    else
                        // Sample the scheduler-owned heap/stack before the
                        // first call. Retirement is fenced by joinInstance,
                        // not inferred from a later lookup of this PID.
                        let window = if mode >= 10 then rtProcWindowPages job.Host else 0
                        let spaces = Array.create (if mode >= 10 then 8 else 0) None
                        let protocol =
                            match section with
                            | Some pages -> servePages t pages requests replies mode frames peer
                            | None -> serveEngine instance.Root t requests replies mode peer screen image spaces disk diskPage
                        let forced = interrupted screen
                        if forced || not protocol then UmSection.stopTarget t
                        endpointCloseSend replies |> ignore
                        endpointCloseRecv requests |> ignore
                        let expect = if forced then pagerStopped elif mode = 0 || mode = 4 || mode >= 8 then 0 else 270
                        let retired = joinInstance job expect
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
        ok

let private runPageWorker gate image mode peer grants port disk =
    let rootless = fwcfgFind "opt/fsc/engine-rootless" <> 0
    let screen =
        if not (gpuPortAvailable port) then None
        elif rootless && mode = 10 then RawSurface.openRootlessClient port 100 80 1024 768
        elif rootless then RawSurface.openRootlessClient port 1060 80 800 600
        elif mode = 10 then RawSurface.openClient port 1024 768
        else RawSurface.openClient port 800 600
    match screen with
    | None ->
        not (gpuPortAvailable port) && pageInstance gate image mode peer grants None disk
    | Some client ->
        let mutable next = peer
        let mutable running = true
        let mutable ok = true
        while running do
            let display = desktopScreen client
            ok <- pageInstance gate image mode next grants (Some display) disk
            let restart = ok && (display.Exit = ForceRestart || display.Exit = GracefulRestart)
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

// The workers share only the immutable image, not their disk providers.
let private runDesktop gate image mode peer grants port (diskGrant: HvDiskGrant option) =
    match diskGrant with
    | None -> runPageWorker gate image mode peer grants port (desktopEnvironment None None)
    | Some grant ->
        bufCapStrict ()
        match hvDiskOpen grant with
        | None ->
            gpuClosePort port
            false
        | Some lease ->
            let diskPort = hvDiskForChild lease
            let stage =
                if hvDiskCapacity diskPort = engineDiskSectors + engineHiveSectors then bufAllocTry (int HV_DISK_SECTOR)
                else 0
            let buffer = if stage <> 0 then bufAddrPtr stage else kptrNull
            let ran =
                if buffer = kptrNull then
                    gpuClosePort port
                    false
                else
                    let disk = desktopBlockSlice diskPort 0L engineDiskSectors
                    let hive = desktopBlockSlice diskPort engineDiskSectors engineHiveSectors
                    let env = desktopDiskBind (desktopEnvironment disk hive) stage
                    runPageWorker gate image mode peer grants port env
            let closed = hvDiskClose lease
            if stage <> 0 then bufRelease stage
            ran && closed

let private pageWorker (gate, image, mode, peer, result, grants, port, diskGrant) =
    let ok = runDesktop gate image mode (Some peer) grants port diskGrant
    endpointTrySend result (if ok then mode else 0) |> ignore

// An installation holds frozen boot media, not an already running engine.
// Decode only in the new worker's heap. No global device lookup, pairing
// barrier, or privilege to transfer the display escapes to the desktop.
let private desktopWorker (gate, media, port, mode, disk) =
    bufCapStrict ()
    let mutable ok = false
    if bufFrozenTake media then
        let scratch = umTryNewPage ()
        if scratch <> kptrNull then
            let loaded = ntLoadPages true true media (bufFrozenLength media * 1<bytes>) scratch
            pageFreeK scratch
            bufFrozenRelease media
            match loaded with
            | Some (struct (image, grants)) ->
                ok <- runDesktop gate image mode None grants port disk
                releaseImage image
            | None -> gpuClosePort port
        else
            bufFrozenRelease media
            gpuClosePort port
    else gpuClosePort port
    if ok then putS "[PAGER] desktop released mode=" else putS "[PAGER] desktop failed mode="
    putd mode; nl ()

let umLaunchDesktop gate media port mode disk =
    if (mode <> 10 && mode <> 11) || not (gpuPortAvailable port) || media = noFrozenBuf then 0L<procidentity>
    else
        let wire child =
            let display = gpuBindPort port child
            if gpuPortAvailable display && bufFrozenShare media child then Some (gate, media, display, mode, disk)
            else None
        let abort child =
            bufFrozenReclaim media child
            endpointAbort child
        spawnWithWiring "nt-desktop" 0 (heapSize 2097152L<bytes>) 131072L<bytes> wire desktopWorker abort

let private pagePair gate image profile grants displayA displayB (disks: HvBootDisks) =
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
                if gpuPortAvailable graphics && not (gpuPortAvailable display) then None
                else Some (gate, image, mode, peer, result, grants, display, disk)
        let heap = if profile = 10 then 2097152L<bytes> else 1048576L<bytes>
        let id = spawnWithEndpointWiring "page-pair" 0 (heapSize heap) 131072L<bytes> wire pageWorker
        if int64 id = 0L then putS "[PAGER] page worker launch failed\n"
        struct (ctl, recv, id)
    let join mode (struct (ctl, recv, id)) =
        if int64 id <> 0L then
            waitRetired id deadlineNever |> ignore
        let ok = int64 id <> 0L && endpointTryRecv recv = mode
        endpointRevoke ctl |> ignore
        ok
    let left = start profile a d displayA disks.First
    let right = start (profile + 1) c b displayB disks.Second
    let first = join profile left
    let second = join (profile + 1) right
    endpointRevoke ab |> ignore
    endpointRevoke ba |> ignore
    first && second

let private pagerComposer (gate, media, size, profile, left, right, diskBoot) =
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
            if profile >= 8 then ok <- pagePair gate image profile grants left right pair
            else
                ok <- true
                for i = 0 to 4 do
                    let mode = profile + i % 4
                    if not (pageInstance gate image mode None None None (desktopEnvironment None None)) then
                        putS "[PAGER] failed mode="; putd mode; nl ()
                        ok <- false
            releaseImage image
        | _ -> putS "[PAGER] no valid boot media or disk grants\n"
    if ok && profile = 10 then putS "[PAGER] concurrent executive namespaces PASS\n"
    elif ok && profile = 8 then putS "[PAGER] concurrent private images PASS\n"
    elif ok && profile = 4 then putS "[PAGER] local resolution and retry PASS\n"
    elif ok then putS "[PAGER] first-touch, remap, revoke, RO and NX PASS\n"
    else putS "[PAGER] FAIL\n"

let umPagerStart gate media size profile left right (diskBoot: ((int * int * int) * RecvEndpoint) option) =
    let wire child =
        let a = gpuMovePort left child
        let b = gpuMovePort right child
        if gpuPortAvailable left <> gpuPortAvailable a || gpuPortAvailable right <> gpuPortAvailable b then None
        elif not (bufFrozenShare media child) then None
        else
            match diskBoot with
            | Some (labels, scan) ->
                let moved = endpointMoveRecv scan child false
                if moved = 0L<recvendpoint> then None
                else Some (gate, media, size, profile, a, b, Some (labels, moved))
            | None -> Some (gate, media, size, profile, a, b, None)
    let heap = if profile = 10 then 2097152L<bytes> else 1048576L<bytes>
    let id = spawnWithEndpointWiring "page-owner" 0 (heapSize heap) 131072L<bytes> wire pagerComposer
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
                launchBound gate image instance role false None (Some view) gpuNoPort sections false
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
                    let app = launchBound gate image instance identity false None (Some view) graphics sections false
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
let private winComposer (gate, left, right, client, clientSize) =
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
                let first = launchBound gate image a 0 false None None left None false
                let second = launchBound gate image b 1 false None None right None false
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

let umWinStart gate left right client clientSize =
    let wire child =
        if not (bufFrozenShare client child) then None
        else
            let a = gpuMovePort left child
            let b = gpuMovePort right child
            if gpuPortAvailable a && gpuPortAvailable b then Some (gate, a, b, client, clientSize) else None
    let owner = spawnWithEndpointWiring "win-owner" 0 (heapSize 2097152L<bytes>) 131072L<bytes> wire winComposer
    bufFrozenRelease client
    if int64 owner = 0L then kernelPanic "Win32 composer spawn failed"
