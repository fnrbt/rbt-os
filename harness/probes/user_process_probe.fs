module UserProcessProbe

open UserProcess

let private putU32LE (buf: byte[]) (off: int) (v: uint32) =
    buf.[off] <- byte (v &&& 0xFFu)
    buf.[off + 1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[off + 2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[off + 3] <- byte ((v >>> 24) &&& 0xFFu)

let private putU64LE (buf: byte[]) (off: int) (v: int64) =
    let u = uint64 v
    for i = 0 to 7 do
        buf.[off + i] <- byte ((u >>> (i * 8)) &&& 0xFFUL)

let private fail msg =
    putS "[USER-PROC-PROBE] FAIL: "
    putS msg
    nl ()
    false

// Proof 1: pure ring-3 CodeRx + 8-byte ImportSlots syscall trampoline round-trip.
let private proofTrampoline (gate: Ring3Gate) =
    let root = createRootWithGate gate 32 4
    let codeVa = userWindowBase + 0x10000L
    let trampVa = userWindowBase + 0x11000L
    let stackVa = userWindowBase + 0x20000L

    // Exact 8-byte trampoline: mov eax, 133; syscall; ret
    let tramp = [| 0xB8uy; 0x85uy; 0x00uy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy; 0xC3uy |]

    // mov edi, 0x1234; movabs rax, trampVa; call rax; mov rdi, rax; mov eax, 60; syscall; hlt
    let code = Array.zeroCreate<byte> 27
    code.[0] <- 0xBFuy; putU32LE code 1 0x1234u
    code.[5] <- 0x48uy; code.[6] <- 0xB8uy; putU64LE code 7 trampVa
    code.[15] <- 0xFFuy; code.[16] <- 0xD0uy
    code.[17] <- 0x48uy; code.[18] <- 0x89uy; code.[19] <- 0xC7uy
    code.[20] <- 0xB8uy; putU32LE code 21 60u
    code.[25] <- 0x0Fuy; code.[26] <- 0x05uy

    let segs =
        [| { UserVa = codeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some code }
           { UserVa = trampVa; Pages = 1; Kind = CodeRx; InitialBytes = Some tramp } |]
    match spawn root segs codeVa stackVa with
    | Error _ ->
        revokeDomain root
        fail "trampoline spawn failed"
    | Ok sb ->
        let mutable sawSlot133 = false
        let mutable sawExit = false
        let mutable exitVal = 0L
        let handler rax rdi _ _ _ _ _ =
            if rax = 133L && rdi = 0x1234L then
                sawSlot133 <- true
                0x5678L
            elif rax = 60L then
                sawExit <- true
                exitVal <- rdi
                rdi
            else
                -1L
        let s1 = resumeWithGate gate sb handler
        let s2 = resumeWithGate gate sb handler
        revokeDomain root
        match s1, s2 with
        | SyscallReturn 0x5678L, SyscallReturn 0x5678L when sawSlot133 && sawExit && exitVal = 0x5678L ->
            putS "[USER-PROC-PROBE] 1. CodeRx + ImportSlots trampoline PASS\n"
            true
        | _ ->
            fail "trampoline syscall round-trip mismatch"

// Proof 2: hardware W^X on DualCodeWx (host RW alias executes, guest write triggers #PF).
let private proofDualCodeWx (gate: Ring3Gate) =
    let root = createRootWithGate gate 32 4
    let codeVa = userWindowBase + 0x10000L
    let stackVa = userWindowBase + 0x20000L

    // mov edi, 42; mov eax, 42; syscall; movabs rax, codeVa; mov dword [rax], 0x90909090; syscall
    let code = Array.zeroCreate<byte> 30
    code.[0] <- 0xBFuy; putU32LE code 1 42u
    code.[5] <- 0xB8uy; putU32LE code 6 42u
    code.[10] <- 0x0Fuy; code.[11] <- 0x05uy
    code.[12] <- 0x48uy; code.[13] <- 0xB8uy; putU64LE code 14 codeVa
    code.[22] <- 0xC7uy; code.[23] <- 0x00uy; putU32LE code 24 0x90909090u
    code.[28] <- 0x0Fuy; code.[29] <- 0x05uy

    let segs = [| { UserVa = codeVa; Pages = 1; Kind = DualCodeWx; InitialBytes = None } |]
    match spawn root segs codeVa stackVa with
    | Error _ ->
        revokeDomain root
        fail "DualCodeWx spawn failed"
    | Ok sb ->
        match writeDualCode sb 0 0 code with
        | Error _ ->
            revokeDomain root
            fail "DualCodeWx host write failed"
        | Ok () ->
            let handler rax rdi _ _ _ _ _ =
                if rax = 42L && rdi = 42L then 42L else -1L
            let s1 = resumeWithGate gate sb handler
            let s2 = resumeWithGate gate sb handler
            let sealOk =
                match sealRegionRx sb 0 with
                | Ok () ->
                    match writeDualCode sb 0 0 code with
                    | Error Denied -> true
                    | _ -> false
                | Error _ -> false
            revokeDomain root
            match s1, s2 with
            | SyscallReturn 42L, Faulted (14, err, faultLocation)
                when faultLocation = codeVa && (err &&& 2L) <> 0L && sealOk ->
                putS "[USER-PROC-PROBE] 2. DualCodeWx hardware W^X (#PF on write) + sealRegionRx PASS\n"
                true
            | _ ->
                fail "DualCodeWx W^X fault did not match expected #PF"

// Proof 3: protectPages NoAccess guard page triggers #PF, restoring ReadWrite succeeds.
let private proofGuardPage (gate: Ring3Gate) =
    let root = createRootWithGate gate 32 4
    let codeVa = userWindowBase + 0x10000L
    let dataVa = userWindowBase + 0x12000L
    let stackVa = userWindowBase + 0x20000L

    // movabs rax, dataVa; mov edi, [rax]; mov eax, 60; syscall
    let code = Array.zeroCreate<byte> 19
    code.[0] <- 0x48uy; code.[1] <- 0xB8uy; putU64LE code 2 dataVa
    code.[10] <- 0x8Buy; code.[11] <- 0x38uy
    code.[12] <- 0xB8uy; putU32LE code 13 60u
    code.[17] <- 0x0Fuy; code.[18] <- 0x05uy

    let data = [| 0xEFuy; 0xBEuy; 0xADuy; 0xDEuy |]
    let segs =
        [| { UserVa = codeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some code }
           { UserVa = dataVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = Some data } |]
    match spawn root segs codeVa stackVa with
    | Error _ ->
        revokeDomain root
        fail "guard page spawn failed"
    | Ok sb ->
        match protectPages sb dataVa 1 NoAccess with
        | Error _ ->
            revokeDomain root
            fail "protectPages NoAccess failed"
        | Ok () ->
            let handler rax rdi _ _ _ _ _ =
                if rax = 60L then rdi else -1L
            let s1 = resumeWithGate gate sb handler
            let restoreOk =
                match protectPages sb dataVa 1 ReadWrite with
                | Ok () -> true
                | Error _ -> false
            let s2 = if restoreOk then resumeWithGate gate sb handler else Killed
            revokeDomain root
            match s1, s2 with
            | Faulted (14, err, faultLocation), SyscallReturn 0xDEADBEEFL
                when faultLocation = dataVa && (err &&& 1L) = 0L && restoreOk ->
                putS "[USER-PROC-PROBE] 3. protectPages NoAccess guard #PF + ReadWrite restore PASS\n"
                true
            | _ ->
                fail "guard page #PF / restore mismatch"

// Proof 4: hierarchical Domain cascade teardown reaps nested child domains & user processes.
let private proofCascade (gate: Ring3Gate) =
    let root = createRootWithGate gate 32 4
    let rights = { CanDerive = true; CanSpawn = true; CanHandover = false }
    match derive root 16 2 rights with
    | Error _ ->
        revokeDomain root
        fail "derive child failed"
    | Ok child ->
        let codeVa = userWindowBase + 0x10000L
        let stackVa = userWindowBase + 0x20000L
        let code = [| 0x0Fuy; 0x05uy |]
        let segs = [| { UserVa = codeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some code } |]
        match spawn child segs codeVa stackVa with
        | Error _ ->
            revokeDomain root
            fail "child spawn failed"
        | Ok sb ->
            let beforeOk = child.Active && sb.Alive && root.UsedPages = 16 && root.UsedProcesses = 2 && child.UsedPages = 2
            revokeDomain root
            let afterOk = not root.Active && not child.Active && not sb.Alive && child.UsedPages = 0 && child.UsedProcesses = 0
            if beforeOk && afterOk then
                putS "[USER-PROC-PROBE] 4. Domain cascade teardown PASS\n"
                true
            else
                fail "cascade teardown accounting mismatch"

// Proof 5: high canonical user VAs matching BLV4SNAP (code @ 0x460000000000,
// trampolines @ 0x5300003FF000, RW ImportSlots table @ 0x530000400000).
let private proofHighVaImportSlots (gate: Ring3Gate) =
    let root = createRootWithGate gate 32 4
    let codeVa = 0x460000000000L
    let trampVa = 0x5300003FF000L
    let slotsVa = 0x530000400000L
    let slotOff = 133 * 8
    let slotAddr = slotsVa + int64 slotOff
    let stackVa = userWindowBase + 0x20000L

    let tramp = [| 0xB8uy; 0x85uy; 0x00uy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy; 0xC3uy |]
    let slots = Array.zeroCreate<byte> 4096
    putU64LE slots slotOff trampVa

    // mov edi, 0x1234; movabs rax, slotAddr; mov rax, [rax]; call rax; mov rdi, rax; mov eax, 60; syscall
    let code = Array.zeroCreate<byte> 30
    code.[0] <- 0xBFuy; putU32LE code 1 0x1234u
    code.[5] <- 0x48uy; code.[6] <- 0xB8uy; putU64LE code 7 slotAddr
    code.[15] <- 0x48uy; code.[16] <- 0x8Buy; code.[17] <- 0x00uy
    code.[18] <- 0xFFuy; code.[19] <- 0xD0uy
    code.[20] <- 0x48uy; code.[21] <- 0x89uy; code.[22] <- 0xC7uy
    code.[23] <- 0xB8uy; putU32LE code 24 60u
    code.[28] <- 0x0Fuy; code.[29] <- 0x05uy

    let segs =
        [| { UserVa = codeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some code }
           { UserVa = trampVa; Pages = 1; Kind = CodeRx; InitialBytes = Some tramp }
           { UserVa = slotsVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = Some slots } |]
    match spawn root segs codeVa stackVa with
    | Error _ ->
        revokeDomain root
        fail "high-VA spawn failed"
    | Ok sb ->
        let mutable sawSlot = false
        let mutable sawExit = false
        let handler rax rdi _ _ _ _ _ =
            if rax = 133L && rdi = 0x1234L then
                sawSlot <- true
                0x9988L
            elif rax = 60L && rdi = 0x9988L then
                sawExit <- true
                0x9988L
            else
                -1L
        let s1 = resumeWithGate gate sb handler
        let s2 = resumeWithGate gate sb handler
        revokeDomain root
        match s1, s2 with
        | SyscallReturn 0x9988L, SyscallReturn 0x9988L when sawSlot && sawExit ->
            putS "[USER-PROC-PROBE] 5. High-VA BLV4SNAP (0x460000000000/0x530000400000) ImportSlots PASS\n"
            true
        | _ ->
            fail "high-VA BLV4SNAP ImportSlots mismatch"

// Proof 6: multi-thread shared CR3 with distinct %fs TLS bases, futex wait/wake,
// and hardware #PF delivery to a registered ring-3 fault upcall.
let private proofMtTlsFutexUpcall (gate: Ring3Gate) =
    let root = createRootWithGate gate 32 4
    let codeVa = userWindowBase + 0x10000L
    let dataVa = userWindowBase + 0x12000L
    let tls1Va = userWindowBase + 0x30000L
    let tls2Va = userWindowBase + 0x31000L
    let guardVa = userWindowBase + 0x32000L
    let stk1Base = userWindowBase + 0x33000L
    let stk2Base = userWindowBase + 0x34000L
    let stk3Base = userWindowBase + 0x35000L

    let code = Array.zeroCreate<byte> 4096
    // Thread 1 @ +0x00: mov edi, fs:[0]; mov eax, 1; syscall; mov eax, 2; syscall; movabs rax, dataVa; mov edi, [rax]; mov eax, 60; syscall
    let t1 = 0
    code.[t1 + 0] <- 0x64uy; code.[t1 + 1] <- 0x8Buy; code.[t1 + 2] <- 0x3Cuy; code.[t1 + 3] <- 0x25uy
    putU32LE code (t1 + 4) 0u
    code.[t1 + 8] <- 0xB8uy; putU32LE code (t1 + 9) 1u
    code.[t1 + 13] <- 0x0Fuy; code.[t1 + 14] <- 0x05uy
    code.[t1 + 15] <- 0xB8uy; putU32LE code (t1 + 16) 2u
    code.[t1 + 20] <- 0x0Fuy; code.[t1 + 21] <- 0x05uy
    code.[t1 + 22] <- 0x48uy; code.[t1 + 23] <- 0xB8uy; putU64LE code (t1 + 24) dataVa
    code.[t1 + 32] <- 0x8Buy; code.[t1 + 33] <- 0x38uy
    code.[t1 + 34] <- 0xB8uy; putU32LE code (t1 + 35) 60u
    code.[t1 + 39] <- 0x0Fuy; code.[t1 + 40] <- 0x05uy

    // Thread 2 @ +0x40: mov edi, fs:[0]; mov eax, 1; syscall; movabs rax, dataVa; mov dword [rax], 77; mov eax, 3; syscall; mov eax, 60; syscall
    let t2 = 0x40
    code.[t2 + 0] <- 0x64uy; code.[t2 + 1] <- 0x8Buy; code.[t2 + 2] <- 0x3Cuy; code.[t2 + 3] <- 0x25uy
    putU32LE code (t2 + 4) 0u
    code.[t2 + 8] <- 0xB8uy; putU32LE code (t2 + 9) 1u
    code.[t2 + 13] <- 0x0Fuy; code.[t2 + 14] <- 0x05uy
    code.[t2 + 15] <- 0x48uy; code.[t2 + 16] <- 0xB8uy; putU64LE code (t2 + 17) dataVa
    code.[t2 + 25] <- 0xC7uy; code.[t2 + 26] <- 0x00uy; putU32LE code (t2 + 27) 77u
    code.[t2 + 31] <- 0xB8uy; putU32LE code (t2 + 32) 3u
    code.[t2 + 36] <- 0x0Fuy; code.[t2 + 37] <- 0x05uy
    code.[t2 + 38] <- 0xB8uy; putU32LE code (t2 + 39) 60u
    code.[t2 + 43] <- 0x0Fuy; code.[t2 + 44] <- 0x05uy

    // Upcall trigger @ +0x80: movabs rax, guardVa; mov edi, [rax]
    let t3 = 0x80
    code.[t3 + 0] <- 0x48uy; code.[t3 + 1] <- 0xB8uy; putU64LE code (t3 + 2) guardVa
    code.[t3 + 10] <- 0x8Buy; code.[t3 + 11] <- 0x38uy

    // Upcall handler @ +0xA0: mov eax, 4; syscall
    let upcallVa = codeVa + 0xA0L
    let h = 0xA0
    code.[h + 0] <- 0xB8uy; putU32LE code (h + 1) 4u
    code.[h + 5] <- 0x0Fuy; code.[h + 6] <- 0x05uy

    let tls1 = Array.zeroCreate<byte> 4096
    putU32LE tls1 0 0x11111111u
    let tls2 = Array.zeroCreate<byte> 4096
    putU32LE tls2 0 0x22222222u

    let segs =
        [| { UserVa = codeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some code }
           { UserVa = dataVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
           { UserVa = tls1Va; Pages = 1; Kind = PrivateRwNx; InitialBytes = Some tls1 }
           { UserVa = tls2Va; Pages = 1; Kind = PrivateRwNx; InitialBytes = Some tls2 }
           { UserVa = guardVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
           { UserVa = stk1Base; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
           { UserVa = stk2Base; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
           { UserVa = stk3Base; Pages = 1; Kind = PrivateRwNx; InitialBytes = None } |]
    match spawn root segs codeVa stk1Base with
    | Error _ ->
        revokeDomain root
        fail "MT/TLS spawn failed"
    | Ok sb ->
        let mutable tls1Val = 0L
        let mutable tls2Val = 0L
        let mutable parked = false
        let mutable woken = 0
        let mutable t1Exit = 0L
        let mutable upcallOk = false
        let mutable ok = false
        match spawnThread sb codeVa (stk1Base + 4080L) 0L,
              spawnThread sb (codeVa + 0x40L) (stk2Base + 4080L) 0L,
              spawnThread sb (codeVa + 0x80L) (stk3Base + 4080L) 0L with
        | Ok th1, Ok th2, Ok th3 ->
            let fs1 = setThreadFsBase th1 tls1Va
            let fs2 = setThreadFsBase th2 tls2Va
            let gok = protectPages sb guardVa 1 NoAccess
            let uok = registerFaultUpcall sb upcallVa
            match fs1, fs2, gok, uok with
            | Ok (), Ok (), Ok (), Ok () ->
                let h1 rax rdi _ _ _ _ _ =
                    if rax = 1L then tls1Val <- rdi; 1L
                    elif rax = 2L then
                        match futexWait sb th1 dataVa 0 with
                        | Ok true -> parked <- true; 1L
                        | _ -> -1L
                    elif rax = 60L then t1Exit <- rdi; rdi
                    else -1L
                let h2 rax rdi _ _ _ _ _ =
                    if rax = 1L then tls2Val <- rdi; 1L
                    elif rax = 3L then
                        match futexWake sb dataVa 1 with
                        | Ok n -> woken <- n; int64 n
                        | _ -> -1L
                    elif rax = 60L then 0L
                    else -1L
                let h3 rax rdi rsi _ _ _ _ =
                    if rax = 4L && rdi = guardVa && (rsi &&& 1L) = 0L then
                        upcallOk <- true
                        completeFaultUpcall sb
                        99L
                    else -1L
                let _ = resumeThreadWithGate gate th1 h1 // TLS 1
                let _ = resumeThreadWithGate gate th1 h1 // futexWait -> parked
                let _ = resumeThreadWithGate gate th2 h2 // TLS 2
                let _ = resumeThreadWithGate gate th2 h2 // write 77 + futexWake
                let _ = resumeThreadWithGate gate th1 h1 // read 77 + exit
                let _ = resumeThreadWithGate gate th3 h3 // #PF -> upcall -> syscall 4
                ok <- tls1Val = 0x11111111L && tls2Val = 0x22222222L && parked && woken = 1 && t1Exit = 77L && upcallOk
            | _ -> ()
            exitThread th1 0L
            exitThread th2 0L
            exitThread th3 0L
        | _ -> ()
        revokeDomain root
        if ok then
            putS "[USER-PROC-PROBE] 6. Multi-thread %fs TLS + futex + #PF upcall PASS\n"
            true
        else
            fail "MT %fs TLS / futex / #PF upcall mismatch"

// ---- Syscall supervision ----------------------------------------------------

let private supvCodeVa = userWindowBase + 0x10000L
let private supvMailVa = userWindowBase + 0x12000L
let private supvStackVa = userWindowBase + 0x20000L
let private supvThreadStackVa = userWindowBase + 0x30000L
let private supvRights = { CanDerive = true; CanSpawn = true; CanHandover = false }
let private mayChoose = { SupvChooseBroker = true }
let private fixedBroker = { SupvChooseBroker = false }

// Ring-3 broker, running with no syscall of its own. For each new request ticket it replies
// rax + r10 + bias, reading both registers from its mailbox, then keeps spinning.
let private brokerCode (bias: uint32) : byte[] =
    let c = Array.zeroCreate<byte> 65
    c.[0] <- 0x48uy; c.[1] <- 0xBBuy; putU64LE c 2 supvMailVa             // movabs rbx, mailbox
    c.[10] <- 0x45uy; c.[11] <- 0x31uy; c.[12] <- 0xE4uy                   // xor r12d, r12d
    c.[13] <- 0x48uy; c.[14] <- 0x8Buy; c.[15] <- 0x4Buy; c.[16] <- 0x10uy // loop: mov rcx, [rbx+16]
    c.[17] <- 0x48uy; c.[18] <- 0x85uy; c.[19] <- 0xC9uy                   // test rcx, rcx
    c.[20] <- 0x74uy; c.[21] <- 39uy                                       // jz idle
    c.[22] <- 0x4Cuy; c.[23] <- 0x39uy; c.[24] <- 0xE1uy                   // cmp rcx, r12
    c.[25] <- 0x74uy; c.[26] <- 34uy                                       // je idle
    c.[27] <- 0x48uy; c.[28] <- 0x8Buy; c.[29] <- 0x43uy; c.[30] <- 0x50uy // mov rax, [rbx+80]   (rax)
    c.[31] <- 0x48uy; c.[32] <- 0x03uy; c.[33] <- 0x83uy; putU32LE c 34 160u // add rax, [rbx+160] (r10)
    c.[38] <- 0x48uy; c.[39] <- 0x05uy; putU32LE c 40 bias                 // add rax, bias
    c.[44] <- 0x48uy; c.[45] <- 0x89uy; c.[46] <- 0x83uy; putU32LE c 47 520u // mov [rbx+520], rax
    c.[51] <- 0x48uy; c.[52] <- 0x89uy; c.[53] <- 0x8Buy; putU32LE c 54 512u // mov [rbx+512], rcx
    c.[58] <- 0x49uy; c.[59] <- 0x89uy; c.[60] <- 0xCCuy                   // mov r12, rcx
    c.[61] <- 0xF3uy; c.[62] <- 0x90uy                                     // idle: pause
    c.[63] <- 0xEBuy; c.[64] <- 0xCCuy                                     // jmp loop
    c

// A broker that is itself supervised: it makes syscall 39 (r10 = 0x77) before replying with
// that syscall's result + bias.
let private nestedBrokerCode (bias: uint32) : byte[] =
    let c = Array.zeroCreate<byte> 70
    Array.blit (brokerCode 0u) 0 c 0 27
    c.[21] <- 44uy                                                         // jz idle
    c.[26] <- 39uy                                                         // je idle
    c.[27] <- 0x49uy; c.[28] <- 0x89uy; c.[29] <- 0xCDuy                   // mov r13, rcx
    c.[30] <- 0x41uy; c.[31] <- 0xBAuy; putU32LE c 32 0x77u                // mov r10d, 0x77
    c.[36] <- 0xB8uy; putU32LE c 37 39u                                    // mov eax, 39
    c.[41] <- 0x0Fuy; c.[42] <- 0x05uy                                     // syscall
    c.[43] <- 0x48uy; c.[44] <- 0x05uy; putU32LE c 45 bias                 // add rax, bias
    c.[49] <- 0x48uy; c.[50] <- 0x89uy; c.[51] <- 0x83uy; putU32LE c 52 520u // mov [rbx+520], rax
    c.[56] <- 0x4Cuy; c.[57] <- 0x89uy; c.[58] <- 0xABuy; putU32LE c 59 512u // mov [rbx+512], r13
    c.[63] <- 0x4Duy; c.[64] <- 0x89uy; c.[65] <- 0xECuy                   // mov r12, r13
    c.[66] <- 0xF3uy; c.[67] <- 0x90uy                                     // idle: pause
    c.[68] <- 0xEBuy; c.[69] <- 0xC7uy                                     // jmp loop
    c

// A hostile broker: answers ticket 1 in its own mailbox although nothing was delivered to it.
let private forgerCode () : byte[] =
    let c = Array.zeroCreate<byte> 36
    c.[0] <- 0x48uy; c.[1] <- 0xBBuy; putU64LE c 2 supvMailVa              // movabs rbx, mailbox
    c.[10] <- 0x48uy; c.[11] <- 0xC7uy; c.[12] <- 0x83uy; putU32LE c 13 520u; putU32LE c 17 0x666u
    c.[21] <- 0x48uy; c.[22] <- 0xC7uy; c.[23] <- 0x83uy; putU32LE c 24 512u; putU32LE c 28 1u
    c.[32] <- 0xF3uy; c.[33] <- 0x90uy; c.[34] <- 0xEBuy; c.[35] <- 0xFCuy // pause; jmp back
    c

// Offsets of the instructions following the subject's two SYSCALLs.
let private subjectRip1 = 40L
let private subjectRip2 = 50L

// Load the six Linux argument registers, syscall `nr`, then exit(first result).
let private subjectImage (nr: uint32) : byte[] =
    let c = Array.zeroCreate<byte> 51
    c.[0] <- 0xBFuy; putU32LE c 1 0x11u                   // mov edi
    c.[5] <- 0xBEuy; putU32LE c 6 0x22u                   // mov esi
    c.[10] <- 0xBAuy; putU32LE c 11 0x33u                 // mov edx
    c.[15] <- 0x41uy; c.[16] <- 0xBAuy; putU32LE c 17 0x44u // mov r10d
    c.[21] <- 0x41uy; c.[22] <- 0xB8uy; putU32LE c 23 0x55u // mov r8d
    c.[27] <- 0x41uy; c.[28] <- 0xB9uy; putU32LE c 29 0x66u // mov r9d
    c.[33] <- 0xB8uy; putU32LE c 34 nr                    // mov eax, nr
    c.[38] <- 0x0Fuy; c.[39] <- 0x05uy                    // syscall
    c.[40] <- 0x48uy; c.[41] <- 0x89uy; c.[42] <- 0xC7uy  // mov rdi, rax
    c.[43] <- 0xB8uy; putU32LE c 44 60u                   // mov eax, 60
    c.[48] <- 0x0Fuy; c.[49] <- 0x05uy                    // syscall
    c.[50] <- 0xF4uy                                      // hlt
    c

let private spawnSubject (d: Domain) (nr: uint32) =
    let segs =
        [| { UserVa = supvCodeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some (subjectImage nr) }
           { UserVa = supvThreadStackVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = None } |]
    spawn d segs supvCodeVa supvStackVa

// Brokers run on a UserThread so a broker that never makes a syscall is still preempted.
let private spawnBroker (d: Domain) (code: byte[]) : Result<UserProc * UserThread * SupervisorEndpoint, UserProcessError> =
    let segs =
        [| { UserVa = supvCodeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some code }
           { UserVa = supvMailVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = None } |]
    match spawn d segs supvCodeVa supvStackVa with
    | Error e -> Error e
    | Ok proc ->
        match spawnThread proc supvCodeVa (supvStackVa + 4080L) 0L with
        | Error e -> Error e
        | Ok th ->
            match createSupervisorEndpoint proc supvMailVa with
            | Error e -> Error e
            | Ok ep -> Ok (proc, th, ep)

let private inFlight (ep: SupervisorEndpoint) (ticket: int64) =
    match supervisorInFlightTicket ep with
    | Some t -> t = ticket
    | None -> false

let private idleEndpoint (ep: SupervisorEndpoint) =
    match supervisorInFlightTicket ep with
    | Some _ -> false
    | None -> true

// Run the broker's own ring-3 code until it has answered `ticket`.
let private driveBroker gate (th: UserThread) (ep: SupervisorEndpoint) (ticket: int64) handler =
    let mutable slices = 0
    let mutable ok = true
    while ok && inFlight ep ticket && slices < 64 do
        match resumeThreadWithGate gate th handler with
        | Preempted | SyscallReturn _ -> ()
        | _ -> ok <- false
        slices <- slices + 1
    ok && not (inFlight ep ticket)

let private isPreempted stop =
    match stop with
    | Preempted -> true
    | _ -> false

let private returned stop (value: int64) =
    match stop with
    | SyscallReturn v -> v = value
    | _ -> false

let private supervisionDead stop =
    match stop with
    | Faulted (vec, _, _) -> vec = supervisionFaultVector
    | _ -> false

let private isDenied res =
    match res with
    | Error Denied -> true
    | _ -> false

let private isRevoked res =
    match res with
    | Error Revoked -> true
    | _ -> false

let private getI64 (buf: byte[]) (off: int) : int64 =
    let mutable v = 0UL
    for i = 0 to 7 do
        v <- v ||| (uint64 buf.[off + i] <<< (i * 8))
    int64 v

// Compare the broker page with the exact first SYSCALL of `subjectImage nr`.
let private firstTrapMatches (broker: UserProc) (subject: UserProc) (ticket: int64) (threadId: int) (rsp: int64) (nr: int64) =
    let page = Array.zeroCreate<byte> 528
    match readGuest broker supvMailVa page 0 528 with
    | Error _ -> false
    | Ok () ->
        match decodeUContext page supvContextOff with
        | Error _ -> false
        | Ok c ->
            getI64 page 0 = supervisorMailboxMagic &&
            getI64 page supvRequestTicketOff = ticket &&
            getI64 page supvSubjectOff = subject.SupvSubjectId && subject.SupvSubjectId > 0L &&
            getI64 page supvGenerationOff = subject.Generation &&
            getI64 page supvThreadOff = int64 threadId &&
            c.Rax = nr && c.Rdi = 0x11L && c.Rsi = 0x22L && c.Rdx = 0x33L &&
            c.R10 = 0x44L && c.R8 = 0x55L && c.R9 = 0x66L &&
            c.Rip = supvCodeVa + subjectRip1 && c.Rsp = rsp &&
            c.Cs = userCs && c.Ss = userSs && c.Rflags = sanitizeRflags c.Rflags

let private exitTrapMatches (broker: UserProc) (ticket: int64) (firstResult: int64) =
    let page = Array.zeroCreate<byte> 528
    match readGuest broker supvMailVa page 0 528 with
    | Error _ -> false
    | Ok () ->
        match decodeUContext page supvContextOff with
        | Error _ -> false
        | Ok c ->
            getI64 page supvRequestTicketOff = ticket &&
            c.Rax = 60L && c.Rdi = firstResult && c.R10 = 0x44L &&
            c.Rip = supvCodeVa + subjectRip2

let private step name ok =
    if not ok then
        putS "[USER-PROC-PROBE] supervision step failed: "
        putS name
        nl ()
    ok

// Proof 7: exact trap, blocking, forged/stale/duplicate rejection, and a ring-3 reply.
let private proofSupervisedReply (gate: Ring3Gate) =
    let root = createRootWithGate gate 64 16
    let native = [| 0 |]
    let handler (rax: int64) _ _ _ _ _ _ =
        native.[0] <- native.[0] + 1
        rax + 1L
    let ok =
        match spawnBroker root (brokerCode 0x1000u), spawnBroker root (forgerCode ()) with
        | Ok (broker, brokerTh, ep), Ok (_, forgerTh, forgerEp) ->
            match spawnSubject root 200u, deriveSupervised root 16 2 supvRights ep fixedBroker with
            | Ok plain, Ok domain ->
                match spawnSubject domain 200u with
                | Error _ -> step "spawn" false
                | Ok subject ->
                    let first = 200L + 0x44L + 0x1000L
                    step "unbrokered" (returned (resumeWithGate gate plain handler) 201L && native.[0] = 1 && not (supervisionPending plain)) &&
                    step "trap" (isPreempted (resumeWithGate gate subject handler) && supervisionPending subject) &&
                    step "context" (inFlight ep 1L && firstTrapMatches broker subject 1L 0 (supvStackVa + 4088L) 200L) &&
                    step "blocked" (isPreempted (resumeWithGate gate subject handler) && supervisionPending subject) &&
                    step "wrong endpoint" (isDenied (replySupervisedCall forgerEp 1L 0x666L)) &&
                    step "wrong ticket" (isDenied (replySupervisedCall ep 2L 0x666L) && inFlight ep 1L) &&
                    step "forger ran" (isPreempted (resumeThreadWithGate gate forgerTh handler)) &&
                    step "forgery rejected" (supervisorRejectedReplies forgerEp >= 2L && inFlight ep 1L) &&
                    step "still blocked" (isPreempted (resumeWithGate gate subject handler) && supervisionPending subject) &&
                    step "ring-3 reply" (driveBroker gate brokerTh ep 1L handler) &&
                    step "duplicate" (isDenied (replySupervisedCall ep 1L 0x666L)) &&
                    step "result" (returned (resumeWithGate gate subject handler) first && not (supervisionPending subject)) &&
                    step "exit trapped" (isPreempted (resumeWithGate gate subject handler) && inFlight ep 2L && exitTrapMatches broker 2L first) &&
                    step "stale" (isDenied (replySupervisedCall ep 1L 0x666L) && inFlight ep 2L) &&
                    step "exit reply" (driveBroker gate brokerTh ep 2L handler) &&
                    step "exit result" (returned (resumeWithGate gate subject handler) (60L + 0x44L + 0x1000L)) &&
                    step "no native dispatch" (native.[0] = 1)
            | _ -> step "setup" false
        | _ -> step "brokers" false
    revokeDomain root
    if ok then
        putS "[USER-PROC-PROBE] 7. Supervised SYSCALL trap + ring-3 broker reply + forged/stale/duplicate rejection PASS\n"
        true
    else
        fail "supervised syscall round-trip mismatch"

// Proof 8: the thread resume path, with two callers of one process queued on one mailbox.
let private proofSupervisedThreads (gate: Ring3Gate) =
    let root = createRootWithGate gate 64 16
    let native = [| 0 |]
    let handler (_: int64) _ _ _ _ _ _ =
        native.[0] <- native.[0] + 1
        -1L
    let ok =
        match spawnBroker root (brokerCode 0x2000u) with
        | Error _ -> step "broker" false
        | Ok (broker, brokerTh, ep) ->
            match deriveSupervised root 16 2 supvRights ep fixedBroker with
            | Error _ -> step "derive" false
            | Ok domain ->
                match spawnSubject domain 300u with
                | Error _ -> step "spawn" false
                | Ok subject ->
                    match spawnThread subject supvCodeVa (supvThreadStackVa + 4080L) 0L with
                    | Error _ -> step "spawnThread" false
                    | Ok th ->
                        let expected = 300L + 0x44L + 0x2000L
                        step "thread trap" (isPreempted (resumeThreadWithGate gate th handler) && supervisionPendingThread th && not (supervisionPending subject)) &&
                        step "thread context" (firstTrapMatches broker subject 1L th.Id (supvThreadStackVa + 4080L) 300L) &&
                        step "main queued" (isPreempted (resumeWithGate gate subject handler) && supervisionPending subject && inFlight ep 1L) &&
                        step "thread reply" (driveBroker gate brokerTh ep 1L handler) &&
                        step "main delivered" (inFlight ep 2L && firstTrapMatches broker subject 2L 0 (supvStackVa + 4088L) 300L) &&
                        step "thread result" (returned (resumeThreadWithGate gate th handler) expected && supervisionPending subject) &&
                        step "main reply" (driveBroker gate brokerTh ep 2L handler) &&
                        step "main result" (returned (resumeWithGate gate subject handler) expected) &&
                        step "thread exit trap" (isPreempted (resumeThreadWithGate gate th handler) && inFlight ep 3L) &&
                        (exitThread th 0L
                         step "exited caller is stale" (isDenied (replySupervisedCall ep 3L 0L))) &&
                        step "no native dispatch" (native.[0] = 0)
    revokeDomain root
    if ok then
        putS "[USER-PROC-PROBE] 8. Supervised threads: authentic ids + queued delivery PASS\n"
        true
    else
        fail "supervised thread mismatch"

// Proof 9: attenuation, direct delivery to an alternate broker, no escape by reparenting,
// and a supervised broker whose own SYSCALL goes to its supervisor.
let private proofSupervisedNesting (gate: Ring3Gate) =
    let root = createRootWithGate gate 128 32
    let native = [| 0 |]
    let handler (_: int64) _ _ _ _ _ _ =
        native.[0] <- native.[0] + 1
        -1L
    let ok =
        match spawnBroker root (brokerCode 0x1000u), spawnBroker root (brokerCode 0x3000u) with
        | Ok (_, _, epA), Ok (brokerC, threadC, epC) ->
            match deriveSupervised root 48 8 supvRights epA mayChoose, derive root 8 2 supvRights with
            | Ok outer, Ok plain ->
                match deriveSupervised outer 32 6 supvRights epC fixedBroker with
                | Error _ -> step "alternate broker" false
                | Ok inner ->
                    match derive inner 16 3 supvRights, spawnBroker inner (nestedBrokerCode 0x10u), spawnSubject root 400u,
                          mintAdopt plain 64 16 false, mintAdopt inner 64 16 false with
                    | Ok leaf, Ok (_, threadN, epN), Ok native0, Ok toPlain, Ok toInner ->
                        match spawnSubject leaf 400u, deriveSupervised root 16 2 supvRights epN fixedBroker with
                        | Ok subject, Ok underNested ->
                            match spawnSubject underNested 500u with
                            | Error _ -> step "nested spawn" false
                            | Ok client ->
                                let clientResult = 39L + 0x77L + 0x3000L + 0x10L
                                let driveNested () =
                                    let mutable rounds = 0
                                    while inFlight epN 1L && rounds < 64 do
                                        resumeThreadWithGate gate threadN handler |> ignore
                                        if supervisionPendingThread threadN then
                                            resumeThreadWithGate gate threadC handler |> ignore
                                        rounds <- rounds + 1
                                    not (inFlight epN 1L)
                                step "cannot switch broker" (isDenied (deriveSupervised inner 1 1 supvRights epA fixedBroker)) &&
                                step "cannot regain right" (isDenied (deriveSupervised inner 1 1 supvRights epC mayChoose)) &&
                                step "unsupervised cannot enter" (isDenied (reparentProcess native0 toInner) && isDenied (reparentDomain plain toInner)) &&
                                step "reparent out" (match reparentProcess subject toPlain with Ok () -> true | Error _ -> false) &&
                                step "still supervised" (isPreempted (resumeWithGate gate subject handler) && supervisionPending subject) &&
                                step "direct delivery" (idleEndpoint epA && inFlight epC 1L && firstTrapMatches brokerC subject 1L 0 (supvStackVa + 4088L) 400L) &&
                                step "alternate reply" (driveBroker gate threadC epC 1L handler) &&
                                step "alternate result" (returned (resumeWithGate gate subject handler) (400L + 0x44L + 0x3000L)) &&
                                step "nested trap" (isPreempted (resumeWithGate gate client handler) && inFlight epN 1L) &&
                                step "supervised broker" (driveNested ()) &&
                                step "nested result" (returned (resumeWithGate gate client handler) clientResult) &&
                                step "outer broker uninvolved" (idleEndpoint epA && native.[0] = 0)
                        | _ -> step "leaf setup" false
                    | _ -> step "inner setup" false
            | _ -> step "outer setup" false
        | _ -> step "brokers" false
    revokeDomain root
    if ok then
        putS "[USER-PROC-PROBE] 9. Nested supervision: direct alternate delivery + attenuation + supervised broker PASS\n"
        true
    else
        fail "nested supervision mismatch"

// Proof 10: broker death and endpoint revocation fail closed.
let private proofSupervisorDeath (gate: Ring3Gate) =
    let root = createRootWithGate gate 64 16
    let native = [| 0 |]
    let handler (_: int64) _ _ _ _ _ _ =
        native.[0] <- native.[0] + 1
        -1L
    let ok =
        match spawnBroker root (brokerCode 0u), spawnBroker root (brokerCode 0u) with
        | Ok (broker, _, epDead), Ok (_, _, epRevoked) ->
            match deriveSupervised root 16 3 supvRights epDead fixedBroker, deriveSupervised root 16 3 supvRights epRevoked fixedBroker with
            | Ok d1, Ok d2 ->
                match spawnSubject d1 1u, spawnSubject d2 1u with
                | Ok pending, Ok fresh ->
                    step "trap" (isPreempted (resumeWithGate gate pending handler) && inFlight epDead 1L) &&
                    (kill broker
                     revokeSupervisorEndpoint epRevoked
                     step "endpoints dead" (not (supervisorEndpointActive epDead) && not (supervisorEndpointActive epRevoked))) &&
                    step "pending caller" (supervisionDead (resumeWithGate gate pending handler) && supervisionDead (resumeWithGate gate pending handler)) &&
                    step "fresh caller" (supervisionDead (resumeWithGate gate fresh handler)) &&
                    step "late reply" (isRevoked (replySupervisedCall epDead 1L 0L)) &&
                    step "no new subjects" (isRevoked (spawnSubject d1 1u) && isRevoked (derive d1 1 1 supvRights)) &&
                    step "no new threads" (isRevoked (spawnThread fresh supvCodeVa (supvThreadStackVa + 4080L) 0L)) &&
                    step "no native dispatch" (native.[0] = 0)
                | _ -> step "spawn" false
            | _ -> step "derive" false
        | _ -> step "brokers" false
    revokeDomain root
    if ok then
        putS "[USER-PROC-PROBE] 10. Broker death + endpoint revocation fail closed PASS\n"
        true
    else
        fail "broker death did not fail closed"

// Resuming ring 3 can yield (blocked supervised callers, timer preemption), so the proofs
// need a scheduled process with a saved context; the boot path has none.
let private probeHost (gate: Ring3Gate) =
    let ok1= proofTrampoline gate
    let ok2 = proofDualCodeWx gate
    let ok3 = proofGuardPage gate
    let ok4 = proofCascade gate
    let ok5 = proofHighVaImportSlots gate
    let ok6 = proofMtTlsFutexUpcall gate
    let ok7 = proofSupervisedReply gate
    let ok8 = proofSupervisedThreads gate
    let ok9 = proofSupervisedNesting gate
    let ok10 = proofSupervisorDeath gate
    if ok1 && ok2 && ok3 && ok4 && ok5 && ok6 && ok7 && ok8 && ok9 && ok10 then
        putS "[USER-PROC-PROBE] ALL PASS\n"
    else
        putS "[USER-PROC-PROBE] FAILED\n"

// Called during boot, before kernelSchedule: only admits the host, which runs once the BSP
// dispatches. The heap covers the proofs' code/page arrays and domain records.
let run (gate: Ring3Gate) =
    let pid = spawnWith "user-proc-probe" 0 (heapSize 4194304L<bytes>) 262144L<bytes> gate probeHost
    if int pid = 0 then kernelPanic "user process probe spawn failed"
