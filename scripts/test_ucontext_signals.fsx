#load "../os/user_process.fs"

open System
open System.IO
open System.Text.RegularExpressions
open UserProcess

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectOk name res =
    match res with
    | Ok v ->
        passed <- passed + 1
        v
    | Error e ->
        failed <- failed + 1
        failwithf "FAIL: %s (unexpected Error %A)" name e

let expectErr name expected res =
    match res with
    | Error e when e = expected -> passed <- passed + 1
    | Error e ->
        failed <- failed + 1
        printfn "FAIL: %s (expected Error %A, got Error %A)" name expected e
    | Ok _ ->
        failed <- failed + 1
        printfn "FAIL: %s (expected Error %A, got Ok)" name expected

let getI32LE (buf: byte[]) (off: int) : int =
    int (uint32 buf.[off]
         ||| (uint32 buf.[off + 1] <<< 8)
         ||| (uint32 buf.[off + 2] <<< 16)
         ||| (uint32 buf.[off + 3] <<< 24))

let getI64LE (buf: byte[]) (off: int) : int64 =
    let lo = int64 (uint32 buf.[off]
                    ||| (uint32 buf.[off + 1] <<< 8)
                    ||| (uint32 buf.[off + 2] <<< 16)
                    ||| (uint32 buf.[off + 3] <<< 24))
    let hi = int64 (uint32 buf.[off + 4]
                    ||| (uint32 buf.[off + 5] <<< 8)
                    ||| (uint32 buf.[off + 6] <<< 16)
                    ||| (uint32 buf.[off + 7] <<< 24))
    lo ||| (hi <<< 32)

let putI64LE (buf: byte[]) (off: int) (v: int64) : unit =
    let u = uint64 v
    for i = 0 to 7 do
        buf.[off + i] <- byte ((u >>> (i * 8)) &&& 0xFFUL)

let repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let fullRights = { CanDerive = true; CanSpawn = true; CanHandover = true }
let page = 4096L
let codeBase = userWindowBase + 0x10000L
let dataBase = userWindowBase + 0x30000L
let stackBase = userWindowBase + 0x40000L
let stackTop = stackBase + 4L * page - 16L

let makeUserProc (root: Domain) (baseOff: int64) =
    let cVa = userWindowBase + baseOff
    let dVa = cVa + 0x10000L
    let sVa = cVa + 0x20000L
    let segs = [|
        { UserVa = cVa; Pages = 2; Kind = CodeRx; InitialBytes = None }
        { UserVa = dVa; Pages = 2; Kind = PrivateRwNx; InitialBytes = None }
        { UserVa = sVa; Pages = 4; Kind = PrivateRwNx; InitialBytes = None }
    |]
    let sb = expectOk "spawn user process" (spawn root segs cVa defaultStackVa)
    (sb, cVa, dVa, sVa, sVa + 4L * page - 16L)

let sampleCtx (rip: int64) (rsp: int64) : UContext =
    {
        Magic = ucontextMagic
        Version = ucontextVersion
        Signo = 0
        Rax = 0x1111111111111111L
        Rbx = 0x2222222222222222L
        Rcx = 0x3333333333333333L
        Rdx = 0x4444444444444444L
        Rsi = 0x5555555555555555L
        Rdi = 0x6666666666666666L
        Rbp = rsp + 0x100L
        Rsp = rsp
        R8  = 0x0808080808080808L
        R9  = 0x0909090909090909L
        R10 = 0x0A0A0A0A0A0A0A0AL
        R11 = 0x0B0B0B0B0B0B0B0BL
        R12 = 0x0C0C0C0C0C0C0C0CL
        R13 = 0x0D0D0D0D0D0D0D0DL
        R14 = 0x0E0E0E0E0E0E0E0EL
        R15 = 0x0F0F0F0F0F0F0F0FL
        Rip = rip
        Rflags = 0x246L
        Cs = userCs
        Ss = userSs
        FaultAddr = 0L
        ErrCode = 0L
        SigMask = 0L
        Reserved = 0L
    }

