[<AutoOpen>]
module Ap

// ============================================================================
// SMP: Collect sleep deadlines (moved here so AP/BSP scheduler can use it)
// ============================================================================

// Allocation-free (scheduler path): recursion, no mutable locals
let rec collectSleepFrom (pi: int) =
    if pi < maxProcs then
        let d = procDesc pi
        if ptrRead64 (d + procState) = PROC_SLEEPING then
            let deadline = ptrRead64 (d + procWakeDeadline)
            if deadline > 0 then
                ptrWrite64 (d + procWakeDeadline) 0
                timerInsert deadline pi
        collectSleepFrom (pi + 1)

let collectSleepDeadlines () = collectSleepFrom 1

// ============================================================================
// SMP: AP entry function
// ============================================================================

let mutable apSchedCount = 0  // count of AP-scheduled process switches

// Flag in the trampoline page (+0x300): 0 = APs wait, 1 = APs may schedule.
// Set by bootAPs once the trampoline page is chosen (0 = no APs started).
let mutable apReadyFlag = 0

// Per-CPU descriptor setup run on each AP (usermode.fs: own GDT + TSS)
let mutable apCpuSetupHook : unit -> unit = fun () -> ()

let apEntry () =
    lapicInit ()
    apCpuSetupHook ()
    let cpuId = getLapicId ()
    setMyPid 0
    // Store AP's context pointer in per-CPU table
    ptrWrite64 (perCpuTable + cpuId * perCpuEntrySize + 32) (ctxSelfAddr ())
    putS "[AP] CPU "
    putd cpuId
    // trampoline +0x2A8 (= ready flag - 0x58): the BSP's IA32_PAT
    if cpuReadMsr 0x277 = ptrRead64 (apReadyFlag - 0x58) then putS " online pat=bsp\n"
    else putS " online PAT MISMATCH\n"
    // Wait for BSP to finish init before scheduling
    while ptrRead64 apReadyFlag = 0 do
        cpuPause ()
    putS "[AP] sched start cpu="; putd cpuId; nl ()
    // AP scheduler loop — uses while loop (not let rec) to avoid closure allocation on AP heap
    // No `let mutable` in this loop: fsc boxes mutable locals on the heap and
    // this AP context has no collector (schedAllocCheck guards it).
    kernelHeapFreezeHere ()   // this AP's idle context must not allocate from here on
    while apReadyFlag <> 0 do
        let mark = allocPtrNow ()
        // Check if sync transferred schedLock to us via per-CPU flag at offset 40
        let hasLock = ptrRead32 (perCpuTable + cpuId * perCpuEntrySize + 40)
        if hasLock = 1 then
            ptrWrite32 (perCpuTable + cpuId * perCpuEntrySize + 40) 0
        else
            spinLock schedLock
        // Convert YIELDING→READY (state is now fully saved by processSwitch)
        schedYieldingToReady 1
        collectSleepDeadlines ()
        checkTimers ()
        schedAllocCheck mark "AP scheduler allocated (YIELDING scan / checkTimers)"
        let next = findNextReady ()
        schedAllocCheck mark "AP scheduler allocated (findNextReady)"
        if next <> -1 then
            schedBusy cpuId
            apSchedCount <- apSchedCount + 1
            if apSchedCount < 0 then
                putS "[AP] d="; putd next; nl ()
            let save = perCpuTable + cpuId * perCpuEntrySize + 8
            ptrWrite64 (procDesc next + procState) PROC_RUNNING
            setMyPid next
            let nextCtx = ptrRead64 (procDesc next + procCtxPtr)
            spinUnlock schedLock
            processSwitch save (procDesc next + procSaveRSP) nextCtx
            // Resume: immediately re-enter loop (do NOT HLT — sync may have transferred lock)
            schedAllocCheck mark "AP scheduler allocated (dispatch / processSwitch return)"
        else
            spinUnlock schedLock
            // Idle: spin a little, then HLT until a timer/IPI/MSI (proc.fs)
            schedIdle cpuId
            schedAllocCheck mark "AP scheduler allocated (idle)"

// ============================================================================
// SMP: AP trampoline and boot
// ============================================================================

// Busy-wait loop for INIT-SIPI-SIPI delays
let busyWait (count: int) =
    let mutable i = 0
    while i < count do
        i <- i + 1

// Trampoline page (SIPI vector = page >> 12). Prefers 0x8000; on real
// firmware it is picked from the UEFI memory map (below 64 KiB, since the
// real-mode code addresses its data with DS=0), never from LoaderCode/Data
// (our own image, GC heap, memory map) and never page 0x1000 (GOP info).
let mutable apTramp = 0
// Layout (offsets from apTramp):
//   +0x000 16-bit code   +0x040 32-bit code   +0x100 64-bit code
//   +0x200 GDT (8 entries: 0x08 64-bit code, 0x10 data, 0x30 32-bit code;
//          0x08/0x10 match the kernel GDT so IDT gates work on APs)
//   +0x240 GDT pointer   +0x250 PML4 below 4 GiB (for 32-bit mov cr3)
//   +0x258 AP closure    +0x260 AP ready counter   +0x268 IDTR address
//   +0x270 slot claim counter (starts at 1)   +0x278 slot limit
//   +0x288 real CR3      +0x290 EFER   +0x298 CR4   +0x2A0 CR0   +0x2A8 IA32_PAT
//   +0x300 apReadyFlag   +0x400 per-slot stack tops   +0x600 per-slot ctx
// An AP claims a slot with lock xadd (so sparse or large APIC IDs are fine);
// APs beyond the slot limit park in cli/hlt.
let apMaxSlots = 64

let apCopyBytes (dst: int) (bytes: int[]) =
    let mutable i = 0
    while i < Array.length bytes do
        ptrWrite8 (dst + i) bytes.[i]
        i <- i + 1

let apWriteCode16 (tb: int) =
    // cli; xor ax,ax; mov ds,ax; lgdt [tb+0x240]; mov eax,cr0; or al,1;
    // mov cr0,eax; jmp far 0x0030:tb+0x40
    apCopyBytes tb [| 0xFA; 0x31; 0xC0; 0x8E; 0xD8;
                      0x66; 0x0F; 0x01; 0x16; 0x00; 0x00;
                      0x0F; 0x20; 0xC0; 0x0C; 0x01; 0x0F; 0x22; 0xC0;
                      0xEA; 0x00; 0x00; 0x30; 0x00 |]
    ptrWrite16 (tb + 9) (tb + 0x240)
    ptrWrite16 (tb + 20) (tb + 0x40)

