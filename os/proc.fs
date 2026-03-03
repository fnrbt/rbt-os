[<AutoOpen>]
module Proc

// ============================================================================
// LAPIC Timer
// ============================================================================

let lapicBase = (0xFEE <<< 20)  // 0xFEE00000 — avoid sign extension of int literal
let lapicEoi        = lapicBase + 0xB0
let lapicSpurious   = lapicBase + 0xF0
let lapicLvtTimer   = lapicBase + 0x320
let lapicInitCount  = lapicBase + 0x380
let lapicCurrCount  = lapicBase + 0x390
let lapicDivConfig  = lapicBase + 0x3E0

let lapicInit () =
    // Enable LAPIC: set bit 8 + spurious vector 0xFF
    ptrWrite32 lapicSpurious (0x100 ||| 0xFF)
    // Divide config: divide by 1 (0x0B)
    ptrWrite32 lapicDivConfig 0x0B
    // LVT Timer: vector 48, one-shot mode, unmasked
    ptrWrite32 lapicLvtTimer 48

let lapicOneShot (count: int) =
    if count > 0 then
        ptrWrite32 lapicInitCount count

// ============================================================================
// IDT — Minimal interrupt descriptor table
// ============================================================================

let mutable idtPage = 0
let mutable isrStubPage = 0

// Write a single IDT entry (16 bytes): interrupt gate, DPL=0, present, code seg 0x08
let mutable currentCS = 0x38  // default to UEFI's typical CS; updated at boot

let idtSetEntry (vector: int) (handler: int) =
    let entry = idtPage + vector * 16
    let offsetLo = handler &&& 0xFFFF
    let offsetMid = (handler >>> 16) &&& 0xFFFF
    let offsetHi = (handler >>> 32) &&& 0xFFFFFFFF
    ptrWrite16 entry offsetLo               // offset 15:0
    ptrWrite16 (entry + 2) currentCS        // code segment selector
    ptrWrite8 (entry + 4) 0                 // IST = 0
    ptrWrite8 (entry + 5) 0x8E             // type_attr: present, DPL=0, interrupt gate (0x8E)
    ptrWrite16 (entry + 6) offsetMid        // offset 31:16
    ptrWrite32 (entry + 8) offsetHi         // offset 63:32
    ptrWrite32 (entry + 12) 0              // reserved

let idtInit () =
    idtPage <- pageAllocContiguous 1   // 256 entries * 16 bytes = 4096
    isrStubPage <- pageAllocContiguous 1
    if idtPage = 0 || isrStubPage = 0 then ()
    else
        // Zero IDT
        let mutable i = 0
        while i < 4096 do
            ptrWrite64 (idtPage + i) 0
            i <- i + 8

        // Write LAPIC timer ISR stub at isrStubPage (vector 48)
        // LAPIC EOI = write 0 to 0xFEE000B0
        // Use movabs rcx, imm64 for 64-bit address
        let stub = isrStubPage
        let eoiAddr = lapicBase + 0xB0
        // Write the imm64 bytes for EOI address first
        let b0 = eoiAddr &&& 0xFF
        let b1 = (eoiAddr >>> 8) &&& 0xFF
        let b2 = (eoiAddr >>> 16) &&& 0xFF
        let b3 = (eoiAddr >>> 24) &&& 0xFF
        // Stub: push rax; push rcx; movabs rcx,eoiAddr; xor eax,eax; mov [rcx],eax; pop rcx; pop rax; iretq
        let bytes = [| 0x50; 0x51;                         // push rax; push rcx
                       0x48; 0xB9; b0; b1; b2; b3; 0; 0; 0; 0;  // movabs rcx, eoiAddr
                       0x31; 0xC0;                         // xor eax, eax
                       0x89; 0x01;                         // mov [rcx], eax
                       0x59; 0x58;                         // pop rcx; pop rax
                       0x48; 0xCF |]                       // iretq
        let mutable bi = 0
        while bi < Array.length bytes do
            ptrWrite8 (stub + bi) bytes.[bi]
            bi <- bi + 1

        // Set IDT entry for vector 48
        idtSetEntry 48 stub

        // Build IDTR: [limit:16][base:64] = 10 bytes, must be in memory
        let idtr = isrStubPage + 256  // use space in stub page (after stub code)
        ptrWrite16 idtr 4095          // limit = 256*16 - 1
        ptrWrite64 (idtr + 2) idtPage // base
        cpuLidt idtr

