module SandboxProbe

open UmSandbox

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
    putS "[SANDBOX-PROBE] FAIL: "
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
            putS "[SANDBOX-PROBE] 1. CodeRx + ImportSlots trampoline PASS\n"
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
                putS "[SANDBOX-PROBE] 2. DualCodeWx hardware W^X (#PF on write) + sealRegionRx PASS\n"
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
                putS "[SANDBOX-PROBE] 3. protectPages NoAccess guard #PF + ReadWrite restore PASS\n"
                true
            | _ ->
                fail "guard page #PF / restore mismatch"

// Proof 4: hierarchical Domain cascade teardown reaps nested child domains & sandboxes.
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
            let beforeOk = child.Active && sb.Alive && root.UsedPages = 16 && root.UsedSandboxes = 2 && child.UsedPages = 2
            revokeDomain root
            let afterOk = not root.Active && not child.Active && not sb.Alive && child.UsedPages = 0 && child.UsedSandboxes = 0
            if beforeOk && afterOk then
                putS "[SANDBOX-PROBE] 4. Domain cascade teardown PASS\n"
                true
            else
                fail "cascade teardown accounting mismatch"

let run (gate: Ring3Gate) =
    let ok1 = proofTrampoline gate
    let ok2 = proofDualCodeWx gate
    let ok3 = proofGuardPage gate
    let ok4 = proofCascade gate
    if ok1 && ok2 && ok3 && ok4 then
        putS "[SANDBOX-PROBE] ALL PASS\n"
    else
        putS "[SANDBOX-PROBE] FAILED\n"
