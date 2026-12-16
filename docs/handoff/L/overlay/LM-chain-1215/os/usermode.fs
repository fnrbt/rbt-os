[<AutoOpen>]
module Usermode

// ============================================================================
// Ring-3 (user mode) plumbing — experimental
// ----------------------------------------------------------------------------
// Replaces UEFI's GDT with our own that has both kernel and user segments
// plus a TSS, sets up SYSCALL/SYSRET MSRs, and runs a hand-written ring-3
// blob that issues SYSCALLs.
//
// GDT layout (chosen so SYSCALL/SYSRET selectors line up):
//   0x00  null
//   0x08  kernel CS  (64-bit code, DPL=0)
//   0x10  kernel SS  (data,        DPL=0)
//   0x18  user   SS  (data,        DPL=3)
//   0x20  user   CS  (64-bit code, DPL=3)
//   0x28  TSS (16 bytes — fills slots 5 and 6)
//
// STAR MSR:
//   bits[47:32] = 0x08  → SYSCALL CS=0x08, SS=0x10
//   bits[63:48] = 0x13  → SYSRET CS=0x13+16=0x23, SS=0x13+8=0x1B (RPL 3
//                         on AMD too, which doesn't force SS.RPL=3)
// ============================================================================

// Local MSR numbers — kept independent so usermode.fs can be compiled before vmx.fs.
let IA32_EFER_UM       = 0xC0000080
let IA32_STAR          = 0xC0000081
let IA32_LSTAR         = 0xC0000082
let IA32_FMASK         = 0xC0000084
let IA32_KERNEL_GS_BASE = 0xC0000102

let EFER_SCE_BIT = 1   // bit 0: System Call Extensions

// Allocated at init
let mutable umCtrlPage      = 0   // control + GDT + TSS + stubs + slots
// (per isolated proc now: ICB field) let mutable umKernelStack   = 0   // kernel stack for SYSCALL/ISR (lowest usable byte)
// (per isolated proc now: ICB field) let mutable umKStackGuard   = 0   // canary page directly below umKernelStack
// (per isolated proc now: ICB field) let mutable umUserCodePage  = 0   // user-mapped page holding ring-3 code
// (per isolated proc now: ICB field) let mutable umUserStackPage = 0   // user-mapped page for ring-3 stack

// Offsets within umCtrlPage
let umOff_Gdt          = 0      // 64 bytes
let umOff_Tss          = 128    // 104 bytes
let umOff_Gdtr         = 256    // 10 bytes (limit:2 + base:8)
let umOff_SyscallSavedRsp = 272 // 8 bytes: user RSP stashed by syscall stub
let umOff_KernelRsp    = 280    // 8 bytes: kernel RSP to use in syscall handler
let umOff_UserRip      = 288    // 8 bytes
let umOff_UserRsp      = 296    // 8 bytes
let umOff_SyscallCount = 304    // 8 bytes: counts handled syscalls
let umOff_LastSyscall  = 312    // 8 bytes: last RAX seen
let umOff_LastArg      = 320    // 8 bytes: last RDI seen
let umOff_KernelCr3    = 328    // 8 bytes: kernel's original CR3 (for return path)
let umOff_DrainBase    = 336    // 8 bytes: base addr the drain syscall (rdi=0xFF) reads from

// State captured by SYSCALL stub before calling F# dispatch.
// Args: SyscallArg0/Arg1 reuse LastSyscall/LastArg (=312/320, written by stub).
// Return: dispatcher writes here; stub puts it in RAX.
// SavedUserRsp reuses umOff_SyscallSavedRsp (=272).
let umOff_KernelR14    = 344    // kernel R14 (ctx ptr) — set at init
let umOff_KernelR12    = 352    // kernel R12 (alloc ptr cache) — set at init
let umOff_SyscallReturn   = 360
let umOff_MidLine = 1264        // 1 = ring 3's last putc wasn't a newline
let umOff_DispatchClosure = 368  // closure ptr for the F# dispatcher
let umOff_SavedUserRcx    = 376  // user RIP (hardware put it in RCX on SYSCALL)
let umOff_SavedUserR11    = 384  // user RFLAGS (hardware put it in R11 on SYSCALL)
let umOff_SavedUserRsi    = 392
let umOff_SavedUserRdi    = 400
let umOff_SavedUserR8     = 408
let umOff_SavedUserR9     = 416
let umOff_SavedUserR14    = 424
let umOff_SavedUserR12    = 432
let umOff_SavedUserRbx    = 440
let umOff_SavedUserRbp    = 448
let umOff_SavedUserR13    = 456
let umOff_SavedUserR15    = 464
let umOff_TimerClosure    = 472  // closure ptr for the timer-preempt F# entry
let umOff_PreemptCount    = 480  // counts timer preemptions of the isolated proc
let umOff_FxArea          = 488  // isolated proc's FXSAVE/XSAVE area (see umFxInit)

// Raw-bytes regions. SyscallStub grew past 256B once it saves the full
// register set, so the layout is re-packed tighter.
let umOff_SyscallStub  = 512    // raw bytes (~290B, slot 320B)
let umOff_ReloadStub   = 832    // raw bytes
let umOff_IretStub     = 896    // raw bytes
let umOff_PfStub       = 960    // raw bytes — #PF handler
// Timer ISR lives at 2560 (past the fake closures): the full-save version
// is ~330 bytes and no longer fits in the old 1024..1279 slot.
let umOff_TimerStub    = 2560   // raw bytes — ring-3-aware LAPIC timer ISR

// Isolated-proc full register save area + scheduler save areas. The trampoline
// (umOff_TrampStub) restores from Ring3State and IRETQs; yield/timer save into
// Ring3State and processSwitch back to the dispatcher.
let umOff_Ring3State    = 1280   // 168-byte register state (see r3* offsets below)
let umOff_Ring3ProcSave = 1448   // 24 bytes: processSwitch load-area, constant → trampoline stack
let umOff_DispatchSave  = 1472   // 24 bytes: processSwitch save-area for the dispatcher
let umOff_DummySave     = 1496   // 24 bytes: throwaway save-area for the one-way switch back
let umOff_TrampStub     = 1536   // raw bytes: ring-3 dispatch trampoline (~220B)

let umOff_ReloadCl     = 2048   // fake closure (16 bytes)
let umOff_IretCl       = 2080   // fake closure (16 bytes)

// Field offsets within the Ring3State region.
let r3RAX = 0
let r3RBX = 8
let r3RCX = 16
let r3RDX = 24
let r3RSI = 32
let r3RDI = 40
let r3RBP = 48
let r3RSP = 56
let r3R8  = 64
let r3R9  = 72
let r3R10 = 80
let r3R11 = 88
let r3R12 = 96
let r3R13 = 104
let r3R14 = 112
let r3R15 = 120
let r3RIP = 128
let r3RFLAGS = 136
let r3CS = 144
let r3SS = 152
let r3CR3 = 160

// ----------------------------------------------------------------------------
// Isolated procs: each has its own control block (ICB, one page laid out
// like the boot ctrl page: Ring3State, SYSCALL scratch slots, its own
// syscall / timer / trampoline stubs, processSwitch save areas, XSAVE area
// pointer) plus the per-proc fields below. umAddr resolves against the ICB
// current on this CPU: umCurTable[lapic id] (a page, out of heap), set by
// the host proc before each dispatch. Before the table exists (boot) it is
// the boot ctrl page (GDT/TSS of the BSP, boot-only stubs).
// ----------------------------------------------------------------------------
let mutable umCurTable = 0      // page: 8 bytes per LAPIC id -> current ICB
let mutable umTssTable = 0      // page: 8 bytes per LAPIC id -> that CPU's TSS

let umCur () : int =
    if umCurTable = 0 then umCtrlPage
    else
        let c = ptrRead64 (umCurTable + getLapicId () * 8)
        if c = 0 then umCtrlPage else c

let umCurSet (icb: int) =
    if umCurTable <> 0 then ptrWrite64 (umCurTable + getLapicId () * 8) icb

let umAddr (off: int) = umCur () + off

// per-proc ICB fields (the 1024..1279 hole of the ctrl page layout)
let icbUserPml4 = 1024
let icbUserCodeVa = 1032
let icbUserStackVa = 1040
let icbIpcPhys = 1048
let icbTrampPage = 1056
let icbKStackLow = 1064
let icbKStackGuard = 1072
let icbSleepUntil = 1080
let icbUserCr3 = 1088
let icbHostTurns = 1096
let icbUserCodePage = 1104
let icbUserStackPage = 1112
let icbExitCode = 1120
let icbState = 1128       // 0 = free, 1 = running, 2 = dead
let icbSeed = 1136
let icbHostPid = 1144
let icbIndex = 1152
// 1160: last counter value (the r3multi monitor)
let icbFaultVec = 1168     // 1 + vector of the CPU exception that killed it (0 = none)
let icbFaultErr = 1176
let icbFaultRip = 1184
let icbFaultCr2 = 1192
// 1200..1263: ring handles 0..7 (ring addresses, 0 = unset). Ring 3 names
// rings only by these small ints, never by address. The rings stay owned by
// whoever made them (the ICB only borrows them).
let icbHandles = 1200
let umHandleMax = 8
let icbGet (off: int) : int = ptrRead64 (umAddr off)
let icbSet (off: int) (v: int) = ptrWrite64 (umAddr off) v
let icbRead (icb: int) (off: int) : int = ptrRead64 (icb + off)

// Kernel stack for the SYSCALL path and ring3->ring0 interrupts (TSS.RSP0).
// F# frames here are >= 4 KiB each and the syscall path nests 3-4 of them, so
// one page overflowed downward into whatever page lay below (it used to be
// ctrlPage, and below that the framebuffer). 32 pages + one canary page below
// that is checked after every dispatch (we can't unmap it: the kernel half
// shares UEFI's identity map, which uses large pages).
let umKStackPages = 32
let umKStackCanary = (0x5AFEC0DE <<< 32) ||| 0x0DDBA11
let umKStackTop () = (icbGet icbKStackLow) + umKStackPages * 4096 - 16
let mutable umKStackHigh = 0       // deepest use seen so far (bytes)
let mutable umKStackOverflowed = 0

// Fill guard page + stack with the canary so umKStackCheck can measure depth.
let umKStackFill () =
    let lim = (icbGet icbKStackLow) + umKStackPages * 4096
    let mutable a = (icbGet icbKStackGuard)
    while a < lim do
        ptrWrite64 a umKStackCanary
        a <- a + 8

// Lowest address whose canary was overwritten (= lim if untouched).
let umKStackLowest () : int =
    let lim = (icbGet icbKStackLow) + umKStackPages * 4096
    let mutable a = (icbGet icbKStackGuard)
    let mutable found = lim
    while a < lim do
        if ptrRead64 a <> umKStackCanary then
            found <- a
            a <- lim
        else
            a <- a + 8
    found

let umKStackReportOverflow () =
    if umKStackOverflowed = 0 then
        umKStackOverflowed <- 1
        putS "[UM] KSTACK OVERFLOW: syscall/ISR stack ran into its guard page\n"
        kernelPanic "SYSCALL/ISR kernel stack overflow (canary page overwritten)"

let umKStackCheck () =
    if (icbGet icbKStackGuard) <> 0 then
        let low = umKStackLowest ()
        let used = (icbGet icbKStackLow) + umKStackPages * 4096 - low
        if used > umKStackHigh then
            umKStackHigh <- used
            putS "[UM] kstack high-water="
            putd used
            putS " of "
            putd (umKStackPages * 4096)
            putS " bytes\n"
        if low < (icbGet icbKStackLow) then umKStackReportOverflow ()

let umLog (msg: string) =
    putS msg

// --- GDT/TSS construction ---

// Access bytes have the accessed bit (bit 0) preset: loading a selector
// otherwise makes the CPU write it into the GDT, which real CPUs / KVM do
// strictly (track H: #GP 0x18 at the trampoline's iretq under KVM).
let umBuildGdt () =
    let g = umAddr umOff_Gdt
    // zero everything
    let mutable i = 0
    while i < 64 do
        ptrWrite8 (g + i) 0
        i <- i + 1

    // 0x08: kernel CS (64-bit code, DPL=0)
    //   limit=0xFFFFF, base=0, access=0x9A, flags=G|L|limit_hi(0xF) = 0xAF
    ptrWrite16 (g + 8) 0xFFFF
    ptrWrite8  (g + 13) 0x9B
    ptrWrite8  (g + 14) 0xAF

    // 0x10: kernel SS (data, DPL=0)
    //   access=0x92, flags=G|D|limit_hi(0xF) = 0xCF
    ptrWrite16 (g + 16) 0xFFFF
    ptrWrite8  (g + 21) 0x93
    ptrWrite8  (g + 22) 0xCF

    // 0x18: user SS (data, DPL=3) — access=0xF2
    ptrWrite16 (g + 24) 0xFFFF
    ptrWrite8  (g + 29) 0xF3
    ptrWrite8  (g + 30) 0xCF

    // 0x20: user CS (64-bit code, DPL=3) — access=0xFA, flags=0xAF
    ptrWrite16 (g + 32) 0xFFFF
    ptrWrite8  (g + 37) 0xFB
    ptrWrite8  (g + 38) 0xAF

    // 0x28: TSS descriptor (16 bytes, fills slots 5 and 6)
    let tssAddr = umAddr umOff_Tss
    ptrWrite16 (g + 40) 103                       // limit (TSS size - 1)
    ptrWrite16 (g + 42) (tssAddr &&& 0xFFFF)      // base 15:0
    ptrWrite8  (g + 44) ((tssAddr >>> 16) &&& 0xFF)  // base 23:16
    ptrWrite8  (g + 45) 0x89                      // type=9 (avail 64-bit TSS), DPL=0, P=1
    ptrWrite8  (g + 46) 0                         // flags=0, limit_hi=0
    ptrWrite8  (g + 47) ((tssAddr >>> 24) &&& 0xFF)  // base 31:24
    ptrWrite32 (g + 48) ((tssAddr >>> 32) &&& 0xFFFFFFFF)  // base 63:32
    ptrWrite32 (g + 52) 0

let umBuildTss () =
    let t = umAddr umOff_Tss
    let mutable i = 0
    while i < 104 do
        ptrWrite8 (t + i) 0
        i <- i + 1
    // RSP0 at offset +4 — kernel stack top for ring 3 → ring 0 (interrupt) transitions
    let kStackTop = umKStackTop ()
    ptrWrite64 (t + 4) kStackTop
    // IO map base offset at +102 = size of TSS → no IO bitmap
    ptrWrite16 (t + 102) 104

let umBuildGdtr () =
    let p = umAddr umOff_Gdtr
    ptrWrite16 p 63                                // limit (8 entries * 8 - 1)
    ptrWrite64 (p + 2) (umAddr umOff_Gdt)

// --- Raw-bytes stubs ---
// Helper to write a byte sequence at a target address.
let umEmit (target: int) (bytes: int[]) =
    let mutable i = 0
    while i < Array.length bytes do
        ptrWrite8 (target + i) bytes.[i]
        i <- i + 1

let umEmitImm64 (target: int) (value: int) =
    ptrWrite8 target (value &&& 0xFF)
    ptrWrite8 (target + 1) ((value >>> 8) &&& 0xFF)
    ptrWrite8 (target + 2) ((value >>> 16) &&& 0xFF)
    ptrWrite8 (target + 3) ((value >>> 24) &&& 0xFF)
    ptrWrite8 (target + 4) ((value >>> 32) &&& 0xFF)
    ptrWrite8 (target + 5) ((value >>> 40) &&& 0xFF)
    ptrWrite8 (target + 6) ((value >>> 48) &&& 0xFF)
    ptrWrite8 (target + 7) ((value >>> 56) &&& 0xFF)

