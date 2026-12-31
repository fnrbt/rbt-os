#load "../os/user_process.fs"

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

let fullRights = { CanDerive = true; CanSpawn = true; CanHandover = true }
let spawnOnly = { CanDerive = false; CanSpawn = true; CanHandover = false }
let noRights = { CanDerive = false; CanSpawn = false; CanHandover = false }
let deriveAndSpawn = { CanDerive = true; CanSpawn = true; CanHandover = false }

let page = 4096L
let codeBase = userWindowBase + 0x10000L
let dualBase = userWindowBase + 0x20000L
let dataBase = userWindowBase + 0x30000L

// ---------------------------------------------------------------------------
// 1. derive, budget conservation, and rights attenuation
// ---------------------------------------------------------------------------
let testDeriveAndBudget () =
    let root = createRoot 100 10
    check "root active" root.Active
    check "root initial gen" (root.Generation = 1L)
    check "root initial used" (root.UsedPages = 0 && root.UsedProcesses = 0)

    let c1 = expectOk "derive c1" (derive root 40 4 deriveAndSpawn)
    check "root used after c1" (root.UsedPages = 40 && root.UsedProcesses = 4)

    // Budget / process slot exhaustion
    expectErr "derive over page budget" BudgetExceeded (derive root 61 1 spawnOnly)
    expectErr "derive over process budget" ProcessLimitExceeded (derive root 10 7 spawnOnly)

    // Rights attenuation enforcement
    expectErr "escalate CanHandover" Denied (derive c1 10 1 fullRights)
    let c1a = expectOk "derive c1a spawnOnly" (derive c1 15 2 spawnOnly)
    expectErr "derive from !CanDerive" Denied (derive c1a 1 1 noRights)
    check "c1 used after c1a" (c1.UsedPages = 15 && c1.UsedProcesses = 2)

    // Revoking c1a returns reserved budget to c1
    let genBefore = c1a.Generation
    revokeDomain c1a
    check "c1a inactive" (not c1a.Active)
    check "c1a gen bumped" (c1a.Generation > genBefore)
    check "c1 budget restored" (c1.UsedPages = 0 && c1.UsedProcesses = 0)
    expectErr "derive from revoked" Revoked (derive c1a 1 1 noRights)

    // Negative budget rejected
    expectErr "negative memPages" Denied (derive root -1 1 noRights)
    expectErr "negative maxProcesses" Denied (derive root 1 -1 noRights)

// ---------------------------------------------------------------------------
// 2. spawn validation: alignment, bounds, overlap, entry, stack, PTE flags
// ---------------------------------------------------------------------------
let testSpawnValidation () =
    check "CodeRx PTE is 5L" (pteFlagsForKind CodeRx = 5L)
    check "DualCodeWx PTE is 5L" (pteFlagsForKind DualCodeWx = 5L)
    check "PrivateRwNx PTE is NX|7L" (pteFlagsForKind PrivateRwNx = ((1L <<< 63) ||| 7L))

    let d = createRoot 32 8
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x90uy; 0xC3uy |] }
    let data = { UserVa = dataBase; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }

    // Unaligned segment
    expectErr "unaligned segment" InvalidSegment
        (spawn d [| { code with UserVa = codeBase + 16L } |] (codeBase + 16L) defaultStackVa)
    // Zero pages
    expectErr "zero page segment" InvalidSegment
        (spawn d [| { code with Pages = 0 } |] codeBase defaultStackVa)
    // Out of bounds below userWindowBase
    expectErr "below window" InvalidAddress
        (spawn d [| { code with UserVa = userWindowBase - page } |] (userWindowBase - page) defaultStackVa)
    // Out of bounds above defaultStackVa
    expectErr "above window" InvalidAddress
        (spawn d [| { code with UserVa = defaultStackVa + page } |] (defaultStackVa + page) defaultStackVa)
    // Overflow page count
    expectErr "huge pages overflow" InvalidAddress
        (spawn d [| { code with Pages = 0x7FFFFFFF } |] codeBase defaultStackVa)
    // Overlapping segments
    expectErr "overlapping segments" InvalidSegment
        (spawn d [| { code with Pages = 2 }; { data with UserVa = codeBase + page } |] codeBase defaultStackVa)
    // InitialBytes larger than segment
    expectErr "oversize InitialBytes" InvalidSegment
        (spawn d [| { code with InitialBytes = Some (Array.zeroCreate 4097) } |] codeBase defaultStackVa)
    // Entry outside executable segment
    expectErr "entry unmapped" InvalidAddress
        (spawn d [| code; data |] (codeBase + page) defaultStackVa)
    expectErr "entry in data segment" InvalidAddress
        (spawn d [| code; data |] dataBase defaultStackVa)
    // Unaligned stackVa / out of bounds stackVa
    expectErr "unaligned stackVa" InvalidAddress
        (spawn d [| code |] codeBase (defaultStackVa - 8L))
    expectErr "stackVa above default" InvalidAddress
        (spawn d [| code |] codeBase (defaultStackVa + page))
    // CodeRx overlapping stackVa rejected
    expectErr "CodeRx overlaps stack" InvalidSegment
        (spawn d [| { code with UserVa = defaultStackVa } |] defaultStackVa defaultStackVa)
    // CanSpawn = false rejected
    let noSpawn = expectOk "derive noSpawn" (derive d 8 2 noRights)
    expectErr "spawn denied" Denied (spawn noSpawn [| code |] codeBase defaultStackVa)
    // Budget / slot exceeded
    let tiny = expectOk "derive tiny" (derive d 2 2 spawnOnly)
    // code (1) + data (1) + implicit stack (1) = 3 > 2
    expectErr "spawn budget exceeded" BudgetExceeded (spawn tiny [| code; data |] codeBase defaultStackVa)
    // Explicit PrivateRwNx stack fits in 2 pages!
    let stackSeg = { UserVa = defaultStackVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
    let sbOk = expectOk "spawn explicit stack fits" (spawn tiny [| code; stackSeg |] codeBase defaultStackVa)
    check "explicit stack page count" (sbOk.PageCount = 2)
    check "tiny used after spawn" (tiny.UsedPages = 2 && tiny.UsedProcesses = 1)
    // Slot limit check
    let oneSlot = expectOk "derive oneSlot" (derive d 10 1 spawnOnly)
    let sb1 = expectOk "spawn sb1" (spawn oneSlot [| code |] codeBase defaultStackVa)
    check "implicit stack charged" (sb1.PageCount = 2)
    expectErr "spawn slot limit" ProcessLimitExceeded (spawn oneSlot [| code |] codeBase defaultStackVa)
    // Kill is idempotent and returns budget
    kill sb1
    kill sb1
    check "sb1 dead" (not sb1.Alive)
    check "oneSlot budget returned" (oneSlot.UsedPages = 0 && oneSlot.UsedProcesses = 0)
    // resume on killed returns Killed
    let mutable called = false
    let stop = resume sb1 (fun _ _ _ _ _ _ _ -> called <- true; 42L)
    check "resume killed returns Killed" (stop = Killed && not called)

// ---------------------------------------------------------------------------
// 3. DualCodeWx W^X and readGuest / writeGuest bounds
// ---------------------------------------------------------------------------
let testDualCodeAndGuestMemory () =
    let d = createRoot 16 2
    let segs = [|
        { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x41uy; 0x42uy |] }
        { UserVa = dualBase; Pages = 2; Kind = DualCodeWx; InitialBytes = Some [| 0xCCuy; 0xCCuy |] }
        { UserVa = dataBase; Pages = 2; Kind = PrivateRwNx; InitialBytes = None }
    |]
    let sb = expectOk "spawn dual" (spawn d segs codeBase defaultStackVa)
    check "dual total pages (1+2+2+1stack)" (sb.PageCount = 6)

    // writeDualCode only allows DualCodeWx regions
    expectErr "writeDualCode on CodeRx" Denied (writeDualCode sb 0 0 [| 0x90uy |])
    expectErr "writeDualCode on PrivateRwNx" Denied (writeDualCode sb 2 0 [| 0x90uy |])
    expectErr "writeDualCode on implicit stack" Denied (writeDualCode sb 3 0 [| 0x90uy |])
    expectErr "writeDualCode bad region" NotFound (writeDualCode sb 9 0 [| 0x90uy |])
    expectErr "writeDualCode out of bounds" InvalidAddress (writeDualCode sb 1 8190 [| 1uy; 2uy; 3uy |])
    expectErr "writeDualCode negative offset" InvalidAddress (writeDualCode sb 1 -1 [| 1uy |])

    // Cross-page writeDualCode succeeds and reads back via readGuest
    let patch = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
    expectOk "writeDualCode cross-page" (writeDualCode sb 1 4094 patch)
    let buf = Array.zeroCreate<byte> 4
    expectOk "readGuest cross-page dual" (readGuest sb (dualBase + 4094L) buf 0 4)
    check "readGuest sees patched dual code" (buf = patch)

    // W^X: writeGuest rejects CodeRx and DualCodeWx
    expectErr "writeGuest CodeRx denied" Denied (writeGuest sb codeBase [| 1uy |] 0 1)
    expectErr "writeGuest DualCodeWx denied" Denied (writeGuest sb dualBase [| 1uy |] 0 1)

    // writeGuest / readGuest cross-page PrivateRwNx
    let payload = Array.init 100 (fun i -> byte (i * 3))
    expectOk "writeGuest cross-page data" (writeGuest sb (dataBase + 4050L) payload 0 payload.Length)
    let readBack = Array.zeroCreate<byte> payload.Length
    expectOk "readGuest cross-page data" (readGuest sb (dataBase + 4050L) readBack 0 readBack.Length)
    check "readGuest matches writeGuest" (readBack = payload)

    // Partial/unmapped bounds checks leave dst unchanged
    let sentinel = Array.create 8 0x5Auy
    expectErr "readGuest past end" InvalidAddress (readGuest sb (dataBase + 8190L) sentinel 0 4)
    check "failed readGuest leaves dst untouched" (Array.forall ((=) 0x5Auy) sentinel)
    expectErr "writeGuest past end" InvalidAddress (writeGuest sb (dataBase + 8190L) sentinel 0 4)
    expectErr "readGuest unmapped gap" InvalidAddress (readGuest sb (codeBase + 4096L) sentinel 0 4)
    expectErr "readGuest bad dstOff" InvalidAddress (readGuest sb dataBase sentinel 6 4)
    expectErr "writeGuest bad srcOff" InvalidAddress (writeGuest sb dataBase sentinel -1 2)

    // resume hook works while alive
    let res = resume sb (fun _ _ _ _ _ _ _ -> 77L)
    check "resume live returns SyscallReturn" (res = SyscallReturn 77L)
    check "sb not running after resume" (not sb.Running)

    // After kill, memory ops fail with Revoked
    kill sb
    expectErr "readGuest revoked" Revoked (readGuest sb dataBase sentinel 0 1)
    expectErr "writeGuest revoked" Revoked (writeGuest sb dataBase sentinel 0 1)
    expectErr "writeDualCode revoked" Revoked (writeDualCode sb 1 0 [| 1uy |])

