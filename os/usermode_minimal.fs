[<AutoOpen>]
module Usermode

// Minimal pure-OS ring-3 paging, ELF loader, and isolated-process core
// (os/files.txt). NT/Win32 sessions, component-image probes, and embedded
// hello/worker ELF blobs live in os/usermode.fs (os/files_desktop.txt).

open UmSection

let umNewTable () : KPtr =
    let page = umTryNewPage ()
    if page = kptrNull then kernelPanic "ring-3 page allocation failed"
    page

let umMapUserPage (root: KPtr) (va: UserVa) (page: PAddr) (flags: int64) : unit =
    if not (umTryMapUserPage root va page flags) then kernelPanic "ring-3 page mapping failed"

/// Map the canonical global RO kernel clock page at `ClockPage.clockPageVa`
/// with strict RO+USER+NX+LOAN permissions (Present=1, Write=0, User=1, NX=1).
let umMapClockPage (root: KPtr) : bool =
    if root = kptrNull || not (ClockPage.isReady ()) then false
    else
        let va = ClockPage.clockPageVa * 1L<userva>
        let existing = umLeafSlot root va
        if existing <> kptrNull && kRd64 existing 0<bytes> &&& 1L <> 0L then
            ClockPage.isStrictReadOnlyUserNxPte (kRd64 existing 0<bytes>)
        else
            let ok = umTryMapUserPage root va (ClockPage.framePaddr ()) ClockPage.clockRoNxFlags
            if not ok then false
            else
                let slot = umLeafSlot root va
                slot <> kptrNull && ClockPage.isStrictReadOnlyUserNxPte (kRd64 slot 0<bytes>)

/// Map a per-process RO status page (`win32_msg_seq`) at `ClockPage.procStatusPageVa`
/// with strict RO+USER+NX+LOAN permissions (freed explicitly on process teardown).
let umMapProcStatusPage (root: KPtr) (statusPage: KPtr) : bool =
    if root = kptrNull || statusPage = kptrNull then false
    else
        let va = ClockPage.procStatusPageVa * 1L<userva>
        let ok = umTryMapUserPage root va (paddrOfKva statusPage) ClockPage.clockRoNxFlags
        if not ok then false
        else
            let slot = umLeafSlot root va
            slot <> kptrNull && ClockPage.isStrictReadOnlyUserNxPte (kRd64 slot 0<bytes>)

// Copy only supervisor mappings. PML4[1] remains private, so its user
// entries can coexist with kernel mappings in the rest of that PDPT.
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

let internal umAddressSpacePages () : int = 2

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
let private umSharedVa = umUserWindowBase + 0x10000L<userva>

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
                if kind = 2 || kind = 3 then valid <- false
                elif kind = 1 then
                    let pf = kRd32 ph 4<bytes>
                    let off = kRd64 ph 8<bytes>
                    let va = kRd64 ph 16<bytes>
                    let filesz = kRd64 ph 32<bytes>
                    let memsz = kRd64 ph 40<bytes>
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

type UmCall = { Send: SendEndpoint; Receive: RecvEndpoint }
type UmSlots = private {
    Exchange: KPtr; Outputs: SendEndpoint[]; Call: UmCall option
    Graphics: GpuPort; Sections: UmSection.Target option; Pager: bool }
type UmHost =
    { State: KPtr; Root: KPtr; Shared: KPtr; Gate: Ring3Gate; OwnsRoot: bool
      WorkerImage: KPtr; Report: SendEndpoint; Slots: UmSlots option; DataFlags: int64; Storm: int }

type UmClient = private { Dummy: int }

let umNativeTurnsOff = 1216<bytes>
let umNativePreemptsOff = 1224<bytes>
let private umNativeFaultOff = 1232<bytes>
let private faultAddress = 1248<bytes>
let private faultError = 1256<bytes>

let internal umPageFault state =
    if kRd64 state umNativeFaultOff <> 14L then None
    else Some (struct (kRd64 state faultAddress, kRd64 state faultError))

let internal umInitState (state: KPtr) (root: PAddr) (entry: UserVa) (sp: int64) (arg: int64) =
    fpuDropOwner state
    kWr64 state 40<bytes> arg
    kWr64 state 56<bytes> sp
    kWr64 state 128<bytes> (int64 entry)
    kWr64 state 136<bytes> 0x202L
    kWr64 state 144<bytes> 0x33L
    kWr64 state 152<bytes> 0x2BL
    kWr16 state 176<bytes> 0x037F
    kWr32 state 200<bytes> 0x1F80
    ring3SetCr3 state root

let usermodeInit requireNx storm (_qualify: bool) =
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
    { State = kptrNull; Root = kptrNull; Shared = kptrNull; Gate = gate; OwnsRoot = false
      WorkerImage = kptrNull; Report = 0L<sendendpoint>; Slots = None; DataFlags = dataFlags; Storm = storm }

let private umNativeOutput (shared: KPtr) (arg: int64) =
    if arg = 0xFFL && shared <> kptrNull then
        let mutable i = 128<bytes>
        let mutable c = kRd8 shared i
        while i < pageBytes && c <> 0 do
            putcSerial c
            i <- i + 1<bytes>
            if i < pageBytes then c <- kRd8 shared i
    else putcSerial (int (arg &&& 0xFFL))