// Reload-GDT stub: load GDTR, refresh data segments, far-return to caller with new CS=0x08.
//   Entry: standard System-V (RDI = closure ptr, ignored). Interrupts assumed disabled by caller.
//   Sequence:
//     movabs rax, <gdtr_addr>         ; 48 B8 + imm64
//     lgdt   [rax]                    ; 0F 01 10
//     mov    eax, 0x10                ; B8 10 00 00 00
//     mov    ds, ax                   ; 8E D8
//     mov    es, ax                   ; 8E C0
//     mov    ss, ax                   ; 8E D0
//     xor    eax, eax                 ; 31 C0
//     mov    fs, ax                   ; 8E E0
//     mov    gs, ax                   ; 8E E8
//     pop    rax                      ; 58  (return addr)
//     push   0x08                     ; 6A 08
//     push   rax                      ; 50
//     lretq                           ; 48 CB
let umBuildReloadStub () =
    let s = umAddr umOff_ReloadStub
    let gdtrAddr = umAddr umOff_Gdtr
    // movabs rax, gdtrAddr
    umEmit s [| 0x48; 0xB8 |]
    umEmitImm64 (s + 2) gdtrAddr
    // lgdt [rax]; mov eax,0x10; data seg reloads; xor eax,eax; fs/gs; lretq dance
    umEmit (s + 10) [|
        0x0F; 0x01; 0x10                              // lgdt [rax]
        0xB8; 0x10; 0x00; 0x00; 0x00                  // mov eax, 0x10
        0x8E; 0xD8                                    // mov ds, ax
        0x8E; 0xC0                                    // mov es, ax
        0x8E; 0xD0                                    // mov ss, ax
        0x31; 0xC0                                    // xor eax, eax
        0x8E; 0xE0                                    // mov fs, ax
        0x8E; 0xE8                                    // mov gs, ax
        0x58                                          // pop rax
        0x6A; 0x08                                    // push 0x08
        0x50                                          // push rax
        0x48; 0xCB                                    // lretq
    |]

// ============================================================================
// SYSCALL dispatch (F#)
// ----------------------------------------------------------------------------
// The SYSCALL stub saves user state, restores kernel R14/R12, then invokes
// the closure stored at umOff_DispatchClosure. The closure reads its args
// from the LastSyscall/LastArg slots and writes its return value to the
// SyscallReturn slot. New syscalls are added here, not in raw asm.
//
// The dispatcher MUST NOT allocate (no heap allocs in the closure body),
// because we still run on the user stack and the kernel safepoint/stackmap
// machinery isn't set up for this call frame.
// ============================================================================

let mutable umDispatchClosure : unit -> unit = fun () -> ()

// Drain helper — kept as a top-level function so its compiled control flow
// doesn't bleed into umDispatch's frame.
let umDrainSharedRegion () : unit =
    let mutable p = ptrRead64 (umAddr umOff_DrainBase)
    let mutable c = ptrRead8 p
    while c <> 0 do
        putcSerial c
        p <- p + 1
        c <- ptrRead8 p

// Slot holding the active isolated proc's CR3 (= its user PML4 phys addr).
// (per isolated proc now: ICB field) let mutable umActiveUserCr3 = 0

// Scratch stack page for the ring-3 dispatch trampoline. Allocated in
// usermodeInit (before umBuildTrampStub, which embeds an address into it).
// (per isolated proc now: ICB field) let mutable umTrampStackPage = 0

// --- Isolated-proc state capture (yield path) ---
// The SYSCALL stub saved the full user register set into ctrlPage slots.
// These helpers copy that into Ring3State in the layout the trampoline reads.
// Split into small chunks so no single F# function has a long bind chain
// (fsc's CpsEmit recursion overflows on long sequences).

let umSaveYieldGprs1 () =
    let st = umAddr umOff_Ring3State
    ptrWrite64 (st + r3RAX) 0   // syscall return value (yield returns 0)
    ptrWrite64 (st + r3RBX) (ptrRead64 (umAddr umOff_SavedUserRbx))
    ptrWrite64 (st + r3RCX) (ptrRead64 (umAddr umOff_SavedUserRcx))
    ptrWrite64 (st + r3RDX) 0   // RDX clobbered across syscall — don't care
    ptrWrite64 (st + r3RSI) (ptrRead64 (umAddr umOff_SavedUserRsi))
    ptrWrite64 (st + r3RDI) (ptrRead64 (umAddr umOff_SavedUserRdi))
    ptrWrite64 (st + r3RBP) (ptrRead64 (umAddr umOff_SavedUserRbp))

let umSaveYieldGprs2 () =
    let st = umAddr umOff_Ring3State
    ptrWrite64 (st + r3RSP) (ptrRead64 (umAddr umOff_SyscallSavedRsp))
    ptrWrite64 (st + r3R8)  (ptrRead64 (umAddr umOff_SavedUserR8))
    ptrWrite64 (st + r3R9)  (ptrRead64 (umAddr umOff_SavedUserR9))
    ptrWrite64 (st + r3R10) 0   // R10 clobbered across syscall
    ptrWrite64 (st + r3R11) (ptrRead64 (umAddr umOff_SavedUserR11))
    ptrWrite64 (st + r3R12) (ptrRead64 (umAddr umOff_SavedUserR12))

let umSaveYieldGprs3 () =
    let st = umAddr umOff_Ring3State
    ptrWrite64 (st + r3R13) (ptrRead64 (umAddr umOff_SavedUserR13))
    ptrWrite64 (st + r3R14) (ptrRead64 (umAddr umOff_SavedUserR14))
    ptrWrite64 (st + r3R15) (ptrRead64 (umAddr umOff_SavedUserR15))
    ptrWrite64 (st + r3RIP) (ptrRead64 (umAddr umOff_SavedUserRcx))    // SYSCALL put user RIP in RCX
    ptrWrite64 (st + r3RFLAGS) (ptrRead64 (umAddr umOff_SavedUserR11)) // ...and user RFLAGS in R11

let umSaveYieldFrame () =
    let st = umAddr umOff_Ring3State
    ptrWrite64 (st + r3CS) 0x23
    ptrWrite64 (st + r3SS) 0x1B
    ptrWrite64 (st + r3CR3) (icbGet icbUserCr3)

let umSaveYieldState () =
    umSaveYieldGprs1 ()
    umSaveYieldGprs2 ()
    umSaveYieldGprs3 ()
    umSaveYieldFrame ()

// yield: capture full ring-3 state into Ring3State (from the SYSCALL stub's
// saved slots), switch to kernel CR3, then one-way processSwitch back to the
// dispatcher. Does not return here — the dispatcher re-dispatches us later
// through the trampoline, which restores Ring3State and IRETQs into ring 3.
let umYield () : unit =
    umSaveYieldState ()
    cpuWriteCr3 (ptrRead64 (umAddr umOff_KernelCr3))
    processSwitch (umAddr umOff_DummySave) (umAddr umOff_DispatchSave) (ctxSelfAddr ())

// Each syscall path is its own top-level helper to keep umDispatch's control
// flow flat. Combining the branches in-line hits the same codegen quirk that
// extracting the drain loop fixed earlier.
let umDispatchPutcOrDrain () : unit =
    let arg = ptrRead64 (umAddr umOff_LastArg)
    if arg = 0xFF then
        umDrainSharedRegion ()
    else
        putcSerial arg
        let ml = if arg = 10 then 0 else 1
        ptrWrite64 (umAddr umOff_MidLine) ml

// Sleep syscall (rax = 0x61, rdi = microseconds): note the wake time and
// yield; the host proc then blocks on the timer (umHostSleep) instead of
// re-dispatching ring 3, so the CPU can idle.
// (per isolated proc now: ICB field) let mutable umSleepUntil = 0

let umSleepSyscall () : unit =
    let us = ptrRead64 (umAddr umOff_LastArg)
    let t = if us > 0 then us else 1
    icbSet icbSleepUntil (cpuRdtsc () + t * tscPerUs)
    umYield ()

// Ring syscalls. rdi = handle | (value << 8):
//   0x62 ring write: rax = 1 if queued, 0 if full or a bad handle
//   0x63 ring read:  rax = the value, or -1 if empty or a bad handle
let umHandleRing (h: int) : int =
    if h >= 0 && h < umHandleMax then icbGet (icbHandles + h * 8) else 0

let umRingWriteSys () : unit =
    let arg = ptrRead64 (umAddr umOff_LastArg)
    let rb = umHandleRing (arg &&& 0xFF)
    let v = (arg >>> 8) &&& 0x7FFFFFFF
    let r = if rb = 0 then 0 else ringTryWrite rb v
    ptrWrite64 (umAddr umOff_SyscallReturn) r

let umRingReadSys () : unit =
    let arg = ptrRead64 (umAddr umOff_LastArg)
    let rb = umHandleRing arg
    let r = if rb = 0 then -1 else ringTryRead rb
    ptrWrite64 (umAddr umOff_SyscallReturn) r

let umDispatchRing2 (rax: int) : unit =
    if rax = 0x63 then umRingReadSys ()
    else umDispatchPutcOrDrain ()

let umDispatchRing (rax: int) : unit =
    if rax = 0x62 then umRingWriteSys ()
    else umDispatchRing2 rax

let umDispatchOther () : unit =
    let rax = ptrRead64 (umAddr umOff_LastSyscall)
    if rax = 0x61 then umSleepSyscall ()
    else umDispatchRing rax

let umDispatch () : unit =
    // default result; a handler may overwrite it (yield never returns here)
    ptrWrite64 (umAddr umOff_SyscallReturn) 0
    let rax = ptrRead64 (umAddr umOff_LastSyscall)
    if rax = 0x60 then
        umYield ()
    else
        umDispatchOther ()

// Timer preemption of the isolated proc: the timer ISR has already saved the
// full ring-3 register state into Ring3State and switched to the kernel CR3,
// stack and ctx. One-way switch back to the host proc, like umYield.
let mutable umTimerClosure : unit -> unit = fun () -> ()
let umTimerPreempt () : unit =
    let n = ptrRead64 (umAddr umOff_PreemptCount)
    ptrWrite64 (umAddr umOff_PreemptCount) (n + 1)
    processSwitch (umAddr umOff_DummySave) (umAddr umOff_DispatchSave) (ctxSelfAddr ())

// The two F# entry closures are made once, in PID 0's boot heap (never
// collected, so their addresses are stable), and their raw addresses are
// copied into every ICB.
let mutable umTimerClosureAddr = 0
let mutable umDispatchClosureAddr = 0

let umInstallDispatch () =
    if umTimerClosureAddr = 0 then
        umTimerClosure <- fun () -> umTimerPreempt ()
        umTimerClosureAddr <- objAddr umTimerClosure
        umDispatchClosure <- fun () -> umDispatch ()
        umDispatchClosureAddr <- objAddr umDispatchClosure
    // closure-call ABI: RDI = closure, call [closure+8]
    ptrWrite64 (umAddr umOff_TimerClosure) umTimerClosureAddr
    ptrWrite64 (umAddr umOff_DispatchClosure) umDispatchClosureAddr

// SYSCALL entry stub — calls into the F# dispatcher.
//
// On entry: RAX=syscall#, RDI=arg, RCX=user RIP, R11=user RFLAGS,
//           RSP=user RSP, CS=0x08, SS=0x10. IF cleared by FMASK.
//
// We stash user state in ctrlPage slots, restore kernel R14/R12 (so F# can
// run), invoke the dispatch closure (closure-call ABI: RDI=closure ptr, call
// [closure+8]), then restore user state and SYSRETQ.
//
// Stack: we stay on the user stack throughout. F# dispatcher MUST be small
// (no allocs, no nested calls into safepoint-heavy F#). Real kernel-stack
// switching comes when we add yield.
//
// All slot references go through R10 = umCtrlPage. Each ld/st is REX.W +
// opcode + ModRM (mod=10, reg=src, rm=010 for R10) + disp32 = 7 bytes.
// ----------------------------------------------------------------------------
// x87/SSE(/AVX) state of the isolated proc. Ring-3 C code uses XMM registers
// freely, and kernel code run while ring 3 is switched out uses them too (fsc
// float ops use XMM0/1; other native procs and C/crypto may use more). So the
// timer-preempt and SYSCALL entries save the state into a per-proc area
// (out of heap, page-aligned) and the trampoline / SYSRET path restore it.
// Eager save, no CR0.TS lazy switching. FXSAVE64 (512 B) unless CR4.OSXSAVE
// is on, then XSAVE64 with all XCR0 components, area sized from CPUID 0xD.
// Every save/restore clobbers RCX (+ RAX/RDX for XSAVE): call sites only
// emit them where those are already saved or dead.
// ----------------------------------------------------------------------------
let mutable umFxMode = 0     // 1 = FXSAVE64, 2 = XSAVE64, 0 = off (test knob)
let mutable umFxSize = 0
let mutable umFxArea = 0
let mutable umXsaveSizeStub = 0
let mutable umXmmTest = 0    // fw_cfg opt/fsc/xmmtest present (1 or 2)

// CPUID.(EAX=0xD, ECX=0).EBX: XSAVE area size for the components in XCR0.
// The cpuCpuid intrinsic returns ECX only and leaves the subleaf unset.
let umXsaveSize () : int =
    if umXsaveSizeStub = 0 then
        let pg = pageAllocContiguous 1
        ptrWrite64 pg 0
        ptrWrite64 (pg + 8) (pg + 16)
        // push rbx ; mov eax,0xD ; xor ecx,ecx ; cpuid ; mov eax,ebx ; pop rbx ; ret
        umEmit (pg + 16) [| 0x53; 0xB8; 0x0D; 0; 0; 0; 0x31; 0xC9; 0x0F; 0xA2;
                            0x89; 0xD8; 0x5B; 0xC3 |]
        umXsaveSizeStub <- pg
    callClosure1 umXsaveSizeStub 0

// ----------------------------------------------------------------------------
// Hardening: EFER.NXE (user data/stack mapped no-execute), CR4.SMEP (the
// kernel never executes user pages) and CR4.SMAP (nor reads/writes them:
// the kernel reaches ring-3 memory only through its own supervisor
// identity mapping of the physical pages, so no STAC/CLAC is needed).
// Detected once on the BSP (raw CPUID stubs, the intrinsic can't set the
// subleaf / return EBX), applied on every CPU in umSyscallMsrs.
// ----------------------------------------------------------------------------
let mutable umNxBit = 0          // PTE bit 63 when EFER.NXE is on, else 0
let mutable umCr4Harden = 0      // SMEP (bit 20) | SMAP (bit 21), as supported
let mutable umNxOk = 0

// closure-shaped raw stub: push rbx ; mov eax, leaf ; xor ecx,ecx ; cpuid ;
// mov eax, <ebx|edx> ; pop rbx ; ret
let umCpuidStub (leaf: int) (movEax: int) : int =
    let pg = pageAllocContiguous 1
    if pg <> 0 then
        ptrWrite64 pg 0
        ptrWrite64 (pg + 8) (pg + 16)
        umEmit (pg + 16) [| 0x53; 0xB8; 0; 0; 0; 0; 0x31; 0xC9; 0x0F; 0xA2;
                            0x89; movEax; 0x5B; 0xC3 |]
        ptrWrite32 (pg + 18) leaf
    pg