// ---------------------------------------------------------------------------
// 4. reparentProcess, single-use & revoked AdoptCap
// ---------------------------------------------------------------------------
let testReparentProcess () =
    let root = createRoot 40 10
    let a = expectOk "derive a" (derive root 15 3 fullRights)
    let b = expectOk "derive b" (derive root 15 3 fullRights)
    let code = { UserVa = codeBase; Pages = 2; Kind = CodeRx; InitialBytes = None }
    let sb = expectOk "spawn in a" (spawn a [| code |] codeBase defaultStackVa)
    check "sb pages = 3" (sb.PageCount = 3)
    check "a used = 3/1" (a.UsedPages = 3 && a.UsedProcesses = 1)

    // AdoptCap with insufficient MaxPages fails and is NOT consumed
    let smallCap = expectOk "mint small" (mintAdopt b 2 1 true)
    expectErr "reparent over cap MaxPages" BudgetExceeded (reparentProcess sb smallCap)
    check "smallCap not consumed on failure" (not smallCap.Used)

    // Single-use cap succeeds once then rejects reuse
    let oneCap = expectOk "mint single" (mintAdopt b 5 1 true)
    expectOk "reparent sb a->b" (reparentProcess sb oneCap)
    check "a returned budget" (a.UsedPages = 0 && a.UsedProcesses = 0)
    check "b charged budget" (b.UsedPages = 3 && b.UsedProcesses = 1)
    check "sb owner is b" (obj.ReferenceEquals(sb.Owner, b))
    expectErr "reuse single-use cap" Revoked (reparentProcess sb oneCap)

    // Revoked AdoptCap rejected
    let revCap = expectOk "mint revCap" (mintAdopt a 10 2 false)
    revokeAdopt revCap
    expectErr "reparent with revoked cap" Revoked (reparentProcess sb revCap)

    // Revoking old owner `a` does NOT kill reparented `sb`!
    revokeDomain a
    check "sb survived old owner revoke" sb.Alive
    check "root recovered a budget" (root.UsedPages = 15 && root.UsedProcesses = 3)

    // Revoking new owner `b` DOES kill `sb`!
    revokeDomain b
    check "sb killed by new owner revoke" (not sb.Alive)
    check "root fully cleared" (root.UsedPages = 0 && root.UsedProcesses = 0)

// ---------------------------------------------------------------------------
// 5. reparentDomain + cycle detection
// ---------------------------------------------------------------------------
let testReparentDomainAndCycles () =
    let root = createRoot 100 20
    let branchA = expectOk "derive branchA" (derive root 40 8 fullRights)
    let branchB = expectOk "derive branchB" (derive root 40 8 fullRights)
    let child = expectOk "derive child" (derive branchA 20 4 fullRights)
    let grand = expectOk "derive grand" (derive child 10 2 fullRights)
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = None }
    let sb = expectOk "spawn in grand" (spawn grand [| code |] codeBase defaultStackVa)

    // Self-cycle rejected
    let selfCap = expectOk "mint self" (mintAdopt child 100 20 false)
    expectErr "self cycle rejected" CycleDetected (reparentDomain child selfCap)

    // Descendant cycle rejected
    let grandCap = expectOk "mint grand" (mintAdopt grand 100 20 false)
    expectErr "descendant cycle rejected" CycleDetected (reparentDomain child grandCap)

    // Target budget too small rejected
    let tightB = expectOk "derive tightB" (derive branchB 5 1 fullRights)
    let tightCap = expectOk "mint tight" (mintAdopt tightB 100 20 true)
    expectErr "target budget exceeded" BudgetExceeded (reparentDomain child tightCap)
    check "tightCap not consumed on failure" (not tightCap.Used)

    // Valid reparent branchA/child -> branchB/child
    let bCap = expectOk "mint bCap" (mintAdopt branchB 25 5 true)
    expectOk "reparentDomain child->branchB" (reparentDomain child bCap)
    check "branchA returned child budget" (branchA.UsedPages = 0 && branchA.UsedProcesses = 0)
    check "branchB charged child budget" (branchB.UsedPages = 25 && branchB.UsedProcesses = 5)
    check "grandchild sb still alive" sb.Alive
    expectErr "single-use domain cap spent" Revoked (reparentDomain child bCap)

    // Revoke branchA -> child, grand, sb all survive
    revokeDomain branchA
    check "child survived branchA revoke" (child.Active && grand.Active && sb.Alive)

    // Revoke branchB -> cascade kills child, grand, sb
    revokeDomain branchB
    check "cascade killed subtree" (not child.Active && not grand.Active && not sb.Alive)
    check "root back to 0" (root.UsedPages = 0 && root.UsedProcesses = 0)

// ---------------------------------------------------------------------------
// 6. handover (non-root, root, CanHandover=false, non-direct child, sibling teardown)
// ---------------------------------------------------------------------------
let testHandover () =
    let root = createRoot 100 20
    let parent = expectOk "derive parent" (derive root 50 10 fullRights)
    let noHo = expectOk "derive noHo" (derive root 10 2 deriveAndSpawn)
    let noHoChild = expectOk "derive noHoChild" (derive noHo 5 1 noRights)
    expectErr "handover without CanHandover" Denied (handover noHo noHoChild)

    let promoted = expectOk "derive promoted" (derive parent 20 4 deriveAndSpawn)
    let sibling = expectOk "derive sibling" (derive parent 15 3 fullRights)
    let grand = expectOk "derive grand" (derive promoted 8 2 spawnOnly)
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = None }
    let parentSb = expectOk "spawn parentSb" (spawn parent [| code |] codeBase defaultStackVa)
    let sibSb = expectOk "spawn sibSb" (spawn sibling [| code |] codeBase defaultStackVa)
    let grandSb = expectOk "spawn grandSb" (spawn grand [| code |] codeBase defaultStackVa)

    // Non-direct child rejected
    expectErr "handover grandchild rejected" NotDirectChild (handover parent grand)
    expectErr "handover unrelated rejected" NotDirectChild (handover parent noHoChild)

    // AdoptCap minted by `parent` must become invalid after handover
    let parentAdopt = expectOk "mint parentAdopt" (mintAdopt parent 10 2 false)
    let rootUsedPagesBefore = root.UsedPages
    let rootUsedSbBefore = root.UsedProcesses

    expectOk "handover parent -> promoted" (handover parent promoted)
    check "parent retired" (not parent.Active)
    check "parentAdopt invalidated by handover" (
        match reparentProcess grandSb parentAdopt with Error Revoked -> true | _ -> false
    )
    check "sibling & sibSb killed" (not sibling.Active && not sibSb.Alive)
    check "parentSb killed" (not parentSb.Alive)
    check "promoted kept grand & grandSb" (promoted.Active && grand.Active && grandSb.Alive)
    check "promoted inherited parent ceiling" (promoted.MemBudgetPages = 50 && promoted.MaxProcesses = 10)
    check "promoted preserved used accounting" (promoted.UsedPages = 8 && promoted.UsedProcesses = 2)
    check "promoted did NOT escalate rights" (not promoted.Rights.CanHandover)
    check "root accounting unchanged" (root.UsedPages = rootUsedPagesBefore && root.UsedProcesses = rootUsedSbBefore)
    check "promoted is now direct child of root" (
        match promoted.Parent with
        | Some p -> obj.ReferenceEquals(p, root)
        | None -> false
    )

    // Revoking root kills promoted -> grand -> grandSb
    revokeDomain root
    check "root revoke kills promoted subtree" (not promoted.Active && not grand.Active && not grandSb.Alive)

    // Root handover
    let r2 = createRoot 60 12
    let heir = expectOk "derive heir" (derive r2 20 4 spawnOnly)
    let sib2 = expectOk "derive sib2" (derive r2 10 2 spawnOnly)
    let sib2Sb = expectOk "spawn sib2Sb" (spawn sib2 [| code |] codeBase defaultStackVa)
    let heirSb = expectOk "spawn heirSb" (spawn heir [| code |] codeBase defaultStackVa)
    expectOk "root handover r2 -> heir" (handover r2 heir)
    check "r2 retired" (not r2.Active)
    check "heir is new root" (heir.Parent = None && heir.MemBudgetPages = 60 && heir.MaxProcesses = 12)
    check "heir preserved used" (heir.UsedPages = 2 && heir.UsedProcesses = 1)
    check "sib2 killed" (not sib2.Active && not sib2Sb.Alive)
    check "heirSb survived" heirSb.Alive
    check "heir kept attenuated rights" (not heir.Rights.CanDerive && not heir.Rights.CanHandover)

// ---------------------------------------------------------------------------
// 7. Deep cascade revokeDomain
// ---------------------------------------------------------------------------
let testDeepCascade () =
    let root = createRoot 200 50
    let chain = Array.zeroCreate<Domain> 16
    let sbs = Array.zeroCreate<UserProc> 16
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = None }
    chain.[0] <- root
    sbs.[0] <- expectOk "spawn d0" (spawn root [| code |] codeBase defaultStackVa)
    for i = 1 to 15 do
        let d = expectOk (sprintf "derive d%d" i) (derive chain.[i - 1] (160 - i * 8) (40 - i * 2) fullRights)
        chain.[i] <- d
        sbs.[i] <- expectOk (sprintf "spawn d%d" i) (spawn d [| code |] codeBase defaultStackVa)
    revokeDomain chain.[1]
    check "root survived revoke of chain.[1]" (root.Active && sbs.[0].Alive)
    check "root usage returned" (root.UsedPages = 2 && root.UsedProcesses = 1)
    for i = 1 to 15 do
        check (sprintf "d%d dead" i) (not chain.[i].Active && not sbs.[i].Alive)
    // Idempotent revoke
    revokeDomain chain.[1]
    check "root usage unchanged after second revoke" (root.UsedPages = 2 && root.UsedProcesses = 1)

