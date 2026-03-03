[<AutoOpen>]
module Ap

// ============================================================================
// SMP: Collect sleep deadlines (moved here so AP/BSP scheduler can use it)
// ============================================================================

let collectSleepDeadlines () =
    let mutable pi = 1
    while pi < maxProcs do
        let d = procDesc pi
        let st = ptrRead64 (d + procState)
        if st = PROC_SLEEPING then
            let deadline = ptrRead64 (d + procWakeDeadline)
            if deadline > 0 then
                ptrWrite64 (d + procWakeDeadline) 0
                timerInsert deadline pi
        pi <- pi + 1

// ============================================================================
// SMP: AP entry function
// ============================================================================

let mutable apSchedCount = 0  // count of AP-scheduled process switches

// Flag at fixed address 0x8300: 0 = APs wait, 1 = APs may schedule
let apReadyFlag = 0x8300

let apEntry () =
    lapicInit ()
    let cpuId = getLapicId ()
    setMyPid 0
    // Store AP's context pointer in per-CPU table
    ptrWrite64 (perCpuTable + cpuId * perCpuEntrySize + 32) (ctxSelfAddr ())
    putS "[AP] CPU "
    putd cpuId
    putS " online\n"
    // Wait for BSP to finish init before scheduling
    while ptrRead64 apReadyFlag = 0 do
        cpuPause ()
    putS "[AP] sched start cpu="; putd cpuId; nl ()
    // AP scheduler loop — uses while loop (not let rec) to avoid closure allocation on AP heap
    let mutable apRunning = 1
    while apRunning = 1 do
        // Check if sync transferred schedLock to us via per-CPU flag at offset 40
        let hasLock = ptrRead32 (perCpuTable + cpuId * perCpuEntrySize + 40)
        if hasLock = 1 then
            ptrWrite32 (perCpuTable + cpuId * perCpuEntrySize + 40) 0
        else
            spinLock schedLock
        // Convert YIELDING→READY (state is now fully saved by processSwitch)
        let mutable yi = 1
        while yi < maxProcs do
            if ptrRead64 (procDesc yi + procState) = PROC_YIELDING then
                ptrWrite64 (procDesc yi + procState) PROC_READY
            yi <- yi + 1
        checkTimers ()
        let next = findNextReady ()
        if next <> -1 then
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
            ()
        else
            spinUnlock schedLock
            // Yield CPU time in idle loop (critical for QEMU TCG mode)
            let mutable idle = 0
            while idle < 100 do
                cpuPause ()
                idle <- idle + 1

// ============================================================================
// SMP: AP trampoline and boot
// ============================================================================

// Busy-wait loop for INIT-SIPI-SIPI delays
let busyWait (count: int) =
    let mutable i = 0
    while i < count do
        i <- i + 1