// ---------------------------------------------------------------------------
// 1. Exact byte-for-byte ABI layout matching user/dotnet-pal/rbt_pal.h
// ---------------------------------------------------------------------------
let testAbiLayout () =
    let uc = {
        Magic = ucontextMagic
        Version = ucontextVersion
        Signo = sigSegv
        Rax = 0x01L; Rbx = 0x02L; Rcx = 0x03L; Rdx = 0x04L
        Rsi = 0x05L; Rdi = 0x06L; Rbp = 0x07L; Rsp = 0x08L
        R8  = 0x09L; R9  = 0x0AL; R10 = 0x0BL; R11 = 0x0CL
        R12 = 0x0DL; R13 = 0x0EL; R14 = 0x0FL; R15 = 0x10L
        Rip = 0x11L; Rflags = 0x202L; Cs = userCs; Ss = userSs
        FaultAddr = 0x12345678L; ErrCode = 0x06L
        SigMask = 0x1400L; Reserved = 0L
    }
    let bytes = encodeUContext uc
    check "ucontext size == 208" (bytes.Length = 208 && ucontextSize = 208)
    check "offset magic == 0" (getI64LE bytes 0 = ucontextMagic)
    check "offset version == 8" (getI32LE bytes 8 = 1)
    check "offset signo == 12" (getI32LE bytes 12 = sigSegv)
    check "offset rax == 16" (getI64LE bytes 16 = 0x01L)
    check "offset rbx == 24" (getI64LE bytes 24 = 0x02L)
    check "offset rcx == 32" (getI64LE bytes 32 = 0x03L)
    check "offset rdx == 40" (getI64LE bytes 40 = 0x04L)
    check "offset rsi == 48" (getI64LE bytes 48 = 0x05L)
    check "offset rdi == 56" (getI64LE bytes 56 = 0x06L)
    check "offset rbp == 64" (getI64LE bytes 64 = 0x07L)
    check "offset rsp == 72" (getI64LE bytes 72 = 0x08L)
    check "offset r8  == 80" (getI64LE bytes 80 = 0x09L)
    check "offset r9  == 88" (getI64LE bytes 88 = 0x0AL)
    check "offset r10 == 96" (getI64LE bytes 96 = 0x0BL)
    check "offset r11 == 104" (getI64LE bytes 104 = 0x0CL)
    check "offset r12 == 112" (getI64LE bytes 112 = 0x0DL)
    check "offset r13 == 120" (getI64LE bytes 120 = 0x0EL)
    check "offset r14 == 128" (getI64LE bytes 128 = 0x0FL)
    check "offset r15 == 136" (getI64LE bytes 136 = 0x10L)
    check "offset rip == 144" (getI64LE bytes 144 = 0x11L)
    check "offset rflags == 152" (getI64LE bytes 152 = 0x202L)
    check "offset cs == 160" (getI64LE bytes 160 = 0x23L)
    check "offset ss == 168" (getI64LE bytes 168 = 0x1BL)
    check "offset fault_addr == 176" (getI64LE bytes 176 = 0x12345678L)
    check "offset err_code == 184" (getI64LE bytes 184 = 0x06L)
    check "offset sigmask == 192" (getI64LE bytes 192 = 0x1400L)
    check "offset reserved == 200" (getI64LE bytes 200 = 0L)

    let decoded = expectOk "decodeUContext roundtrip" (decodeUContext bytes 0)
    check "decodeUContext matches original" (decoded = uc)

    let si = {
        SiSigno = sigUsr1; SiErrno = 0; SiCode = 2; SiTid = 7
        SiAddr = 0xABCDL; SiErrCode = 4L; SiValue = 99L; Reserved = 0L
    }
    let siBytes = encodeSigInfo si
    check "siginfo size == 48" (siBytes.Length = 48 && siginfoSize = 48)
    check "si_signo @0" (getI32LE siBytes 0 = sigUsr1)
    check "si_errno @4" (getI32LE siBytes 4 = 0)
    check "si_code @8" (getI32LE siBytes 8 = 2)
    check "si_tid @12" (getI32LE siBytes 12 = 7)
    check "si_addr @16" (getI64LE siBytes 16 = 0xABCDL)
    check "si_err_code @24" (getI64LE siBytes 24 = 4L)
    check "si_value @32" (getI64LE siBytes 32 = 99L)
    check "si reserved @40" (getI64LE siBytes 40 = 0L)

    // Cross-check C header _Static_assert offsets directly against F# ABI constants.
    let headerPath = Path.Combine(repoRoot, "user", "dotnet-pal", "rbt_pal.h")
    let header = File.ReadAllText(headerPath)
    let expectedAsserts = [
        ("rbt_ucontext_t", 208)
        ("rbt_siginfo_t", 48)
    ]
    for (tname, sz) in expectedAsserts do
        let needle = sprintf "_Static_assert(sizeof(%s) == %dU" tname sz
        check (sprintf "rbt_pal.h contains %s" needle) (header.Contains needle)

    let fieldOffsets = [
        ("magic", 0); ("version", 8); ("signo", 12)
        ("rax", 16); ("rbx", 24); ("rcx", 32); ("rdx", 40)
        ("rsi", 48); ("rdi", 56); ("rbp", 64); ("rsp", 72)
        ("r8", 80); ("r9", 88); ("r10", 96); ("r11", 104)
        ("r12", 112); ("r13", 120); ("r14", 128); ("r15", 136)
        ("rip", 144); ("rflags", 152); ("cs", 160); ("ss", 168)
        ("fault_addr", 176); ("err_code", 184); ("sigmask", 192); ("reserved", 200)
    ]
    for (fname, foff) in fieldOffsets do
        let needle = sprintf "offsetof(rbt_ucontext_t, %s) == %dU" fname foff
        check (sprintf "rbt_pal.h offset %s == %d" fname foff) (header.Contains needle)