// ---------------------------------------------------------------------------
// 8. Multi-thread shared CR3, thread budgets, and lifecycle conservation
// ---------------------------------------------------------------------------
let testThreadsAndBudgets () =
    // Default maxThreads = max 1 (maxProcesses * 8)
    let rDef = createRoot 40 2
    check "default maxThreads = max(1, 2*8)" (rDef.MaxThreads = 16 && rDef.UsedThreads = 0)
    let rZero = createRoot 40 0
    check "default maxThreads when maxProcesses=0" (rZero.MaxThreads = 1)

    // derive caps threads to parent's remaining thread budget
    let rTight = createRootWithThreads 40 4 5
    check "custom maxThreads" (rTight.MaxThreads = 5)
    let cCap = expectOk "derive capped threads" (derive rTight 10 2 deriveAndSpawn)
    check "child threads capped to parent remaining (5)" (cCap.MaxThreads = 5 && rTight.UsedThreads = 5)
    let cZero = expectOk "derive when parent threads exhausted" (derive rTight 10 1 spawnOnly)
    check "second child gets 0 threads" (cZero.MaxThreads = 0 && rTight.UsedThreads = 5)
    revokeDomain cZero
    revokeDomain cCap
    check "parent threads restored after revoke" (rTight.UsedThreads = 0)

    // deriveWithThreads explicit budget + errors
    expectErr "negative maxThreads rejected" Denied (deriveWithThreads rTight 1 1 -1 noRights)
    expectErr "maxThreads over parent budget" BudgetExceeded (deriveWithThreads rTight 1 1 6 noRights)
    let dA = expectOk "deriveWithThreads dA" (deriveWithThreads rTight 16 2 3 fullRights)
    let dB = expectOk "deriveWithThreads dB" (deriveWithThreads rTight 16 2 2 fullRights)
    check "rTight used threads = 5" (rTight.UsedThreads = 5)

    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x90uy; 0xC3uy |] }
    let data = { UserVa = dataBase; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
    let sb = expectOk "spawn mt sb" (spawn dA [| code; data |] codeBase defaultStackVa)

    // Invalid entry / stack checks
    expectErr "spawnThread unmapped entry" InvalidAddress (spawnThread sb (codeBase + page) dataBase 0L)
    expectErr "spawnThread non-exec entry" InvalidAddress (spawnThread sb dataBase dataBase 0L)
    expectErr "spawnThread unaligned stack (8)" InvalidAddress (spawnThread sb codeBase (dataBase + 8L) 0L)
    expectErr "spawnThread unaligned stack (1)" InvalidAddress (spawnThread sb codeBase (dataBase + 1L) 0L)
    expectErr "spawnThread non-writable stack" InvalidAddress (spawnThread sb codeBase codeBase 0L)
    expectErr "spawnThread unmapped stack" InvalidAddress (spawnThread sb codeBase (dataBase + page) 0L)

    // Spawn up to MaxThreads (3)
    let t1 = expectOk "spawn t1" (spawnThread sb codeBase dataBase 11L)
    let t2 = expectOk "spawn t2" (spawnThread sb codeBase (dataBase + 256L) 22L)
    let t3 = expectOk "spawn t3" (spawnThread sb codeBase (dataBase + 512L) 33L)
    check "t1 fields" (t1.Id = 1 && t1.Arg0 = 11L && t1.State = ThreadState.Ready && t1.Generation = sb.Generation)
    check "t2/t3 unique ids" (t2.Id = 2 && t3.Id = 3)
    check "dA usedThreads = 3" (dA.UsedThreads = 3 && sb.LiveThreadCount = 3)
    expectErr "spawnThread budget exceeded" BudgetExceeded (spawnThread sb codeBase (dataBase + 768L) 44L)

    // exitThread returns budget and is idempotent
    exitThread t2 9L
    exitThread t2 99L
    check "t2 exited with first code" (t2.State = ThreadState.Exited 9L)
    check "dA usedThreads = 2 after exit" (dA.UsedThreads = 2 && sb.LiveThreadCount = 2)

    // Reparent user process with 2 live threads into dB (MaxThreads = 2) succeeds and transfers accounting
    let bCap = expectOk "mint bCap" (mintAdopt dB 10 2 true)
    expectOk "reparent sb with live threads" (reparentProcess sb bCap)
    check "dA usedThreads = 0 after reparent" (dA.UsedThreads = 0)
    check "dB usedThreads = 2 after reparent" (dB.UsedThreads = 2)

    // Reparent user process exceeding target thread budget fails
    let dTiny = expectOk "deriveWithThreads dTiny" (deriveWithThreads (createRootWithThreads 20 2 1) 10 1 1 fullRights)
    let tinyCap = expectOk "mint tinyCap" (mintAdopt dTiny 10 1 true)
    expectErr "reparentProcess over target thread budget" BudgetExceeded (reparentProcess sb tinyCap)
    check "tinyCap not consumed" (not tinyCap.Used)

    // kill deterministically kills & reaps all remaining live threads and returns budget
    kill sb
    check "t1 killed by process kill" (t1.State = ThreadState.Killed)
    check "t2 stays Exited 9L" (t2.State = ThreadState.Exited 9L)
    check "t3 killed by process kill" (t3.State = ThreadState.Killed)
    check "dB usedThreads returned after kill" (dB.UsedThreads = 0 && sb.LiveThreadCount = 0)
    expectErr "spawnThread on killed process" Revoked (spawnThread sb codeBase dataBase 0L)

    // revokeDomain kills threads and conserves parent UsedThreads
    let root2 = createRootWithThreads 40 4 10
    let sub = expectOk "deriveWithThreads sub" (deriveWithThreads root2 20 2 6 fullRights)
    let sb2 = expectOk "spawn sb2" (spawn sub [| code; data |] codeBase defaultStackVa)
    let ts1 = expectOk "spawn ts1" (spawnThread sb2 codeBase dataBase 1L)
    let ts2 = expectOk "spawn ts2" (spawnThread sb2 codeBase (dataBase + 128L) 2L)
    check "sub usedThreads = 2" (sub.UsedThreads = 2)
    revokeDomain sub
    check "ts1/ts2 killed by revokeDomain" (ts1.State = ThreadState.Killed && ts2.State = ThreadState.Killed)
    check "sub usedThreads zeroed" (sub.UsedThreads = 0)
    check "root2 usedThreads restored" (root2.UsedThreads = 0)

    // handover preserves promoted child's UsedThreads and inherits current's MaxThreads
    let rHo = createRootWithThreads 60 6 12
    let cur = expectOk "deriveWithThreads cur" (deriveWithThreads rHo 40 4 10 fullRights)
    let heir = expectOk "deriveWithThreads heir" (deriveWithThreads cur 20 2 4 spawnOnly)
    let sib = expectOk "deriveWithThreads sib" (deriveWithThreads cur 10 1 3 spawnOnly)
    let sibSb = expectOk "spawn sibSb" (spawn sib [| code; data |] codeBase defaultStackVa)
    let sibTh = expectOk "spawn sibTh" (spawnThread sibSb codeBase dataBase 0L)
    let heirSb = expectOk "spawn heirSb" (spawn heir [| code; data |] codeBase defaultStackVa)
    let heirTh = expectOk "spawn heirTh" (spawnThread heirSb codeBase dataBase 0L)
    expectOk "handover with threads" (handover cur heir)
    check "sibTh killed on handover" (sibTh.State = ThreadState.Killed)
    check "heirTh alive on handover" (heirTh.State = ThreadState.Ready)
    check "heir inherited cur MaxThreads" (heir.MaxThreads = 10 && heir.UsedThreads = 1)
    check "cur usedThreads cleared" (cur.UsedThreads = 0)
    check "rHo usedThreads unchanged (10)" (rHo.UsedThreads = 10)

// ---------------------------------------------------------------------------
// 9. futexWait / futexWake
// ---------------------------------------------------------------------------
let testFutex () =
    let root = createRootWithThreads 32 4 8
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0xC3uy |] }
    let data = { UserVa = dataBase; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
    let sb = expectOk "spawn futex sb" (spawn root [| code; data |] codeBase defaultStackVa)
    let otherSb = expectOk "spawn other sb" (spawn root [| code; data |] codeBase defaultStackVa)

    let t1 = expectOk "ft1" (spawnThread sb codeBase dataBase 1L)
    let t2 = expectOk "ft2" (spawnThread sb codeBase (dataBase + 64L) 2L)
    let t3 = expectOk "ft3" (spawnThread sb codeBase (dataBase + 128L) 3L)

    let futexVa = dataBase + 256L
    let otherVa = dataBase + 260L
    // Store little-endian 0x0000002A (42)
    expectOk "write futex word" (writeGuest sb futexVa [| 42uy; 0uy; 0uy; 0uy |] 0 4)
    expectOk "write other futex word" (writeGuest sb otherVa [| 7uy; 0uy; 0uy; 0uy |] 0 4)

    // Value mismatch does not park
    let noPark = expectOk "futexWait mismatch" (futexWait sb t1 futexVa 99)
    check "mismatch returns false and stays Ready" (not noPark && t1.State = ThreadState.Ready)

    // Unaligned / unmapped / wrong-process rejected
    expectErr "futexWait unaligned" InvalidAddress (futexWait sb t1 (futexVa + 2L) 42)
    expectErr "futexWake unaligned" InvalidAddress (futexWake sb (futexVa + 1L) 1)
    expectErr "futexWait unmapped" InvalidAddress (futexWait sb t1 (dataBase + page) 0)
    expectErr "futexWait cross-process thread" Denied (futexWait otherSb t1 futexVa 42)

    // Guard page (NoAccess) blocks futexWait read
    expectOk "guard futex page" (protectPages sb dataBase 1 NoAccess)
    expectErr "futexWait on NoAccess denied" Denied (futexWait sb t1 futexVa 42)
    expectOk "unguard futex page" (protectPages sb dataBase 1 ReadWrite)

    // Matching value parks all 3 threads
    check "t1 parks on futexVa" (expectOk "wait t1" (futexWait sb t1 futexVa 42) && t1.State = ThreadState.BlockedOnFutex futexVa)
    check "t2 parks on futexVa" (expectOk "wait t2" (futexWait sb t2 futexVa 42) && t2.State = ThreadState.BlockedOnFutex futexVa)
    check "t3 parks on otherVa" (expectOk "wait t3" (futexWait sb t3 otherVa 7) && t3.State = ThreadState.BlockedOnFutex otherVa)

    // Already blocked rejected
    expectErr "futexWait already blocked" Denied (futexWait sb t1 futexVa 42)

    // Single wake wakes only 1 waiter on futexVa
    let w1 = expectOk "futexWake 1" (futexWake sb futexVa 1)
    check "single wake returns 1" (w1 = 1 && t1.State = ThreadState.Ready && t2.State = ThreadState.BlockedOnFutex futexVa && t3.State = ThreadState.BlockedOnFutex otherVa)

    // Broadcast wake wakes remaining waiter on futexVa, not otherVa
    let wAll = expectOk "futexWake broadcast" (futexWake sb futexVa 10)
    check "broadcast wake returns 1" (wAll = 1 && t2.State = ThreadState.Ready && t3.State = ThreadState.BlockedOnFutex otherVa)

    // Wake with maxWake <= 0 wakes 0
    check "maxWake=0 returns 0" (expectOk "wake 0" (futexWake sb otherVa 0) = 0 && t3.State = ThreadState.BlockedOnFutex otherVa)

    // Exit while blocked is clean and releases thread budget
    exitThread t3 55L
    check "exited blocked thread" (t3.State = ThreadState.Exited 55L && root.UsedThreads = 2)
    expectErr "futexWait on exited thread" Revoked (futexWait sb t3 futexVa 42)
    check "wake after exit returns 0" (expectOk "wake exited" (futexWake sb otherVa 10) = 0)

    // Wake/wait on killed process return Revoked
    kill sb
    expectErr "futexWait on killed process" Revoked (futexWait sb t1 futexVa 42)
    expectErr "futexWake on killed process" Revoked (futexWake sb futexVa 1)

// ---------------------------------------------------------------------------
// 10. protectPages & W^X enforcement
// ---------------------------------------------------------------------------
let testProtectPages () =
    let root = createRoot 32 4
    let segs = [|
        { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x90uy; 0xC3uy |] }
        { UserVa = dualBase; Pages = 1; Kind = DualCodeWx; InitialBytes = Some [| 0xCCuy |] }
        { UserVa = dataBase; Pages = 2; Kind = PrivateRwNx; InitialBytes = Some [| 0x11uy; 0x22uy |] }
    |]
    let sb = expectOk "spawn prot sb" (spawn root segs codeBase defaultStackVa)
    let buf = Array.zeroCreate<byte> 2

    // W^X: reject CodeRx -> ReadWrite and DualCodeWx -> ReadWrite
    expectErr "CodeRx->ReadWrite denied" Denied (protectPages sb codeBase 1 ReadWrite)
    expectErr "DualCodeWx->ReadWrite denied" Denied (protectPages sb dualBase 1 ReadWrite)

    // Validation errors
    expectErr "protectPages zero pages" InvalidAddress (protectPages sb dataBase 0 ReadOnly)
    expectErr "protectPages unaligned" InvalidAddress (protectPages sb (dataBase + 8L) 1 ReadOnly)
    expectErr "protectPages unmapped" InvalidAddress (protectPages sb (codeBase + page) 1 ReadOnly)
    expectErr "protectPages partial unmapped" InvalidAddress (protectPages sb dataBase 3 ReadOnly)

    // NoAccess guard page blocks readGuest & writeGuest
    expectOk "protect NoAccess" (protectPages sb dataBase 1 NoAccess)
    expectErr "readGuest on NoAccess denied" Denied (readGuest sb dataBase buf 0 2)
    expectErr "writeGuest on NoAccess denied" Denied (writeGuest sb dataBase [| 9uy |] 0 1)
    // Second page remains ReadWrite
    expectOk "writeGuest on unguarded page2" (writeGuest sb (dataBase + page) [| 0x77uy |] 0 1)

    // ReadOnly allows readGuest, blocks writeGuest
    expectOk "protect ReadOnly" (protectPages sb dataBase 1 ReadOnly)
    expectOk "readGuest on ReadOnly ok" (readGuest sb dataBase buf 0 2)
    check "ReadOnly preserved bytes" (buf = [| 0x11uy; 0x22uy |])
    expectErr "writeGuest on ReadOnly denied" Denied (writeGuest sb dataBase [| 9uy |] 0 1)

    // ReadWrite restores both
    expectOk "protect ReadWrite" (protectPages sb dataBase 1 ReadWrite)
    expectOk "writeGuest restored" (writeGuest sb dataBase [| 0xABuy; 0xCDuy |] 0 2)
    expectOk "readGuest restored" (readGuest sb dataBase buf 0 2)
    check "ReadWrite updated bytes" (buf = [| 0xABuy; 0xCDuy |])

    // ExecRead allows readGuest & execution checks, blocks writeGuest
    expectOk "protect ExecRead" (protectPages sb dataBase 1 ExecRead)
    expectOk "readGuest on ExecRead ok" (readGuest sb dataBase buf 0 2)
    expectErr "writeGuest on ExecRead denied" Denied (writeGuest sb dataBase [| 1uy |] 0 1)
    expectOk "registerFaultUpcall on ExecRead data page ok" (registerFaultUpcall sb dataBase)
    expectOk "restore data page to ReadWrite" (protectPages sb dataBase 1 ReadWrite)

    // Protect on killed process returns Revoked
    kill sb
    expectErr "protectPages revoked" Revoked (protectPages sb dataBase 1 ReadOnly)