// ============================================================================
// TSC Calibration
// ============================================================================

// Calibration: store scaled ratio (x256) for precision
let mutable tscPerLapicX256 = 0

let mutable calibTscElapsed = 0
let mutable calibLapicElapsed = 0

let calibrateTsc () =
    // Use a large countdown to get a precise ratio
    // Start LAPIC counting from 10M ticks
    let initCount = 10000000
    ptrWrite32 lapicInitCount initCount
    let tsc0 = cpuRdtsc ()
    // Busy-wait until LAPIC counts down to ~0 (or close to it)
    let target = 1000  // stop near the end
    let mutable curr = ptrRead32 lapicCurrCount
    while curr > target do
        cpuPause ()
        curr <- ptrRead32 lapicCurrCount
    let tsc1 = cpuRdtsc ()
    let lapicFinal = ptrRead32 lapicCurrCount
    calibTscElapsed <- tsc1 - tsc0
    calibLapicElapsed <- initCount - lapicFinal
    if calibLapicElapsed > 0 then
        // Store ratio * 256 to avoid integer truncation
        tscPerLapicX256 <- (calibTscElapsed * 256) / calibLapicElapsed
    // Stop LAPIC timer
    ptrWrite32 lapicInitCount 0

let tscToLapic (tscDelta: int) =
    if tscPerLapicX256 > 0 then (tscDelta * 256) / tscPerLapicX256
    else 1000000

// ============================================================================
// SMP: Per-CPU state
// ============================================================================

let maxCpus = 1
let perCpuEntrySize = 64  // bytes per CPU entry
// Per-CPU layout:
//  +0:  currentPid (8)
//  +8:  idleSaveRSP (8)
//  +16: idleSaveRBP (8)
//  +24: idleSaveRBX (8)
//  +32: idleCtxPtr (8)
//  +40: hasLock (4) + padding (4)
//  +48: lastSched (8)
//  +56: (reserved 8)

let mutable perCpuTable = 0

let getLapicId () =
    (ptrRead32 (lapicBase + 0x20)) >>> 24

let getMyPid () = ptrRead64 (perCpuTable + getLapicId () * perCpuEntrySize)
let setMyPid (pid: int) = ptrWrite64 (perCpuTable + getLapicId () * perCpuEntrySize) pid

let perCpuInit () =
    perCpuTable <- pageAllocContiguous 1
    if perCpuTable <> 0 then
        memzero perCpuTable 4096
    // Allocate lock page (separate cache lines)
    let lockPage = pageAllocContiguous 1
    if lockPage <> 0 then
        memzero lockPage 4096
        schedLock <- lockPage
        pageAllocLock <- lockPage + 64
        msgAllocLock <- lockPage + 128

// ============================================================================
// Process table
// ============================================================================

[<Literal>]
let PROC_FREE = 0
[<Literal>]
let PROC_READY = 1
[<Literal>]
let PROC_RUNNING = 2
[<Literal>]
let PROC_SLEEPING = 3
[<Literal>]
let PROC_DEAD = 4
[<Literal>]
let PROC_YIELDING = 5

let maxProcs = 16
let procEntrySize = 64  // bytes per process descriptor

// Offsets within a process descriptor
[<Literal>]
let procSaveRSP = 0
[<Literal>]
let procSaveRBP = 8
[<Literal>]
let procSaveRBX = 16
[<Literal>]
let procCtxPtr = 24
[<Literal>]
let procState = 32
[<Literal>]
let procWakeDeadline = 40
[<Literal>]
let procStackBase = 48
[<Literal>]
let procHeapFromBase = 56

let mutable procTable = 0
let mutable currentPid = 0

