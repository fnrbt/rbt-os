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

let run (gate: Ring3Gate) =
    let ok1 = proofTrampoline gate
    let ok2 = proofDualCodeWx gate
    let ok3 = proofGuardPage gate
    let ok4 = proofCascade gate
    let ok5 = proofHighVaImportSlots gate
    let ok6 = proofMtTlsFutexUpcall gate
    if ok1 && ok2 && ok3 && ok4 && ok5 && ok6 then
        putS "[USER-PROC-PROBE] ALL PASS\n"
    else
        putS "[USER-PROC-PROBE] FAILED\n"