// ---------------------------------------------------------------------------
// 11. registerFaultUpcall & recursive #PF guard
// ---------------------------------------------------------------------------
let testFaultUpcall () =
    let root = createRoot 16 2
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x90uy |] }
    let data = { UserVa = dataBase; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
    let sb = expectOk "spawn fault sb" (spawn root [| code; data |] codeBase defaultStackVa)

    // No handler registered -> PropagateFault
    check "no upcall propagates" (simulateFaultDelivery sb (dataBase + 16L) 4L = PropagateFault)

    // Non-executable / unmapped handler rejected
    expectErr "fault upcall in data denied" InvalidAddress (registerFaultUpcall sb dataBase)
    expectErr "fault upcall unmapped denied" InvalidAddress (registerFaultUpcall sb (codeBase + page))

    // Valid exec handler registered & delivered
    let handlerVa = codeBase + 32L
    expectOk "register valid upcall" (registerFaultUpcall sb handlerVa)
    let d1 = simulateFaultDelivery sb (dataBase + 16L) 6L
    check "first #PF delivers to upcall" (d1 = DeliverToUpcall (handlerVa, dataBase + 16L, 6L))

    // Recursive #PF while InFaultUpcall = true propagates safely
    let d2 = simulateFaultDelivery sb (dataBase + 32L) 4L
    check "recursive #PF propagates" (d2 = PropagateFault)

    // After completeFaultUpcall, next #PF delivers again
    completeFaultUpcall sb
    let d3 = simulateFaultDelivery sb (dataBase + 48L) 20L
    check "post-complete #PF delivers" (d3 = DeliverToUpcall (handlerVa, dataBase + 48L, 20L))

    // Guarded code page is no longer executable for registration
    expectOk "guard code page" (protectPages sb codeBase 1 NoAccess)
    expectErr "fault upcall on NoAccess code denied" InvalidAddress (registerFaultUpcall sb handlerVa)

    // Killed process propagates even with registered handler
    kill sb
    check "killed process fault propagates" (simulateFaultDelivery sb dataBase 4L = PropagateFault)
    expectErr "registerFaultUpcall on killed" Revoked (registerFaultUpcall sb handlerVa)

// ---------------------------------------------------------------------------
// 12. allocDualRegion + writeDualCode + sealRegionRx
// ---------------------------------------------------------------------------
let testDynamicWxAndSeal () =
    let root = createRoot 12 2
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x90uy |] }
    let data = { UserVa = dataBase; Pages = 2; Kind = PrivateRwNx; InitialBytes = Some [| 0x55uy |] }
    let sb = expectOk "spawn wx sb" (spawn root [| code; data |] codeBase defaultStackVa)
    // Used: code(1) + data(2) + implicitStack(1) = 4; remaining = 8
    check "initial wx budget used = 4" (root.UsedPages = 4 && sb.PageCount = 4)

    // Validation errors on allocDualRegion
    expectErr "allocDual zero pages" InvalidSegment (allocDualRegion sb dualBase 0)
    expectErr "allocDual unaligned" InvalidSegment (allocDualRegion sb (dualBase + 16L) 1)
    expectErr "allocDual overlap code" InvalidSegment (allocDualRegion sb codeBase 1)
    expectErr "allocDual overlap data" InvalidSegment (allocDualRegion sb (dataBase + page) 1)
    expectErr "allocDual out of bounds" InvalidAddress (allocDualRegion sb (userWindowBase - page) 1)
    expectErr "allocDual over budget" BudgetExceeded (allocDualRegion sb dualBase 9)

    // Allocate dynamic DualCodeWx region (2 pages)
    let dynId = expectOk "allocDualRegion 2 pages" (allocDualRegion sb dualBase 2)
    check "budget charged after allocDualRegion" (root.UsedPages = 6 && sb.PageCount = 6)

    // Write via kernel RW alias and verify guest cannot write directly
    let jitCode = [| 0x48uy; 0x31uy; 0xC0uy; 0xC3uy |]
    expectOk "writeDualCode on allocDualRegion" (writeDualCode sb dynId 0 jitCode)
    expectErr "writeGuest on DualCodeWx denied" Denied (writeGuest sb dualBase [| 1uy |] 0 1)
    let readBuf = Array.zeroCreate<byte> 4
    expectOk "readGuest sees jitCode" (readGuest sb dualBase readBuf 0 4)
    check "jitCode bytes match" (readBuf = jitCode)

    // sealRegionRx on DualCodeWx: one-way transition to immutable CodeRx
    expectOk "seal DualCodeWx" (sealRegionRx sb dynId)
    expectOk "seal CodeRx idempotent" (sealRegionRx sb dynId)
    expectErr "writeDualCode after seal denied" Denied (writeDualCode sb dynId 0 [| 0x90uy |])
    expectErr "protectPages ReadWrite after seal denied" Denied (protectPages sb dualBase 1 ReadWrite)
    expectErr "writeGuest after seal denied" Denied (writeGuest sb dualBase [| 0x90uy |] 0 1)
    expectOk "readGuest still works after seal" (readGuest sb dualBase readBuf 0 4)
    check "sealed bytes preserved" (readBuf = jitCode)

    // sealRegionRx on PrivateRwNx (with a NoAccess guard page preserved!)
    expectOk "guard data page 1" (protectPages sb (dataBase + page) 1 NoAccess)
    expectOk "seal PrivateRwNx region 1" (sealRegionRx sb 1)
    expectErr "writeGuest after PrivateRwNx seal denied" Denied (writeGuest sb dataBase [| 0x99uy |] 0 1)
    expectErr "protectPages ReadWrite after PrivateRwNx seal denied" Denied (protectPages sb dataBase 1 ReadWrite)
    expectErr "NoAccess guard page preserved across seal" Denied (readGuest sb (dataBase + page) readBuf 0 1)
    expectOk "sealed data page 0 is now executable" (registerFaultUpcall sb dataBase)

    // Implicit stack (region index 2) cannot be sealed
    expectErr "seal implicit stack denied" Denied (sealRegionRx sb 2)
    expectErr "seal invalid regionId" NotFound (sealRegionRx sb 99)

    // Killed process returns all pages including dynamically allocated dual region
    kill sb
    check "budget fully returned after kill" (root.UsedPages = 0 && root.UsedProcesses = 0)
    expectErr "allocDualRegion on killed" Revoked (allocDualRegion sb dualBase 1)
    expectErr "sealRegionRx on killed" Revoked (sealRegionRx sb dynId)