let procDesc (pid: int) = procTable + pid * procEntrySize

let procTableInit () =
    let pages = ((maxProcs * procEntrySize) + 4095) / 4096
    procTable <- pageAllocContiguous pages
    if procTable <> 0 then
        // Zero all entries
        let mutable i = 0
        while i < maxProcs * procEntrySize do
            ptrWrite64 (procTable + i) 0
            i <- i + 8
        // PID 0 = kernel/scheduler, mark as running
        ptrWrite64 (procDesc 0 + procState) PROC_RUNNING
        // Store the kernel's context pointer (R14) so processes can switch back
        ptrWrite64 (procDesc 0 + procCtxPtr) (ctxSelfAddr ())

// ============================================================================
// Process spawn
// ============================================================================

// Global used to pass closure pointer to new process
let mutable newProcessClosure = 0

// Called when a spawned process's closure returns.
// Marks itself dead and switches back to the scheduler.
// BSP: acquires schedLock, transfers to scheduler.
// AP: no lock needed (DEAD not schedulable, so no race).
let processExit () =
    let myPid = getMyPid ()
    let d = procDesc myPid
    let cpuId = getLapicId ()
    if cpuId = 0 then
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_DEAD
        let schedD = procDesc 0
        let schedCtx = ptrRead64 (schedD + procCtxPtr)
        currentPid <- 0
        setMyPid 0
        // schedLock transfers to scheduler (it will inherit the held lock)
        processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx
    else
        // AP: set DEAD (not schedulable, no race), no lock needed
        ptrWrite64 (d + procState) PROC_DEAD
        let save = perCpuTable + cpuId * perCpuEntrySize + 8
        let ctx = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
        setMyPid 0
        processSwitch (d + procSaveRSP) save ctx
    ()

// Find a free process slot
let procFindFree () =
    let mutable i = 1  // skip PID 0 (scheduler)
    let mutable found = -1
    while i < maxProcs && found = -1 do
        if ptrRead64 (procDesc i + procState) = PROC_FREE then
            found <- i
        i <- i + 1
    found