// ---------------------------------------------------------------------------
// 2. RFLAGS sanitization strips privileged bits and preserves user flags + IF=1
// ---------------------------------------------------------------------------
let testRflagsSanitization () =
    // Trying to set IOPL=3, NT, VM, VIF, VIP, TF, RF, AC, ID, and upper bits + clear IF
    let hostile = 0xFFFFFFFFFFFFF000L ||| 0x03000L ||| 0x04000L ||| 0x20000L ||| 0x80000L ||| 0x100000L ||| 0x100L ||| 0x10000L ||| 0x40000L ||| 0x200000L
    let s1 = sanitizeRflags hostile
    check "hostile rflags stripped to IF|Reserved1" (s1 = 0x202L)
    check "IF=0 forced back to IF=1" ((sanitizeRflags 0L) = 0x202L)
    check "IOPL stripped" ((sanitizeRflags 0x3202L &&& 0x3000L) = 0L)
    check "NT stripped" ((sanitizeRflags 0x4202L &&& 0x4000L) = 0L)
    check "VM stripped" ((sanitizeRflags 0x20202L &&& 0x20000L) = 0L)
    check "VIF stripped" ((sanitizeRflags 0x80202L &&& 0x80000L) = 0L)
    check "VIP stripped" ((sanitizeRflags 0x100202L &&& 0x100000L) = 0L)
    check "TF stripped" ((sanitizeRflags 0x302L &&& 0x100L) = 0L)
    check "RF stripped" ((sanitizeRflags 0x10202L &&& 0x10000L) = 0L)
    check "AC stripped" ((sanitizeRflags 0x40202L &&& 0x40000L) = 0L)
    check "ID stripped" ((sanitizeRflags 0x200202L &&& 0x200000L) = 0L)
    // User arithmetic flags CF|PF|AF|ZF|SF|DF|OF = 0xCD5 preserved with IF=1|Reserved1 = 0x202
    let arith = 0x001L ||| 0x004L ||| 0x010L ||| 0x040L ||| 0x080L ||| 0x400L ||| 0x800L
    check "arithmetic flags + DF preserved with IF=1" (sanitizeRflags arith = (arith ||| 0x202L))
    check "arithmetic flags + hostile bits yields exact clean flags" (sanitizeRflags (arith ||| hostile) = (arith ||| 0x202L))

// ---------------------------------------------------------------------------
// 3. Canonical VA validation, alignment, frame overflow & user process bounds
// ---------------------------------------------------------------------------
let testCanonicalAndBounds () =
    check "low null rejected" (not (isCanonicalUserVa 0L))
    check "below 64 KiB rejected" (not (isCanonicalUserVa 0xF000L))
    check "64 KiB accepted" (isCanonicalUserVa 0x10000L)
    check "userWindowBase accepted" (isCanonicalUserVa userWindowBase)
    check "top canonical user byte accepted" (isCanonicalUserVa 0x00007FFFFFFFFFFFL)
    check "non-canonical boundary rejected" (not (isCanonicalUserVa 0x0000800000000000L))
    check "kernel half rejected" (not (isCanonicalUserVa -0x80000000L))
    check "kernel text rejected" (not (isCanonicalUserVa 0xFFFFFFFF80000000L))

    // Frame layout overflow / underflow / alignment
    expectErr "frame push at kernel RSP rejected" InvalidAddress (computeSignalFrameLayout 0x0000800000000000L)
    expectErr "frame push at sign-extended kernel RSP rejected" InvalidAddress (computeSignalFrameLayout -0x1000L)
    expectErr "frame push near low guard underflow rejected" InvalidAddress (computeSignalFrameLayout 0x10100L)
    let layout = expectOk "valid frame layout" (computeSignalFrameLayout (stackTop - 7L))
    check "uctx 16-byte aligned" ((layout.UContextVa &&& 15L) = 0L)
    check "siginfo 16-byte aligned" ((layout.SigInfoVa &&& 15L) = 0L)
    check "ret slot SysV entry aligned (% 16 == 8)" ((layout.RetSlotVa &&& 15L) = 8L)
    check "red zone of 128 bytes respected" (layout.FrameHiVa <= (stackTop - 7L) - 128L)
    check "layout ordered cleanly" (layout.RetSlotVa + 8L = layout.UContextVa && layout.UContextVa + int64 ucontextSize = layout.SigInfoVa && layout.SigInfoVa + int64 siginfoSize = layout.FrameHiVa)

    // User process registration & restore bounds checks
    let root = createRoot 128 8
    let (sb, cVa, dVa, sVa, sTop) = makeUserProc root 0x10000L
    let th = expectOk "spawn main thread" (spawnThread sb cVa sTop 0L)
    let handlerVa = cVa + 0x200L
    let restorerVa = cVa + 0x300L

    expectErr "reject non-executable handler (data VA)" InvalidAddress (registerSigHandler sb sigSegv dVa saSiginfo 0L restorerVa)
    expectErr "reject kernel handler VA" InvalidAddress (registerSigHandler sb sigSegv 0xFFFFFFFF80001000L saSiginfo 0L restorerVa)
    expectErr "reject non-executable restorer" InvalidAddress (registerSigHandler sb sigSegv handlerVa saSiginfo 0L dVa)
    expectErr "reject unsupported signal 99" InvalidAddress (registerSigHandler sb 99 handlerVa saSiginfo 0L restorerVa)
    expectErr "reject unknown SA flag" InvalidAddress (registerSigHandler sb sigSegv handlerVa 0x100L 0L restorerVa)
    expectOk "register valid SIGSEGV handler" (registerSigHandler sb sigSegv handlerVa saSiginfo 0L restorerVa)

    // Read-only stack page rejects signal frame push (fail closed)
    let roStack = sVa + page
    expectOk "protect stack page RO" (protectPages sb roStack 1 ReadOnly)
    let roCtx = sampleCtx (cVa + 0x40L) (roStack + 0x400L)
    expectErr "frame push onto RO stack fails closed" Denied (pushSignalFrame sb th sigSegv 0L 0L roCtx)
    check "failed push leaves InSignalFrame=false" (not th.InSignalFrame)

    // Tampered ucontext restore checks
    let baseUc = sampleCtx (cVa + 0x50L) sTop
    let badCases = [
        ("wrong magic", { baseUc with Magic = 0xDEADBEEFL })
        ("wrong version", { baseUc with Version = 2 })
        ("ring-0 CS=0x08", { baseUc with Cs = 0x08L })
        ("ring-0 SS=0x10", { baseUc with Ss = 0x10L })
        ("kernel RIP", { baseUc with Rip = 0xFFFFFFFF80001000L })
        ("non-canonical RIP", { baseUc with Rip = 0x0000800000000000L })
        ("RW data RIP", { baseUc with Rip = dVa })
        ("unmapped RIP", { baseUc with Rip = userWindowBase + 0x900000L })
        ("kernel RSP", { baseUc with Rsp = 0xFFFFFFFF80002000L })
        ("RX code RSP", { baseUc with Rsp = cVa })
        ("unmapped RSP", { baseUc with Rsp = userWindowBase + 0x900000L })
    ]
    for (label, badUc) in badCases do
        let raw = encodeUContext badUc
        expectOk ("write " + label) (writeGuest sb dVa raw 0 ucontextSize)
        expectErr ("reject sigreturn " + label) InvalidAddress (sigreturnWithContext sb th dVa)

    expectErr "reject unaligned uctx pointer" InvalidAddress (sigreturnWithContext sb th (dVa + 4L))
    expectErr "reject kernel uctx pointer" InvalidAddress (sigreturnWithContext sb th 0xFFFFFFFF80001000L)
    revokeDomain root