// ---------------------------------------------------------------------------
// 13. High canonical user VAs (PML4[2..255]) and rejection of PML4[0]/kernel
// ---------------------------------------------------------------------------
let testHighCanonicalUserVas () =
    let snapCodeVa = 0x460000000000L
    let importSlotsVa = 0x530000400000L
    let highStackVa = 0x530000500000L
    let highDualVa = 0x460000100000L

    // Range helper checks
    check "high VA 0x460000000000 allowed" (isAllowedUserVaRange 0n snapCodeVa 4)
    check "high VA 0x530000400000 allowed" (isAllowedUserVaRange 0n importSlotsVa 2)
    check "low window base allowed" (isAllowedUserVaRange 0n userWindowBase 1)
    check "default stack VA allowed" (isAllowedUserVaRange 0n defaultStackVa 1)
    check "maxCanonicalUserVa 1 page allowed" (isAllowedUserVaRange 0n maxCanonicalUserVa 1)
    check "maxCanonicalUserVa 2 pages rejected" (not (isAllowedUserVaRange 0n maxCanonicalUserVa 2))
    check "0x0 rejected" (not (isAllowedUserVaRange 0n 0x0L 1))
    check "0x1000 rejected" (not (isAllowedUserVaRange 0n 0x1000L 1))
    check "0x10000 (PML4[0]) rejected" (not (isAllowedUserVaRange 0n 0x10000L 1))
    check "userWindowBase-page (PML4[0]) rejected" (not (isAllowedUserVaRange 0n (userWindowBase - page) 1))
    check "defaultStackVa+page (PML4[1] out of window) rejected" (not (isAllowedUserVaRange 0n (defaultStackVa + page) 1))
    check "0x800000000000 (kernel/non-canonical) rejected" (not (isAllowedUserVaRange 0n 0x800000000000L 1))
    check "-0x1000 rejected" (not (isAllowedUserVaRange 0n -0x1000L 1))
    check "huge page count near canonical end rejected" (not (isAllowedUserVaRange 0n 0x7FFFFFF00000L 0x7FFFFFFF))
    check "huge page count spanning valid high slots allowed" (isAllowedUserVaRange 0n snapCodeVa 0x7FFFFFFF)
    check "0x7FFFFFFF pages at 0x7F0000000000 rejected" (not (isAllowedUserVaRange 0n 0x7F0000000000L 0x7FFFFFFF))
    check "zero pages rejected" (not (isAllowedUserVaRange 0n snapCodeVa 0))
    check "negative pages rejected" (not (isAllowedUserVaRange 0n snapCodeVa -1))

    let root = createRoot 32 4
    let highCode = { UserVa = snapCodeVa; Pages = 2; Kind = CodeRx; InitialBytes = Some [| 0x90uy; 0xC3uy |] }
    let highSlots = { UserVa = importSlotsVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }

    // Reject invalid low / kernel / negative spawn addresses
    expectErr "spawn at 0x0 rejected" InvalidAddress
        (spawn root [| { highCode with UserVa = 0x0L } |] 0x0L defaultStackVa)
    expectErr "spawn at 0x1000 rejected" InvalidAddress
        (spawn root [| { highCode with UserVa = 0x1000L } |] 0x1000L defaultStackVa)
    expectErr "spawn at 0x800000000000 rejected" InvalidAddress
        (spawn root [| { highCode with UserVa = 0x800000000000L } |] 0x800000000000L defaultStackVa)
    expectErr "spawn at -0x1000 rejected" InvalidAddress
        (spawn root [| { highCode with UserVa = -0x1000L } |] -0x1000L defaultStackVa)

    // Spawn with BLV4SNAP-like code VA + ImportSlots-like data VA + high stack VA
    let sb = expectOk "spawn high canonical user process" (spawn root [| highCode; highSlots |] snapCodeVa highStackVa)
    check "high user process page count (2+1+1stack)" (sb.PageCount = 4)

    // Read/write guest memory at high canonical VA
    let slotBytes = [| 0xB8uy; 0x85uy; 0x00uy; 0x00uy; 0x00uy; 0x0Fuy; 0x05uy; 0xC3uy |]
    expectOk "writeGuest high import slot" (writeGuest sb importSlotsVa slotBytes 0 slotBytes.Length)
    let readBack = Array.zeroCreate<byte> slotBytes.Length
    expectOk "readGuest high import slot" (readGuest sb importSlotsVa readBack 0 readBack.Length)
    check "high import slot round-trip" (readBack = slotBytes)

    // Dynamic DualCodeWx + writeDualCode + protectPages + sealRegionRx at high VA
    let dynId = expectOk "allocDualRegion high VA" (allocDualRegion sb highDualVa 1)
    let jitStub = [| 0x48uy; 0x31uy; 0xC0uy; 0xC3uy |]
    expectOk "writeDualCode high VA" (writeDualCode sb dynId 0 jitStub)
    expectOk "protectPages NoAccess high VA" (protectPages sb importSlotsVa 1 NoAccess)
    expectErr "readGuest NoAccess high VA denied" Denied (readGuest sb importSlotsVa readBack 0 1)
    expectOk "protectPages ReadWrite high VA" (protectPages sb importSlotsVa 1 ReadWrite)
    expectOk "sealRegionRx high VA" (sealRegionRx sb dynId)
    expectErr "writeDualCode after high VA seal denied" Denied (writeDualCode sb dynId 0 jitStub)

    // Reject readGuest/writeGuest at invalid VAs
    expectErr "readGuest 0x0 rejected" InvalidAddress (readGuest sb 0x0L readBack 0 1)
    expectErr "readGuest 0x1000 rejected" InvalidAddress (readGuest sb 0x1000L readBack 0 1)
    expectErr "readGuest 0x800000000000 rejected" InvalidAddress (readGuest sb 0x800000000000L readBack 0 1)
    expectErr "writeGuest -0x1000 rejected" InvalidAddress (writeGuest sb -0x1000L slotBytes 0 1)
    expectErr "readGuest overflow at canonical end" InvalidAddress (readGuest sb maxCanonicalUserVa readBack 0 4097)

    // Reject allocDualRegion / protectPages at invalid VAs
    expectErr "allocDualRegion 0x800000000000" InvalidAddress (allocDualRegion sb 0x800000000000L 1)
    expectErr "protectPages 0x1000" InvalidAddress (protectPages sb 0x1000L 1 ReadOnly)

    kill sb
    check "high user process budget returned on kill" (root.UsedPages = 0 && root.UsedProcesses = 0)

// ---------------------------------------------------------------------------
// 14. Per-thread %fs TLS base (setThreadFsBase) and multi-thread cleanup
// ---------------------------------------------------------------------------
let testThreadFsBaseAndCleanup () =
    let root = createRootWithThreads 32 4 8
    let highCodeVa = 0x460000000000L
    let highDataVa = 0x530000400000L
    let code = { UserVa = highCodeVa; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0xC3uy |] }
    let data = { UserVa = highDataVa; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
    let sb = expectOk "spawn mt high sb" (spawn root [| code; data |] highCodeVa defaultStackVa)

    let t1 = expectOk "spawn t1 high" (spawnThread sb highCodeVa highDataVa 1L)
    let t2 = expectOk "spawn t2 high" (spawnThread sb highCodeVa (highDataVa + 256L) 2L)
    let t3 = expectOk "spawn t3 high" (spawnThread sb highCodeVa (highDataVa + 512L) 3L)

    check "initial FsBase is 0" (t1.FsBase = 0L && t2.FsBase = 0L && t3.FsBase = 0L)

    // Independent valid TLS bases
    let tls1 = highDataVa + 1024L
    let tls2 = userWindowBase + 0x30000L
    expectOk "set t1 fsBase high VA" (setThreadFsBase t1 tls1)
    expectOk "set t2 fsBase window VA" (setThreadFsBase t2 tls2)
    expectOk "set t3 fsBase minCanonical" (setThreadFsBase t3 minCanonicalUserVa)
    check "t1/t2/t3 independent fsBase" (t1.FsBase = tls1 && t2.FsBase = tls2 && t3.FsBase = minCanonicalUserVa)

    // Boundary maxCanonicalUserVa allowed, clearing to 0 allowed
    expectOk "set t3 fsBase maxCanonical" (setThreadFsBase t3 maxCanonicalUserVa)
    check "t3 fsBase updated to maxCanonical" (t3.FsBase = maxCanonicalUserVa)
    expectOk "clear t3 fsBase to 0" (setThreadFsBase t3 0L)
    check "t3 fsBase cleared" (t3.FsBase = 0L)

    // Invalid fsBase values rejected without mutating existing FsBase
    expectErr "fsBase 0x1000 rejected" InvalidAddress (setThreadFsBase t1 0x1000L)
    expectErr "fsBase 0x800000000000 rejected" InvalidAddress (setThreadFsBase t1 0x800000000000L)
    expectErr "fsBase 0x7FFFFFFFF001 rejected" InvalidAddress (setThreadFsBase t1 0x7FFFFFFFF001L)
    expectErr "fsBase -0x1000 rejected" InvalidAddress (setThreadFsBase t1 -0x1000L)
    check "t1 fsBase preserved after rejections" (t1.FsBase = tls1)

    // setThreadFsBase allowed while blocked on futex
    expectOk "write futex 0" (writeGuest sb highDataVa [| 0uy; 0uy; 0uy; 0uy |] 0 4)
    check "t2 parks on futex" (expectOk "wait t2" (futexWait sb t2 highDataVa 0))
    expectOk "set fsBase while blocked on futex" (setThreadFsBase t2 (highDataVa + 2048L))
    check "t2 fsBase updated while blocked" (t2.FsBase = highDataVa + 2048L)

    // exitThread clears FsBase and rejects subsequent setThreadFsBase
    exitThread t1 0L
    check "t1 fsBase cleared on exit" (t1.FsBase = 0L && t1.State = ThreadState.Exited 0L)
    expectErr "setThreadFsBase on exited thread" Revoked (setThreadFsBase t1 tls1)

    // kill clears remaining threads' FsBase and marks them Killed
    kill sb
    check "t2 killed and fsBase cleared" (t2.State = ThreadState.Killed && t2.FsBase = 0L)
    check "t3 killed and fsBase cleared" (t3.State = ThreadState.Killed && t3.FsBase = 0L)
    expectErr "setThreadFsBase on killed thread" Revoked (setThreadFsBase t2 tls2)
    check "all thread budgets returned after kill" (root.UsedThreads = 0 && sb.LiveThreadCount = 0)

    // revokeDomain clears FsBase on nested child user process threads
    let child = expectOk "derive child mt" (deriveWithThreads root 16 2 4 fullRights)
    let sb2 = expectOk "spawn child sb2" (spawn child [| code; data |] highCodeVa defaultStackVa)
    let ct1 = expectOk "spawn ct1" (spawnThread sb2 highCodeVa highDataVa 7L)
    expectOk "set ct1 fsBase" (setThreadFsBase ct1 (highDataVa + 128L))
    revokeDomain child
    check "ct1 killed and fsBase cleared by revokeDomain" (ct1.State = ThreadState.Killed && ct1.FsBase = 0L)
    check "root usedThreads restored after child revoke" (root.UsedThreads = 0)

let testInSyscallGuestAccess () =
    let root = createRoot 16 2
    let data = { UserVa = dataBase; Pages = 1; Kind = PrivateRwNx; InitialBytes = None }
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x0Fuy; 0x05uy |] }
    let sb = expectOk "spawn syscall-rw sb" (spawn root [| code; data |] codeBase defaultStackVa)
    let mutable readOk = false
    let mutable writeOk = false
    let mutable reenterBlocked = false
    let mutable sawPayload = 0uy
    expectOk "pre-seed guest byte" (writeGuest sb dataBase [| 0x42uy |] 0 1)
    let stop =
        resume sb (fun _ _ _ _ _ _ _ ->
            let inBuf = Array.zeroCreate<byte> 1
            readOk <- (readGuest sb dataBase inBuf 0 1 = Ok ())
            sawPayload <- inBuf.[0]
            writeOk <- (writeGuest sb dataBase [| 0x99uy |] 0 1 = Ok ())
            reenterBlocked <- (resume sb (fun _ _ _ _ _ _ _ -> 0L) = Faulted (-1, 0L, 0L))
            77L)
    check "syscall returned 77" (stop = SyscallReturn 77L)
    check "readGuest allowed inside onSyscall" (readOk && sawPayload = 0x42uy)
    check "writeGuest allowed inside onSyscall" writeOk
    check "re-entrant resume blocked inside onSyscall" reenterBlocked
    check "InSyscall cleared after resume" (not sb.InSyscall && not sb.Running)
    let outBuf = Array.zeroCreate<byte> 1
    expectOk "readGuest after syscall" (readGuest sb dataBase outBuf 0 1)
    check "guest byte updated by writeGuest in onSyscall" (outBuf.[0] = 0x99uy)
    revokeDomain root