let spawn (f: unit -> unit) : int =
    let pid = procFindFree ()
    if pid = -1 then -1
    else
        let d = procDesc pid

        // Allocate per-process heap: from-space (64 pages = 256KB)
        let heapPages = 64
        let fromBase = pageAllocContiguous heapPages
        let toBase = pageAllocContiguous heapPages
        if fromBase = 0 || toBase = 0 then -1
        else

        // Allocate context (1 page)
        let ctx = pageAllocContiguous 1
        if ctx = 0 then -1
        else

        memzero ctx 4096

        // Copy global tables from kernel context
        let heapSize = heapPages * 4096
        ptrWrite64 (ctx + ctxAllocPtr) fromBase
        ptrWrite64 (ctx + ctxAllocEnd) (fromBase + heapSize)
        ptrWrite64 (ctx + ctxYoungFromBase) fromBase
        ptrWrite64 (ctx + ctxYoungToBase) toBase
        ptrWrite64 (ctx + ctxYoungSize) heapSize

        // Copy function/type/stackmap tables from kernel context
        // Copy shared tables from kernel context
        let copyCtxField off = ptrWrite64 (ctx + off) (ctxRead64 off)
        copyCtxField ctxTypeDescTable
        copyCtxField ctxTypeDescCount
        copyCtxField ctxStackMapTable
        copyCtxField ctxStackMapCount
        copyCtxField ctxFuncTableBase
        copyCtxField ctxFuncTableCount
        copyCtxField ctxBuiltinTableBase
        copyCtxField ctxBuiltinTableCount
        copyCtxField ctxFuncGcInfoBase
        copyCtxField ctxFuncGcInfoCount
        copyCtxField ctxCodeBaseAddr
        copyCtxField ctxGcTrampoline

        // Allocate cleaner table for this process (1 page)
        let cleanerPage = pageAllocContiguous 1
        if cleanerPage <> 0 then
            memzero cleanerPage 4096
            ptrWrite64 (ctx + ctxCleanerTableBase) cleanerPage
            ptrWrite64 (ctx + ctxCleanerTableCount) 0
            ptrWrite64 (ctx + ctxCleanerTableCap) 256

        // Allocate stack (64 pages = 256KB — env tuple extraction inflates frames)
        let stackPages = 64
        let stackBase = pageAllocContiguous stackPages
        if stackBase = 0 then -1
        else

        let stackTop = stackBase + stackPages * 4096

        // Create wrapper closure that calls f then exits
        let wrapper () =
            f ()
            processExit ()
        let closureAddr = objAddr wrapper

        // Write trampoline at stack base:
        //   mov rdi, rbx       — closure ptr from RBX to first arg (RDI)
        //   mov r11, [rdi+8]   — load func ptr from closure[1]
        //   push rbp; mov rbp, rsp — set up frame
        //   call r11            — call the wrapper closure
        //   hlt; jmp -2         — should never reach here
        let tramp = stackBase
        let trampBytes = [| 0x48; 0x89; 0xDF;              // mov rdi, rbx
                            0x4C; 0x8B; 0x5F; 0x08;        // mov r11, [rdi+8]
                            0x55;                           // push rbp
                            0x48; 0x89; 0xE5;               // mov rbp, rsp
                            0x41; 0xFF; 0xD3;               // call r11
                            0xF4;                           // hlt
                            0xEB; 0xFD |]                   // jmp -2
        let mutable ti = 0
        while ti < Array.length trampBytes do
            ptrWrite8 (tramp + ti) trampBytes.[ti]
            ti <- ti + 1

        // Stack layout matches processSwitch push order:
        // [top] resume/trampoline addr, [+8] R15=0, [+16] R13=0
        let newSP = stackTop - 24
        ptrWrite64 newSP tramp            // resume address (trampoline)
        ptrWrite64 (newSP + 8) 0          // R15 (popped at resume label)
        ptrWrite64 (newSP + 16) 0         // R13 (popped at resume label)

        // Save area: RSP, RBP, RBX
        ptrWrite64 (d + procSaveRSP) newSP
        ptrWrite64 (d + procSaveRBP) 0           // RBP = 0 (end of chain)
        ptrWrite64 (d + procSaveRBX) closureAddr  // RBX = closure ptr
        ptrWrite64 (d + procCtxPtr) ctx
        ptrWrite64 (d + procState) PROC_READY
        ptrWrite64 (d + procWakeDeadline) 0
        ptrWrite64 (d + procStackBase) stackBase
        ptrWrite64 (d + procHeapFromBase) fromBase

        pid

// ============================================================================
// Timer priority queue (min-heap, raw memory)
// ============================================================================

let timerMaxEntries = 64
let mutable timerCount = 0
let mutable timerDeadlinesBase = 0  // array of int64 deadlines
let mutable timerPidsBase = 0       // parallel array of int64 pids

let timerInit () =
    timerDeadlinesBase <- pageAllocContiguous 1
    timerPidsBase <- pageAllocContiguous 1
    if timerDeadlinesBase <> 0 then
        let mutable i = 0
        while i < timerMaxEntries * 8 do
            ptrWrite64 (timerDeadlinesBase + i) 0
            ptrWrite64 (timerPidsBase + i) 0
            i <- i + 8

let timerParent (i: int) = (i - 1) / 2
let timerLeft (i: int) = 2 * i + 1
let timerRight (i: int) = 2 * i + 2

let timerSwap (i: int) (j: int) =
    let di = ptrRead64 (timerDeadlinesBase + i * 8)
    let dj = ptrRead64 (timerDeadlinesBase + j * 8)
    let pi = ptrRead64 (timerPidsBase + i * 8)
    let pj = ptrRead64 (timerPidsBase + j * 8)
    ptrWrite64 (timerDeadlinesBase + i * 8) dj
    ptrWrite64 (timerDeadlinesBase + j * 8) di
    ptrWrite64 (timerPidsBase + i * 8) pj
    ptrWrite64 (timerPidsBase + j * 8) pi