// ---------------------------------------------------------------------------
// 4. Simulated #PF null-check rewrite + sigreturn restores exact modified regs
// ---------------------------------------------------------------------------
let testNullCheckPfRewrite () =
    let root = createRoot 128 8
    let (sb, cVa, _dVa, _sVa, sTop) = makeUserProc root 0x10000L
    let th = expectOk "spawn thread" (spawnThread sb cVa sTop 0L)
    let faultRip = cVa + 0x100L
    let resumeRip = cVa + 0x104L // skip 4-byte faulting mov
    let handlerVa = cVa + 0x200L
    let restorerVa = cVa + 0x300L
    let nullVa = 0x0L

    expectOk "register SIGSEGV handler" (registerSigHandler sb sigSegv handlerVa saSiginfo (1L <<< sigUsr1) restorerVa)
    let preFault = sampleCtx faultRip sTop
    let preFaultWithFlags = { preFault with Rflags = 0x246L }
    let (entryCtx, layout) = expectOk "push #PF SIGSEGV frame" (pushSignalFrame sb th sigSegv nullVa 0x04L preFaultWithFlags)

    check "handler entry rip" (entryCtx.Rip = handlerVa)
    check "handler entry rdi == SIGSEGV" (entryCtx.Rdi = int64 sigSegv)
    check "handler entry rsi == siginfoVa" (entryCtx.Rsi = layout.SigInfoVa)
    check "handler entry rdx == uctxVa" (entryCtx.Rdx = layout.UContextVa)
    check "handler entry rsp == retSlot" (entryCtx.Rsp = layout.RetSlotVa)
    check "handler entry rflags == 0x202" (entryCtx.Rflags = 0x202L)
    check "thread marked InSignalFrame" th.InSignalFrame
    check "SIGSEGV and handler mask blocked" (th.SignalMask = ((1L <<< sigSegv) ||| (1L <<< sigUsr1)))

    // Verify restorer trampoline written at [rsp]
    let retSlotBuf = Array.zeroCreate<byte> 8
    expectOk "read retSlot" (readGuest sb layout.RetSlotVa retSlotBuf 0 8)
    check "retSlot contains restorerVa" (getI64LE retSlotBuf 0 = restorerVa)

    // Read siginfo_t and ucontext_t from user stack
    let siBuf = Array.zeroCreate<byte> siginfoSize
    expectOk "read siginfo" (readGuest sb layout.SigInfoVa siBuf 0 siginfoSize)
    check "siginfo si_signo == SIGSEGV" (getI32LE siBuf 0 = sigSegv)
    check "siginfo si_tid == th.Id" (getI32LE siBuf 12 = th.Id)
    check "siginfo si_addr == nullVa" (getI64LE siBuf 16 = nullVa)
    check "siginfo si_err_code == 4" (getI64LE siBuf 24 = 4L)

    let ucBuf = Array.zeroCreate<byte> ucontextSize
    expectOk "read pushed ucontext" (readGuest sb layout.UContextVa ucBuf 0 ucontextSize)
    let savedUc = expectOk "decode pushed ucontext" (decodeUContext ucBuf 0)
    check "saved rip matches faulting rip" (savedUc.Rip = faultRip)
    check "saved rsp matches original rsp" (savedUc.Rsp = sTop)
    check "saved rax matches original rax" (savedUc.Rax = preFault.Rax)
    check "saved r15 matches original r15" (savedUc.R15 = preFault.R15)

    // Recursive fault while InSignalFrame is rejected
    expectErr "recursive signal frame push blocked" Denied (pushSignalFrame sb th sigSegv nullVa 4L entryCtx)

    // Handler rewrites rip past faulting instruction, sets rax=0xBEEF, rbx=0xCAFE,
    // and attempts to smuggle IOPL=3 + IF=0 + ZF=1 + CF=1.
    let modifiedUc = {
        savedUc with
            Rip = resumeRip
            Rax = 0xBEEFL
            Rbx = 0xCAFEL
            Rflags = 0x3041L // IOPL=3, ZF=1, CF=1, IF=0
    }
    let modBytes = encodeUContext modifiedUc
    expectOk "write modified ucontext" (writeGuest sb layout.UContextVa modBytes 0 ucontextSize)

    // Sigreturn restores modified registers and strips privileged rflags bits
    let restored = expectOk "sigreturn restores modified context" (sigreturnWithContext sb th layout.UContextVa)
    check "restored rip == resumeRip" (restored.Rip = resumeRip)
    check "restored rsp == original sTop" (restored.Rsp = sTop)
    check "restored rax == 0xBEEF" (restored.Rax = 0xBEEFL)
    check "restored rbx == 0xCAFE" (restored.Rbx = 0xCAFEL)
    check "restored r12 preserved" (restored.R12 = preFault.R12)
    check "restored rflags sanitized (ZF|CF|IF|Res1)" (restored.Rflags = (0x41L ||| 0x202L))
    check "restored cs == userCs" (restored.Cs = userCs)
    check "restored ss == userSs" (restored.Ss = userSs)
    check "InSignalFrame cleared after sigreturn" (not th.InSignalFrame)
    check "SignalMask restored to 0" (th.SignalMask = 0L)

    // Also verify vectorToSignal mapping
    check "vec 14 -> SIGSEGV" (vectorToSignal 14 = sigSegv)
    check "vec 13 -> SIGSEGV" (vectorToSignal 13 = sigSegv)
    check "vec 0  -> SIGFPE" (vectorToSignal 0 = sigFpe)
    check "vec 6  -> SIGILL" (vectorToSignal 6 = sigIll)
    check "vec 3  -> SIGTRAP" (vectorToSignal 3 = sigTrap)
    check "vec 17 -> SIGBUS" (vectorToSignal 17 = sigBus)
    check "vec 99 -> 0" (vectorToSignal 99 = 0)
    revokeDomain root