let apWriteCode32 (tb: int) =
    // segments; cr4 = BSP CR4; cr3 = low PML4; EFER = BSP EFER; cr0 = BSP CR0
    // (paging on, caches on); jmp far 0x0008:tb+0x80
    let c = tb + 0x40
    apCopyBytes c [| 0x66; 0xB8; 0x10; 0x00; 0x8E; 0xD8; 0x8E; 0xC0; 0x8E; 0xD0;
                     0xA1; 0; 0; 0; 0; 0x0F; 0x22; 0xE0;                  // cr4
                     0xA1; 0; 0; 0; 0; 0x0F; 0x22; 0xD8;                  // cr3
                     0xB9; 0x80; 0x00; 0x00; 0xC0;
                     0xA1; 0; 0; 0; 0; 0x31; 0xD2; 0x0F; 0x30;            // EFER
                     0xB9; 0x77; 0x02; 0x00; 0x00;                        // ecx = IA32_PAT
                     0xA1; 0; 0; 0; 0; 0x8B; 0x15; 0; 0; 0; 0; 0x0F; 0x30; // PAT = BSP's (before paging)
                     0xA1; 0; 0; 0; 0; 0x0F; 0x22; 0xC0;                  // cr0 (paging on)
                     0xEA; 0; 0; 0; 0; 0x08; 0x00 |]
    ptrWrite32 (c + 11) (tb + 0x298)
    ptrWrite32 (c + 19) (tb + 0x250)
    ptrWrite32 (c + 32) (tb + 0x290)
    ptrWrite32 (c + 46) (tb + 0x2A8)
    ptrWrite32 (c + 52) (tb + 0x2AC)
    ptrWrite32 (c + 59) (tb + 0x2A0)
    ptrWrite32 (c + 67) (tb + 0x100)

let apWriteCode64 (tb: int) =
    let c = tb + 0x100
    apCopyBytes c [| 0xB8; 0x10; 0x00; 0x00; 0x00; 0x8E; 0xD8; 0x8E; 0xD0;   // ds=ss=0x10
                     0x48; 0x8B; 0x04; 0x25; 0; 0; 0; 0; 0x0F; 0x22; 0xD8;  // cr3 = real CR3
                     0xB8; 0x01; 0x00; 0x00; 0x00;                          // eax = 1
                     0xF0; 0x0F; 0xC1; 0x04; 0x25; 0; 0; 0; 0;             // lock xadd [claim],eax
                     0x3B; 0x04; 0x25; 0; 0; 0; 0;                         // cmp eax,[limit]
                     0x73; 0x43;                                           // jae park
                     0xB9; 0; 0; 0; 0; 0x48; 0x8B; 0x24; 0xC1;             // rsp = stacks[slot]
                     0xB9; 0; 0; 0; 0; 0x4C; 0x8B; 0x34; 0xC1;             // r14 = ctx[slot]
                     0x4D; 0x8B; 0x26;                                     // r12 = [r14]
                     0xF0; 0x48; 0xFF; 0x04; 0x25; 0; 0; 0; 0;             // lock inc [ready]
                     0xB8; 0; 0; 0; 0; 0x48; 0x8B; 0x00; 0x0F; 0x01; 0x18; // lidt [[idtr]]
                     0xB8; 0; 0; 0; 0; 0x48; 0x8B; 0x18;                   // rbx = closure
                     0xFB;                                                 // sti
                     0x48; 0x89; 0xDF; 0x4C; 0x8B; 0x5F; 0x08;             // rdi=rbx; r11=[rdi+8]
                     0x55; 0x48; 0x89; 0xE5; 0x41; 0xFF; 0xD3;             // push rbp; mov rbp,rsp; call r11
                     0xF4; 0xEB; 0xFD;                                     // hlt loop
                     0xFA; 0xF4; 0xEB; 0xFD |]                             // park: cli; hlt loop
    ptrWrite32 (c + 13) (tb + 0x288)
    ptrWrite32 (c + 30) (tb + 0x270)
    ptrWrite32 (c + 37) (tb + 0x278)
    ptrWrite32 (c + 44) (tb + 0x400)
    ptrWrite32 (c + 53) (tb + 0x600)
    ptrWrite32 (c + 69) (tb + 0x260)
    ptrWrite32 (c + 74) (tb + 0x268)
    ptrWrite32 (c + 85) (tb + 0x258)

let apGdtEntry (g: int) (access: int) (flags: int) =
    ptrWrite16 g 0xFFFF
    ptrWrite16 (g + 2) 0
    ptrWrite8 (g + 4) 0
    ptrWrite8 (g + 5) access
    ptrWrite8 (g + 6) flags
    ptrWrite8 (g + 7) 0

let apWriteGdt (tb: int) =
    let g = tb + 0x200
    apGdtEntry (g + 0x08) 0x9A 0xAF   // 64-bit code (L=1)
    apGdtEntry (g + 0x10) 0x92 0xCF   // data
    apGdtEntry (g + 0x30) 0x9A 0xCF   // 32-bit code (protected-mode stage)
    ptrWrite16 (tb + 0x240) 63
    ptrWrite32 (tb + 0x242) g

let writeApTrampoline (tb: int) =
    memzero tb 4096
    apWriteCode16 tb
    apWriteCode32 tb
    apWriteCode64 tb
    apWriteGdt tb

// UEFI memory type covering [addr, addr+4K), or -1
let apUefiTypeAt (addr: int) =
    let mapBase = ctxRead64 ctxMemoryMapBase
    let mapCount = ctxRead64 ctxMemoryMapCount
    let descSize = ctxRead64 ctxMemoryMapDescSize
    let mutable typ = -1
    let mutable di = 0
    if mapBase <> 0 && descSize <> 0 then
        while di < mapCount do
            let desc = mapBase + di * descSize
            let phys = ptrRead64 (desc + 8)
            let bytes = ptrRead64 (desc + 24) * 4096
            if addr >= phys && addr + 4096 <= phys + bytes then typ <- ptrRead32 desc
            di <- di + 1
    typ

// 7 = Conventional; 3/4 = BootServices code/data (free after ExitBootServices)
let apPageUsable (addr: int) (pass: int) =
    let t = apUefiTypeAt addr
    if t = 7 then 1
    elif pass = 1 && (t = 3 || t = 4) then 1
    else 0

let apPickTrampoline () =
    if ctxRead64 ctxMemoryMapBase = 0 then 0x8000
    elif apPageUsable 0x8000 0 = 1 then 0x8000
    else
        let mutable pick = 0
        let mutable pass = 0
        while pass < 2 && pick = 0 do
            let mutable a = 0x2000
            while a <= 0xF000 && pick = 0 do
                if apPageUsable a pass = 1 then pick <- a
                a <- a + 0x1000
            pass <- pass + 1
        pick

// CPUs to run (BSP included): MADT count capped at maxCpus; without a MADT,
// maxCpus (with a broadcast SIPI, extra APs park).
let apWantCpus () =
    if acpiCpuCount > 0 && acpiCpuCount < maxCpus then acpiCpuCount else maxCpus