let umHardenDetect () =
    let ext = umCpuidStub 0x80000000 0xC0
    let maxExt = if ext <> 0 then callClosure1 ext 0 &&& 0xFFFFFFFF else 0
    let s81 = umCpuidStub 0x80000001 0xD0
    let edx81 = if s81 <> 0 && maxExt >= 0x80000001 then callClosure1 s81 0 else 0
    umNxOk <- (edx81 >>> 20) &&& 1
    let s7 = umCpuidStub 7 0xD8
    let ebx7 = if s7 <> 0 then callClosure1 s7 0 else 0
    let smep = (ebx7 >>> 7) &&& 1
    let smap = (ebx7 >>> 20) &&& 1
    let off = fwcfgFind "opt/fsc/nohardening"
    if off = 0 then
        umCr4Harden <- (smep <<< 20) ||| (smap <<< 21)
        if umNxOk = 1 then umNxBit <- 1 <<< 63
    putS "[UM] hardening: nx="
    putd ((umNxBit >>> 63) &&& 1)
    putS " smep="
    putd ((umCr4Harden >>> 20) &&& 1)
    putS " smap="
    putd ((umCr4Harden >>> 21) &&& 1)
    nl ()

let umHardenCpu () =
    if umNxBit <> 0 then
        let efer = cpuReadMsr 0xC0000080
        cpuWriteMsr 0xC0000080 (efer ||| 0x800)
    if umCr4Harden <> 0 then cpuWriteCr4 (cpuReadCr4 () ||| umCr4Harden)

let umFxInit () =
    let cr0 = cpuReadCr0 ()
    // EM or TS set: every SSE instruction (and FXSAVE) would fault
    if (cr0 &&& 0xC) <> 0 then cpuWriteCr0 ((cr0 &&& ~~~0xC) ||| 2)
    let cr4 = cpuReadCr4 ()
    // OSFXSR | OSXMMEXCPT (UEFI already sets them; APs copy the BSP's CR4)
    if (cr4 &&& 0x600) <> 0x600 then cpuWriteCr4 (cr4 ||| 0x600)
    let osx = (cpuReadCr4 () >>> 18) &&& 1
    let mode = if osx = 1 then 2 else 1
    let xs = if osx = 1 then umXsaveSize () else 0
    let size = if xs > 512 then xs else 512
    umFxSize <- size
    umFxMode <- mode
    // opt/fsc/xmmtest=<n>: n ring-3 SIMD checkers (see umXmmTestStart);
    // opt/fsc/xmmnosave: no save/restore, to prove the test catches it
    let key = fwcfgFind "opt/fsc/xmmtest"
    if key <> 0 then
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        let n = if d >= 1 && d <= 8 then d else 1
        umXmmTest <- n
    if fwcfgFind "opt/fsc/xmmnosave" <> 0 then umFxMode <- 0
    umLog "[UM] simd state: mode="
    putd umFxMode
    putS " size="
    putd size
    nl ()

// A fresh state area for one isolated proc (out of heap, page-aligned):
// FCW = 0x037F, MXCSR = 0x1F80 (all exceptions masked); XSAVE header
// XSTATE_BV = 0 -> everything else at its init value.
let umFxAreaNew () : int =
    let pages = (umFxSize + 4095) / 4096
    let a = pageAllocContiguous pages
    if a <> 0 then
        memzero a (pages * 4096)
        ptrWrite16 (a + 0) 0x037F
        ptrWrite32 (a + 24) 0x1F80
    a

// [or eax,-1 ; or edx,-1] ; fxsave64/fxrstor64/xsave64/xrstor64 [rcx]
let umEmitFxOp (p0: int) (restore: int) : int =
    let mutable p = p0
    if umFxMode = 2 then
        umEmit p [| 0x83; 0xC8; 0xFF; 0x83; 0xCA; 0xFF |]; p <- p + 6
    // modrm /0 fxsave, /1 fxrstor, /4 xsave, /5 xrstor ; base rcx
    let xs = if umFxMode = 2 then 4 else 0
    let ext = xs + restore
    umEmit p [| 0x48; 0x0F; 0xAE |]; p <- p + 3
    ptrWrite8 p ((ext <<< 3) ||| 1)
    p + 1

// movabs rcx, area ; op
let umEmitFx (p0: int) (restore: int) : int =
    if umFxMode = 0 then p0
    else
        umEmit p0 [| 0x48; 0xB9 |]
        umEmitImm64 (p0 + 2) umFxArea
        umEmitFxOp (p0 + 10) restore

// mov rcx, [r10 + umOff_FxArea] ; op   (syscall stub: R10 = ctrl page, 3 B shorter)
let umEmitFxR10 (p0: int) (restore: int) : int =
    if umFxMode = 0 then p0
    else
        umEmit p0 [| 0x49; 0x8B; 0x8A |]
        ptrWrite32 (p0 + 3) umOff_FxArea
        umEmitFxOp (p0 + 7) restore

// panic if an emitted stub ran past its slot in the ctrl page
let umStubFits (name: string) (endP: int) (limitOff: int) =
    if endP > umAddr limitOff then
        putS "[UM] stub overflows its slot: "
        putS name
        nl ()
        kernelPanic "usermode stub overflow"

let umBuildSyscallStub () =
    let s = umAddr umOff_SyscallStub
    let ctrlPage = umCur ()

    // Emit `mov [r10+disp32], <reg>` (REX.W store). regCode 0..7 = RAX..RDI,
    // 8..15 = R8..R15 (REX.R). Returns next byte addr.
    let storeViaR10 (p: int) (disp: int) (regCode: int) : int =
        let rex = 0x49 ||| (if regCode >= 8 then 0x04 else 0)
        let modrm = 0x82 ||| ((regCode &&& 7) <<< 3)
        ptrWrite8 p rex
        ptrWrite8 (p + 1) 0x89
        ptrWrite8 (p + 2) modrm
        ptrWrite8 (p + 3) (disp &&& 0xFF)
        ptrWrite8 (p + 4) ((disp >>> 8) &&& 0xFF)
        ptrWrite8 (p + 5) ((disp >>> 16) &&& 0xFF)
        ptrWrite8 (p + 6) ((disp >>> 24) &&& 0xFF)
        p + 7
    // Emit `mov <reg>, [r10+disp32]` (REX.W load).
    let loadViaR10 (p: int) (regCode: int) (disp: int) : int =
        let rex = 0x49 ||| (if regCode >= 8 then 0x04 else 0)
        let modrm = 0x82 ||| ((regCode &&& 7) <<< 3)
        ptrWrite8 p rex
        ptrWrite8 (p + 1) 0x8B
        ptrWrite8 (p + 2) modrm
        ptrWrite8 (p + 3) (disp &&& 0xFF)
        ptrWrite8 (p + 4) ((disp >>> 8) &&& 0xFF)
        ptrWrite8 (p + 5) ((disp >>> 16) &&& 0xFF)
        ptrWrite8 (p + 6) ((disp >>> 24) &&& 0xFF)
        p + 7

    let RAX = 0
    let RCX = 1
    let RDX = 2
    let RBX = 3
    let RBP = 5
    let RSI = 6
    let RDI = 7
    let R8  = 8
    let R9  = 9
    let R11 = 11
    let R12 = 12
    let R13 = 13
    let R14 = 14
    let R15 = 15
    let RSP_ = 4    // RSP is reg #4 in encoding (special — but ok for reg field)

    let mutable p = s
    // movabs r10, ctrlPage                                ; 49 BA + imm64
    umEmit p [| 0x49; 0xBA |]; umEmitImm64 (p + 2) ctrlPage; p <- p + 10

    // Save user regs to slots. We save ALL of RBX/RBP/R13/R15 too (the
    // callee-saved set) because the yield path captures the full register
    // state for later trampoline restore — it can't rely on F# preserving
    // them through the dispatch call.
    p <- storeViaR10 p umOff_SyscallSavedRsp RSP_
    p <- storeViaR10 p umOff_SavedUserRcx RCX
    p <- storeViaR10 p umOff_SavedUserR11 R11
    p <- storeViaR10 p umOff_SavedUserRsi RSI
    p <- storeViaR10 p umOff_SavedUserRdi RDI
    p <- storeViaR10 p umOff_SavedUserR8  R8
    p <- storeViaR10 p umOff_SavedUserR9  R9
    p <- storeViaR10 p umOff_SavedUserR14 R14
    p <- storeViaR10 p umOff_SavedUserR12 R12
    p <- storeViaR10 p umOff_SavedUserRbx RBX
    p <- storeViaR10 p umOff_SavedUserRbp RBP
    p <- storeViaR10 p umOff_SavedUserR13 R13
    p <- storeViaR10 p umOff_SavedUserR15 R15
    // Stash syscall # (rax) and arg (rdi) where the dispatcher reads them.
    p <- storeViaR10 p umOff_LastSyscall RAX
    p <- storeViaR10 p umOff_LastArg     RDI
    // SIMD state (RAX/RCX/RDX: stashed or clobbered by the syscall ABI)
    p <- umEmitFxR10 p 0

    // Restore kernel R14, R12, RSP. F# functions reserve >=4KB on entry,
    // so we MUST be off the user stack before the call.
    p <- loadViaR10 p R14 umOff_KernelR14
    p <- loadViaR10 p R12 umOff_KernelR12
    p <- loadViaR10 p RSP_ umOff_KernelRsp

    // Load dispatch closure ptr into RDI = first arg (closure env).
    p <- loadViaR10 p RDI umOff_DispatchClosure
    // mov r11, [rdi+8]   — load funcPtr from closure[1]              ; 4C 8B 5F 08
    umEmit p [| 0x4C; 0x8B; 0x5F; 0x08 |]; p <- p + 4
    // Take the alloc ptr from the ctx: mov r12, [r14+0]               ; 4D 8B 26
    // (The ctx is authoritative: processSwitch flushed R12 into it when the
    // host proc dispatched ring 3. Writing the KernelR12 slot back into the
    // ctx, as this used to do, rewound the heap to wherever it was when
    // usermodeInit ran, once the kernel kept allocating after that.)
    umEmit p [| 0x4D; 0x8B; 0x26 |]; p <- p + 3
    // call r11                                                       ; 41 FF D3
    umEmit p [| 0x41; 0xFF; 0xD3 |]; p <- p + 3

    // R10 was caller-save and likely clobbered; reload it.
    // movabs r10, ctrlPage                                ; 49 BA + imm64
    umEmit p [| 0x49; 0xBA |]; umEmitImm64 (p + 2) ctrlPage; p <- p + 10
    // Reload alloc ptr: mov r12, [r14+0]                              ; 4D 8B 26
    umEmit p [| 0x4D; 0x8B; 0x26 |]; p <- p + 3
    // Persist updated kernel R12 (alloc ptr advanced) and R14 for next time.
    p <- storeViaR10 p umOff_KernelR14 R14
    p <- storeViaR10 p umOff_KernelR12 R12

    // SIMD state back (yield/sleep return through the trampoline instead)
    p <- umEmitFxR10 p 1
    // Read syscall return value into RAX.
    p <- loadViaR10 p RAX umOff_SyscallReturn

    // Restore user state.
    p <- loadViaR10 p R12 umOff_SavedUserR12
    p <- loadViaR10 p R14 umOff_SavedUserR14
    p <- loadViaR10 p R13 umOff_SavedUserR13
    p <- loadViaR10 p R15 umOff_SavedUserR15
    p <- loadViaR10 p RBX umOff_SavedUserRbx
    p <- loadViaR10 p RBP umOff_SavedUserRbp
    p <- loadViaR10 p R9  umOff_SavedUserR9
    p <- loadViaR10 p R8  umOff_SavedUserR8
    p <- loadViaR10 p RDI umOff_SavedUserRdi
    p <- loadViaR10 p RSI umOff_SavedUserRsi
    p <- loadViaR10 p R11 umOff_SavedUserR11
    p <- loadViaR10 p RCX umOff_SavedUserRcx
    p <- loadViaR10 p RSP_ umOff_SyscallSavedRsp

    // sysretq (64-bit) = REX.W 0F 07                                 ; 48 0F 07
    umEmit p [| 0x48; 0x0F; 0x07 |]; p <- p + 3
    umStubFits "syscall" p umOff_ReloadStub

// IRET-to-ring-3 stub.
//   Reads user RIP and user RSP from fixed slots, pushes iretq frame, executes IRETQ.
//
//   Sequence:
//     movabs rdi, userRipSlot
//     mov    rdi, [rdi]
//     movabs rsi, userRspSlot
//     mov    rsi, [rsi]
//     push   0x1B                 (user SS, RPL=3)
//     push   rsi
//     push   0x202                (RFLAGS: bit 1 reserved + IF)
//     push   0x23                 (user CS, RPL=3)
//     push   rdi
//     iretq
let umBuildIretStub () =
    let s = umAddr umOff_IretStub
    let ripSlot = umAddr umOff_UserRip
    let rspSlot = umAddr umOff_UserRsp

    let mutable p = s
    // movabs rdi, ripSlot
    umEmit p [| 0x48; 0xBF |]; umEmitImm64 (p + 2) ripSlot; p <- p + 10
    // mov rdi, [rdi]
    umEmit p [| 0x48; 0x8B; 0x3F |]; p <- p + 3
    // movabs rsi, rspSlot
    umEmit p [| 0x48; 0xBE |]; umEmitImm64 (p + 2) rspSlot; p <- p + 10
    // mov rsi, [rsi]
    umEmit p [| 0x48; 0x8B; 0x36 |]; p <- p + 3
    // push 0x1B
    umEmit p [| 0x6A; 0x1B |]; p <- p + 2
    // push rsi
    umEmit p [| 0x56 |]; p <- p + 1
    // push 0x202 (imm32 sign-extended)
    umEmit p [| 0x68; 0x02; 0x02; 0x00; 0x00 |]; p <- p + 5
    // push 0x23
    umEmit p [| 0x6A; 0x23 |]; p <- p + 2
    // push rdi
    umEmit p [| 0x57 |]; p <- p + 1
    // iretq
    umEmit p [| 0x48; 0xCF |]; p <- p + 2

// #PF (vector 14) handler stub.
//   Hardware pushes: error_code, RIP, CS, RFLAGS, RSP, SS (in standard order).
//   We don't pop them; we just emit "X!\n" on COM1 and halt forever.
//   This is enough to *prove* a fault fired without needing iretq plumbing.
//
//   Sequence:
//     mov dx, 0x3F8
//     mov al, 'X'  ; out dx, al
//     mov al, '!'  ; out dx, al
//     mov al, '\n' ; out dx, al
//   loop:
//     hlt
//     jmp loop
let umBuildPfStub () =
    let s = umAddr umOff_PfStub
    umEmit s [|
        0x66; 0xBA; 0xF8; 0x03            // mov dx, 0x3F8
        0xB0; 0x58                         // mov al, 'X'
        0xEE                                // out dx, al
        0xB0; 0x21                         // mov al, '!'
        0xEE
        0xB0; 0x0A                         // mov al, '\n'
        0xEE
        0xF4                                // hlt
        0xEB; 0xFD                          // jmp $-3
    |]