// Write the AP trampoline at physical 0x8000
// Memory layout:
//   0x8000: 16-bit real mode code
//   0x8040: 32-bit protected mode code
//   0x8080: 64-bit long mode entry
//   0x8200: GDT (8 entries)
//   0x8240: GDT pointer
//   0x8250: BSP CR3 (8 bytes)
//   0x8258: AP closure address (8 bytes)
//   0x8260: AP ready counter (8 bytes)
//   0x8268: IDTR address (8 bytes)
//   0x8280: per-AP stack tops (8 bytes × maxCpus)
//   0x82C0: per-AP context ptrs (8 bytes × maxCpus)
let writeApTrampoline () =
    // Zero the page first
    memzero 0x8000 4096

    // --- 16-bit real mode code at 0x8000 ---
    // cli; xor ax,ax; mov ds,ax; lgdt [0x8240]; mov eax,cr0; or al,1; mov cr0,eax; jmp 0x08:0x8040
    let code16 = [| 0xFA;                           // cli
                    0x31; 0xC0;                     // xor ax, ax
                    0x8E; 0xD8;                     // mov ds, ax
                    0x66; 0x0F; 0x01; 0x16; 0x40; 0x82; // lgdt [0x8240] (32-bit operand)
                    0x0F; 0x20; 0xC0;               // mov eax, cr0
                    0x0C; 0x01;                     // or al, 1
                    0x0F; 0x22; 0xC0;               // mov cr0, eax
                    0xEA; 0x40; 0x80; 0x08; 0x00 |] // jmp far 0x0008:0x8040
    let mutable i = 0
    while i < Array.length code16 do
        ptrWrite8 (0x8000 + i) code16.[i]
        i <- i + 1

    // --- 32-bit protected mode code at 0x8040 ---
    let code32 = [| 0x66; 0xB8; 0x10; 0x00;        // mov ax, 0x10
                    0x8E; 0xD8;                     // mov ds, ax
                    0x8E; 0xC0;                     // mov es, ax
                    0x8E; 0xD0;                     // mov ss, ax
                    0x0F; 0x20; 0xE0;               // mov eax, cr4
                    0x83; 0xC8; 0x20;               // or eax, 0x20 (PAE)
                    0x0F; 0x22; 0xE0;               // mov cr4, eax
                    0xA1; 0x50; 0x82; 0x00; 0x00;   // mov eax, [0x8250] (BSP CR3)
                    0x0F; 0x22; 0xD8;               // mov cr3, eax
                    0xB9; 0x80; 0x00; 0x00; 0xC0;   // mov ecx, 0xC0000080
                    0x0F; 0x32;                     // rdmsr
                    0x0D; 0x00; 0x01; 0x00; 0x00;   // or eax, 0x100 (LME)
                    0x0F; 0x30;                     // wrmsr
                    0x0F; 0x20; 0xC0;               // mov eax, cr0
                    0x0D; 0x00; 0x00; 0x00; 0x80;   // or eax, 0x80000000 (PG)
                    0x0F; 0x22; 0xC0;               // mov cr0, eax
                    0xEA; 0x80; 0x80; 0x00; 0x00; 0x38; 0x00 |] // jmp far 0x0038:0x8080
    i <- 0
    while i < Array.length code32 do
        ptrWrite8 (0x8040 + i) code32.[i]
        i <- i + 1

    // --- 64-bit long mode code at 0x8080 ---
    let code64 = [| 0xB8; 0x10; 0x00; 0x00; 0x00;  // mov eax, 0x10
                    0x8E; 0xD8;                     // mov ds, ax
                    0x8E; 0xD0;                     // mov ss, ax
                    // Read LAPIC ID
                    0x67; 0xA1; 0x20; 0x00; 0xE0; 0xFE; // mov eax, [0xFEE00020]
                    0xC1; 0xE8; 0x18;               // shr eax, 24
                    // Load per-AP stack
                    0xB9; 0x80; 0x82; 0x00; 0x00;   // mov ecx, 0x8280
                    0x48; 0x8B; 0x24; 0xC1;         // mov rsp, [rcx + rax*8]
                    // Load per-AP context
                    0xB9; 0xC0; 0x82; 0x00; 0x00;   // mov ecx, 0x82C0
                    0x4C; 0x8B; 0x34; 0xC1;         // mov r14, [rcx + rax*8]
                    // Load alloc ptr from context
                    0x4D; 0x8B; 0x26;               // mov r12, [r14]
                    // Increment AP ready counter atomically
                    0xF0; 0x48; 0xFF; 0x04; 0x25; 0x60; 0x82; 0x00; 0x00; // lock inc qword [0x8260]
                    // Load IDTR address and load IDT
                    0xB8; 0x68; 0x82; 0x00; 0x00;   // mov eax, 0x8268
                    0x48; 0x8B; 0x00;               // mov rax, [rax]
                    0x0F; 0x01; 0x18;               // lidt [rax]
                    // Load AP closure address
                    0xB8; 0x58; 0x82; 0x00; 0x00;   // mov eax, 0x8258
                    0x48; 0x8B; 0x18;               // mov rbx, [rax]
                    // Enable interrupts
                    0xFB;                           // sti
                    // Call closure: mov rdi,rbx; mov r11,[rdi+8]; push rbp; mov rbp,rsp; call r11; hlt; jmp
                    0x48; 0x89; 0xDF;               // mov rdi, rbx
                    0x4C; 0x8B; 0x5F; 0x08;         // mov r11, [rdi+8]
                    0x55;                           // push rbp
                    0x48; 0x89; 0xE5;               // mov rbp, rsp
                    0x41; 0xFF; 0xD3;               // call r11
                    0xF4;                           // hlt
                    0xEB; 0xFD |]                   // jmp $-1
    i <- 0
    while i < Array.length code64 do
        ptrWrite8 (0x8080 + i) code64.[i]
        i <- i + 1

    // --- GDT at 0x8200 ---
    // Entry 0: null
    ptrWrite64 0x8200 0
    // Entry 1 (0x08): 32-bit code segment
    ptrWrite8 0x8208 0xFF; ptrWrite8 0x8209 0xFF   // limit 0-15
    ptrWrite8 0x820A 0; ptrWrite8 0x820B 0          // base 0-15
    ptrWrite8 0x820C 0                               // base 16-23
    ptrWrite8 0x820D 0x9A                            // access: present, exec/read
    ptrWrite8 0x820E 0xCF                            // flags: G=1, D=1, limit 16-19=F
    ptrWrite8 0x820F 0                               // base 24-31
    // Entry 2 (0x10): data segment
    ptrWrite8 0x8210 0xFF; ptrWrite8 0x8211 0xFF
    ptrWrite8 0x8212 0; ptrWrite8 0x8213 0
    ptrWrite8 0x8214 0
    ptrWrite8 0x8215 0x92                            // access: present, read/write
    ptrWrite8 0x8216 0xCF
    ptrWrite8 0x8217 0
    // Entries 3-6: null (already zeroed)
    // Entry 7 (0x38): 64-bit code segment
    ptrWrite8 0x8238 0; ptrWrite8 0x8239 0
    ptrWrite8 0x823A 0; ptrWrite8 0x823B 0
    ptrWrite8 0x823C 0
    ptrWrite8 0x823D 0x9A                            // access: present, exec/read
    ptrWrite8 0x823E 0x20                            // flags: L=1 (64-bit), D=0
    ptrWrite8 0x823F 0

    // --- GDT pointer at 0x8240 ---
    ptrWrite16 0x8240 63           // limit (8 entries × 8 - 1)
    ptrWrite32 0x8242 0x8200       // base