// Values the 32-bit stage loads (the BSP's control registers, so caching,
// NX (EFER.NXE, needed if firmware page tables use the XD bit), SSE and WP
// match). PCIDE/CET can't be set in that stage and are left off.
let apStoreCpuState (tb: int) =
    let cr3 = cpuReadCr3 ()
    ptrWrite64 (tb + 0x288) cr3
    let low = if cr3 < (1 <<< 32) then cr3 else 0
    ptrWrite64 (tb + 0x250) low
    let efer = cpuReadMsr 0xC0000080
    ptrWrite64 (tb + 0x290) ((efer &&& ~~~0x400) ||| 0x100)
    let cr4 = cpuReadCr4 ()
    ptrWrite64 (tb + 0x298) ((cr4 &&& ~~~((1 <<< 17) ||| (1 <<< 23))) ||| 0x20)
    ptrWrite64 (tb + 0x2A0) (cpuReadCr0 () ||| (1 <<< 31) ||| 1)
    // IA32_PAT (J maps the GPU aperture WC via PAT entry 4): every CPU must
    // use the same PAT, so APs load the BSP's before enabling paging.
    ptrWrite64 (tb + 0x2A8) (cpuReadMsr 0x277)

// The BSP's PML4 must be below 4 GiB for the 32-bit mov cr3; if it isn't,
// give the APs a low copy for the switch (they reload the real CR3 at once).
let apLowPml4 (tb: int) =
    if ptrRead64 (tb + 0x250) = 0 then
        let pg = pageAllocContiguous 1
        if pg <> 0 then
            let src = cpuReadCr3 () &&& ~~~0xFFF
            let mutable i = 0
            while i < 4096 do
                ptrWrite64 (pg + i) (ptrRead64 (src + i))
                i <- i + 8
            ptrWrite64 (tb + 0x250) pg

// Scheduler stack + context (own heap, shared code tables) for one AP slot
let apPrepareSlot (tb: int) (slot: int) =
    // 256KB per AP scheduler stack (same as spawned procs): fsc frames
    // run 4-40KB each (putS alone is ~9KB), so 16KB overflowed.
    let apStackPages = 64
    let stack = pageAllocContiguous apStackPages
    let ctx = pageAllocContiguous 1
    if ctx <> 0 then
        memzero ctx 4096
        // AP heap: 64 pages (256KB) — closures capture many module globals
        let apHeapPages = 64
        let apHeap = pageAllocContiguous apHeapPages
        if apHeap <> 0 then
            ptrWrite64 (ctx + ctxAllocPtr) apHeap
            ptrWrite64 (ctx + ctxAllocEnd) (apHeap + apHeapPages * 4096)
        // Copy shared tables from BSP context
        let copyCtxField off = ptrWrite64 (ctx + off) (ctxRead64 off)
        copyCtxField ctxTypeDescTable; copyCtxField ctxTypeDescCount
        copyCtxField ctxStackMapTable; copyCtxField ctxStackMapCount
        copyCtxField ctxFuncTableBase; copyCtxField ctxFuncTableCount
        copyCtxField ctxBuiltinTableBase; copyCtxField ctxBuiltinTableCount
        copyCtxField ctxFuncGcInfoBase; copyCtxField ctxFuncGcInfoCount
        copyCtxField ctxCodeBaseAddr; copyCtxField ctxGcTrampoline
    if stack <> 0 && ctx <> 0 then
        ptrWrite64 (tb + 0x400 + slot * 8) (stack + apStackPages * 4096)
        ptrWrite64 (tb + 0x600 + slot * 8) ctx
        1
    else 0

// kernel.fs: let the started APs enter their schedulers
let apSignalReady () =
    if apReadyFlag <> 0 then
        ptrWrite64 apReadyFlag 1

let lapicIcrLo = lapicBase + 0x300
let lapicIcrHi = lapicBase + 0x310

let apIcrWait () =
    let mutable n = 1000000
    while (ptrRead32 lapicIcrLo) &&& 0x1000 <> 0 && n > 0 do
        cpuPause ()
        n <- n - 1

// INIT, then SIPI twice (per the MP spec) to one APIC ID
let apStartOne (apicId: int) (vector: int) =
    apIcrWait ()
    ptrWrite32 lapicIcrHi (apicId <<< 24)
    ptrWrite32 lapicIcrLo 0x00004500
    delayUs 10000      // SDM: 10 ms after INIT
    apIcrWait ()
    ptrWrite32 lapicIcrHi (apicId <<< 24)
    ptrWrite32 lapicIcrLo (0x00004600 ||| vector)
    delayUs 200        // 200 us after each SIPI
    apIcrWait ()
    ptrWrite32 lapicIcrHi (apicId <<< 24)
    ptrWrite32 lapicIcrLo (0x00004600 ||| vector)
    delayUs 200

// No MADT: broadcast to all-excluding-self (extra APs park)
let apStartBroadcast (vector: int) =
    ptrWrite32 lapicIcrLo 0x000C4500
    delayUs 10000
    ptrWrite32 lapicIcrLo (0x000C4600 ||| vector)
    delayUs 200
    ptrWrite32 lapicIcrLo (0x000C4600 ||| vector)
    delayUs 200

// Start the MADT's enabled APs (not the BSP), at most `limit`
let apStartListed (vector: int) (limit: int) =
    let bspId = getLapicId ()
    let mutable started = 0
    let mutable i = 0
    while i < acpiCpuCount && i < acpiMaxCpuIds && started < limit do
        let id = acpiCpuIds.[i]
        if id <> bspId then
            apStartOne id vector
            started <- started + 1
        i <- i + 1
    started

// Up to ~1 s for the started APs to check in
let apWaitReady (tb: int) (want: int) =
    let mutable ready = ptrRead64 (tb + 0x260)
    let mutable ms = 0
    while ready < want && ms < 1000 do
        delayUs 1000
        ready <- ptrRead64 (tb + 0x260)
        ms <- ms + 1
    ready

let bootAPs () =
    let want = apWantCpus () - 1
    let tb = apPickTrampoline ()
    putS "[SMP] trampoline="
    putx32 tb
    putS " uefi-type="
    putd (apUefiTypeAt tb)
    putS " gop-page-type="
    putd (apUefiTypeAt 0x1000)
    nl ()
    if want <= 0 then
        putS "[SMP] 1 CPUs online\n"
    elif tb = 0 then
        putS "[SMP] no free page below 64K for the AP trampoline; APs not started\n"
    else
        apTramp <- tb
        apReadyFlag <- tb + 0x300
        writeApTrampoline tb
        apStoreCpuState tb
        apLowPml4 tb
        ptrWrite64 (tb + 0x260) 0
        ptrWrite64 apReadyFlag 0
        ptrWrite64 (tb + 0x268) (isrStubPage + 256)  // BSP's IDTR (shared IDT)
        ptrWrite64 (tb + 0x258) (objAddr (fun () -> apEntry ()))
        ptrWrite64 (tb + 0x270) 1
        let mutable slots = 1
        while slots <= want && slots < apMaxSlots && apPrepareSlot tb slots = 1 do
            slots <- slots + 1
        ptrWrite64 (tb + 0x278) slots
        let vector = tb / 4096
        // line-atomic console + per-CPU log lines before any AP can print
        putcSmp <- 1
        logRingSmp <- 1
        let sent = if acpiCpuCount > 1 then apStartListed vector (slots - 1) else 0
        if acpiCpuCount <= 1 then apStartBroadcast vector
        let ready = apWaitReady tb (slots - 1)
        smpCpusOnline <- ready + 1
        if ready > 0 then isrWakeSetSmp 1
        putS "[SMP] "
        putd (ready + 1)
        putS " CPUs online (madt="
        putd acpiCpuCount
        putS " sent="
        putd sent
        putS ")\n"