// ---------------------------------------------------------------------------
// 5. THREAD_SIGNAL (SIGUSR1/SIGUSR2), cross-process -EPERM & single delivery
// ---------------------------------------------------------------------------
let testThreadSignal () =
    let root = createRoot 256 16
    let (sbA, cVaA, _dVaA, _sVaA, sTopA) = makeUserProc root 0x10000L
    let (sbB, cVaB, _dVaB, _sVaB, sTopB) = makeUserProc root 0x50000L
    let tA1 = expectOk "spawn tA1" (spawnThread sbA cVaA sTopA 0L)
    let tA2 = expectOk "spawn tA2" (spawnThread sbA cVaA (sTopA - 0x1000L) 0L)
    let tB1 = expectOk "spawn tB1" (spawnThread sbB cVaB sTopB 0L)

    let hUsr1 = cVaA + 0x200L
    let hUsr2 = cVaA + 0x280L
    let restorer = cVaA + 0x300L
    expectOk "register SIGUSR1" (registerSigHandler sbA sigUsr1 hUsr1 saSiginfo 0L restorer)
    expectOk "register SIGUSR2" (registerSigHandler sbA sigUsr2 hUsr2 saSiginfo 0L restorer)

    // Cross-process target strictly rejected with Denied (mapped to -RBT_EPERM in PalHost.fs)
    expectErr "cross-process SIGUSR1 rejected" Denied (threadSignal tA1 tB1 sigUsr1)
    expectErr "cross-process sig=0 probe rejected" Denied (threadSignal tA1 tB1 0)
    check "tB1 pending mask untouched" (tB1.PendingSignals = 0L)

    // Same-process probe and invalid signal check
    expectOk "same-process sig=0 probe" (threadSignal tA1 tA2 0)
    expectErr "invalid signal rejected" InvalidAddress (threadSignal tA1 tA2 99)

    // Latch SIGUSR1 and SIGUSR2 on sibling thread tA2
    expectOk "latch SIGUSR1 on tA2" (threadSignal tA1 tA2 sigUsr1)
    expectOk "latch SIGUSR2 on tA2" (threadSignal tA1 tA2 sigUsr2)
    check "tA2 has both SIGUSR1 and SIGUSR2 pending" (tA2.PendingSignals = ((1L <<< sigUsr1) ||| (1L <<< sigUsr2)))

    // Mask SIGUSR1 -> SIGUSR2 delivers first
    tA2.SignalMask <- (1L <<< sigUsr1)
    let curCtx = sampleCtx (cVaA + 0x60L) (sTopA - 0x1000L)
    let firstOpt = expectOk "deliver unmasked SIGUSR2" (tryDeliverPendingSignal sbA tA2 curCtx)
    let firstCtx =
        match firstOpt with
        | Some c -> c
        | None -> failwith "expected SIGUSR2 delivery"
    check "first delivered is SIGUSR2" (firstCtx.Rdi = int64 sigUsr2 && firstCtx.Rip = hUsr2)
    check "SIGUSR2 bit cleared, SIGUSR1 remains latched" (tA2.PendingSignals = (1L <<< sigUsr1))

    // While inside handler, second delivery is suppressed
    let nestedOpt = expectOk "suppress nested pending delivery" (tryDeliverPendingSignal sbA tA2 firstCtx)
    check "no nested delivery" nestedOpt.IsNone

    // Sigreturn restores mask (SIGUSR1 still masked) -> still deferred
    let _ = expectOk "sigreturn from SIGUSR2" (sigreturnWithContext sbA tA2 firstCtx.Rdx)
    let deferredOpt = expectOk "SIGUSR1 stays deferred while masked" (tryDeliverPendingSignal sbA tA2 curCtx)
    check "SIGUSR1 deferred" deferredOpt.IsNone

    // Unmask SIGUSR1 -> delivered once
    tA2.SignalMask <- 0L
    let secondOpt = expectOk "deliver SIGUSR1 once unmasked" (tryDeliverPendingSignal sbA tA2 curCtx)
    let secondCtx =
        match secondOpt with
        | Some c -> c
        | None -> failwith "expected SIGUSR1 delivery"
    check "second delivered is SIGUSR1" (secondCtx.Rdi = int64 sigUsr1 && secondCtx.Rip = hUsr1)
    check "all pending bits cleared" (tA2.PendingSignals = 0L)

    // After sigreturn, no duplicate delivery occurs
    let _ = expectOk "sigreturn from SIGUSR1" (sigreturnWithContext sbA tA2 secondCtx.Rdx)
    let dupOpt = expectOk "no duplicate delivery" (tryDeliverPendingSignal sbA tA2 curCtx)
    check "no duplicate delivery" dupOpt.IsNone

    // Exited sibling thread cannot be signaled
    exitThread tA2 0L
    expectErr "signal exited thread rejected" NotFound (threadSignal tA1 tA2 sigUsr1)
    revokeDomain root