// ---------------------------------------------------------------------------
// 16. LazyRwNx virtual reservations, demand zero-fill #PF, decommit & split
// ---------------------------------------------------------------------------
let testLazyVirtualReservations () =
    // Tiny physical budget (6 pages) holds a 1 GiB spawn segment + 32 GiB dynamic arena!
    let root = createRoot 6 2
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x90uy; 0xC3uy |] }
    let lazyVa = 0x5600D0000000L
    let lazyPages = 262144 // 1 GiB virtual
    let lazySeg = { UserVa = lazyVa; Pages = lazyPages; Kind = LazyRwNx; InitialBytes = None }

    // Validation rejections
    expectErr "LazyRwNx with InitialBytes rejected" InvalidSegment
        (spawn root [| code; { lazySeg with InitialBytes = Some [| 1uy |] } |] codeBase defaultStackVa)
    expectErr "entryVa inside LazyRwNx rejected" InvalidAddress
        (spawn root [| code; lazySeg |] lazyVa defaultStackVa)

    let sb = expectOk "spawn 1 GiB LazyRwNx on 6-page budget" (spawn root [| code; lazySeg |] codeBase defaultStackVa)
    // Only code (1) + implicit stack (1) = 2 eager pages charged!
    check "LazyRwNx charged 0 eager pages" (root.UsedPages = 2 && sb.PageCount = 2)

    // Reading uncommitted LazyRwNx returns zeros without allocating
    let zbuf = Array.create 16 0xFFuy
    expectOk "readGuest uncommitted lazy returns ok" (readGuest sb (lazyVa + page * 100L) zbuf 0 16)
    check "readGuest uncommitted lazy yields zeros" (Array.forall (fun b -> b = 0uy) zbuf)
    check "readGuest uncommitted did not commit" (root.UsedPages = 2 && sb.PageCount = 2)

    // allocVirtualRegion: 32 GiB in PML4[2], strict W^X rejects ExecRead
    let arenaVa = 0x10000000000L
    let arenaPages = 8388608 // 32 GiB
    expectErr "allocVirtualRegion ExecRead denied" Denied (allocVirtualRegion sb arenaVa 16 ExecRead)
    let _arenaRid = expectOk "allocVirtualRegion 32 GiB PROT_NONE" (allocVirtualRegion sb arenaVa arenaPages NoAccess)
    check "32 GiB reservation charged 0 eager pages" (root.UsedPages = 2 && sb.PageCount = 2)
    check "queryPagePerm on PROT_NONE arena" (queryPagePerm sb (arenaVa + page * 1000L) = Some NoAccess)

    // tryHandleDemandPageFault error-code & permission checks
    check "NoAccess #PF rejected" (not (tryHandleDemandPageFault sb arenaVa 0x04L))
    check "NoAccess write #PF rejected" (not (tryHandleDemandPageFault sb arenaVa 0x06L))
    expectOk "commit 4 pages RW in 32 GiB arena" (protectPages sb (arenaVa + page * 10L) 4 ReadWrite)
    check "queryPagePerm inside committed RW slice" (queryPagePerm sb (arenaVa + page * 10L) = Some ReadWrite)
    check "queryPagePerm outside committed RW slice" (queryPagePerm sb (arenaVa + page * 14L) = Some NoAccess)
    check "present #PF (P=1) rejected" (not (tryHandleDemandPageFault sb (arenaVa + page * 10L) 0x05L))
    check "supervisor #PF (U=0) rejected" (not (tryHandleDemandPageFault sb (arenaVa + page * 10L) 0x00L))
    check "reserved-bit #PF (RSVD=1) rejected" (not (tryHandleDemandPageFault sb (arenaVa + page * 10L) 0x0CL))
    check "instruction fetch #PF (I/D=1) rejected" (not (tryHandleDemandPageFault sb (arenaVa + page * 10L) 0x14L))
    check "valid demand-zero write #PF commits" (tryHandleDemandPageFault sb (arenaVa + page * 10L) 0x06L)
    check "demand fault charged 1 page" (root.UsedPages = 3 && sb.PageCount = 3)

    // ReadOnly allows read #PF (err=4) but denies write #PF (err=6)
    expectOk "set page 11 ReadOnly" (protectPages sb (arenaVa + page * 11L) 1 ReadOnly)
    check "ReadOnly write #PF rejected" (not (tryHandleDemandPageFault sb (arenaVa + page * 11L) 0x06L))
    check "ReadOnly read #PF commits" (tryHandleDemandPageFault sb (arenaVa + page * 11L) 0x04L)
    check "second demand fault charged 1 page" (root.UsedPages = 4 && sb.PageCount = 4)

    // Strict W^X: ExecRead and sealRegionRx denied on LazyRwNx
    expectErr "protectPages ExecRead on LazyRwNx denied" Denied (protectPages sb (arenaVa + page * 10L) 1 ExecRead)
    expectErr "sealRegionRx on LazyRwNx denied" Denied (sealRegionRx sb 2)

    // writeGuest commits lazily and budget exhaustion propagates (returns false)
    let payload = [| 0xDEuy; 0xADuy; 0xBEuy; 0xEFuy |]
    expectOk "writeGuest commits page 12" (writeGuest sb (arenaVa + page * 12L) payload 0 4)
    expectOk "writeGuest commits page 13" (writeGuest sb (arenaVa + page * 13L) payload 0 4)
    check "budget now full (6/6)" (root.UsedPages = 6 && sb.PageCount = 6)
    check "demand fault over budget rejected" (not (tryHandleDemandPageFault sb lazyVa 0x06L))

    // Read back written bytes
    let rbuf = Array.zeroCreate<byte> 4
    expectOk "readGuest sees lazy written bytes" (readGuest sb (arenaVa + page * 12L) rbuf 0 4)
    check "lazy bytes match" (rbuf = payload)

    // NoAccess uncommits and refunds budget
    expectOk "decommit page 12 via NoAccess" (protectPages sb (arenaVa + page * 12L) 1 NoAccess)
    check "decommit refunded 1 page (5/6)" (root.UsedPages = 5 && sb.PageCount = 5)
    check "decommitted page 12 is NoAccess" (queryPagePerm sb (arenaVa + page * 12L) = Some NoAccess)
    expectErr "readGuest on decommitted page denied" Denied (readGuest sb (arenaVa + page * 12L) rbuf 0 4)
    expectOk "recommit page 12 RW" (protectPages sb (arenaVa + page * 12L) 1 ReadWrite)
    expectOk "readGuest recommitted page yields zeros" (readGuest sb (arenaVa + page * 12L) rbuf 0 4)
    check "recommitted page is zeroed" (rbuf = [| 0uy; 0uy; 0uy; 0uy |])

    // freeVirtualRegion splits middle, uncommits page 11, preserves page 10 & 13
    expectErr "freeVirtualRegion on eager code denied" Denied (freeVirtualRegion sb codeBase 1)
    expectOk "freeVirtualRegion splits middle (page 11..12)" (freeVirtualRegion sb (arenaVa + page * 11L) 2)
    check "free middle refunded page 11 (4/6)" (root.UsedPages = 4 && sb.PageCount = 4)
    check "middle hole unmapped" (queryPagePerm sb (arenaVa + page * 11L) = None)
    check "left preserved" (queryPagePerm sb (arenaVa + page * 10L) = Some ReadWrite)
    check "right preserved" (queryPagePerm sb (arenaVa + page * 13L) = Some ReadWrite)
    expectOk "right data still intact after split" (readGuest sb (arenaVa + page * 13L) rbuf 0 4)
    check "right bytes intact" (rbuf = payload)
    // Reuse freed hole
    expectOk "realloc freed middle hole" (allocVirtualRegion sb (arenaVa + page * 11L) 2 NoAccess) |> ignore

    // 64 GiB LazyRwNx reservation testing offsets > 2 GiB (verifies 64-bit rel64 math, no int32 overflow)
    let bigVa = 0x20000000000L
    let bigPages = 16777216 // 64 GiB
    let hiOff = 5L * 1024L * 1024L * 1024L // +5 GiB
    let hiVa = bigVa + hiOff
    expectOk "allocVirtualRegion 64 GiB" (allocVirtualRegion sb bigVa bigPages NoAccess) |> ignore
    expectOk "protect +5 GiB RW" (protectPages sb hiVa 2 ReadWrite)
    check "queryPagePerm +5 GiB RW" (queryPagePerm sb hiVa = Some ReadWrite)
    check "demand #PF at +5 GiB commits" (tryHandleDemandPageFault sb hiVa 0x06L)
    let hiPayload = [| 0xCAuy; 0xFEuy; 0xBAuy; 0xBEuy |]
    expectOk "writeGuest at +5 GiB" (writeGuest sb (hiVa + 16L) hiPayload 0 4)
    let hiRead = Array.zeroCreate<byte> 4
    expectOk "readGuest at +5 GiB" (readGuest sb (hiVa + 16L) hiRead 0 4)
    check "readGuest +5 GiB bytes match" (hiRead = hiPayload)
    expectOk "freeVirtualRegion at +5 GiB" (freeVirtualRegion sb hiVa 2)
    check "freed +5 GiB hole unmapped" (queryPagePerm sb hiVa = None)
    check "neighbor after +5 GiB preserved" (queryPagePerm sb (hiVa + page * 2L) = Some NoAccess)

    // kill returns all committed + eager pages
    kill sb
    check "kill returned full budget after lazy ops" (root.UsedPages = 0 && root.UsedProcesses = 0)
    revokeDomain root