// ============================================================================
// Kernel panic: serial report + crash screen drawn straight into the
// framebuffer(s). Runs with interrupts off on whatever CPU failed; takes no
// locks, allocates nothing, never touches the GPU process or the scheduler.
// ============================================================================
// panicArea (one page) is filled by the exception stub (usermode.fs) or by
// panicSoftware:  +0..+120 GPRs by x86 number (rax rcx rdx rbx rsp rbp rsi
// rdi r8..r15), +128 vector (255 = software panic), +136 error code, +144 RIP,
// +152 CS, +160 RFLAGS, +168 RSP, +176 SS, +184 CR2, +192 CR3,
// +256 lock word (first CPU to panic wins; the rest park).
let mutable panicArea = 0
let mutable panicStackTop = 0
let mutable panicCtx = 0
let mutable panicRbpStub = 0     // fake closure: mov rax, rbp ; ret
let mutable panicMsg = ""

let panicAreaInit () =
    if panicArea = 0 then
        let pg = pageAllocContiguous 1
        if pg <> 0 then memzero pg 4096
        panicArea <- pg

// --- framebuffer text (8x16 font from font.fs, read-only) ---
let mutable panicFb = 0
let mutable panicStride = 0
let mutable panicW = 0
let mutable panicH = 0

let panicFill (color: int) =
    let pair = (color <<< 32) ||| color
    let mutable y = 0
    while y < panicH do
        let row = panicFb + y * panicStride
        let mutable x = 0
        while x + 1 < panicW do
            ptrWrite64 (row + x * 4) pair
            x <- x + 2
        y <- y + 1

let panicDrawChar (col: int) (rowIdx: int) (ch: int) (fg: int) (bg: int) =
    let x0 = col * 8
    let y0 = rowIdx * 16
    if x0 + 8 <= panicW && y0 + 16 <= panicH then
        let c = if ch < 32 || ch > 126 then 63 else ch
        let mutable r = 0
        while r < 16 do
            let bits = fontGlyphs.[c * 16 + r]
            let p = panicFb + (y0 + r) * panicStride + x0 * 4
            let mutable b = 0
            while b < 8 do
                let px = if (bits >>> (7 - b)) &&& 1 = 1 then fg else bg
                ptrWrite32 (p + b * 4) px
                b <- b + 1
            r <- r + 1

// Text cursor (character cells)
let mutable panicCol = 0
let mutable panicRow = 0
let mutable panicFg = 0xFFFFFF
let panicBg = 0x00600000

let panicNl () =
    panicCol <- 0
    panicRow <- panicRow + 1

let panicCh (c: int) =
    if c = 10 then panicNl ()
    elif c = 13 then ()
    else
        if panicCol >= panicW / 8 then panicNl ()
        panicDrawChar panicCol panicRow c panicFg panicBg
        panicCol <- panicCol + 1

let panicDrawText (str: string) =
    let s = objAddr str
    let byteLen = (ptrRead64 s >>> 16) &&& 0xFFFF
    let mutable i = 0
    while i < byteLen do
        panicCh (ptrRead8 (s + 16 + i))
        i <- i + 1

let panicHexN (v: int) (digits: int) =
    let mutable i = (digits - 1) * 4
    while i >= 0 do
        let d = (v >>> i) &&& 0xF
        panicCh (if d < 10 then 48 + d else 87 + d)
        i <- i - 4

let panicHex (v: int) = panicHexN v 16

let panicDec (v: int) =
    if v < 0 then
        panicCh 45
        panicHexN (0 - v) 16
    else
        let mutable div = 1
        while div * 10 <= v do
            div <- div * 10
        let mutable n = v
        while div > 0 do
            panicCh (48 + n / div)
            n <- n - (n / div) * div
            div <- div / 10

// --- report pieces (drawn on the current surface) ---
let panicExcNames = [| "#DE divide error"; "#DB debug"; "NMI"; "#BP breakpoint";
                        "#OF overflow"; "#BR bound range"; "#UD invalid opcode";
                        "#NM device not available"; "#DF double fault"; "CPU exception";
                        "#TS invalid TSS"; "#NP segment not present"; "#SS stack-segment fault";
                        "#GP general protection"; "#PF page fault"; "CPU exception";
                        "#MF x87 FP error"; "#AC alignment check"; "#MC machine check";
                        "#XM SIMD FP" |]

// The GC traps with UD2 when a process's heap is exhausted; tell that apart
// by the faulting context (saved R14) being mid-collection.
// Also: the allocation slow path calls ctx[72] (GC trampoline). Kernel
// contexts get a UD2 stub there (panicInit), so RIP = that stub means the
// kernel heap ran out (or, in an image without a collector, any heap).
let mutable panicGcStub = 0

let panicIsGcOom () =
    let r14 = ptrRead64 (panicArea + 112)
    if ptrRead64 (panicArea + 128) <> 6 && ptrRead64 (panicArea + 128) <> 13 && ptrRead64 (panicArea + 128) <> 14 then 0
    elif r14 < 0x1000 || r14 >= (1 <<< 32) || r14 &&& 7 <> 0 then 0
    elif ptrRead64 (panicArea + 128) = 6 && ptrRead64 (r14 + 160) <> 0 then 1   // ctx[160] = GC active
    elif panicGcStub <> 0 && ptrRead64 (panicArea + 144) = panicGcStub then 2
    else 0

let panicOnPid0 () =
    if perCpuTable = 0 then 1
    elif getMyPid () = 0 then 1
    else 0

let panicExcName (v: int) =
    if panicIsGcOom () = 1 then "GC heap exhausted (UD2 trap in the collector)"
    elif panicIsGcOom () = 2 && panicOnPid0 () = 1 && kernelHeapFrozen = 1 then "kernel allocated after init (kernel heap is frozen; see the frames below)"
    elif panicIsGcOom () = 2 && panicOnPid0 () = 1 then "kernel heap exhausted (kernel context has no collector)"
    elif panicIsGcOom () = 2 then "GC heap exhausted (process heap full; no collector wired for it)"
    elif v = 255 then "kernel panic"
    elif v >= 0 && v < 20 then panicExcNames.[v]
    else "CPU exception"