// ---------------------------------------------------------------------------
// 6. Syscall numbering preservation (0x1001..0x101E untouched + 0x101F..0x1021)
// ---------------------------------------------------------------------------
let testSyscallNumbersPreserved () =
    let header = File.ReadAllText(Path.Combine(repoRoot, "user", "dotnet-pal", "rbt_pal.h"))
    let probe = File.ReadAllText(Path.Combine(repoRoot, "user", "libc", "PalHost.fs"))
    let expectedSyscalls = [
        ("RBT_SYS_ALLOC_PAGES",           "sysAllocPages",           0x1001)
        ("RBT_SYS_FREE_PAGES",            "sysFreePages",            0x1002)
        ("RBT_SYS_PROTECT_PAGES",         "sysProtectPages",         0x1003)
        ("RBT_SYS_SPAWN_THREAD",          "sysSpawnThread",          0x1004)
        ("RBT_SYS_EXIT_THREAD",           "sysExitThread",           0x1005)
        ("RBT_SYS_FUTEX_WAIT",            "sysFutexWait",            0x1006)
        ("RBT_SYS_FUTEX_WAKE",            "sysFutexWake",            0x1007)
        ("RBT_SYS_SET_FS_BASE",           "sysSetFsBase",            0x1008)
        ("RBT_SYS_REGISTER_FAULT_UPCALL", "sysRegisterFaultUpcall",  0x1009)
        ("RBT_SYS_CLOCK_NOW_NS",          "sysClockNowNs",           0x100A)
        ("RBT_SYS_GET_RANDOM",            "sysGetRandom",            0x100B)
        ("RBT_SYS_PKG_OPEN_ASSET",        "sysPkgOpenAsset",         0x100C)
        ("RBT_SYS_EXIT",                  "sysExit",                 0x100D)
        ("RBT_SYS_ALLOC_DUAL_CODE",       "sysAllocDualCode",        0x100E)
        ("RBT_SYS_WRITE_DUAL_CODE",       "sysWriteDualCode",        0x100F)
        ("RBT_SYS_SEAL_CODE_RX",          "sysSealCodeRx",           0x1010)
        ("RBT_SYS_PKG_READ_ASSET",        "sysPkgReadAsset",         0x1011)
        ("RBT_SYS_PKG_CLOSE_ASSET",       "sysPkgCloseAsset",        0x1012)
        ("RBT_SYS_WRITE_LOG",             "sysWriteLog",             0x1013)
        ("RBT_SYS_VFS_OPEN",              "sysVfsOpen",              0x1014)
        ("RBT_SYS_VFS_READ",              "sysVfsRead",              0x1015)
        ("RBT_SYS_VFS_WRITE",             "sysVfsWrite",             0x1016)
        ("RBT_SYS_VFS_STAT",              "sysVfsStat",              0x1017)
        ("RBT_SYS_VFS_CLOSE",             "sysVfsClose",             0x1018)
        ("RBT_SYS_VFS_UNLINK",            "sysVfsUnlink",            0x1019)
        ("RBT_SYS_VFS_MKDIR",             "sysVfsMkdir",             0x101A)
        ("RBT_SYS_VFS_LIST",              "sysVfsList",              0x101B)
        ("RBT_SYS_VFS_REVOKE",            "sysVfsRevoke",            0x101C)
        ("RBT_SYS_VFS_RENAME",            "sysVfsRename",            0x101D)
        ("RBT_SYS_VFS_TRUNCATE",          "sysVfsTruncate",          0x101E)
        ("RBT_SYS_REGISTER_SIG_HANDLER",  "sysRegisterSigHandler",   0x101F)
        ("RBT_SYS_SIGRETURN",             "sysSigreturn",            0x1020)
        ("RBT_SYS_THREAD_SIGNAL",         "sysThreadSignal",         0x1021)
    ]
    for (cName, fsName, num) in expectedSyscalls do
        let cPat = sprintf @"#define\s+%s\s+0x%XL" cName num
        let fsPat = sprintf @"let\s+private\s+%s\s*=\s*0x%XL" fsName num
        check (sprintf "rbt_pal.h defines %s = 0x%X" cName num) (Regex.IsMatch(header, cPat))
        check (sprintf "PalHost.fs defines %s = 0x%X" fsName num) (Regex.IsMatch(probe, fsPat))
    check "allSyscallsMask preserved at 0x3FFFFFFF" (probe.Contains "let private allSyscallsMask = 0x3FFFFFFF")