let rec timerSiftUp (i: int) =
    if i > 0 then
        let p = timerParent i
        let di = ptrRead64 (timerDeadlinesBase + i * 8)
        let dp = ptrRead64 (timerDeadlinesBase + p * 8)
        if di < dp then
            timerSwap i p
            timerSiftUp p

let rec timerSiftDown (i: int) =
    let l = timerLeft i
    let r = timerRight i
    let mutable smallest = i
    if l < timerCount then
        if ptrRead64 (timerDeadlinesBase + l * 8) < ptrRead64 (timerDeadlinesBase + smallest * 8) then
            smallest <- l
    if r < timerCount then
        if ptrRead64 (timerDeadlinesBase + r * 8) < ptrRead64 (timerDeadlinesBase + smallest * 8) then
            smallest <- r
    if smallest <> i then
        timerSwap i smallest
        timerSiftDown smallest

let timerInsert (deadline: int) (pid: int) =
    if timerCount < timerMaxEntries then
        let idx = timerCount
        ptrWrite64 (timerDeadlinesBase + idx * 8) deadline
        ptrWrite64 (timerPidsBase + idx * 8) pid
        timerCount <- timerCount + 1
        timerSiftUp idx

let timerPeekDeadline () =
    if timerCount > 0 then ptrRead64 timerDeadlinesBase
    else 0

let timerPop () =
    if timerCount > 0 then
        let pid = ptrRead64 timerPidsBase
        timerCount <- timerCount - 1
        if timerCount > 0 then
            ptrWrite64 timerDeadlinesBase (ptrRead64 (timerDeadlinesBase + timerCount * 8))
            ptrWrite64 timerPidsBase (ptrRead64 (timerPidsBase + timerCount * 8))
            timerSiftDown 0
        pid
    else -1

// ============================================================================
// Scheduler
// ============================================================================

// Per-CPU last-scheduled PID for round-robin fairness
// Stored at perCpuTable + cpuId * perCpuEntrySize + 40
let getLastSched () =
    ptrRead64 (perCpuTable + getLapicId () * perCpuEntrySize + 48)
let setLastSched (pid: int) =
    ptrWrite64 (perCpuTable + getLapicId () * perCpuEntrySize + 48) pid

let findNextReady () =
    // Round-robin starting from last scheduled + 1
    let last = getLastSched ()
    let mutable i = 1
    let mutable found = -1
    while i < maxProcs && found = -1 do
        let pid = ((last + i) - ((last + i) / maxProcs) * maxProcs)
        let pid2 = if pid < 0 then pid + maxProcs else pid
        if pid2 > 0 then  // skip PID 0 (scheduler)
            if ptrRead64 (procDesc pid2 + procState) = PROC_READY then
                found <- pid2
        i <- i + 1
    if found > 0 then setLastSched found
    found

let checkTimers () =
    let now = cpuRdtsc ()
    let mutable cont = 1
    while cont = 1 do
        let deadline = timerPeekDeadline ()
        if deadline > 0 && deadline <= now then
            let pid = timerPop ()
            if pid >= 0 && pid < maxProcs then
                let st = ptrRead64 (procDesc pid + procState)
                if st = PROC_SLEEPING then
                    ptrWrite64 (procDesc pid + procState) PROC_READY
                    ptrWrite64 (procDesc pid + procWakeDeadline) 0
        else
            cont <- 0

let yield_ () =
    let myPid = getMyPid ()
    let d = procDesc myPid
    let cpuId = getLapicId ()
    if cpuId = 0 then
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_READY
        let schedD = procDesc 0
        currentPid <- 0
        setMyPid 0
        let schedCtx = ptrRead64 (schedD + procCtxPtr)
        // schedLock transfers to BSP scheduler
        processSwitch (d + procSaveRSP) (schedD + procSaveRSP) schedCtx
    else
        // AP: set YIELDING (not schedulable until AP scheduler converts to READY)
        // No lock needed — YIELDING prevents other CPUs from dispatching
        ptrWrite64 (d + procState) PROC_YIELDING
        let save = perCpuTable + cpuId * perCpuEntrySize + 8
        let ctx = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
        setMyPid 0
        processSwitch (d + procSaveRSP) save ctx