let panicA (off: int) = ptrRead64 (panicArea + off)

let panicReg (name: string) (off: int) =
    panicDrawText name
    panicCh 61
    panicHex (panicA off)
    panicDrawText "  "

let panicDrawHeader (cpu: int) (pid: int) =
    let v = panicA 128
    panicFg <- 0xFFFF40
    panicDrawText "*** fsc OS: KERNEL PANIC ***"
    panicNl ()
    panicNl ()
    panicFg <- 0xFFFFFF
    panicDrawText (panicExcName v)
    if v <> 255 then
        panicDrawText "  (vector "
        panicDec v
        panicDrawText ", error code "
        panicHex (panicA 136)
        panicCh 41
    else
        panicDrawText ": "
        panicDrawText panicMsg
    panicNl ()
    panicDrawText "cpu (LAPIC id) "
    panicDec cpu
    panicDrawText "   process pid "
    panicDec pid
    panicNl ()

let panicDrawRegs () =
    panicReg "RIP" 144
    panicReg "CS" 152
    panicReg "RFLAGS" 160
    panicNl ()
    panicReg "RSP" 168
    panicReg "SS" 176
    panicReg "CR2" 184
    panicReg "CR3" 192
    panicNl ()
    panicReg "RAX" 0
    panicReg "RBX" 24
    panicReg "RCX" 8
    panicReg "RDX" 16
    panicNl ()
    panicReg "RSI" 48
    panicReg "RDI" 56
    panicReg "RBP" 40
    panicReg "R8 " 64
    panicNl ()
    panicReg "R9 " 72
    panicReg "R10" 80
    panicReg "R11" 88
    panicReg "R12" 96
    panicNl ()
    panicReg "R13" 104
    panicReg "R14" 112
    panicReg "R15" 120
    panicNl ()

// Frame-pointer chain: [rbp] = caller's rbp, [rbp+8] = return address.
// Stops on anything implausible (null, unaligned, non-increasing, > 4 GiB).
let panicFrameOk (rbp: int) (prev: int) =
    if rbp = 0 then 0
    elif rbp &&& 7 <> 0 then 0
    elif rbp <= prev then 0
    elif rbp < 0x1000 || rbp >= (1 <<< 32) then 0
    else 1

// Code base = address of compiler code offset 0, so "code+X" matches the
// compiler's layout (func[name] = X in the build log / <image>.map):
// ctx[192], else boot-info v2 +0x48, else unknown (0: offsets not shown).
// (Function-table entry 0 is NOT offset 0: the runtime comes first.)
let panicCodeBase () =
    let cb = ctxRead64 ctxCodeBaseAddr
    if cb <> 0 then cb
    elif bootInfoAddr <> 0 && ptrRead64 (bootInfoAddr + 0x38) >= 2 then ptrRead64 (bootInfoAddr + 0x48)
    else 0

// Lowest function entry (lower bound of the fsc code when the base is unknown)
let panicCodeLow () =
    let ft = ctxRead64 ctxFuncTableBase
    let n = ctxRead64 ctxFuncTableCount
    let mutable lo = 0
    let mutable i = 0
    if ft <> 0 then
        while i < n do
            let e = ptrRead64 (ft + i * 8)
            if lo = 0 || e < lo then lo <- e
            i <- i + 1
    lo

// Code end ~ last function-table entry (+ slack for its body)
let panicCodeEnd () =
    let ft = ctxRead64 ctxFuncTableBase
    let n = ctxRead64 ctxFuncTableCount
    let mutable hi = 0
    let mutable i = 0
    if ft <> 0 then
        while i < n do
            let e = ptrRead64 (ft + i * 8)
            if e > hi then hi <- e
            i <- i + 1
    if hi = 0 then 0 else hi + 0x100000

let panicInCode (addr: int) =
    let cb = panicCodeBase ()
    let lo = if cb <> 0 then cb else panicCodeLow ()
    if lo <> 0 && addr >= lo && addr < panicCodeEnd () then 1 else 0

let panicCodeOff (addr: int) = addr - panicCodeBase ()

// Index of the function containing addr (largest entry point <= addr), -1
let mutable panicFnStart = 0
let panicFnIndex (addr: int) =
    let ft = ctxRead64 ctxFuncTableBase
    let n = ctxRead64 ctxFuncTableCount
    let mutable best = -1
    let mutable bestAddr = 0
    let mutable i = 0
    if ft <> 0 then
        while i < n do
            let e = ptrRead64 (ft + i * 8)
            if e <= addr && e >= bestAddr then
                best <- i
                bestAddr <- e
            i <- i + 1
    panicFnStart <- bestAddr
    best

// "code+XXXXXXXX fn#N+off"
// Symbol table (boot-info v2 +0x40, "FSCSYM1"; see Main.fs buildSymTab):
// returns the 24-byte entry covering addr, or 0.
let panicSymTab () =
    if bootInfoAddr = 0 then 0
    elif ptrRead64 (bootInfoAddr + 0x38) < 2 then 0
    else
        let t = ptrRead64 (bootInfoAddr + 0x40)
        if t <> 0 && ptrRead64 t = ((0x314D59 <<< 32) ||| 0x53435346) then t else 0

let panicSymEntry (addr: int) =
    let t = panicSymTab ()
    let cb = panicCodeBase ()
    let mutable found = 0
    if t <> 0 && cb <> 0 && addr >= cb then
        let off = addr - cb
        // binary search: last entry with offset <= off (entries are sorted)
        let mutable lo = 0
        let mutable hi = ptrRead64 (t + 8) - 1
        let mutable best = -1
        while lo <= hi do
            let mid = (lo + hi) / 2
            if ptrRead32 (t + 16 + mid * 24) <= off then
                best <- mid
                lo <- mid + 1
            else hi <- mid - 1
        if best >= 0 then
            let e = t + 16 + best * 24
            if off < ptrRead32 e + ptrRead32 (e + 4) then found <- e
    found

// name bytes of a symbol entry, at most 40, through emit (screen or serial)
let panicSymName (e: int) (emit: int -> unit) =
    let t = panicSymTab ()
    let p = t + ptrRead32 (e + 8)
    let len = ptrRead32 (e + 12)
    let n = if len > 40 then 40 else len
    let mutable i = 0
    while i < n do
        emit (ptrRead8 (p + i))
        i <- i + 1

let panicDrawSym (addr: int) =
    let e = panicSymEntry addr
    if e <> 0 then
        panicDrawText "  "
        panicSymName e (fun c -> panicCh c)
        panicCh 43
        panicHexN (addr - panicCodeBase () - ptrRead32 e) 4