// ---------------------------------------------------------------------------
// 17. SharedRegion strict-W^X dual-VA mapping & refcount lifecycle
// ---------------------------------------------------------------------------
let testSharedRegionDualVa () =
    // Strict PTE flag invariants: NEVER RWX
    let rxFlags = sharedPteFlags ExecRead
    let rwFlags = sharedPteFlags ReadWrite
    let roFlags = sharedPteFlags ReadOnly
    let naFlags = sharedPteFlags NoAccess
    let nxBit = 1L <<< 63
    check "ExecRead PTE has P|U, no W, no NX" (rxFlags = 5L && (rxFlags &&& 2L) = 0L && (rxFlags &&& nxBit) = 0L)
    check "ReadWrite PTE has P|W|U|NX" (rwFlags = (nxBit ||| 7L) && (rwFlags &&& 2L) <> 0L && (rwFlags &&& nxBit) <> 0L)
    check "ReadOnly PTE has P|U|NX, no W" (roFlags = (nxBit ||| 5L) && (roFlags &&& 2L) = 0L && (roFlags &&& nxBit) <> 0L)
    check "NoAccess PTE is non-present 0x400L" (naFlags = 0x400L && (naFlags &&& 1L) = 0L)

    let root = createRoot 16 4
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0xC3uy |] }
    // SharedAlias cannot be passed directly to spawn
    expectErr "spawn rejects SharedAlias" InvalidSegment
        (spawn root [| code; { UserVa = dualBase; Pages = 1; Kind = SharedAlias; InitialBytes = None } |] codeBase defaultStackVa)

    let sb1 = expectOk "spawn sb1 shared" (spawn root [| code |] codeBase defaultStackVa)
    let sb2 = expectOk "spawn sb2 shared" (spawn root [| code |] codeBase defaultStackVa)
    // sb1 (2) + sb2 (2) = 4 pages used
    check "initial used = 4" (root.UsedPages = 4)

    // Invalid createSharedRegion args
    expectErr "createSharedRegion 0 pages" InvalidSegment (createSharedRegion root 0)
    expectErr "createSharedRegion -1 pages" InvalidSegment (createSharedRegion root -1)
    expectErr "createSharedRegion over budget" BudgetExceeded (createSharedRegion root 13)

    let sr = expectOk "createSharedRegion 2 pages" (createSharedRegion root 2)
    check "sr initial ref=1 budget=6" (sr.RefCount = 1 && sr.HandleLive && not sr.Freed && sr.FreeCount = 0 && root.UsedPages = 6)

    let rxVa = 0x470000000000L
    let rwVa = 0x470000100000L
    let roVa = 0x470000200000L
    let naVa = 0x470000300000L

    // Validation errors: alignment, overflow, overlap, bad VAs
    expectErr "mapSharedRegion unaligned" InvalidSegment (mapSharedRegion sb1 sr (rxVa + 16L) 0 1 ExecRead)
    expectErr "mapSharedRegion 0 pages" InvalidSegment (mapSharedRegion sb1 sr rxVa 0 0 ExecRead)
    expectErr "mapSharedRegion negative offset" InvalidSegment (mapSharedRegion sb1 sr rxVa -1 1 ExecRead)
    expectErr "mapSharedRegion offset overflow" InvalidSegment (mapSharedRegion sb1 sr rxVa 1 2 ExecRead)
    expectErr "mapSharedRegion int max overflow" InvalidSegment (mapSharedRegion sb1 sr rxVa 0x7FFFFFFF 2 ExecRead)
    expectErr "mapSharedRegion kernel VA" InvalidAddress (mapSharedRegion sb1 sr 0x800000000000L 0 1 ReadWrite)
    expectErr "mapSharedRegion PML4[0] VA" InvalidAddress (mapSharedRegion sb1 sr 0x10000L 0 1 ReadWrite)
    expectErr "mapSharedRegion overlaps code" InvalidSegment (mapSharedRegion sb1 sr codeBase 0 1 ReadWrite)
    expectErr "mapDualSharedPair overlapping RX/RW" InvalidSegment (mapDualSharedPair sb1 sr rxVa (rxVa + page) 0 2)
    expectErr "mapDualSharedPair same RX/RW" InvalidSegment (mapDualSharedPair sb1 sr rxVa rxVa 0 1)
    expectErr "mapDualSharedPair over sr pages" InvalidSegment (mapDualSharedPair sb1 sr rxVa rwVa 1 2)
    expectErr "mapDualSharedPair rw overlaps code" InvalidSegment (mapDualSharedPair sb1 sr rxVa codeBase 0 1)
    check "failed dual map left ref=1" (sr.RefCount = 1)

    // Atomic dual-VA mapping: RX (no write) + RW (no exec) backed by exact same frames
    let (rxId, rwId) = expectOk "mapDualSharedPair 2 pages" (mapDualSharedPair sb1 sr rxVa rwVa 0 2)
    check "dual map ids distinct" (rxId <> rwId)
    check "ref=3 after RX+RW maps" (sr.RefCount = 3)
    check "RX perm is ExecRead" (queryPagePerm sb1 rxVa = Some ExecRead)
    check "RW perm is ReadWrite" (queryPagePerm sb1 rwVa = Some ReadWrite)

    // Additional ReadOnly and NoAccess aliases
    let _roId = expectOk "mapSharedRegion ReadOnly" (mapSharedRegion sb1 sr roVa 0 2 ReadOnly)
    let _naId = expectOk "mapSharedRegion NoAccess" (mapSharedRegion sb1 sr naVa 0 2 NoAccess)
    check "ref=5 after RO+NA maps" (sr.RefCount = 5)

    // Write via RW alias across page boundary; immediately visible via RX and RO aliases
    let stub = [| 0xB8uy; 0x2Auy; 0x00uy; 0x00uy; 0x00uy; 0xC3uy |]
    expectOk "writeGuest via RW alias cross-page" (writeGuest sb1 (rwVa + 4093L) stub 0 stub.Length)
    let rxBuf = Array.zeroCreate<byte> stub.Length
    let roBuf = Array.zeroCreate<byte> stub.Length
    expectOk "readGuest via RX alias sees RW write" (readGuest sb1 (rxVa + 4093L) rxBuf 0 rxBuf.Length)
    expectOk "readGuest via RO alias sees RW write" (readGuest sb1 (roVa + 4093L) roBuf 0 roBuf.Length)
    check "RX bytes match RW write" (rxBuf = stub)
    check "RO bytes match RW write" (roBuf = stub)

    // Strict W^X enforcement across all aliases
    expectErr "writeGuest on RX alias denied" Denied (writeGuest sb1 rxVa [| 0x90uy |] 0 1)
    expectErr "writeGuest on RO alias denied" Denied (writeGuest sb1 roVa [| 0x90uy |] 0 1)
    expectErr "writeGuest on NA alias denied" Denied (writeGuest sb1 naVa [| 0x90uy |] 0 1)
    expectErr "readGuest on NA alias denied" Denied (readGuest sb1 naVa rxBuf 0 1)
    expectErr "protectPages RX->RW denied" Denied (protectPages sb1 rxVa 1 ReadWrite)
    expectErr "protectPages RW->RX denied" Denied (protectPages sb1 rwVa 1 ExecRead)
    expectErr "protectPages RO->RW denied" Denied (protectPages sb1 roVa 1 ReadWrite)
    expectErr "protectPages RO->RX denied" Denied (protectPages sb1 roVa 1 ExecRead)
    expectErr "sealRegionRx on SharedAlias denied" Denied (sealRegionRx sb1 rxId)
    expectErr "writeDualCode on SharedAlias denied" Denied (writeDualCode sb1 rxId 0 [| 0x90uy |])
    expectErr "freeVirtualRegion on SharedAlias denied" Denied (freeVirtualRegion sb1 rwVa 1)

    // Exec checks: RX alias allows registerFaultUpcall/spawnThread entry; RW/RO/NA reject
    expectOk "registerFaultUpcall on RX alias ok" (registerFaultUpcall sb1 rxVa)
    expectErr "registerFaultUpcall on RW alias denied" InvalidAddress (registerFaultUpcall sb1 rwVa)
    expectErr "registerFaultUpcall on RO alias denied" InvalidAddress (registerFaultUpcall sb1 roVa)
    expectErr "registerFaultUpcall on NA alias denied" InvalidAddress (registerFaultUpcall sb1 naVa)

    // Narrowing RW -> RO -> RW works; RX -> NA -> RX works
    expectOk "narrow RW alias page 0 to ReadOnly" (protectPages sb1 rwVa 1 ReadOnly)
    expectErr "writeGuest denied on narrowed RO page 0" Denied (writeGuest sb1 rwVa [| 1uy |] 0 1)
    expectOk "restore RW alias page 0 to ReadWrite" (protectPages sb1 rwVa 1 ReadWrite)
    expectOk "narrow RX alias page 0 to NoAccess" (protectPages sb1 rxVa 1 NoAccess)
    expectErr "readGuest denied on narrowed NA RX page 0" Denied (readGuest sb1 rxVa rxBuf 0 1)
    expectOk "restore RX alias page 0 to ExecRead" (protectPages sb1 rxVa 1 ExecRead)

    // Map into a second process sb2 before releasing creator handle:
    // strict W^X denies plain RX while sb1 holds RW; explicit dual-VA helper permits it.
    expectErr "mapSharedRegion RX while RW active denied (W^X)" Denied (mapSharedRegion sb2 sr rxVa 0 1 ExecRead)
    let _sb2Rx = expectOk "mapSharedRegionAllowDual into sb2 RX" (mapSharedRegionAllowDual sb2 sr rxVa 0 1 ExecRead)
    check "ref=6 with sb2 mapped" (sr.RefCount = 6)

    // Release creator handle: idempotent, frames stay alive while mapped, new maps denied
    releaseSharedRegion sr
    releaseSharedRegion sr
    check "handle released, ref=5, not freed" (not sr.HandleLive && sr.RefCount = 5 && not sr.Freed && root.UsedPages = 6)
    expectErr "mapSharedRegion after handle release denied" Revoked (mapSharedRegion sb2 sr rwVa 0 1 ReadWrite)

    // Unmap RX in sb1: RW/RO/NA/sb2 remain alive
    expectOk "unmap RX in sb1" (unmapSharedRegion sb1 rxVa)
    expectErr "double unmap RX returns NotFound" NotFound (unmapSharedRegion sb1 rxVa)
    check "ref=4 after unmap RX, still not freed" (sr.RefCount = 4 && not sr.Freed && sr.FreeCount = 0)
    expectOk "RW still readable after RX unmap" (readGuest sb1 (rwVa + 4093L) roBuf 0 stub.Length)
    check "RW bytes intact after RX unmap" (roBuf = stub)

    // Kill sb1: drops RW, RO, NA (3 refs -> ref=1), frames STILL alive for sb2!
    kill sb1
    check "ref=1 after kill sb1, sb2 keeps frames alive" (sr.RefCount = 1 && not sr.Freed && sr.FreeCount = 0 && root.UsedPages = 4)
    let sb2Buf = Array.zeroCreate<byte> 1
    expectOk "sb2 RX still readable after sb1 killed" (readGuest sb2 rxVa sb2Buf 0 1)

    // Kill sb2: final ref drops (ref=0), frames freed EXACTLY once, budget returned cleanly!
    kill sb2
    check "sr freed once when last mapping dropped" (sr.RefCount = 0 && sr.Freed && sr.FreeCount = 2 && root.UsedPages = 0 && root.UsedProcesses = 0)
    // Extra releaseSharedRegion is a safe no-op (zero double-free)
    releaseSharedRegion sr
    check "no double-free on post-free release" (sr.FreeCount = 2 && root.UsedPages = 0)

    // Verify revokeDomain frees owned SharedRegion frames cleanly when unmapped
    let sub = expectOk "derive sub for sr revoke" (derive root 8 2 fullRights)
    let subSb = expectOk "spawn subSb" (spawn sub [| code |] codeBase defaultStackVa)
    let sr2 = expectOk "create sr2 in sub" (createSharedRegion sub 3)
    let _pair = expectOk "dual map sr2 in subSb" (mapDualSharedPair subSb sr2 rxVa rwVa 0 3)
    check "sr2 ref=3 sub used=5" (sr2.RefCount = 3 && sub.UsedPages = 5)
    revokeDomain sub
    check "revokeDomain freed sr2 once and restored root budget" (sr2.RefCount = 0 && sr2.Freed && sr2.FreeCount = 3 && not sr2.HandleLive && root.UsedPages = 0 && root.UsedProcesses = 0)

    // Cross-domain revoke: process in root keeps frames alive after child owner revoked
    let ownerDom = expectOk "derive ownerDom" (derive root 6 2 fullRights)
    let holderSb = expectOk "spawn holderSb in root" (spawn root [| code |] codeBase defaultStackVa)
    let sr3 = expectOk "create sr3 in ownerDom" (createSharedRegion ownerDom 2)
    let _hRw = expectOk "map sr3 RW in holderSb" (mapSharedRegion holderSb sr3 rwVa 0 2 ReadWrite)
    expectOk "write marker in sr3 via holderSb" (writeGuest holderSb rwVa [| 0x5Auy; 0xA5uy |] 0 2)
    revokeDomain ownerDom
    check "sr3 survives owner revoke while holderSb mapped" (sr3.RefCount = 1 && not sr3.Freed && sr3.FreeCount = 0 && not sr3.HandleLive)
    let marker = Array.zeroCreate<byte> 2
    expectOk "holderSb still reads sr3 after owner revoke" (readGuest holderSb rwVa marker 0 2)
    check "sr3 marker intact" (marker = [| 0x5Auy; 0xA5uy |])
    kill holderSb
    check "sr3 freed once when holderSb dies" (sr3.RefCount = 0 && sr3.Freed && sr3.FreeCount = 2 && root.UsedPages = 0)
    revokeDomain root