// ---------------------------------------------------------------------------
// 7. PalProbe pal-test vs runtime mode multi-PD VA layout & budget invariants
// ---------------------------------------------------------------------------
let testProbeLayoutAndBudgets () =
    let rangesDisjoint (aStart: int64) (aPages: int) (bStart: int64) (bPages: int) : bool =
        let aEnd = aStart + int64 aPages * page
        let bEnd = bStart + int64 bPages * page
        aEnd <= bStart || bEnd <= aStart

    // pal-test layout: all 3 windows stay in one 2 MiB PD entry (0x8002000000..0x80021FFFFF)
    let ptStackVa = userWindowBase + 0x2000000L
    let ptStackPages = 4
    let ptHeapVa = userWindowBase + 0x2040000L
    let ptHeapPages = 128
    let ptDualVa = userWindowBase + 0x2100000L
    let ptDualPages = 16
    let ptPd = ptStackVa >>> 21
    check "pal-test stack allowed" (isAllowedUserVaRange 0n ptStackVa ptStackPages)
    check "pal-test heap allowed" (isAllowedUserVaRange 0n ptHeapVa ptHeapPages)
    check "pal-test dual allowed" (isAllowedUserVaRange 0n ptDualVa ptDualPages)
    check "pal-test windows share single 2 MiB PD entry"
        ((ptStackVa + int64 ptStackPages * page - 1L) >>> 21 = ptPd
         && ptHeapVa >>> 21 = ptPd
         && (ptHeapVa + int64 ptHeapPages * page - 1L) >>> 21 = ptPd
         && ptDualVa >>> 21 = ptPd
         && (ptDualVa + int64 ptDualPages * page - 1L) >>> 21 = ptPd)
    check "pal-test windows disjoint"
        (rangesDisjoint ptStackVa ptStackPages ptHeapVa ptHeapPages
         && rangesDisjoint ptStackVa ptStackPages ptDualVa ptDualPages
         && rangesDisjoint ptHeapVa ptHeapPages ptDualVa ptDualPages)

    let ptElfVa = userWindowBase + 0x10000L
    let ptElfPages = 16
    let ptRoot = createRootWithThreads (ptElfPages + ptStackPages + ptHeapPages + ptDualPages) 1 8
    let ptSegs = [|
        { UserVa = ptElfVa; Pages = ptElfPages; Kind = CodeRx; InitialBytes = None }
        { UserVa = ptStackVa; Pages = ptStackPages; Kind = PrivateRwNx; InitialBytes = None }
        { UserVa = ptHeapVa; Pages = ptHeapPages; Kind = PrivateRwNx; InitialBytes = None }
    |]
    let ptSb = expectOk "pal-test spawn succeeds at exact budget" (spawn ptRoot ptSegs ptElfVa ptStackVa)
    expectOk "pal-test heap pool initial NoAccess" (protectPages ptSb ptHeapVa ptHeapPages NoAccess)
    let _ = expectOk "pal-test dual headroom alloc" (allocDualRegion ptSb ptDualVa ptDualPages)
    expectErr "pal-test budget exhausted after full dual alloc" BudgetExceeded (allocDualRegion ptSb (ptDualVa + 0x10000L) 1)
    revokeDomain ptRoot
    check "pal-test root budget reclaimed" (ptRoot.UsedPages = 0 && ptRoot.UsedProcesses = 0)

    // runtime layout: 256 MiB ELF64 headroom, 256 KiB stack, 32 MiB multi-PD heap, 1 MiB dual window
    let rtStackVa = userWindowBase + 0x10000000L
    let rtStackPages = 64
    let rtHeapVa = userWindowBase + 0x10200000L
    let rtHeapPages = 8192
    let rtDualVa = userWindowBase + 0x12400000L
    let rtDualPages = 256
    let rtElfVa = userWindowBase + 0x10000L
    let rtElfPages = 1024 // 4 MiB mock RX binary
    let rtDualEnd = rtDualVa + int64 rtDualPages * page
    let umApertureBase = userWindowBase + 0x4000000L
    let umAperturePages = 0x8000000 / 4096

    check "runtime leaves >= 31 MiB above userWindowBase" (rtStackVa - userWindowBase >= 31L * 1024L * 1024L)
    check "runtime stack is 256 KiB (64 pages)" (rtStackPages = 64)
    check "runtime heap is 32 MiB (8192 pages)" (rtHeapPages = 8192)
    check "runtime dual headroom is 1 MiB (256 pages)" (rtDualPages = 256)
    check "runtime stack allowed" (isAllowedUserVaRange 0n rtStackVa rtStackPages)
    check "runtime heap allowed" (isAllowedUserVaRange 0n rtHeapVa rtHeapPages)
    check "runtime dual allowed" (isAllowedUserVaRange 0n rtDualVa rtDualPages)
    check "runtime ends strictly below defaultStackVa" (rtDualEnd <= defaultStackVa)
    check "runtime windows disjoint from each other"
        (rangesDisjoint rtStackVa rtStackPages rtHeapVa rtHeapPages
         && rangesDisjoint rtStackVa rtStackPages rtDualVa rtDualPages
         && rangesDisjoint rtHeapVa rtHeapPages rtDualVa rtDualPages)
    check "runtime windows clear UmSection aperture"
        (rangesDisjoint umApertureBase umAperturePages rtStackVa rtStackPages
         && rangesDisjoint umApertureBase umAperturePages rtHeapVa rtHeapPages
         && rangesDisjoint umApertureBase umAperturePages rtDualVa rtDualPages)
    let heapPdSpan = ((rtHeapVa + int64 rtHeapPages * page - 1L) >>> 21) - (rtHeapVa >>> 21) + 1L
    check "runtime 32 MiB heap spans 16 x 2 MiB PD entries" (heapPdSpan = 16L)

    // Exact PT overhead formula used in PalProbe.run runtimeMode
    let elfPtPages = (rtElfPages + 511) / 512 + 1
    let stackPtPages = (rtStackPages + 511) / 512 + 1
    let heapPtPages = (rtHeapPages + 511) / 512 + 1
    let dualPtPages = (rtDualPages + 511) / 512 + 1
    let rtOverhead = 3 + 9 + elfPtPages + stackPtPages + heapPtPages + dualPtPages
    let rtBudget = rtElfPages + rtStackPages + rtHeapPages + rtDualPages + rtOverhead
    let rtRoot = createRootWithThreads rtBudget 1 8
    let rtSegs = [|
        { UserVa = rtElfVa; Pages = rtElfPages; Kind = CodeRx; InitialBytes = None }
        { UserVa = rtStackVa; Pages = rtStackPages; Kind = PrivateRwNx; InitialBytes = None }
        { UserVa = rtHeapVa; Pages = rtHeapPages; Kind = PrivateRwNx; InitialBytes = None }
    |]
    let rtSb = expectOk "runtime spawn succeeds with 32 MiB multi-PD heap" (spawn rtRoot rtSegs rtElfVa rtStackVa)
    expectOk "runtime 32 MiB heap initial NoAccess" (protectPages rtSb rtHeapVa rtHeapPages NoAccess)

    // Exercise read/write spanning a 2 MiB PD boundary inside the 32 MiB heap pool
    let boundaryVa = rtHeapVa + 0x200000L - 8L
    expectOk "runtime enable 2 pages across 2 MiB PD boundary" (protectPages rtSb (rtHeapVa + 0x1FF000L) 2 ReadWrite)
    let pattern = [| 0x11uy; 0x22uy; 0x33uy; 0x44uy; 0x55uy; 0x66uy; 0x77uy; 0x88uy; 0x99uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy; 0xEEuy; 0xF0uy; 0x0Fuy |]
    expectOk "runtime write across 2 MiB PD boundary" (writeGuest rtSb boundaryVa pattern 0 pattern.Length)
    let readBack = Array.zeroCreate<byte> pattern.Length
    expectOk "runtime read across 2 MiB PD boundary" (readGuest rtSb boundaryVa readBack 0 readBack.Length)
    check "runtime cross-PD roundtrip matches" (readBack = pattern)

    // Exercise full 1 MiB DualCodeWx headroom allocation
    let _ = expectOk "runtime full 256-page dual alloc" (allocDualRegion rtSb rtDualVa rtDualPages)
    check "runtime budget retains PT/state overhead" (rtRoot.MemBudgetPages - rtRoot.UsedPages = rtOverhead)
    revokeDomain rtRoot
    check "runtime root budget reclaimed" (rtRoot.UsedPages = 0 && rtRoot.UsedProcesses = 0)

testAbiLayout ()
testRflagsSanitization ()
testCanonicalAndBounds ()
testNullCheckPfRewrite ()
testThreadSignal ()
testSyscallNumbersPreserved ()
testProbeLayoutAndBudgets ()

printfn "ucontext_signals: %d passed, %d failed" passed failed
if failed > 0 then exit 1