let panicDrawWhereIn (addr: int) =
    if panicCodeBase () <> 0 then
        panicDrawText "  code+"
        panicHexN (panicCodeOff addr) 8
    let fi = panicFnIndex addr
    if fi < 0 then panicDrawText "  (top-level/main code)"
    if fi >= 0 then
        panicDrawText "  fn#"
        panicDec fi
        panicCh 43
        panicHexN (addr - panicFnStart) 4

let panicDrawWhere (addr: int) =
    if panicInCode addr = 0 then panicDrawText "  (not in fsc code)"
    else
        panicDrawWhereIn addr
        panicDrawSym addr

let panicDrawBacktrace () =
    panicFg <- 0x80FFFF
    panicDrawText "backtrace (return addresses; code+offset = compiler offset; fn#N = function-table index):"
    panicNl ()
    panicFg <- 0xFFFFFF
    panicDrawText "  #0  "
    panicHex (panicA 144)
    panicDrawWhere (panicA 144)
    panicNl ()
    // [RSP]: the caller's return address when RIP came from a bad call/jump
    let rsp = panicA 168
    if panicFrameOk rsp 0 = 1 then
        panicDrawText "  [rsp] "
        panicHex (ptrRead64 rsp)
        panicDrawWhere (ptrRead64 rsp)
        panicNl ()
    let mutable rbp = panicA 40
    let mutable prev = 0
    let mutable n = 1
    while n < 12 && panicFrameOk rbp prev = 1 do
        let ret = ptrRead64 (rbp + 8)
        panicDrawText "  #"
        panicDec n
        panicCh 32
        if n < 10 then panicCh 32
        panicHex ret
        panicDrawWhere ret
        panicNl ()
        prev <- rbp
        rbp <- ptrRead64 rbp
        n <- n + 1

// The last log lines that fit on screen
let mutable panicLogEnd = 0      // log position before the serial report

let panicDrawLog () =
    let rowsLeft = panicH / 16 - panicRow - 2
    if rowsLeft > 2 && logRingBase <> 0 then
        panicFg <- 0x80FFFF
        panicDrawText "last log lines:"
        panicNl ()
        panicFg <- 0xC0C0C0
        let start = logTailStart logRingBase logRingSize panicLogEnd (rowsLeft - 1)
        let mutable k = start
        while k < panicLogEnd && panicRow < panicH / 16 do
            panicCh (ptrRead8 (logRingBase + (k &&& (logRingSize - 1))))
            k <- k + 1

let panicDrawScreen (cpu: int) (pid: int) =
    panicFill panicBg
    panicCol <- 0
    panicRow <- 0
    panicDrawHeader cpu pid
    panicFg <- 0x80FFFF
    panicDrawText "press R to reboot, P to power off (PS/2 keyboard)"
    panicFg <- 0xFFFFFF
    panicNl ()
    panicNl ()
    panicDrawRegs ()
    panicNl ()
    panicDrawBacktrace ()
    panicNl ()
    panicDrawLog ()

let panicSurface (fb: int) (stride: int) (cpu: int) (pid: int) =
    if fb <> 0 && stride >= panicW * 4 then
        panicFb <- fb
        panicStride <- stride
        panicDrawScreen cpu pid

// Every surface that may be on screen: the scanout buffers (linear Intel:
// both, whichever is front), the draw buffer, or the raw GOP framebuffer.
let panicDrawAll (cpu: int) (pid: int) =
    if gpuReady = 1 then
        panicW <- gpuFbWidth
        panicH <- gpuFbHeight
        if gpuBackend = 2 && intelTiling = 0 then
            panicSurface (intelBufCpu 0) intelFbStride cpu pid
            panicSurface (intelBufCpu 1) intelFbStride cpu pid
        panicSurface gpuFbAddr gpuFbStride cpu pid
    elif bootGopInfo () <> 0 then
        let gi = bootGopInfo ()
        panicW <- ptrRead32 (gi + 0x10)
        panicH <- ptrRead32 (gi + 0x14)
        panicSurface (ptrRead64 gi) ((ptrRead32 (gi + 0x18)) * 4) cpu pid
    cpuWbinvd ()   // the display engine doesn't snoop CPU caches

// --- serial report ---
let panicSerialReg (name: string) (off: int) =
    putS name
    putc 61
    putx (panicA off)
    putc 32

// " 0x<addr> code+XXXXXXXX fn#N+off" (or "not in fsc code")
let panicSerialWhere (addr: int) =
    putS " "
    putx addr
    if panicInCode addr = 0 then putS " (not in fsc code)"
    else
        if panicCodeBase () <> 0 then
            putS " code+"
            putx32 (panicCodeOff addr)
        let fi = panicFnIndex addr
        if fi < 0 then putS " (top-level/main code)"
        if fi >= 0 then
            putS " fn#"
            putd fi
            putS "+"
            putx32 (addr - panicFnStart)
        let e = panicSymEntry addr
        if e <> 0 then
            putS " "
            panicSymName e (fun c -> putc c)

let panicSerialReport (cpu: int) (pid: int) =
    let v = panicA 128
    putS "\n*** KERNEL PANIC: "
    putS (panicExcName v)
    if v = 255 then
        putS ": "
        putS panicMsg
    if v = 255 && spinDeadlockAddr <> 0 then
        putS " lock="
        putx spinDeadlockAddr
    putS " vector="
    putd v
    putS " err="
    putx (panicA 136)
    putS " cpu="
    putd cpu
    putS " pid="
    putd pid
    nl ()
    panicSerialReg "RIP" 144
    panicSerialReg "RSP" 168
    panicSerialReg "RBP" 40
    panicSerialReg "CR2" 184
    panicSerialReg "CR3" 192
    nl ()
    let mutable rbp = panicA 40
    let mutable prev = 0
    let mutable n = 1
    putS "  [rsp]"
    if panicFrameOk (panicA 168) 0 = 1 then panicSerialWhere (ptrRead64 (panicA 168))
    nl ()
    putS "  #0"
    panicSerialWhere (panicA 144)
    nl ()
    while n < 12 && panicFrameOk rbp prev = 1 do
        putS "  #"
        putd n
        panicSerialWhere (ptrRead64 (rbp + 8))
        nl ()
        prev <- rbp
        rbp <- ptrRead64 rbp
        n <- n + 1

// Freeze the other CPUs: NMI to all-excluding-self; their NMI lands in the
// exception stub, finds the panic lock taken and parks in cli/hlt.
let panicStopOthers () =
    if apReadyFlag <> 0 then
        ptrWrite32 (lapicBase + 0x300) 0x000C4400

// Poll the i8042 directly (interrupts off; IRQ1 masked at the IOAPIC so a
// parked CPU can't take the bytes). Set 1 (translated) or raw set 2 codes.
let panicKeyIs (b: int) (set1: int) (set2: int) =
    if ps2Present = 1 && ps2Xlat = 0 then (if b = set2 then 1 else 0)
    else (if b = set1 then 1 else 0)