// Release what a table owns, but not the table. Counts the pages that the
// allocator took back.
let rec internal releaseUserEntries (table: KPtr) (level: int) : int =
    let mutable freed = 0
    for i in 0 .. 511 do
        let entry = kRd64 table ((i * 8) * 1<bytes>)
        if entry &&& (umLoan ||| 5L) = 5L then
            let child = kvaOfPaddr (paddrOf (entry &&& umPageAddressMask))
            if level > 1 then
                if entry &&& 0x80L <> 0L then kernelPanic "ring-3 large page ownership"
                freed <- freed + releaseUserEntries child (level - 1)
            if pageTryFreeK child then freed <- freed + 1
    freed

let internal releaseUserPages (table: KPtr) (level: int) : int =
    if level = 4 && table <> kptrNull then pcidFreeSpace (paddrOfKva table)
    let freed = releaseUserEntries table level
    if pageTryFreeK table then freed + 1 else freed

let umFreeUserTable table level = releaseUserPages table level |> ignore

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

let rec umNativeHostLoop (h: UmHost) =
    if ClockPage.isReady () then umMapClockPage h.Root |> ignore
    let mutable status = 0
    let mutable finished = false
    while not finished do
        ClockPage.refresh procTimerCounter
        umSyncSupervisorMappings (kvaOfPaddr (addressSpaceCurrent ())) h.Root
        let deadline = cycles () + int64 tscPerUs * 500L * 1L<tsc>
        let mutable doneTurn = false
        while not doneTurn do
            ring3BeforeDispatch h.State
            let wasEnabled = irqSaveDisable ()
            let remaining = deadline - cycles ()
            if remaining <= 0L<tsc> then
                irqRestore wasEnabled
                doneTurn <- true
            else
                let reason = umResumeWithTls h.Gate h.State 0L<userva> 0L<userva> remaining
                irqRestore wasEnabled
                if reason = 1 then
                    let nr = kRd64 h.State 0<bytes>
                    let arg = kRd64 h.State 40<bytes>
                    let mutable result = 0L
                    match nr with
                    | 0x55L ->
                        if h.Shared = kptrNull then result <- -1L else umNativeOutput h.Shared arg
                    | 0x60L ->
                        putFlushRing3 ()
                        doneTurn <- true
                    | 0x61L ->
                        putFlushRing3 ()
                        syncUntil Never (deadlineInUs (max 1L arg * 1L<us>)) |> ignore
                        doneTurn <- true
                    | 0x62L | 0x10062L ->
                        status <- int (arg &&& 0xFFL)
                        finished <- true
                        doneTurn <- true
                    | _ -> result <- -38L
                    kWr64 h.State 0<bytes> result
                elif reason = 2 then
                    ClockPage.refresh procTimerCounter
                    let n = kRd64 h.State umNativePreemptsOff + 1L
                    kWr64 h.State umNativePreemptsOff n
                    doneTurn <- true
                elif reason = 3 then
                    let vector = int (kRd64 h.State umNativeFaultOff)
                    putS "[RING3] killed vector="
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
            kWr64 h.State umNativeTurnsOff (kRd64 h.State umNativeTurnsOff + 1L)
            yield_ ()
    putFlushRing3 ()
    if h.OwnsRoot then
        umFreeUserTable h.Root 4
        fpuReleaseThread h.State
        pageFreeK h.State
    if int64 h.Report <> 0L then endpointTrySend h.Report status |> ignore

let private umTrySpawn name gate root entry sp arg second (report: SendEndpoint) (slots: UmSlots option) dataFlags =
    let state = umTryNewPage ()
    if state = kptrNull then 0L<procidentity>
    else
        umInitState state (paddrOfKva root) entry sp arg
        kWr64 state 32<bytes> second
        let wire child =
            let moved = if int64 report = 0L then report else endpointMoveSend report child false
            let ok = int64 report = 0L || int64 moved <> 0L
            if not ok then None
            else Some { State = state; Root = root; Shared = kptrNull; Gate = gate; OwnsRoot = true
                        WorkerImage = kptrNull; Report = moved; Slots = slots; DataFlags = dataFlags; Storm = 0 }
        let id = spawnWithEndpointWiring name 0 (heapSize 1048576L<bytes>) 131072L<bytes> wire umNativeHostLoop
        if int64 id = 0L then pageFreeK state
        id

let spawnIsolated gate (userPml4: PAddr) (entryVa: UserVa) (userStackVa: UserVa) dataFlags =
    umTrySpawn "user-divide" gate (kvaOfPaddr userPml4) entryVa (int64 userStackVa) 0L 0L 0L<sendendpoint> None dataFlags
    |> procIdentityPid

let usermodeStartIsolated (h: UmHost) =
    if h.State = kptrNull then 0
    else
        let pid = spawnWith "ring3-host" 0 (heapSize 1048576L<bytes>) 131072L<bytes> h umNativeHostLoop
        if int pid = 0 then kernelPanic "ring-3 host spawn failed"
        int pid

let umLatStart (_h: UmHost) = ()

let umStartClient (_gate: Ring3Gate) (_layout: OperatorImage.Image) (_port: UmCall) : UmClient option = None
let umJoinClient (_client: UmClient) : bool = false