// LAPIC timer ISR — ring-3-aware preemptive scheduler entry.
//
// On a timer interrupt the CPU pushes (from rsp): RIP, CS, RFLAGS, RSP, SS.
// We `push rax` to free a scratch reg, then check the saved CS:
//   CS == 0x23 → interrupted an isolated proc. Save the FULL register set
//                (preemption can land anywhere) into Ring3State, EOI, re-arm,
//                switch to a clean kernel stack + kernel R14/R12, and call the
//                umTimerPreempt closure (which processSwitches to the
//                dispatcher). Never returns through here.
//   CS == 0x08 → interrupted a native proc — cooperative, leave it alone:
//                EOI, re-arm, restore rax, iretq.
// Isolated-proc quantum: 2 ms (it was a fixed 20M LAPIC counts, ~170 ms
// under QEMU, so a native proc woken by I/O waited up to that long on a
// single CPU). The one-shot is also cut short by the next timer deadline
// (sleeping native procs), and wakeups preempt ring 3 early (schedKick's
// IPI from another CPU, or a device ISR firing the LAPIC timer).
let umQuantumUs = 2000
// ...when native procs are waiting for the CPU: they get it back sooner. A
// native proc that yields every ~1 ms (the GPU proc) then gets ~2/3 of the
// CPU instead of 1/21 with a 20 ms quantum (track J's measurement).
let umQuantumBusyUs = 500
let umTimerQuantum = 20000000   // fallback before TSC/LAPIC calibration

let mutable umLastArm = 0
let mutable umLastDl = 0

// A timer deadline already due: skip ring 3 for a turn so the scheduler
// serves it first, but at most 2 turns in a row. Procs that keep re-arming
// short sleeps (AML Stall loops under an interrupt storm) always have one
// due, and ring 3 would never run again; the 3rd turn runs ring 3 for the
// minimum quantum.
let mutable umDueSkips = 0
let umDueSkip (minC: int) : int =
    if umDueSkips < 2 then
        umDueSkips <- umDueSkips + 1
        0
    else
        umDueSkips <- 0
        minC

let umQuantumCount () =
    if tscPerLapicX256 > 0 && tscPerUs > 0 then
        let qUs = if schedWorkPending 1 = 1 then umQuantumBusyUs else umQuantumUs
        let q = (qUs * tscPerUs * 256) / tscPerLapicX256
        let now = cpuRdtsc ()
        let dl = timerPeekDeadline ()
        // a deadline already due: 0 = don't dispatch ring 3 this turn
        let toDl = if dl > now then ((dl - now) * 256) / tscPerLapicX256 elif dl > 0 then 0 else q
        let c = if toDl < q then toDl else q
        umLastArm <- c
        umLastDl <- if dl > 0 then (dl - now) / tscPerUs else -1
        // at least 20 us, so it can't fire before the iretq into ring 3
        // (the kernel-mode path of the timer ISR only EOIs)
        let minC = (20 * tscPerUs * 256) / tscPerLapicX256
        if c <= 0 then umDueSkip minC elif c < minC then minC else c
    else umTimerQuantum

// Timer ISR (task #14). Emitted in small pieces: every helper takes the
// write cursor and returns the next one, so no F# function gets a long
// ptrWrite8 chain (those used to blow up fsc's frame size).

// mov [rax+disp32], reg   (REX.W store, base = RAX)
let umStRax (p: int) (reg: int) (disp: int) : int =
    let rex = 0x48 ||| (if reg >= 8 then 0x04 else 0)
    let modrm = 0x80 ||| ((reg &&& 7) <<< 3)
    ptrWrite8 p rex
    ptrWrite8 (p + 1) 0x89
    ptrWrite8 (p + 2) modrm
    ptrWrite32 (p + 3) disp
    p + 7

// mov reg, [r10+disp32]   (REX.W load, base = R10)
let umLdR10 (p: int) (reg: int) (disp: int) : int =
    let rex = 0x49 ||| (if reg >= 8 then 0x04 else 0)
    let modrm = 0x82 ||| ((reg &&& 7) <<< 3)
    ptrWrite8 p rex
    ptrWrite8 (p + 1) 0x8B
    ptrWrite8 (p + 2) modrm
    ptrWrite32 (p + 3) disp
    p + 7

// movabs rax, Ring3State ; save RBX RDX RSI RDI RBP
let umTimerEmitSave1 (p0: int) : int =
    umEmit p0 [| 0x48; 0xB8 |]
    umEmitImm64 (p0 + 2) (umAddr umOff_Ring3State)
    let mutable p = p0 + 10
    p <- umStRax p 3 r3RBX
    p <- umStRax p 2 r3RDX
    p <- umStRax p 6 r3RSI
    p <- umStRax p 7 r3RDI
    p <- umStRax p 5 r3RBP
    p

// save R8..R15
let umTimerEmitSave2 (p0: int) : int =
    let mutable p = p0
    p <- umStRax p 8  r3R8
    p <- umStRax p 9  r3R9
    p <- umStRax p 10 r3R10
    p <- umStRax p 11 r3R11
    p <- umStRax p 12 r3R12
    p <- umStRax p 13 r3R13
    p <- umStRax p 14 r3R14
    p <- umStRax p 15 r3R15
    p

// pop the ISR's scratch RCX/RAX into the state, then copy the iretq frame
// ([rsp]=RIP, +8 CS, +16 RFLAGS, +24 RSP, +32 SS) and CR3.
let umTimerEmitSave3 (p0: int) : int =
    let mutable p = p0
    umEmit p [| 0x59 |]; p <- p + 1                       // pop rcx (user rcx)
    p <- umStRax p 1 r3RCX
    umEmit p [| 0x59 |]; p <- p + 1                       // pop rcx (user rax)
    p <- umStRax p 1 r3RAX
    umEmit p [| 0x48; 0x8B; 0x0C; 0x24 |]; p <- p + 4     // mov rcx, [rsp]
    p <- umStRax p 1 r3RIP
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x08 |]; p <- p + 5
    p <- umStRax p 1 r3CS
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x10 |]; p <- p + 5
    p <- umStRax p 1 r3RFLAGS
    p

let umTimerEmitSave4 (p0: int) : int =
    let mutable p = p0
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x18 |]; p <- p + 5
    p <- umStRax p 1 r3RSP
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x20 |]; p <- p + 5
    p <- umStRax p 1 r3SS
    umEmit p [| 0x0F; 0x20; 0xD9 |]; p <- p + 3           // mov rcx, cr3
    p <- umStRax p 1 r3CR3
    p

// EOI, then kernel CR3 / RSP / R14 / R12 and call the preempt closure.
let umTimerEmitEnterKernel (p0: int) : int =
    let mutable p = p0
    umEmit p [| 0x48; 0xB9 |]; umEmitImm64 (p + 2) (lapicBase + 0xB0); p <- p + 10
    umEmit p [| 0x31; 0xD2; 0x89; 0x11 |]; p <- p + 4     // xor edx,edx ; mov [rcx],edx
    umEmit p [| 0x49; 0xBA |]; umEmitImm64 (p + 2) (umCur ()); p <- p + 10
    p <- umLdR10 p 1 umOff_KernelCr3
    umEmit p [| 0x0F; 0x22; 0xD9 |]; p <- p + 3           // mov cr3, rcx
    p <- umLdR10 p 4 umOff_KernelRsp
    p <- umLdR10 p 14 umOff_KernelR14
    umEmit p [| 0x4D; 0x8B; 0x26 |]; p <- p + 3           // mov r12, [r14]
    p <- umLdR10 p 7 umOff_TimerClosure
    umEmit p [| 0x4C; 0x8B; 0x5F; 0x08 |]; p <- p + 4     // mov r11, [rdi+8]
    umEmit p [| 0x41; 0xFF; 0xD3 |]; p <- p + 3           // call r11
    umEmit p [| 0xF4; 0xEB; 0xFD |]; p <- p + 3           // hlt ; jmp $-1 (never)
    p

// Kernel was interrupted (CS != 0x23): EOI and return, no re-arm.
let umTimerEmitNotRing3 (p0: int) : int =
    let mutable p = p0
    umEmit p [| 0x48; 0xB9 |]; umEmitImm64 (p + 2) (lapicBase + 0xB0); p <- p + 10
    umEmit p [| 0x31; 0xC0; 0x89; 0x01 |]; p <- p + 4     // xor eax,eax ; mov [rcx],eax
    umEmit p [| 0x59; 0x58; 0x48; 0xCF |]; p <- p + 4     // pop rcx ; pop rax ; iretq
    p

// LAPIC timer ISR (vector 48):
//   push rax ; push rcx ; mov rax,[rsp+0x18] (saved CS) ; cmp rax,0x23 ; jne notRing3
//   ring 3: save the full register set into Ring3State, EOI, switch to the
//           kernel CR3 + (icbGet icbKStackLow) + host ctx, call umTimerPreempt, which
//           processSwitches back to the host proc (never returns here).
//   kernel: EOI + iretq.
// The host proc arms the one-shot before each dispatch and disarms after.
let umBuildTimerStub () =
    let s = umAddr umOff_TimerStub
    umEmit s [| 0x50; 0x51; 0x48; 0x8B; 0x44; 0x24; 0x18; 0x48; 0x83; 0xF8; 0x23;
                0x0F; 0x85; 0; 0; 0; 0 |]
    let p1 = umTimerEmitSave1 (s + 17)
    let p2 = umTimerEmitSave2 p1
    let p3 = umTimerEmitSave3 p2
    let p4 = umTimerEmitSave4 p3
    let p5 = umEmitFx p4 0          // GPRs saved: RAX/RCX/RDX are free
    let notR3 = umTimerEmitEnterKernel p5
    ptrWrite32 (s + 13) (notR3 - (s + 17))
    let pe = umTimerEmitNotRing3 notR3
    umStubFits "timer" pe 4096

// Shared vector-48 entry (the IDT is shared by all CPUs, the per-proc timer
// stubs are not). From kernel code (CS != 0x23): EOI and iretq. From ring 3:
// look up this CPU's current ICB (umCurTable[LAPIC id], set by the host
// before the dispatch) and jump to that ICB's own timer stub with the stack
// untouched:
//   push rax ; push rcx ; mov rax,[rsp+0x18] ; cmp rax,0x23 ; jne kern
//   movabs rax, LAPIC_ID ; mov eax,[rax] ; shr eax,24
//   movabs rcx, umCurTable ; mov rax,[rcx+rax*8] ; add rax, TimerStub
//   pop rcx ; xchg [rsp],rax ; ret
// kern: movabs rcx, EOI ; xor eax,eax ; mov [rcx],eax ; pop rcx ; pop rax ; iretq
let mutable umTimerEntry = 0

let umBuildTimerEntry () =
    let e = pageAllocContiguous 1
    umTimerEntry <- e
    umEmit e [| 0x50; 0x51; 0x48; 0x8B; 0x44; 0x24; 0x18; 0x48; 0x83; 0xF8; 0x23; 0x75; 0 |]
    let mutable p = e + 13
    umEmit p [| 0x48; 0xB8 |]; umEmitImm64 (p + 2) (lapicBase + 0x20); p <- p + 10
    umEmit p [| 0x8B; 0x00; 0xC1; 0xE8; 0x18 |]; p <- p + 5
    umEmit p [| 0x48; 0xB9 |]; umEmitImm64 (p + 2) umCurTable; p <- p + 10
    umEmit p [| 0x48; 0x8B; 0x04; 0xC1; 0x48; 0x05 |]; p <- p + 6
    ptrWrite32 p umOff_TimerStub; p <- p + 4
    umEmit p [| 0x59; 0x48; 0x87; 0x04; 0x24; 0xC3 |]; p <- p + 6
    ptrWrite8 (e + 12) (p - (e + 13))
    let _ = umTimerEmitNotRing3 p
    ()

// Ring-3 dispatch trampoline. Reached via processSwitch (its stack-top RET
// target). Restores the isolated proc's full register state from Ring3State,
// switches CR3, and IRETQs into ring 3. Used for the first dispatch and for
// every resume after yield/timer-preempt (Ring3State holds the latest state).
//
//   movabs rax, Ring3State
//   mov rcx, [rax+r3CR3] ; mov cr3, rcx
//   push [rax+r3SS] ; push [rax+r3RSP] ; push [rax+r3RFLAGS] ; push [rax+r3CS] ; push [rax+r3RIP]
//   restore RBX,RCX,RDX,RSI,RDI,RBP,R8..R15, then RAX last
//   iretq
let umBuildTrampStub () =
    let s = umAddr umOff_TrampStub
    let stateAddr = umAddr umOff_Ring3State
    // Scratch RSP for building the iretq frame — a fixed spot inside the
    // tramp-stack page, well clear of the [trampTop] return slot that
    // processSwitch RETs through. The page is allocated before this runs.
    let scratchRsp = (icbGet icbTrampPage) + 2048
    // mov <reg>, [rax + disp32]   (REX.W load, base = RAX, rm=000, mod=10)
    let ldRax (p: int) (reg: int) (disp: int) : int =
        let rex = 0x48 ||| (if reg >= 8 then 0x04 else 0)
        let modrm = 0x80 ||| ((reg &&& 7) <<< 3)
        ptrWrite8 p rex
        ptrWrite8 (p + 1) 0x8B
        ptrWrite8 (p + 2) modrm
        ptrWrite8 (p + 3) (disp &&& 0xFF)
        ptrWrite8 (p + 4) ((disp >>> 8) &&& 0xFF)
        ptrWrite8 (p + 5) ((disp >>> 16) &&& 0xFF)
        ptrWrite8 (p + 6) ((disp >>> 24) &&& 0xFF)
        p + 7
    let mutable p = s
    // cli: the host proc runs with IF=1; an interrupt taken between here and
    // the iretq would land on the scratch stack with the user CR3 loaded (and
    // the one-shot timer could be eaten). iretq reloads IF from Ring3State.
    umEmit p [| 0xFA |]; p <- p + 1
    // SIMD state (kernel CR3 still loaded; all GPRs are reloaded below)
    p <- umEmitFx p 1
    // movabs rax, stateAddr
    umEmit p [| 0x48; 0xB8 |]; umEmitImm64 (p + 2) stateAddr; p <- p + 10
    // movabs rsp, scratchRsp  — reset to a safe scratch area before pushing
    umEmit p [| 0x48; 0xBC |]; umEmitImm64 (p + 2) scratchRsp; p <- p + 10
    // mov rcx, [rax+r3CR3] ; mov cr3, rcx
    p <- ldRax p 1 r3CR3
    umEmit p [| 0x0F; 0x22; 0xD9 |]; p <- p + 3
    // build iretq frame (push SS, RSP, RFLAGS, CS, RIP so RIP ends on top)
    p <- ldRax p 1 r3SS;     umEmit p [| 0x51 |]; p <- p + 1
    p <- ldRax p 1 r3RSP;    umEmit p [| 0x51 |]; p <- p + 1
    p <- ldRax p 1 r3RFLAGS; umEmit p [| 0x51 |]; p <- p + 1
    p <- ldRax p 1 r3CS;     umEmit p [| 0x51 |]; p <- p + 1
    p <- ldRax p 1 r3RIP;    umEmit p [| 0x51 |]; p <- p + 1
    // restore GPRs (RAX last — it holds the state base until then)
    p <- ldRax p 3  r3RBX
    p <- ldRax p 1  r3RCX
    p <- ldRax p 2  r3RDX
    p <- ldRax p 6  r3RSI
    p <- ldRax p 7  r3RDI
    p <- ldRax p 5  r3RBP
    p <- ldRax p 8  r3R8
    p <- ldRax p 9  r3R9
    p <- ldRax p 10 r3R10
    p <- ldRax p 11 r3R11
    p <- ldRax p 12 r3R12
    p <- ldRax p 13 r3R13
    p <- ldRax p 14 r3R14
    p <- ldRax p 15 r3R15
    p <- ldRax p 0  r3RAX
    umEmit p [| 0x48; 0xCF |]; p <- p + 2   // iretq
    umStubFits "tramp" p umOff_ReloadCl