let panicWaitKey () =
    if ps2Irq = 1 then
        let idx = acpiIsoGsi.[1] - acpiIoapicGsiBase
        ioapicWrite (0x10 + idx * 2) (1 <<< 16)
    let mutable go = 1
    while go = 1 do
        if (portIn8 0x64 &&& 0x21) = 1 then
            let b = portIn8 0x60
            if panicKeyIs b 0x13 0x2D = 1 then acpiReboot ()
            if panicKeyIs b 0x19 0x4D = 1 then acpiPoweroff ()
        else cpuPause ()

let panicReport () =
    panicActive <- 1
    putcHookActive <- 0     // no screen-console hook, no line lock: raw serial
    logRingFlushMine ()
    putcSmp <- 0
    logRingSmp <- 0
    panicStopOthers ()
    let cpu = getLapicId ()
    let pid = if perCpuTable <> 0 then getMyPid () else 0
    panicLogEnd <- logRingPos
    panicSerialReport cpu pid
    panicDrawAll cpu pid
    putS "*** system halted ***\n"
    if gpuReady = 1 && gpuBackend <> 2 then
        let _ = gpuDoFlush 0 0 gpuFbWidth gpuFbHeight   // virtio etc.: best effort, last
        ()
    putS "press R to reboot, P to power off (PS/2 keyboard)\n"
    cpuCli ()
    panicWaitKey ()

// Entered from the exception stub on the panic stack, panic context
let panicFromException () =
    panicReport ()

let panicReadRbp () =
    if panicRbpStub = 0 then 0 else callClosure1 panicRbpStub 0

// Software panic (kernelPanic): same report, registers mostly unknown
let panicSoftware (msg: string) =
    cpuCli ()
    if panicArea <> 0 then
        if cpuXchg64 (panicArea + 256) 1 = 0 then
            panicMsg <- msg
            ptrWrite64 (panicArea + 128) 255
            ptrWrite64 (panicArea + 40) (panicReadRbp ())
            ptrWrite64 (panicArea + 168) (cpuReadRsp ())
            ptrWrite64 (panicArea + 192) (cpuReadCr3 ())
            panicReport ()
    while 1 = 1 do
        cpuHlt ()

// Panic stack (256 KiB) + its own context and heap, so the report runs even
// when the faulting stack or allocator state is wrecked. The rbp stub page
// holds the fake closure [0][code]: mov rax, rbp ; ret.
let panicInit () =
    panicAreaInit ()
    let stack = pageAllocContiguous 64
    if stack <> 0 then panicStackTop <- stack + 64 * 4096
    let ctx = pageAllocContiguous 1
    let heap = pageAllocContiguous 32
    if ctx <> 0 && heap <> 0 then
        memzero ctx 4096
        let copyCtxField off = ptrWrite64 (ctx + off) (ctxRead64 off)
        copyCtxField ctxTypeDescTable; copyCtxField ctxTypeDescCount
        copyCtxField ctxStackMapTable; copyCtxField ctxStackMapCount
        copyCtxField ctxFuncTableBase; copyCtxField ctxFuncTableCount
        copyCtxField ctxBuiltinTableBase; copyCtxField ctxBuiltinTableCount
        copyCtxField ctxFuncGcInfoBase; copyCtxField ctxFuncGcInfoCount
        copyCtxField ctxCodeBaseAddr; copyCtxField ctxGcTrampoline
        ptrWrite64 (ctx + ctxAllocPtr) heap
        ptrWrite64 (ctx + ctxAllocEnd) (heap + 32 * 4096)
        panicCtx <- ctx
    let st = pageAlloc ()
    if st <> 0 then
        ptrWrite64 st 0
        ptrWrite64 (st + 8) (st + 16)
        ptrWrite8 (st + 16) 0x48   // mov rax, rbp
        ptrWrite8 (st + 17) 0x89
        ptrWrite8 (st + 18) 0xE8
        ptrWrite8 (st + 19) 0xC3   // ret
        panicRbpStub <- st
    // Kernel contexts (PID 0, APs, panic) must never collect: ctx[72] becomes
    // a UD2 stub; the real collector is kept for spawned processes.
    if st <> 0 then
        ptrWrite8 (st + 64) 0x0F
        ptrWrite8 (st + 65) 0x0B
        panicGcStub <- st + 64
        let real = ctxRead64 72
        if real <> 0 && real <> panicGcStub then gcRealCollector <- real
        ctxWrite64 72 panicGcStub
        if panicCtx <> 0 then ptrWrite64 (panicCtx + 72) panicGcStub
    panicHook <- fun m -> panicSoftware m
    spinDeadlockHook <- fun m -> panicSoftware m

// ============================================================================
// Crash tests (QEMU: -fw_cfg name=opt/fsc/debug,string=<m>). Lower case =
// in kernel main just before the scheduler starts; upper case = inside a
// native process (possibly on an AP) after it has run a while.
//   p #PF (unmapped read)   g #GP (non-canonical read)   u #UD (ud2)
//   z #DE (divide by zero)  d #DF (stack pointer made non-canonical)
//   a kernelPanic (software assert)   O GC heap exhaustion (process only)
// ============================================================================
let mutable debugZero = 0

// 'O': keep allocating 4 KiB arrays, all reachable, until the process's GC
// heap is exhausted (the collector then traps with UD2).
type DebugChain =
    | DNil
    | DCons of int[] * DebugChain

let debugExhaustHeap () =
    let mutable acc = DNil
    let mutable n = 0
    while n < 100000000 do
        acc <- DCons (Array.zeroCreate 512, acc)
        n <- n + 1
    match acc with
    | DNil -> 0
    | DCons (_, _) -> n

let debugRawStub (code: int[]) =
    let pg = pageAlloc ()
    if pg <> 0 then
        ptrWrite64 pg 0
        ptrWrite64 (pg + 8) (pg + 16)
        let mutable i = 0
        while i < Array.length code do
            ptrWrite8 (pg + 16 + i) code.[i]
            i <- i + 1
    pg

let debugCrash (mode: int) =
    let m = mode ||| 0x20
    putS "[DEBUG] forcing crash, mode="
    putc mode
    nl ()
    if m = 0x70 then
        if ptrRead64 ((0x7FFF <<< 32) ||| (0xFFFF <<< 16)) = 12345 then putS "?\n"
    if m = 0x67 then
        if ptrRead64 (0x8000 <<< 48) = 12345 then putS "?\n"
    if m = 0x7A then
        putd (100 / debugZero)
    if m = 0x75 then
        let _ = callClosure0 (debugRawStub [| 0x0F; 0x0B |])
        ()
    if m = 0x64 then
        // movabs rsp, 0x8000000000000000 ; push rax  -> #SS -> #DF (IST1)
        let _ = callClosure0 (debugRawStub [| 0x48; 0xBC; 0; 0; 0; 0; 0; 0; 0; 0x80; 0x50 |])
        ()
    if m = 0x61 then
        kernelPanic "debug assert (opt/fsc/debug)"
    if m = 0x6F then
        putd (debugExhaustHeap ())
    putS "[DEBUG] crash mode did not fault\n"