// ============================================================================
// Channel wakeup (ring buffer + process wake)
// ============================================================================

// Ring buffer offset +12 stores waitPid (-1 = none)
let ringSetWaiter (rb: int) (pid: int) =
    ptrWrite32 (rb + 12) pid

let ringClearWaiter (rb: int) =
    ptrWrite32 (rb + 12) 0

let ringTryWriteWake (rb: int) (value: int) =
    let result = ringTryWrite rb value
    if result = 1 then
        let waiter = ptrRead32 (rb + 12)
        if waiter > 0 then
            putS "[WAKE] pid="
            putd waiter
            nl ()
            ptrWrite32 (rb + 12) 0
            ptrWrite64 (procDesc waiter + procState) PROC_READY
    result

// ============================================================================
// Blocking sync
// ============================================================================

// Register waiters on ring buffers in an event tree
let rec registerWaiters (evt: Event) (pid: int) =
    match evt with
    | Recv rb -> ringSetWaiter rb pid
    | Send(rb, _) -> ringSetWaiter rb pid
    | Choose(a, b) -> registerWaiters a pid; registerWaiters b pid
    | Wrap(inner, _) -> registerWaiters inner pid
    | Always _ -> ()
    | Never -> ()
    | WaitFlag addr ->
        // Store process state address at addr+4 for ISR to wake us
        ptrWrite32 (addr + 4) (procDesc pid + procState)

let rec clearWaiters (evt: Event) =
    match evt with
    | Recv rb -> ringClearWaiter rb
    | Send(rb, _) -> ringClearWaiter rb
    | Choose(a, b) -> clearWaiters a; clearWaiters b
    | Wrap(inner, _) -> clearWaiters inner
    | Always _ -> ()
    | Never -> ()
    | WaitFlag addr -> ptrWrite32 (addr + 4) 0

// Blocking sync: tries event, if not ready, sleeps until woken
// Uses double-check pattern for ISR safety (WaitFlag)
// BSP: acquires schedLock, transfers to scheduler.
// AP: acquires schedLock for state/waiter setup, releases before processSwitch.
let sync (evt: Event) (timeoutTsc: int) : int =
    let r = trySync evt
    if r <> NOT_READY then r
    else
    let myPid = getMyPid ()
    let d = procDesc myPid
    let mutable result = NOT_READY
    while result = NOT_READY do
        spinLock schedLock
        ptrWrite64 (d + procState) PROC_SLEEPING
        registerWaiters evt myPid
        // Double-check: event may have become ready between trySync and registerWaiters
        let r2 = trySync evt
        if r2 <> NOT_READY then
            clearWaiters evt
            ptrWrite64 (d + procState) PROC_RUNNING
            spinUnlock schedLock
            result <- r2
        else
            if timeoutTsc > 0 then
                ptrWrite64 (d + procWakeDeadline) (cpuRdtsc () + timeoutTsc)
            let cpuId = getLapicId ()
            if cpuId = 0 then
                // BSP: schedLock transfers to scheduler
                let schedD = procDesc 0
                currentPid <- 0
                setMyPid 0
                processSwitch (d + procSaveRSP) (schedD + procSaveRSP) (ptrRead64 (schedD + procCtxPtr))
            else
                // AP: hold schedLock through processSwitch to prevent
                // dispatch before registers are saved. Transfer lock to
                // AP idle loop via per-CPU hasLock flag at offset 40.
                ptrWrite32 (perCpuTable + cpuId * perCpuEntrySize + 40) 1
                let save = perCpuTable + cpuId * perCpuEntrySize + 8
                let ctxVal = ptrRead64 (perCpuTable + cpuId * perCpuEntrySize + 32)
                setMyPid 0
                processSwitch (d + procSaveRSP) save ctxVal
            // Woken up — lock is NOT held
            clearWaiters evt
            result <- trySync evt
    result