// Fake closures for call_closure0: header at +0, code ptr at +8.
let umBuildClosures () =
    let rc = umAddr umOff_ReloadCl
    ptrWrite64 rc 0
    ptrWrite64 (rc + 8) (umAddr umOff_ReloadStub)

    let ic = umAddr umOff_IretCl
    ptrWrite64 ic 0
    ptrWrite64 (ic + 8) (umAddr umOff_IretStub)

// --- Per-process page table construction ---

// User virtual layout:
//   PML4[0]   = shared with kernel (kernel identity map, MMIO, etc.)
//   PML4[1]   = private user mappings (VA 0x80_0000_0000 .. 0x100_0000_0000)
let umUserVaBase = 1 <<< 39   // 0x80_0000_0000 — first byte usable by ring 3

// IPC shared region — kernel-allocated pages mapped into the isolated proc's
// user half with U/S=1 so ring 3 can read/write them directly. Physical pages
// stay reachable from kernel via the identity map; both halves alias the
// same RAM, so atomics work across mappings.
//   0x80_0001_0000 = shared message page (one 4KB page; first prototype)
let umIpcSharedVa = umUserVaBase + 0x10000   // 0x80_0001_0000

// (per isolated proc now: ICB field) let mutable umUserPml4   = 0
// (per isolated proc now: ICB field) let mutable umUserCodeVa = 0
// (per isolated proc now: ICB field) let mutable umUserStackVa = 0
// (per isolated proc now: ICB field) let mutable umIpcSharedPhys = 0   // kernel-half phys addr of the shared page

let umAllocZeroedPage () =
    let p = pageAllocContiguous 1
    if p <> 0 then
        let mutable i = 0
        while i < 4096 do
            ptrWrite64 (p + i) 0
            i <- i + 8
    p

// Walk pml4 → pdpt → pd → pt, allocating intermediate tables on the fly.
// All intermediate entries are written with U/S=1 (0x4) so ring 3 can traverse.
// The leaf PTE is written with the caller-supplied flags (use 0x7 for U|R/W|P).
let umMapUserVa (pml4: int) (virt: int) (phys: int) (leafFlags: int) =
    let pml4i = (virt >>> 39) &&& 0x1FF
    let pdpti = (virt >>> 30) &&& 0x1FF
    let pdi   = (virt >>> 21) &&& 0x1FF
    let pti   = (virt >>> 12) &&& 0x1FF

    let ensure (entryAddr: int) =
        let e = ptrRead64 entryAddr
        if e &&& 1 = 1 then e &&& ~~~0xFFF
        else
            let p = umAllocZeroedPage ()
            // P | R/W | U/S = 0x7
            ptrWrite64 entryAddr (p ||| 0x7)
            p

    let pdpt = ensure (pml4 + pml4i * 8)
    let pd   = ensure (pdpt + pdpti * 8)
    let pt   = ensure (pd + pdi * 8)
    ptrWrite64 (pt + pti * 8) ((phys &&& ~~~0xFFF) ||| leafFlags)

// Build a process page table: fresh PML4 with kernel-half PML4[0] copied
// (shallow — same PDPT pointer) so SYSCALL handlers, kernel data, MMIO, etc.
// remain reachable. Returns the new PML4's physical address.
//
// The rest of the kernel's lower half must stay reachable too: interrupts
// (e.g. the Intel GPU MSI handler, which writes BAR0 at 0xC0_1000_0000 on
// q35) run on whatever CR3 is live, including the user one. So PML4[2..255]
// are copied, and PML4[1] (shared with the user window 0x80_0000_0000) gets
// a private PDPT whose entries 1..511 mirror the kernel's. The copies have
// U/S cleared (supervisor only). umSyncKernelHigh refreshes them before each
// dispatch, so kernel mappings added later (pageMapIdentity*) show up.
// The user window itself is PDPT entry 0 (first GiB from 0x80_0000_0000).
let mutable umKernelPml4 = 0

// Mirror one kernel entry, supervisor-only (no if-expression as a call
// argument: fsc miscompiles that shape)
let umSyncEntry (dst: int) (e: int) =
    if e &&& 1 = 1 then ptrWrite64 dst (e &&& ~~~0x4)
    else ptrWrite64 dst 0

let umSyncKernelHigh (userPml4: int) =
    let kp = umKernelPml4
    if kp <> 0 && userPml4 <> 0 then
        let mutable i = 2
        while i < 256 do
            umSyncEntry (userPml4 + i * 8) (ptrRead64 (kp + i * 8))
            i <- i + 1
        let ke = ptrRead64 (kp + 8)
        let ue = ptrRead64 (userPml4 + 8)
        if ke &&& 1 = 1 && ue &&& 1 = 1 then
            let kpdpt = ke &&& ~~~0xFFF &&& ((1 <<< 52) - 1)
            let updpt = ue &&& ~~~0xFFF &&& ((1 <<< 52) - 1)
            let mutable j = 1
            while j < 512 do
                // entries the user window uses (U/S set: the ring-3 code at
                // GiB 0, its stack at GiB 1) are the proc's own: keep them
                if ptrRead64 (updpt + j * 8) &&& 0x4 = 0 then
                    umSyncEntry (updpt + j * 8) (ptrRead64 (kpdpt + j * 8))
                j <- j + 1

let umCreateUserPml4 () =
    let kernelPml4 = cpuReadCr3 () &&& ~~~0xFFF
    umKernelPml4 <- kernelPml4
    let newPml4 = umAllocZeroedPage ()
    // Copy PML4[0] (covers VA 0 .. 512 GiB — all of kernel + identity-mapped RAM + MMIO).
    // U/S cleared: ring 3 can't reach kernel memory through it (the CPU
    // ANDs U/S over all levels, so one supervisor entry covers the subtree)
    let e0 = ptrRead64 kernelPml4
    ptrWrite64 newPml4 (e0 &&& ~~~0x4)
    // private PDPT for PML4[1] (user window at entry 0, kernel mirror 1..511)
    let pdpt = umAllocZeroedPage ()
    ptrWrite64 (newPml4 + 8) (pdpt ||| 0x7)
    umSyncKernelHigh newPml4
    newPml4

// Legacy: mark a page already in the kernel PT as user-accessible. Unused
// now that each process gets its own PML4 — kept temporarily for reference.
let umMarkUser4k (virt: int) =
    let phys = virt &&& ~~~0xFFF
    let pml4 = cpuReadCr3 () &&& ~~~0xFFF
    let pml4i = (phys >>> 39) &&& 0x1FF
    let pdpti = (phys >>> 30) &&& 0x1FF
    let pdi   = (phys >>> 21) &&& 0x1FF
    let pti   = (phys >>> 12) &&& 0x1FF

    let pml4eAddr = pml4 + pml4i * 8
    let pml4e = ptrRead64 pml4eAddr
    if pml4e &&& 1 = 1 then
        ptrWrite64 pml4eAddr (pml4e ||| 0x4)
        let pdpt = pml4e &&& ~~~0xFFF
        let pdpteAddr = pdpt + pdpti * 8
        let pdpte = ptrRead64 pdpteAddr
        if pdpte &&& 1 = 1 then
            ptrWrite64 pdpteAddr (pdpte ||| 0x4)
            if pdpte &&& 0x80 = 0 then
                // PDPT → PD
                let pd = pdpte &&& ~~~0xFFF
                let pdeAddr = pd + pdi * 8
                let pde = ptrRead64 pdeAddr
                if pde &&& 1 = 1 then
                    ptrWrite64 pdeAddr (pde ||| 0x4)
                    if pde &&& 0x80 = 0 then
                        let pt = pde &&& ~~~0xFFF
                        let pteAddr = pt + pti * 8
                        let pte = ptrRead64 pteAddr
                        if pte &&& 1 = 1 then
                            ptrWrite64 pteAddr (pte ||| 0x4)

// --- Test user blobs ---