let debugCrashProc (mode: int) =
    let mutable i = 0
    while i < 50 do
        yield_ ()
        i <- i + 1
    putS "[DEBUG] crash proc on cpu "
    putd (getLapicId ())
    nl ()
    debugCrash mode

// ---------------------------------------------------------------------------
// Scheduler soak (QEMU: -fw_cfg name=opt/fsc/churn,string=<digit>): spawns
// 2 x digit processes that allocate garbage (so their collectors run), keep
// some of it live, yield and sleep on timers. Proc 0 of the set prints a
// heartbeat about every 10 s. Exercises the scheduler loops on every CPU.
// ---------------------------------------------------------------------------
let mutable churnTotal = 0
let mutable churnT0 = 0

let churnWork (id: int) (keep: int[][]) (n: int) =
    let a : int[] = Array.zeroCreate (16 + (n &&& 63))
    a.[0] <- n
    keep.[n &&& 31] <- a
    let l = [ n; id; n + 1 ]
    List.length l

let rec churnLoop (id: int) (keep: int[][]) (n: int) (lastBeat: int) =
    let _ = churnWork id keep n
    churnTotal <- churnTotal + 1
    if (n &&& 7) = 0 then
        let _ = sync Never (tscPerUs * 200)
        ()
    else yield_ ()
    let now = cpuRdtsc ()
    if id = 0 && now - lastBeat > tscPerUs * 10000000 then
        putS "[CHURN] t="
        putd ((now - churnT0) / (tscPerUs * 1000000))
        putS "s iterations="
        putd churnTotal
        putS " cpu="
        putd (getLapicId ())
        putS " halts="
        putd schedHaltCount
        nl ()
        churnLoop id keep (n + 1) now
    else churnLoop id keep (n + 1) lastBeat

let churnProc (id: int) =
    let keep : int[][] = Array.zeroCreate 32
    churnLoop id keep 0 (cpuRdtsc ())

let churnStart () =
    let key = fwcfgFind "opt/fsc/churn"
    if key <> 0 then
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d > 0 && d <= 9 then
            churnT0 <- cpuRdtsc ()
            let mutable i = 0
            while i < d * 2 do
                let id = i
                let pid = spawn (fun () -> churnProc id)
                putS "[CHURN] pid="
                putd pid
                nl ()
                i <- i + 1

// ---------------------------------------------------------------------------
// Interrupt storm (QEMU: -fw_cfg name=opt/fsc/irqstorm,string=<digit>): PIT
// channel 0 periodic at digit x 5 kHz, routed (IOAPIC, ISA IRQ 0) to the
// EOI-only wake vector on the BSP, plus one proc in a tight yield_ loop.
// Asynchronous interrupts at a high rate land in every window of the
// scheduler and the ring-3 dispatch path (stress for switch/IF races).
// ---------------------------------------------------------------------------
let mutable stormYields = 0
let mutable stormOn = 0   // 1: ring-3 hello keeps busy-looping (usermode.fs)

let rec stormYieldLoop (n: int) =
    yield_ ()
    stormYields <- stormYields + 1
    stormYieldLoop (n + 1)

let stormPit (hz: int) =
    let div = 1193182 / hz
    portOut8 0x43 0x34                 // ch0, lo/hi, mode 2 (rate generator)
    portOut8 0x40 (div &&& 0xFF)
    portOut8 0x40 ((div >>> 8) &&& 0xFF)

let irqStormStart () =
    let key = fwcfgFind "opt/fsc/irqstorm"
    if key <> 0 then
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d > 0 && d <= 9 then
            ioapicInit ()
            let routed = ioapicRouteIsa 0 SCHED_WAKE_VECTOR (getLapicId ())
            stormOn <- 1
            stormPit (d * 5000)
            let pid = spawn (fun () -> stormYieldLoop 0)
            putS "[STORM] PIT irq0 at "
            putd (d * 5)
            putS " kHz routed="
            putd routed
            putS " yield pid="
            putd pid
            nl ()

// ---------------------------------------------------------------------------
// sync + waking Wrap (QEMU: -fw_cfg name=opt/fsc/syncwrap,string=<1..4>):
// <digit> pairs of producer -> consumer -> sink. The consumer blocks in
// sync on Wrap(Recv a, fun v -> ringTryWriteWake b v), so the Wrap function
// takes schedLock whenever the sink sleeps on b; the producer writes a in
// bursts with jitter, so a often fills while the consumer is between its
// first trySync and the double-check. That double-check used to run trySync
// (and the Wrap) under schedLock: self-deadlock, all CPUs stuck (I/N2).
// Pair 0's sink prints "[SYNCWRAP] t=<s>s fwd=<n>" about every 10 s.
// ---------------------------------------------------------------------------
let mutable swFwd = 0
let mutable swT0 = 0

let rec swSpin (n: int) =
    if n > 0 then
        cpuPause ()
        swSpin (n - 1)

let rec swProducer (a: int) (n: int) =
    let _ = ringTryWriteWake a n
    swSpin ((n * 37) &&& 255)
    if (n &&& 7) = 0 then
        let _ = sync Never (tscPerUs * (50 + (n &&& 127)))
        ()
    swProducer a (n + 1)

let rec swConsumer (a: int) (b: int) =
    let fwd = fun v ->
        let _ = ringTryWriteWake b v
        v
    let _ = sync (Wrap(Recv a, fwd)) (tscPerUs * 10000)
    swConsumer a b

let rec swSink (id: int) (b: int) (lastBeat: int) =
    let r = sync (Recv b) (tscPerUs * 10000)
    if r <> NOT_READY then swFwd <- swFwd + 1
    let now = cpuRdtsc ()
    if id = 0 && now - lastBeat > tscPerUs * 10000000 then
        putS "[SYNCWRAP] t="
        putd ((now - swT0) / (tscPerUs * 1000000))
        putS "s fwd="
        putd swFwd
        nl ()
        swSink id b now
    else swSink id b lastBeat

let swStartPair (id: int) =
    let a = ringCreate 64
    let b = ringCreate 64
    if a <> 0 && b <> 0 then
        let _ = spawn (fun () -> swSink id b (cpuRdtsc ()))
        let _ = spawn (fun () -> swConsumer a b)
        let _ = spawn (fun () -> swProducer a 1)
        ()

let syncWrapStart () =
    let key = fwcfgFind "opt/fsc/syncwrap"
    if key <> 0 then
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d > 0 && d <= 4 then
            swT0 <- cpuRdtsc ()
            let mutable i = 0
            while i < d do
                swStartPair i
                i <- i + 1
            putS "[SYNCWRAP] pairs="
            putd d
            nl ()