// ---------------------------------------------------------------------------
// 18. Mapped Read-Only Kernel Clock Page & Per-Process Status Page (NT-Z1)
// ---------------------------------------------------------------------------
let testClockAndStatusPages () =
    let root = createRoot 16 4
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = Some [| 0x90uy; 0xC3uy |] }
    let sb1 = expectOk "spawn sb1 for clock page" (spawn root [| code |] codeBase defaultStackVa)
    let sb2 = expectOk "spawn sb2 for clock page" (spawn root [| code |] codeBase defaultStackVa)

    // Strict RO + USER + PRESENT + NX PTE enforcement on both fixed canonical pages
    let clkPte = clockPageLeafPte sb1
    let stPte = procStatusLeafPte sb1
    check "clockPageVa is 0x803FFFE000L" (clockPageVa = 0x803FFFE000L)
    check "procStatusPageVa is 0x803FFFF000L" (procStatusPageVa = 0x803FFFF000L)
    check "clock page PTE is strict RO+USER+NX" (isStrictReadOnlyUserNxPte clkPte)
    check "status page PTE is strict RO+USER+NX" (isStrictReadOnlyUserNxPte stPte)
    check "writable PTE rejected by strict RO checker" (not (isStrictReadOnlyUserNxPte (clkPte ||| 2L)))
    check "executable PTE rejected by strict RO checker" (not (isStrictReadOnlyUserNxPte (clkPte &&& ~~~(1L <<< 63))))
    check "supervisor PTE rejected by strict RO checker" (not (isStrictReadOnlyUserNxPte (clkPte &&& ~~~4L)))
    // Userspace alloc/remap cannot target clockPageVa or procStatusPageVa
    check "clockPageVa excluded from user VA alloc range" (not (isAllowedUserVaRange 0n clockPageVa 1))
    check "procStatusPageVa excluded from user VA alloc range" (not (isAllowedUserVaRange 0n procStatusPageVa 1))

    // Guest read succeeds, guest write strictly fails with Denied (RO write-fault)
    let hdr = Array.zeroCreate<byte> 80
    expectOk "readGuest clock page header" (readGuest sb1 clockPageVa hdr 0 80)
    let rdU32 (b: byte[]) o = (uint32 b.[o]) ||| (uint32 b.[o+1] <<< 8) ||| (uint32 b.[o+2] <<< 16) ||| (uint32 b.[o+3] <<< 24)
    let rdI64 (b: byte[]) o = (int64 (rdU32 b o)) ||| ((int64 (rdU32 b (o+4))) <<< 32)
    check "clock page magic is RBTCLK01" (rdI64 hdr 0 = 0x524254434C4B3031L)
    let v0 = rdU32 hdr 8
    check "clock seqlock version is even" ((v0 &&& 1u) = 0u && v0 >= 2u)
    check "clock flags VALID|TSC_INV" ((rdU32 hdr 12 &&& 3u) = 3u)
    check "clock qpc_freq_hz is 1 MHz" (rdI64 hdr 64 = 1000000L)
    expectErr "writeGuest to RO clock page denied" Denied (writeGuest sb1 clockPageVa [| 0uy; 0uy; 0uy; 0uy |] 0 4)
    expectErr "writeGuest to RO status page denied" Denied (writeGuest sb1 procStatusPageVa [| 0uy; 0uy; 0uy; 0uy |] 0 4)

    // Advance clock and verify seqlock bump + monotonicity across both processes
    hostAdvanceClock 24000000L 1L // +10 ms at 2.4 GHz
    let hdr1 = Array.zeroCreate<byte> 80
    let hdr2 = Array.zeroCreate<byte> 80
    expectOk "readGuest sb1 clock after tick" (readGuest sb1 clockPageVa hdr1 0 80)
    expectOk "readGuest sb2 sees same global clock" (readGuest sb2 clockPageVa hdr2 0 80)
    let v1 = rdU32 hdr1 8
    let mono1 = rdI64 hdr1 40
    let tick1 = rdI64 hdr1 56
    check "seqlock version advanced by 2 (even)" (v1 = v0 + 2u && (v1 &&& 1u) = 0u)
    check "mono_ns_base = 10_000_000 ns" (mono1 = 10000000L)
    check "tick_count_ms = 10 ms" (tick1 = 10L)
    check "irq_ticks = 1" (rdI64 hdr1 72 = 1L)
    check "sb1 and sb2 share identical global clock page" (hdr1 = hdr2)

    // Per-process status page win32_msg_seq isolation between sb1 and sb2
    let st1 = Array.zeroCreate<byte> 32
    let st2 = Array.zeroCreate<byte> 32
    notifyWin32Msg sb1
    expectOk "readGuest sb1 status page" (readGuest sb1 procStatusPageVa st1 0 32)
    expectOk "readGuest sb2 status page" (readGuest sb2 procStatusPageVa st2 0 32)
    check "status page magic is RBTSTA01" (rdI64 st1 0 = 0x5242545354413031L)
    check "sb1 win32_msg_seq = 1 and pending = 1" (rdU32 st1 16 = 1u && rdU32 st1 20 = 1u)
    check "sb2 status page isolated (seq = 0, pending = 0)" (rdU32 st2 16 = 0u && rdU32 st2 20 = 0u)
    clearWin32Pending sb1
    expectOk "readGuest sb1 after clearWin32Pending" (readGuest sb1 procStatusPageVa st1 0 32)
    check "sb1 seq preserved (1) and pending cleared (0)" (rdU32 st1 16 = 1u && rdU32 st1 20 = 0u)

    kill sb1
    kill sb2
    revokeDomain root

testDeriveAndBudget ()
testSpawnValidation ()
testDualCodeAndGuestMemory ()
testReparentProcess ()
testReparentDomainAndCycles ()
testHandover ()
testDeepCascade ()
testThreadsAndBudgets ()
testFutex ()
testProtectPages ()
testFaultUpcall ()
testDynamicWxAndSeal ()
testHighCanonicalUserVas ()
testThreadFsBaseAndCleanup ()
testInSyscallGuestAccess ()
testLazyVirtualReservations ()
testSharedRegionDualVa ()
testClockAndStatusPages ()

printfn "PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