let bootAPs () =
    let cr3 = cpuReadCr3 ()
    writeApTrampoline ()

    // Store BSP's CR3 for APs
    ptrWrite64 0x8250 cr3
    // Store AP ready counter = 0
    ptrWrite64 0x8260 0
    // Ensure AP ready flag is clear (APs wait for BSP to signal)
    ptrWrite64 apReadyFlag 0
    // Store IDTR address (same as BSP's: isrStubPage + 256)
    ptrWrite64 0x8268 (isrStubPage + 256)

    // Create AP entry closure and store its address
    let closureAddr = objAddr (fun () -> apEntry ())
    ptrWrite64 0x8258 closureAddr

    // Allocate per-AP stacks and contexts
    let mutable cpu = 1
    while cpu < maxCpus do
        let stack = pageAllocContiguous 4  // 16KB per AP scheduler stack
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
        // Store stack top and context for this AP
        if stack <> 0 then
            ptrWrite64 (0x8280 + cpu * 8) (stack + 4 * 4096)  // stack top
        if ctx <> 0 then
            ptrWrite64 (0x82C0 + cpu * 8) ctx
        cpu <- cpu + 1

    // Send INIT IPI to all APs (broadcast excluding self)
    // ICR format: bits 18-19 = dest shorthand (11=all-excl-self)
    //             bits 10-8 = delivery mode (101=INIT)
    //             bit 14 = level (1=assert)
    ptrWrite32 (lapicBase + 0x300) 0x000C4500
    busyWait 10000000  // ~10ms delay

    // Send first SIPI: vector 0x08 → start addr = 0x8000
    // delivery mode = 110 (Startup), vector = 0x08
    ptrWrite32 (lapicBase + 0x300) 0x000C4608
    busyWait 1000000   // ~200μs delay

    // Send second SIPI (per Intel spec)
    ptrWrite32 (lapicBase + 0x300) 0x000C4608
    busyWait 1000000

    // Wait for APs to report ready
    let mutable ready = ptrRead64 0x8260
    let mutable timeout = 100000000
    while ready < (maxCpus - 1) && timeout > 0 do
        cpuPause ()
        ready <- ptrRead64 0x8260
        timeout <- timeout - 1
    putS "[SMP] "
    putd (ready + 1)
    putS " CPUs online\n"