// Hello blob: 4 SYSCALLs that print "ABC\n", then halt in an infinite jmp.
let umWriteHelloBlob (page: int) =
    let mutable p = page
    umEmit p [| 0x48; 0xC7; 0xC0; 0x55; 0x00; 0x00; 0x00 |]; p <- p + 7   // mov rax, 0x55
    umEmit p [| 0x48; 0xC7; 0xC7; 0x41; 0x00; 0x00; 0x00 |]; p <- p + 7   // mov rdi, 'A'
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2                                  // syscall
    umEmit p [| 0x48; 0xC7; 0xC7; 0x42; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2
    umEmit p [| 0x48; 0xC7; 0xC7; 0x43; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2
    umEmit p [| 0x48; 0xC7; 0xC7; 0x0A; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2
    umEmit p [| 0xEB; 0xFE |]; p <- p + 2                                  // jmp .

// Isolation blob: tries to read a kernel-only address (0x12345). If the MMU
// is doing its job we never reach the syscall — #PF fires and the handler
// emits "X!\n" instead. If we instead see "ABC", isolation is broken.
//
//   mov rax, 0x12345
//   mov rbx, [rax]     ; expected to #PF (U/S=0 page in PML4[0])
//   ; fall-through ABC path (only reached if isolation broke)
//   mov rax, 0x55 ; mov rdi,'A'; syscall ; ... ABC\n
//   jmp .
let umWriteIsolationBlob (page: int) =
    let mutable p = page
    // mov rax, 0x12345
    umEmit p [| 0x48; 0xC7; 0xC0; 0x45; 0x23; 0x01; 0x00 |]; p <- p + 7
    // mov rbx, [rax]
    umEmit p [| 0x48; 0x8B; 0x18 |]; p <- p + 3
    // Fall-through: ABC path
    umEmit p [| 0x48; 0xC7; 0xC0; 0x55; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x48; 0xC7; 0xC7; 0x41; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2
    umEmit p [| 0x48; 0xC7; 0xC7; 0x42; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2
    umEmit p [| 0x48; 0xC7; 0xC7; 0x43; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2
    umEmit p [| 0x48; 0xC7; 0xC7; 0x0A; 0x00; 0x00; 0x00 |]; p <- p + 7
    umEmit p [| 0x0F; 0x05 |]; p <- p + 2
    umEmit p [| 0xEB; 0xFE |]; p <- p + 2

// Default test: which blob to write into the user code page. Flip at the
// caller's discretion — both observable outcomes are informative.
let mutable umUseIsolationBlob = 0   // 1 = test isolation, 0 = print ABC

let umWriteUserBlob (page: int) =
    if umUseIsolationBlob = 1 then umWriteIsolationBlob page
    else umWriteHelloBlob page

// --- ELF64 loader ---
//
// Parses an ELF64 executable (already byte-copied into a contiguous kernel
// buffer at `elfBuf`), walks its program headers, and maps each PT_LOAD
// segment into the given user PML4 with U/S=1. Allocates fresh physical
// pages for each segment so the user can't see kernel data through them.
// Returns the entry-point VA (or 0 on failure).
let umElfLoad (pml4: int) (elfBuf: int) (elfLen: int) : int =
    if elfLen < 64 then 0
    elif ptrRead8 elfBuf <> 0x7F then 0
    elif ptrRead8 (elfBuf + 1) <> 0x45 then 0
    elif ptrRead8 (elfBuf + 2) <> 0x4C then 0
    elif ptrRead8 (elfBuf + 3) <> 0x46 then 0
    elif ptrRead8 (elfBuf + 4) <> 2 then 0        // EI_CLASS = 2 (ELF64)
    else
        let eEntry  = ptrRead64 (elfBuf + 0x18)
        let ePhoff  = ptrRead64 (elfBuf + 0x20)
        let ePhentsize = ptrRead16 (elfBuf + 0x36) &&& 0xFFFF
        let ePhnum  = ptrRead16 (elfBuf + 0x38) &&& 0xFFFF
        umLog "[ELF] entry="; putx32 eEntry
        putS " phoff="; putx32 ePhoff
        putS " phnum="; putd ePhnum; nl ()
        let mutable pi = 0
        let mutable ok = 1
        while pi < ePhnum && ok = 1 do
            let ph = elfBuf + ePhoff + pi * ePhentsize
            let pType = ptrRead32 ph
            umLog "[ELF] ph#"; putd pi; putS " type="; putd pType; nl ()
            if pType = 1 then  // PT_LOAD
                let pOffset = ptrRead64 (ph + 0x08)
                let pVaddr  = ptrRead64 (ph + 0x10)
                let pFilesz = ptrRead64 (ph + 0x20)
                let pMemsz  = ptrRead64 (ph + 0x28)
                umLog "  vaddr="; putx32 pVaddr
                putS " filesz="; putx32 pFilesz
                putS " memsz="; putx32 pMemsz; nl ()
                // p_flags 1=X, 2=W, 4=R: writable only if W, executable
                // only if X (else NX), never both (W+X is refused)
                let pFlags = ptrRead32 (ph + 0x04)
                let wBit = if pFlags &&& 2 <> 0 then 0x2 else 0
                let nx = if pFlags &&& 1 <> 0 then 0 else umNxBit
                let leaf = 0x5 ||| wBit ||| nx
                if pFlags &&& 3 = 3 then
                    umLog "[ELF] W+X segment refused\n"
                    ok <- 0
                let segVaStart = pVaddr &&& ~~~0xFFF
                let segVaEnd   = (pVaddr + pMemsz + 4095) &&& ~~~0xFFF
                let mutable curVa = segVaStart
                while curVa < segVaEnd && ok = 1 do
                    let phys = pageAllocContiguous 1
                    if phys = 0 then ok <- 0
                    else
                        // Zero the page
                        let mutable z = 0
                        while z < 4096 do
                            ptrWrite64 (phys + z) 0
                            z <- z + 8
                        // Copy any bytes from this page that lie within filesz.
                        // Byte offset in segment for the start of this page:
                        let pageOffInSeg = curVa - pVaddr
                        // Number of file bytes available in this page:
                        let fileStart =
                            if pageOffInSeg < 0 then 0
                            else pageOffInSeg
                        let pageStart =
                            if pageOffInSeg < 0 then -pageOffInSeg
                            else 0
                        if fileStart < pFilesz then
                            let avail = pFilesz - fileStart
                            let copyMax = 4096 - pageStart
                            let copyLen =
                                if avail < copyMax then avail else copyMax
                            let mutable bi = 0
                            while bi < copyLen do
                                let srcByte = ptrRead8 (elfBuf + pOffset + fileStart + bi)
                                ptrWrite8 (phys + pageStart + bi) srcByte
                                bi <- bi + 1
                        umMapUserVa pml4 curVa phys leaf
                    curVa <- curVa + 4096
            pi <- pi + 1
        if ok = 1 then eEntry else 0

// Copy the embedded byte array into a kernel-accessible buffer.
let umMaterializeElf (elfBytes: int[]) (elfLen: int) : int =
    let pages = (elfLen + 4095) / 4096
    let buf = pageAllocContiguous pages
    if buf = 0 then 0
    else
        let mutable i = 0
        while i < elfLen do
            ptrWrite8 (buf + i) elfBytes.[i]
            i <- i + 1
        buf

// --- Setup ---

// Boot-time setup (PID 0, BSP): the boot ctrl page with the BSP's GDT/TSS
// and the boot-only stubs, the per-CPU tables, the SIMD mode, the F# entry
// closures and the shared vector-48 entry. Isolated procs are created later
// by umIcbNew (one ICB each).
let usermodeInit () =
    umLog "[UM] init begin\n"
    umCtrlPage <- pageAllocContiguous 1
    umCurTable <- pageAllocContiguous 1
    umTssTable <- pageAllocContiguous 1
    if umCtrlPage = 0 || umCurTable = 0 || umTssTable = 0 then
        umLog "[UM] ALLOC FAIL\n"
    else
        memzero umCtrlPage 4096
        memzero umCurTable 4096
        memzero umTssTable 4096
        umBuildGdt ()       ; umLog "[UM] gdt\n"
        umBuildTss ()       ; umLog "[UM] tss\n"
        umBuildGdtr ()      ; umLog "[UM] gdtr\n"
        ptrWrite64 (umTssTable + getLapicId () * 8) (umCtrlPage + umOff_Tss)
        umBuildReloadStub ()  ; umLog "[UM] reload\n"
        umInstallDispatch ()
        umFxInit ()
        umHardenDetect ()
        umBuildIretStub ()    ; umLog "[UM] iret\n"
        umBuildPfStub ()      ; umLog "[UM] pf\n"
        umBuildTimerEntry ()  ; umLog "[UM] timer entry\n"
        umBuildClosures ()    ; umLog "[UM] cls\n"
        umLog "[UM] ctrlPage="
        putx32 umCtrlPage
        putS " gdt="
        putx32 (umAddr umOff_Gdt)
        putS " tss="
        putx32 (umAddr umOff_Tss)
        nl ()

// --- One isolated proc: its ICB, stacks, address space and program ---

// kernel stack (32 pages) + canary page below it
let umIcbStacks () =
    let g = pageAllocContiguous (umKStackPages + 1)
    icbSet icbKStackGuard g
    let low = if g = 0 then 0 else g + 4096
    icbSet icbKStackLow low
    umKStackFill ()
    ptrWrite64 (umAddr umOff_KernelRsp) (umKStackTop ())
    icbSet icbTrampPage (pageAllocContiguous 1)

// this proc's syscall / timer / trampoline stubs (absolute addresses of its
// own ICB and XSAVE area are baked in)
let umIcbStubs () =
    umFxArea <- umFxAreaNew ()
    ptrWrite64 (umAddr umOff_FxArea) umFxArea
    umInstallDispatch ()
    ptrWrite64 (umAddr umOff_KernelR14) (ctxSelfAddr ())
    ptrWrite64 (umAddr umOff_KernelR12) (ctxRead64 ctxAllocPtr)
    ptrWrite64 (umAddr umOff_KernelCr3) (cpuReadCr3 ())
    umBuildSyscallStub ()
    umBuildTimerStub ()
    umBuildTrampStub ()

// user stack: one page at the top of the user window (PDPT entry 0)
let umIcbUserStack () =
    let pg = umAllocZeroedPage ()
    icbSet icbUserStackPage pg
    let userStackVa = umUserVaBase + (1 <<< 30) - 0x100000   // 0x80_3FF0_0000
    icbSet icbUserStackVa userStackVa
    let leaf = 0x7 ||| umNxBit
    umMapUserVa (icbGet icbUserPml4) userStackVa pg leaf

// IPC shared page, dual-mapped: [0..127] kernel -> ring 3, [128..] ring 3 ->
// kernel (drain syscall), [256..] free for test counters
let umIcbIpcPage () =
    let pg = umAllocZeroedPage ()
    icbSet icbIpcPhys pg
    if pg <> 0 then
        ptrWrite8 (pg + 0) 0x69     // "ipc!\n"
        ptrWrite8 (pg + 1) 0x70
        ptrWrite8 (pg + 2) 0x63
        ptrWrite8 (pg + 3) 0x21
        ptrWrite8 (pg + 4) 0x0A
        ptrWrite64 (umAddr umOff_DrainBase) (pg + 128)
        let leaf = 0x7 ||| umNxBit
        umMapUserVa (icbGet icbUserPml4) umIpcSharedVa pg leaf

let umPagesFree (addr: int) (n: int) =
    let mutable i = 0
    while i < n do
        pageFree (addr + i * 4096)
        i <- i + 1

let umIcbLoadElf (elfBuf: int) (elfLen: int) =
    let entry = if elfBuf = 0 then 0 else umElfLoad (icbGet icbUserPml4) elfBuf elfLen
    if elfBuf <> 0 then umPagesFree elfBuf ((elfLen + 4095) / 4096)
    icbSet icbUserCodeVa entry
    if entry = 0 then umLog "[UM] ELF load failed\n"

let mutable umIcbCount = 0
let mutable umIcbList = 0      // page: monitored ICBs (umStartOne), in creation order
let mutable umListCount = 0
let mutable umFirstIcb = 0


// Build an isolated proc from an ELF image. Runs on the creating CPU with the
// new ICB temporarily current (umAddr resolves to it). Returns the ICB.
let umIcbNewBuf (elfBuf: int) (elfLen: int) (seed: int) : int =
    let icb = pageAllocContiguous 1
    if icb = 0 then 0
    else
        memzero icb 4096
        let prev = umCur ()
        umCurSet icb
        icbSet icbSeed seed
        icbSet icbIndex umIcbCount
        icbSet icbState 1
        umIcbStacks ()
        umIcbStubs ()
        icbSet icbUserPml4 (umCreateUserPml4 ())
        icbSet icbUserCr3 (icbGet icbUserPml4)
        umIcbUserStack ()
        umIcbIpcPage ()
        umIcbLoadElf elfBuf elfLen
        umLog "[UM] isolated proc #"
        putd umIcbCount
        putS " icb="
        putx32 icb
        putS " pml4="
        putx32 (icbGet icbUserPml4)
        putS " entry="
        putx32 (icbGet icbUserCodeVa)
        nl ()
        umCurSet prev
        if umFirstIcb = 0 then umFirstIcb <- icb
        umIcbCount <- umIcbCount + 1
        icb

// Reload our GDT (interrupts must already be off) and load TR.
let usermodeLoadGdt () =
    cpuCli ()
    // Invoke the reload stub as a fake closure: RDI=closure ptr (ignored), then call [rdi+8].
    callClosure0 (umAddr umOff_ReloadCl)
    // After lretq, CS=0x08, SS=DS=ES=0x10. Now load TR.
    cpuLtr 0x28
    umLog "[UM] GDT/TR loaded\n"

// SYSCALL MSRs of this CPU (BSP here, APs in umApCpuSetup). LSTAR points at
// the dispatched proc's own syscall stub and is written by the host before
// each dispatch.
let umSyscallMsrs () =
    let star = (0x13 <<< 48) ||| (0x08 <<< 32)
    cpuWriteMsr IA32_STAR star
    // FMASK: clear TF, IF, DF, NT and AC on entry
    cpuWriteMsr IA32_FMASK 0x47700
    let efer = cpuReadMsr IA32_EFER_UM
    cpuWriteMsr IA32_EFER_UM (efer ||| EFER_SCE_BIT)
    umHardenCpu ()

// Program the SYSCALL MSRs.
let usermodeInitSyscall () =
    // STAR: bits[47:32]=0x08 (SYSCALL CS/SS base), bits[63:48]=0x13 (SYSRET
    // base, RPL 3 included). SYSRET loads SS = STAR[63:48]+8; Intel ORs in
    // RPL 3, AMD does not: with 0x10 ring 3 ran with SS=0x18 (RPL 0) after
    // its first SYSRET, a timer preempt saved that, and the next dispatch
    // iretq took #GP(0x18) on AMD under KVM (track H). Linux does the same
    // (__USER32_CS = 0x23).
    umSyscallMsrs ()
    umLog "[UM] SYSCALL MSRs set (LSTAR per dispatch)\n"

// Wire the #PF handler into vector 14 and our ring-3-aware LAPIC timer ISR
// into vector 48 of the live IDT. Must be called *after* idtInit() (which
// allocates idtPage and installs the basic timer ISR we override here).
// --- Catch-all exception stubs ---
// Without IDT entries every CPU exception other than #PF triple-faults
// (QEMU just resets). Each stub prints "!EXC vv rip=XXXXXXXXXXXXXXXX" on COM1
// and halts. 128 bytes per vector in one page; the last 16 bytes hold an
// iretq used for the LAPIC spurious vector (0xFF).
let mutable umExcPage = 0

let umHexDigit (n: int) : int = if n < 10 then 0x30 + n else 0x37 + n

// mov al, c ; out dx, al
let umEmitOutChar (p: int) (c: int) : int =
    ptrWrite8 p 0xB0
    ptrWrite8 (p + 1) c
    ptrWrite8 (p + 2) 0xEE
    p + 3

// Prints the 64-bit value in RBX as 16 hex digits (DX = COM1).
let umEmitHex64Rbx (p: int) : int =
    umEmit p [| 0xB9; 0x10; 0x00; 0x00; 0x00;   // mov ecx, 16
                0x48; 0xC1; 0xC3; 0x04;         // l: rol rbx, 4
                0x88; 0xD8;                     // mov al, bl
                0x24; 0x0F;                     // and al, 0x0F
                0x04; 0x30;                     // add al, '0'
                0x3C; 0x39;                     // cmp al, '9'
                0x76; 0x02;                     // jbe +2
                0x04; 0x07;                     // add al, 7
                0xEE;                           // out dx, al
                0xFF; 0xC9;                     // dec ecx
                0x75; 0xEB |]                   // jnz l
    p + 26

let umExcHasErrCode (v: int) : int =
    if v = 8 || v = 10 || v = 11 || v = 12 || v = 13 || v = 14 || v = 17 || v = 21 || v = 29 || v = 30 then 1 else 0

// --- CPU exceptions -> kernel panic (ap.fs) ---
// Per-vector stub at umExcPage + v*16: cli ; [push 0 if the CPU pushes no
// error code] ; push v ; jmp common. The common stub (umExcPage + 2048)
// takes the panic lock (losers, incl. CPUs stopped by the panic NMI, park),
// saves every register plus vector/error/RIP/CS/RFLAGS/RSP/SS/CR2/CR3 into
// panicArea, switches to the panic stack and panic context and calls
// panicFromException. #DF uses IST1 (own stack) so a blown stack still lands
// here instead of triple-faulting.
let umExcCommonOff = 2048

let umEmitImm (p: int) (opBytes: int[]) (imm: int) : int =
    umEmit p opBytes
    let q = p + Array.length opBytes
    umEmitImm64 q imm
    q + 8

let umEmitExcVector (p0: int) (v: int) =
    let common = umExcPage + umExcCommonOff
    ptrWrite8 p0 0xFA                                   // cli
    let mutable p = p0 + 1
    if umExcHasErrCode v = 0 then
        umEmit p [| 0x6A; 0x00 |]                       // push 0
        p <- p + 2
    umEmit p [| 0x6A; v |]                              // push v
    p <- p + 2
    ptrWrite8 p 0xE9                                    // jmp rel32 common
    ptrWrite32 (p + 1) (common - (p + 5))

// Save area writes: rcx/rdx/rbx/rbp/rsi/rdi/r8..r15 at reg*8
let umExcEmitSaveGprs (p0: int) : int =
    let mutable p = p0
    p <- umStRax p 1 8
    p <- umStRax p 2 16
    p <- umStRax p 3 24
    p <- umStRax p 5 40
    p <- umStRax p 6 48
    p <- umStRax p 7 56
    let mutable r = 8
    while r < 16 do
        p <- umStRax p r (r * 8)
        r <- r + 1
    p

// mov rcx, [rsp+k] ; mov [rax+off], rcx
let umExcEmitFrameWord (p: int) (k: int) (off: int) : int =
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; k |]
    umStRax (p + 5) 1 off

let umExcEmitSaveFrame (p0: int) : int =
    let mutable p = p0
    umEmit p [| 0x59 |]                                 // pop rcx (orig rax)
    p <- umStRax (p + 1) 1 0
    umEmit p [| 0x59 |]                                 // pop rcx (vector)
    p <- umStRax (p + 1) 1 128
    umEmit p [| 0x59 |]                                 // pop rcx (error code)
    p <- umStRax (p + 1) 1 136
    p <- umExcEmitFrameWord p 0 144                     // RIP
    p <- umExcEmitFrameWord p 8 152                     // CS
    p <- umExcEmitFrameWord p 16 160                    // RFLAGS
    p <- umExcEmitFrameWord p 24 168                    // RSP
    p <- umStRax p 1 32                                 //   (also as GPR rsp)
    p <- umExcEmitFrameWord p 32 176                    // SS
    umEmit p [| 0x0F; 0x20; 0xD1 |]                     // mov rcx, cr2
    p <- umStRax (p + 3) 1 184
    umEmit p [| 0x0F; 0x20; 0xD9 |]                     // mov rcx, cr3
    umStRax (p + 3) 1 192

// Switch to the panic stack/context and call the panic closure
let umExcEmitCall (p0: int) (closure: int) : int =
    let mutable p = umEmitImm p0 [| 0x48; 0xBC |] panicStackTop   // movabs rsp
    umEmit p [| 0x31; 0xED |]                                     // xor ebp, ebp
    p <- umEmitImm (p + 2) [| 0x49; 0xBE |] panicCtx              // movabs r14
    umEmit p [| 0x4D; 0x8B; 0x26 |]                               // mov r12, [r14]
    p <- umEmitImm (p + 3) [| 0x48; 0xBF |] closure               // movabs rdi
    umEmit p [| 0x4C; 0x8B; 0x5F; 0x08; 0x55; 0x48; 0x89; 0xE5; 0x41; 0xFF; 0xD3 |]
    p <- p + 11                                                   // r11=[rdi+8]; push rbp; mov rbp,rsp; call r11
    umEmit p [| 0xFA; 0xF4; 0xEB; 0xFD |]                         // cli; hlt; jmp hlt
    p + 4

// Lost the panic lock: park. NMIs (the panic stop signal) park silently;
// anything else (a fault inside the panic path, or a 2nd CPU) leaves
// "!EXC2 <vector> @<rip>" on COM1 first. Stack: rcx, rax, vector, err, rip.
let umExcEmitPark (p0: int) : int =
    umEmit p0 [| 0x48; 0x8B; 0x5C; 0x24; 0x10;      // mov rbx, [rsp+16]
                 0x48; 0x83; 0xFB; 0x02;            // cmp rbx, 2
                 0x74; 0x00;                        // je hlt (patched)
                 0x66; 0xBA; 0xF8; 0x03 |]          // mov dx, 0x3F8
    let jePos = p0 + 9
    let mutable p = p0 + 15
    p <- umEmitOutChar p 0x0A
    p <- umEmitOutChar p 0x21
    p <- umEmitOutChar p 0x45
    p <- umEmitOutChar p 0x58
    p <- umEmitOutChar p 0x43
    p <- umEmitOutChar p 0x32
    p <- umEmitOutChar p 0x20
    p <- umEmitHex64Rbx p
    p <- umEmitOutChar p 0x20
    p <- umEmitOutChar p 0x40
    umEmit p [| 0x48; 0x8B; 0x5C; 0x24; 0x20 |]     // mov rbx, [rsp+32] (rip)
    p <- umEmitHex64Rbx (p + 5)
    p <- umEmitOutChar p 0x0A
    ptrWrite8 (jePos + 1) (p - (jePos + 2))
    umEmit p [| 0xFA; 0xF4; 0xEB; 0xFD |]
    p + 4

// A CPU exception from ring 3 (saved CS = 0x23) kills only that isolated
// proc. NMI (the panic stop signal), #DF and #MC still panic. At the common
// stub [rsp] = vector, +8 error code, +16 the CPU frame (RIP, CS, ...):
//   cmp qword [rsp+0x18], 0x23 ; jne kern ; cmp qword [rsp], 2/8/18 ; je kern
//   push rax ; push rcx ; rax = umCurTable[LAPIC id] (this CPU's ICB)
//   ICB.FaultVec = vector+1, .FaultErr, .FaultRip, .FaultCr2 = CR2
//   then drop vector + error code and enter the ICB's timer stub as if the
//   timer had preempted ring 3: it saves the state, switches to the kernel
//   stack/CR3/ctx and switches to the host proc, which sees FaultVec <> 0.
let umExcStoreRcx (p: int) (off: int) : int =
    umEmit p [| 0x48; 0x89; 0x88 |]                 // mov [rax+disp32], rcx
    ptrWrite32 (p + 3) off
    p + 7

let umExcEmitRing3Kill (p0: int) : int =
    umEmit p0 [| 0x48; 0x83; 0x7C; 0x24; 0x18; 0x23; 0x0F; 0x85; 0; 0; 0; 0;
                 0x48; 0x83; 0x3C; 0x24; 0x02; 0x0F; 0x84; 0; 0; 0; 0;
                 0x48; 0x83; 0x3C; 0x24; 0x08; 0x0F; 0x84; 0; 0; 0; 0;
                 0x48; 0x83; 0x3C; 0x24; 0x12; 0x0F; 0x84; 0; 0; 0; 0;
                 0x50; 0x51; 0x48; 0xB8 |]
    let mutable p = p0 + 47
    umEmitImm64 p (lapicBase + 0x20); p <- p + 8
    umEmit p [| 0x8B; 0x00; 0xC1; 0xE8; 0x18; 0x48; 0xB9 |]; p <- p + 7
    umEmitImm64 p umCurTable; p <- p + 8
    umEmit p [| 0x48; 0x8B; 0x04; 0xC1;               // mov rax, [rcx+rax*8]
                0x48; 0x8B; 0x4C; 0x24; 0x10;         // mov rcx, [rsp+16] (vector)
                0x48; 0xFF; 0xC1 |]; p <- p + 12      // inc rcx
    p <- umExcStoreRcx p icbFaultVec
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x18 |]; p <- p + 5
    p <- umExcStoreRcx p icbFaultErr
    umEmit p [| 0x48; 0x8B; 0x4C; 0x24; 0x20 |]; p <- p + 5
    p <- umExcStoreRcx p icbFaultRip
    umEmit p [| 0x0F; 0x20; 0xD1 |]; p <- p + 3       // mov rcx, cr2
    p <- umExcStoreRcx p icbFaultCr2
    umEmit p [| 0x48; 0x05 |]; ptrWrite32 (p + 2) umOff_TimerStub; p <- p + 6
    umEmit p [| 0x48; 0x89; 0x44; 0x24; 0x18;         // mov [rsp+24], rax (target)
                0x59; 0x58;                           // pop rcx ; pop rax
                0x48; 0x83; 0xC4; 0x08;               // add rsp, 8 (vector)
                0xC3 |]; p <- p + 12                  // ret: target, rsp = CPU frame
    ptrWrite32 (p0 + 8) (p - (p0 + 12))
    ptrWrite32 (p0 + 19) (p - (p0 + 23))
    ptrWrite32 (p0 + 30) (p - (p0 + 34))
    ptrWrite32 (p0 + 41) (p - (p0 + 45))
    p

let umEmitExcCommon (closure: int) =
    let c0 = umExcPage + umExcCommonOff
    let c = if umCurTable <> 0 then umExcEmitRing3Kill c0 else c0
    umEmit c [| 0x50; 0x51 |]                                     // push rax; push rcx
    let mutable p = umEmitImm (c + 2) [| 0x48; 0xB8 |] (panicArea + 256)
    umEmit p [| 0xB9; 0x01; 0x00; 0x00; 0x00;                     // mov ecx, 1
                0x48; 0x87; 0x08;                                 // xchg [rax], rcx
                0x48; 0x85; 0xC9;                                 // test rcx, rcx
                0x0F; 0x85; 0; 0; 0; 0;                           // jnz park
                0x59 |]                                           // pop rcx
    let jnzPos = p + 11
    p <- umEmitImm (p + 18) [| 0x48; 0xB8 |] panicArea            // movabs rax, area
    p <- umExcEmitSaveGprs p
    p <- umExcEmitSaveFrame p
    p <- umExcEmitCall p closure
    ptrWrite32 (jnzPos + 2) (p - (jnzPos + 6))
    umExcEmitPark p

let mutable umDfStackTop = 0

let umInstallExcHandlers () =
    umExcPage <- pageAllocContiguous 1
    let df = pageAllocContiguous 16
    if df <> 0 then umDfStackTop <- df + 16 * 4096
    if umExcPage <> 0 && panicArea <> 0 && panicCtx <> 0 then
        memzero umExcPage 4096
        umEmitExcCommon (objAddr (fun () -> panicFromException ()))
        let mutable v = 0
        while v < 32 do
            umEmitExcVector (umExcPage + v * 16) v
            idtSetEntry v (umExcPage + v * 16)
            v <- v + 1
        ptrWrite8 (idtPage + 8 * 16 + 4) 1              // #DF on IST1
        ptrWrite64 (umAddr umOff_Tss + 36) umDfStackTop  // BSP TSS.IST1
        umEmit (umExcPage + 4080) [| 0x48; 0xCF |]  // iretq (spurious: no EOI)
        idtSetEntry 0xFF (umExcPage + 4080)

// Each AP gets its own GDT copy + TSS (so IST1 works there too; the
// trampoline GDT has no TSS). Called on the AP from apEntry.
let umApCpuSetup () =
    let pg = pageAllocContiguous 1
    let df = pageAllocContiguous 16
    if pg <> 0 && df <> 0 then
        memzero pg 4096
        let mutable i = 0
        while i < 64 do
            ptrWrite64 (pg + i) (ptrRead64 (umAddr umOff_Gdt + i))
            i <- i + 8
        let tss = pg + 256
        ptrWrite64 (tss + 36) (df + 16 * 4096)      // IST1
        ptrWrite16 (tss + 102) 104                  // no I/O bitmap
        ptrWrite16 (pg + 42) (tss &&& 0xFFFF)
        ptrWrite8 (pg + 44) ((tss >>> 16) &&& 0xFF)
        ptrWrite8 (pg + 45) 0x89                    // available 64-bit TSS
        ptrWrite8 (pg + 47) ((tss >>> 24) &&& 0xFF)
        ptrWrite32 (pg + 48) (tss >>> 32)
        ptrWrite16 (pg + 128) 63
        ptrWrite64 (pg + 130) pg
        cpuLgdt (pg + 128)
        cpuLtr 0x28
        if umTssTable <> 0 then ptrWrite64 (umTssTable + getLapicId () * 8) tss
        umSyscallMsrs ()

let usermodeRegisterFaultHandlers () =
    umInstallExcHandlers ()
    apCpuSetupHook <- fun () -> umApCpuSetup ()
    idtSetEntry 48 umTimerEntry
    umLog "[UM] exception + #PF + timer handlers wired\n"

// --- Isolated proc setup + dispatch loop ---

// Fill Ring3State with the initial entry state for the isolated proc.
let umZeroRing3Gprs () =
    let st = umAddr umOff_Ring3State
    let mutable i = 0
    while i < 128 do        // r3RAX..r3R15 occupy 0..120
        ptrWrite64 (st + i) 0
        i <- i + 8

let umSetupInitialRing3State () =
    umZeroRing3Gprs ()
    let st = umAddr umOff_Ring3State
    ptrWrite64 (st + r3RSP) ((icbGet icbUserStackVa) + 4096 - 16)
    ptrWrite64 (st + r3RIP) (icbGet icbUserCodeVa)
    ptrWrite64 (st + r3RFLAGS) 0x202     // reserved bit 1 + IF
    ptrWrite64 (st + r3CS) 0x23          // user CS, RPL 3
    ptrWrite64 (st + r3SS) 0x1B          // user SS, RPL 3
    ptrWrite64 (st + r3CR3) (icbGet icbUserPml4)
    ptrWrite64 (st + r3RDI) (icbGet icbSeed)   // _start(seed)

// Set up the isolated proc: initial register state + the trampoline stack
// that Ring3ProcSave points at. Ring3ProcSave is constant — the trampoline
// always re-reads the (mutable) Ring3State. The tramp-stack page itself was
// allocated in usermodeInit; we place the RET-to-trampoline slot near the
// top (the trampoline's pushes happen at page+2048, well clear of it).
let umSetupIsolatedProc () =
    umSetupInitialRing3State ()
    let trampTop = (icbGet icbTrampPage) + 4096 - 24
    ptrWrite64 trampTop (umAddr umOff_TrampStub)
    ptrWrite64 (trampTop + 8) 0
    ptrWrite64 (trampTop + 16) 0
    ptrWrite64 (umAddr umOff_Ring3ProcSave + 0) trampTop
    ptrWrite64 (umAddr umOff_Ring3ProcSave + 8) 0
    ptrWrite64 (umAddr umOff_Ring3ProcSave + 16) 0

// Dispatch the isolated proc: processSwitch from the dispatcher into the
// trampoline (Ring3ProcSave's stack RETs to it). Returns when the proc
// yields (umYield processSwitches back via DispatchSave).
let mutable umTrampClobbers = 0

// The trampoline's RET slot must still hold the trampoline address
let umTrampSlotCheck () =
    let slot = (icbGet icbTrampPage) + 4096 - 24
    let v = ptrRead64 slot
    if v <> umAddr umOff_TrampStub then
        umTrampClobbers <- umTrampClobbers + 1
        putS "[UM] tramp RET slot clobbered n="
        putd umTrampClobbers
        putS " value="
        putx v
        nl ()
        kernelPanic "ring-3 trampoline RET slot clobbered (interrupt during dispatch)"

let umDispatchIsolatedProc () =
    umTrampSlotCheck ()
    // Interrupts off from here to the trampoline's iretq: processSwitch RETs
    // off the tramp stack (RSP = trampTop + 8), so an interrupt taken before
    // the trampoline's own cli pushed its frame over the RET slot (SS = 0
    // lands there). The next dispatch then RET to 0 and ran through zeroed
    // low memory to a #UD at 0xE0000 (track I's soak; reproduced with
    // opt/fsc/irqstorm). The iretq sets IF again from Ring3State; the host
    // re-enables it after a yield or preempt.
    cpuCli ()
    processSwitch (umAddr umOff_DispatchSave) (umAddr umOff_Ring3ProcSave) (ctxSelfAddr ())

// Minimal scheduler loop: dispatch the isolated proc, regain control on
// yield, loop. (Native-proc interleaving comes next.)
let rec umMiniSched () =
    umDispatchIsolatedProc ()
    putS "[SCHED] isolated proc yielded\n"
    umMiniSched ()

// Set up the isolated proc and enter the dispatch loop. Replaces the old
// direct-IRETQ usermodeJumpRing3 — now the kernel keeps control between
// ring-3 dispatches.
let usermodeRunIsolated () =
    let kernelCr3 = cpuReadCr3 ()
    ptrWrite64 (umAddr umOff_KernelCr3) kernelCr3
    icbSet icbUserCr3 ((icbGet icbUserPml4))
    umSetupIsolatedProc ()
    umLog "[UM] isolated proc set up, entering dispatch loop\n"
    // Arm the LAPIC one-shot timer for preemption (ISR still just OUTs 'T'
    // until the timer-preempt save path is wired).
    lapicOneShot (umQuantumCount ())
    umMiniSched ()
    // unreachable

// --- Isolated proc as a scheduled process ---
// A native "host" proc owns the isolated proc: each turn it dispatches ring 3
// for one timer quantum (or until it yields), then yield_()s so the other
// native procs run. Ring 3 only ever runs on the BSP (the TSS, GDT and
// SYSCALL MSRs are only set up there), so on an AP the host just yields.

let umStopTimer () = ptrWrite32 lapicInitCount 0

// The ring-3 proc's output is mid-line (umOff_MidLine): the host stays quiet
// then, so its own lines don't split the proc's (os-kvm matches the hello
// line; KVM preempts in the middle of it).
let umHostReport1 (before: int) =
    let after = ptrRead64 (umAddr umOff_PreemptCount)
    if after = before then
        putS "[SCHED] isolated proc yielded\n"
    else
        if after < 4 || (after &&& 63) = 0 then
            putS "[SCHED] isolated proc preempted n="
            putd after
            putS " p="
            putd (icbGet icbIndex)
            nl ()

let umHostReport0 (before: int) =
    if ptrRead64 (umAddr umOff_MidLine) = 0 then umHostReport1 before

// quiet when the proc went to sleep (sleep syscall)
let umHostReport (before: int) =
    if (icbGet icbSleepUntil) = 0 then umHostReport0 before

// Make icb current on this CPU: the shared vector-48 entry, the SYSCALL
// entry (LSTAR) and interrupts from ring 3 (TSS.RSP0) all lead into it.
let umHostBind (icb: int) =
    let cpu = getLapicId ()
    ptrWrite64 (umCurTable + cpu * 8) icb
    let tss = ptrRead64 (umTssTable + cpu * 8)
    if tss <> 0 then ptrWrite64 (tss + 4) (ptrRead64 (icb + umOff_KernelRsp))
    cpuWriteMsr IA32_LSTAR (icb + umOff_SyscallStub)

let umHostDispatchOnce (icb: int) =
    cpuCli ()
    umHostBind icb
    let before = ptrRead64 (umAddr umOff_PreemptCount)
    // The SYSCALL stub and the timer ISR run F# with this ctx (the host's).
    ptrWrite64 (umAddr umOff_KernelR14) (ctxSelfAddr ())
    let q = umQuantumCount ()
    if q > 0 then
        schedRing3Cpu <- getLapicId ()
        isrWakeSetRing3Cpu schedRing3Cpu
        lapicOneShot q
        umDispatchIsolatedProc ()
        isrWakeSetRing3Cpu -1
        schedRing3Cpu <- -1
        cpuWriteCr3 (ptrRead64 (umAddr umOff_KernelCr3))
        umHostReport before
        // the canary scan reads most of the 128 KiB kernel stack: not on
        // every turn (it made each host turn ~1 ms under TCG)
        if ((icbGet icbHostTurns) &&& 15) = 0 then umKStackCheck ()
    // Back via yield (SYSCALL cleared IF) or timer preempt (interrupt gate
    // cleared IF): native procs run with interrupts on.
    umStopTimer ()
    icbSet icbHostTurns ((icbGet icbHostTurns) + 1)
    cpuSti ()
    if ((icbRead icb icbHostTurns) &&& 63) = 1 then bootStackCheck ()

// The isolated proc asked to sleep: block this host proc until then. The
// host may move CPUs inside sync: icb fields are read directly here.
let umHostSleep (icb: int) =
    // sync can return early (a stale timer entry): sleep until really due
    while icbRead icb icbSleepUntil > cpuRdtsc () do
        let _ = sync Never (icbRead icb icbSleepUntil - cpuRdtsc ())
        ()
    ptrWrite64 (icb + icbSleepUntil) 0

let umPteAddr (e: int) : int = e &&& ~~~0xFFF &&& ((1 <<< 52) - 1)

// free a page table's present leaves, then the table; returns pages freed
let umFreePt (pt: int) : int =
    let mutable n = 0
    let mutable i = 0
    while i < 512 do
        let e = ptrRead64 (pt + i * 8)
        if e &&& 1 = 1 then
            pageFree (umPteAddr e)
            n <- n + 1
        i <- i + 1
    pageFree pt
    n + 1

let umFreePd (pd: int) : int =
    let mutable n = 0
    let mutable i = 0
    while i < 512 do
        let e = ptrRead64 (pd + i * 8)
        if e &&& 0x81 = 1 then n <- n + umFreePt (umPteAddr e)
        i <- i + 1
    pageFree pd
    n + 1

// the user window's PDPT (PML4[1]): only its U/S entries are the proc's own
// (the rest mirror the kernel, supervisor-only)
let umFreeUserPdpt (pdpt: int) : int =
    let mutable n = 0
    let mutable j = 0
    while j < 512 do
        let e = ptrRead64 (pdpt + j * 8)
        if e &&& 0x85 = 5 then n <- n + umFreePd (umPteAddr e)
        j <- j + 1
    pageFree pdpt
    n + 1

// forget icb in the per-CPU and monitor tables
let umIcbUnlink (icb: int) =
    let mutable i = 0
    while i < 512 do
        if ptrRead64 (umCurTable + i * 8) = icb then ptrWrite64 (umCurTable + i * 8) 0
        if ptrRead64 (umIcbList + i * 8) = icb then ptrWrite64 (umIcbList + i * 8) 0
        i <- i + 1
    if umFirstIcb = icb then umFirstIcb <- 0

// Give back every page of a dead isolated proc: user pages + its page
// tables, XSAVE area, kernel stack (+ guard), trampoline page, the ICB.
let umIcbFree (icb: int) : int =
    umIcbUnlink icb
    let pml4 = icbRead icb icbUserPml4
    let mutable n = 0
    if pml4 <> 0 then
        let e1 = ptrRead64 (pml4 + 8)
        if e1 &&& 1 = 1 then n <- umFreeUserPdpt (umPteAddr e1)
        pageFree pml4
        n <- n + 1
    let fx = ptrRead64 (icb + umOff_FxArea)
    let fxPages = (umFxSize + 4095) / 4096
    if fx <> 0 then umPagesFree fx fxPages
    let g = icbRead icb icbKStackGuard
    if g <> 0 then umPagesFree g (umKStackPages + 1)
    let tp = icbRead icb icbTrampPage
    if tp <> 0 then pageFree tp
    pageFree icb
    let fxN = if fx <> 0 then fxPages else 0
    let gN = if g <> 0 then umKStackPages + 1 else 0
    let tN = if tp <> 0 then 1 else 0
    n + fxN + gN + tN + 1

let mutable umKilled = 0

let umKill (icb: int) =
    putS "[UM] isolated proc #"
    putd (icbRead icb icbIndex)
    putS " killed: vector="
    putd (icbRead icb icbFaultVec - 1)
    putS " err="
    putx (icbRead icb icbFaultErr)
    putS " rip="
    putx (icbRead icb icbFaultRip)
    putS " cr2="
    putx (icbRead icb icbFaultCr2)
    nl ()
    let n = umIcbFree icb
    putS "[UM] reclaimed pages="
    putd n
    nl ()
    umKilled <- umKilled + 1

// Host proc of one isolated proc. Any CPU: each turn binds the ICB to the
// CPU it runs on. A CPU exception in ring 3 ends it: the pages go back and
// the host returns (spawn's wrapper then calls processExit).
let rec umHostLoop (icb: int) =
    umHostSleep icb
    umSyncKernelHigh (icbRead icb icbUserPml4)
    umHostDispatchOnce icb
    if icbRead icb icbFaultVec <> 0 then umKill icb
    else
        yield_ ()
        umHostLoop icb

// SIMD-state test (opt/fsc/xmmtest): a native proc that keeps overwriting
// XMM0-15 with its own patterns and yields, so every ring-3 dispatch follows
// kernel code that trashed the vector registers. The ring-3 checker prints
// "X<reg>" if it ever sees a foreign value.
let mutable umXmmSmashStub = 0

let umXmmSmashBuild () =
    let pg = pageAllocContiguous 1
    ptrWrite64 pg 0
    ptrWrite64 (pg + 8) (pg + 16)
    let mutable p = pg + 16
    let mutable n = 0
    while n < 16 do
        // movabs rax, 0x5A5A5A5A_0n0n0n0n ; movq xmmN, rax ; punpcklqdq xmmN, xmmN
        umEmit p [| 0x48; 0xB8 |]
        umEmitImm64 (p + 2) ((0x5A5A5A5A <<< 32) + n * 0x01010101)
        p <- p + 10
        let rexq = if n >= 8 then 0x4C else 0x48
        ptrWrite8 p 0x66
        ptrWrite8 (p + 1) rexq
        ptrWrite8 (p + 2) 0x0F
        ptrWrite8 (p + 3) 0x6E
        ptrWrite8 (p + 4) (0xC0 ||| ((n &&& 7) <<< 3))
        p <- p + 5
        ptrWrite8 p 0x66
        if n >= 8 then
            ptrWrite8 (p + 1) 0x45
            p <- p + 1
        ptrWrite8 (p + 1) 0x0F
        ptrWrite8 (p + 2) 0x6C
        ptrWrite8 (p + 3) (0xC0 ||| ((n &&& 7) <<< 3) ||| (n &&& 7))
        p <- p + 4
        n <- n + 1
    ptrWrite8 p 0xC3
    umXmmSmashStub <- pg

let rec umXmmSmash (n: int) =
    let _ = callClosure1 umXmmSmashStub 0
    if (n &&& 0xFFF) = 0 then
        putS "[XMM] smasher rounds="
        putd n
        nl ()
    yield_ ()
    umXmmSmash (n + 1)

let umXmmTestStart () =
    if umXmmTest > 0 then
        umXmmSmashBuild ()
        let pid = spawn (fun () -> umXmmSmash 0)
        putS "[XMM] test on: ring-3 checkers="
        putd umXmmTest
        putS " + kernel XMM smasher pid="
        putd pid
        putS " save="
        putd umFxMode
        nl ()

// Initial register state + trampoline slot of icb, then spawn its host proc
// (any CPU). Returns the host's pid; ring 3 first runs when a CPU picks it.
let umSpawnIcb (icb: int) : int =
    if icb = 0 then 0
    else
        let prev = umCur ()
        umCurSet icb
        umSetupIsolatedProc ()
        umCurSet prev
        let pid = spawn (fun () -> umHostLoop icb)
        ptrWrite64 (icb + icbHostPid) pid
        umLog "[UM] isolated proc #"
        putd (icbRead icb icbIndex)
        putS " host pid="
        putd pid
        nl ()
        pid

// Spawn an isolated proc from an ELF image held in pages at elfBuf (the
// buffer is adopted: freed once loaded) with rings h0 / h1 as its handles 0
// and 1 (0 = none). Callable from any native proc. Returns the host pid, or
// 0. The rings are borrowed: the caller keeps owning them.
let umSpawnElf (elfBuf: int) (elfLen: int) (h0: int) (h1: int) : int =
    let icb = umIcbNewBuf elfBuf elfLen 0
    if icb = 0 then 0
    else
        ptrWrite64 (icb + icbHandles) h0
        ptrWrite64 (icb + icbHandles + 8) h1
        umSpawnIcb icb

// Fairness monitor (opt/fsc/r3multi): every second prints how far each
// counter proc got: "[R3] round=<r> d=<delta0> <delta1> ...". The counters
// live in each proc's IPC page (+256), written by ring 3 only.

let umR3Delta (i: int) : int =
    let icb = ptrRead64 (umIcbList + i * 8)
    if icb = 0 then 0
    else
        let c = ptrRead64 (icbRead icb icbIpcPhys + 256)
        let d = c - icbRead icb 1160
        ptrWrite64 (icb + 1160) c
        d

let rec umR3Monitor (round: int) =
    let _ = sync Never (tscPerUs * 1000000)
    putS "[R3] round="
    putd round
    putS " d="
    let mutable i = 0
    while i < umListCount do
        putS " "
        putd (umR3Delta i)
        i <- i + 1
    nl ()
    umR3Monitor (round + 1)

let umKnobDigit (name: string) : int =
    let key = fwcfgFind name
    if key = 0 then 0
    else
        fwcfgSel key
        let d = fwcfgByte () - 0x30
        if d >= 1 && d <= 9 then d else 1

let umIcbNew (elf: int[]) (elfLen: int) (seed: int) : int =
    umIcbNewBuf (umMaterializeElf elf elfLen) elfLen seed

let umStartOne (elf: int[]) (elfLen: int) (seed: int) : int =
    let icb = umIcbNew elf elfLen seed
    if icb <> 0 && umListCount < 512 then
        ptrWrite64 (umIcbList + umListCount * 8) icb
        umListCount <- umListCount + 1
    umSpawnIcb icb

// n procs from one image, seeds 1..n; returns the first host pid
let rec umStartN (elf: int[]) (elfLen: int) (i: int) (n: int) (first: int) : int =
    if i >= n then first
    else
        let pid = umStartOne elf elfLen (i + 1)
        let f = if first = 0 then pid else first
        umStartN elf elfLen (i + 1) n f

let umStartXmm () : int =
    let first = umStartN xmmTestElf xmmTestElfLen 0 umXmmTest 0
    umXmmTestStart ()
    first

let umStartMulti (n: int) : int =
    let first = umStartN counterElf counterElfLen 0 n 0
    let _ = spawn (fun () -> umR3Monitor 1)
    putS "[R3] multi: "
    putd n
    putS " counter procs\n"
    first

// Fault churn (opt/fsc/r3fault=<rounds>): 2 counter procs + monitor keep
// running while a native proc starts faulting isolated procs one at a time,
// kinds 1..umFaultKinds per round (see faultElf), each killed + reclaimed before the
// next. "[R3F] round=<r> free=<free pages>" after each round: a leak shows as
// a falling free count.
let umFaultKinds = 8

let umFaultWait (k: int) =
    while umKilled < k do
        let _ = sync Never (tscPerUs * 1000)
        ()

let rec umFaultChurn (r: int) (rounds: int) =
    if r < rounds then
        let mutable kind = 1
        while kind <= umFaultKinds do
            let want = umKilled + 1
            let _ = umSpawnIcb (umIcbNew faultElf faultElfLen kind)
            umFaultWait want
            kind <- kind + 1
        putS "[R3F] round="
        putd (r + 1)
        putS " free="
        putd freePages
        nl ()
        umFaultChurn (r + 1) rounds

let umStartFault (rounds: int) : int =
    let first = umStartMulti 2
    let _ = spawn (fun () -> umFaultChurn 0 rounds)
    putS "[R3F] fault churn: rounds="
    putd rounds
    nl ()
    first

// Ring handoff test (opt/fsc/r3ring): a native echo service makes a request
// and a reply ring, spawns ringEchoElf from a page buffer with them as
// handles 0 / 1, and answers each request v with 3v until v = 0. The client
// checks every reply, then that unset (7) and out-of-range (200) handles
// read as -1, and prints "D" (or "E" / "B").
let rec umRingPut (rb: int) (v: int) =
    if ringTryWrite rb v = 0 then
        yield_ ()
        umRingPut rb v

let rec umEchoServe (req: int) (resp: int) (n: int) =
    let v = ringTryRead req
    if v = -1 then
        yield_ ()
        umEchoServe req resp n
    else umEchoServe2 req resp n v

and umEchoServe2 (req: int) (resp: int) (n: int) (v: int) =
    if v = 0 then
        putS "[R3R] echo done n="
        putd n
        nl ()
    else
        umRingPut resp (v * 3)
        umEchoServe req resp (n + 1)

let umEchoStart () =
    let req = ringCreate 64
    let resp = ringCreate 64
    let buf = umMaterializeElf ringEchoElf ringEchoElfLen
    let pid = if req <> 0 && resp <> 0 && buf <> 0 then umSpawnElf buf ringEchoElfLen req resp else 0
    putS "[R3R] echo client host pid="
    putd pid
    nl ()
    if pid > 0 then umEchoServe req resp 0

// Start the isolated procs. Default: the C demo. opt/fsc/r3multi=<n>: n
// counter procs + the fairness monitor. opt/fsc/xmmtest=<n>: n SIMD checkers
// + the native XMM smasher. Returns the first host's pid.
let usermodeStartIsolated () : int =
    umIcbList <- pageAllocContiguous 1
    memzero umIcbList 4096
    let multi = umKnobDigit "opt/fsc/r3multi"
    let faults = umKnobDigit "opt/fsc/r3fault"
    if fwcfgFind "opt/fsc/r3ring" <> 0 then spawn (fun () -> umEchoStart ())
    elif umXmmTest > 0 then umStartXmm ()
    elif faults > 0 then umStartFault faults
    elif multi > 0 then umStartMulti multi
    else umStartOne helloElf helloElfLen 0

let usermodeTest () =
    usermodeInit ()
    usermodeLoadGdt ()
    usermodeInitSyscall ()
    cpuSti ()
    usermodeRunIsolated ()

// ----------------------------------------------------------------------------
// Wakeup latency under ring-3 load. The ring-3 demo busy-loops (no PAUSE)
// until shared[120] is set; meanwhile a native proc sleeps 200 us at a time
// and measures how late it wakes. With one CPU this used to take a whole
// isolated-proc quantum (~170 ms); now the quantum is cut at the next timer
// deadline and wakeups preempt ring 3. Report-only (see umLatTest).
// ----------------------------------------------------------------------------
let umLatIters = 20

let umLatOnce (sleepTsc: int) =
    let t0 = cpuRdtsc ()
    let _ = sync Never sleepTsc
    let late = cpuRdtsc () - t0 - sleepTsc
    if late > 0 then late else 0

let umLatSamples : int[] = Array.zeroCreate 64

// sort the first n samples (insertion sort; n is small)
let rec umLatInsert (j: int) =
    if j > 0 && umLatSamples.[j - 1] > umLatSamples.[j] then
        let t = umLatSamples.[j]
        umLatSamples.[j] <- umLatSamples.[j - 1]
        umLatSamples.[j - 1] <- t
        umLatInsert (j - 1)

let rec umLatSort (i: int) (n: int) =
    if i < n then
        umLatInsert i
        umLatSort (i + 1) n

// Report-only (timing under TCG on a loaded host is not a boot assertion):
// prints median / p90 / worst wake lateness and PASS or WARN against the
// target (median < 1 ms, p90 < 5 ms). scripts/test_os_ring3_latency.sh
// asserts it.
let umLatTest () =
    while icbRead umFirstIcb icbHostTurns < 4 do
        let _ = sync Never (tscPerUs * 1000)
        ()
    let sleepTsc = 200 * tscPerUs
    // warm-up wake, not counted
    let _ = umLatOnce sleepTsc
    let mutable i = 0
    while i < umLatIters do
        umLatSamples.[i] <- umLatOnce sleepTsc
        i <- i + 1
    // irqstorm: keep ring 3 busy (preempted every quantum) for the stress
    if stormOn = 0 then ptrWrite8 (icbRead umFirstIcb icbIpcPhys + 120) 1
    umLatSort 1 umLatIters
    let med = umLatSamples.[umLatIters / 2] / tscPerUs
    let p90 = umLatSamples.[(umLatIters * 9) / 10] / tscPerUs
    let worst = umLatSamples.[umLatIters - 1] / tscPerUs
    putS "[LAT] wake under ring-3 load: cpu="
    putd (getLapicId ())
    putS " cpus="
    putd smpCpusOnline
    putS " n="
    putd umLatIters
    putS " median-us="
    putd med
    putS " p90-us="
    putd p90
    putS " worst-us="
    putd worst
    if med < 1000 && p90 < 5000 then putS " PASS\n" else putS " WARN\n"

let umLatStart () =
    if umFirstIcb <> 0 && tscPerUs > 0 then
        let _ = spawn (fun () -> umLatTest ())
        ()
