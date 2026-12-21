#load "../os/um_sandbox.fs"

open UmSandbox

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
    check "root initial used" (root.UsedPages = 0 && root.UsedSandboxes = 0)

    let c1 = expectOk "derive c1" (derive root 40 4 deriveAndSpawn)
    check "root used after c1" (root.UsedPages = 40 && root.UsedSandboxes = 4)

    // Budget / sandbox slot exhaustion
    expectErr "derive over page budget" BudgetExceeded (derive root 61 1 spawnOnly)
    expectErr "derive over sandbox budget" SandboxLimitExceeded (derive root 10 7 spawnOnly)

    // Rights attenuation enforcement
    expectErr "escalate CanHandover" Denied (derive c1 10 1 fullRights)
    let c1a = expectOk "derive c1a spawnOnly" (derive c1 15 2 spawnOnly)
    expectErr "derive from !CanDerive" Denied (derive c1a 1 1 noRights)
    check "c1 used after c1a" (c1.UsedPages = 15 && c1.UsedSandboxes = 2)

    // Revoking c1a returns reserved budget to c1
    let genBefore = c1a.Generation
    revokeDomain c1a
    check "c1a inactive" (not c1a.Active)
    check "c1a gen bumped" (c1a.Generation > genBefore)
    check "c1 budget restored" (c1.UsedPages = 0 && c1.UsedSandboxes = 0)
    expectErr "derive from revoked" Revoked (derive c1a 1 1 noRights)

    // Negative budget rejected
    expectErr "negative memPages" Denied (derive root -1 1 noRights)
    expectErr "negative maxSandboxes" Denied (derive root 1 -1 noRights)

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
    check "tiny used after spawn" (tiny.UsedPages = 2 && tiny.UsedSandboxes = 1)
    // Slot limit check
    let oneSlot = expectOk "derive oneSlot" (derive d 10 1 spawnOnly)
    let sb1 = expectOk "spawn sb1" (spawn oneSlot [| code |] codeBase defaultStackVa)
    check "implicit stack charged" (sb1.PageCount = 2)
    expectErr "spawn slot limit" SandboxLimitExceeded (spawn oneSlot [| code |] codeBase defaultStackVa)
    // Kill is idempotent and returns budget
    kill sb1
    kill sb1
    check "sb1 dead" (not sb1.Alive)
    check "oneSlot budget returned" (oneSlot.UsedPages = 0 && oneSlot.UsedSandboxes = 0)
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
// 4. reparentSandbox, single-use & revoked AdoptCap
// ---------------------------------------------------------------------------
let testReparentSandbox () =
    let root = createRoot 40 10
    let a = expectOk "derive a" (derive root 15 3 fullRights)
    let b = expectOk "derive b" (derive root 15 3 fullRights)
    let code = { UserVa = codeBase; Pages = 2; Kind = CodeRx; InitialBytes = None }
    let sb = expectOk "spawn in a" (spawn a [| code |] codeBase defaultStackVa)
    check "sb pages = 3" (sb.PageCount = 3)
    check "a used = 3/1" (a.UsedPages = 3 && a.UsedSandboxes = 1)

    // AdoptCap with insufficient MaxPages fails and is NOT consumed
    let smallCap = expectOk "mint small" (mintAdopt b 2 1 true)
    expectErr "reparent over cap MaxPages" BudgetExceeded (reparentSandbox sb smallCap)
    check "smallCap not consumed on failure" (not smallCap.Used)

    // Single-use cap succeeds once then rejects reuse
    let oneCap = expectOk "mint single" (mintAdopt b 5 1 true)
    expectOk "reparent sb a->b" (reparentSandbox sb oneCap)
    check "a returned budget" (a.UsedPages = 0 && a.UsedSandboxes = 0)
    check "b charged budget" (b.UsedPages = 3 && b.UsedSandboxes = 1)
    check "sb owner is b" (obj.ReferenceEquals(sb.Owner, b))
    expectErr "reuse single-use cap" Revoked (reparentSandbox sb oneCap)

    // Revoked AdoptCap rejected
    let revCap = expectOk "mint revCap" (mintAdopt a 10 2 false)
    revokeAdopt revCap
    expectErr "reparent with revoked cap" Revoked (reparentSandbox sb revCap)

    // Revoking old owner `a` does NOT kill reparented `sb`!
    revokeDomain a
    check "sb survived old owner revoke" sb.Alive
    check "root recovered a budget" (root.UsedPages = 15 && root.UsedSandboxes = 3)

    // Revoking new owner `b` DOES kill `sb`!
    revokeDomain b
    check "sb killed by new owner revoke" (not sb.Alive)
    check "root fully cleared" (root.UsedPages = 0 && root.UsedSandboxes = 0)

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
    check "branchA returned child budget" (branchA.UsedPages = 0 && branchA.UsedSandboxes = 0)
    check "branchB charged child budget" (branchB.UsedPages = 25 && branchB.UsedSandboxes = 5)
    check "grandchild sb still alive" sb.Alive
    expectErr "single-use domain cap spent" Revoked (reparentDomain child bCap)

    // Revoke branchA -> child, grand, sb all survive
    revokeDomain branchA
    check "child survived branchA revoke" (child.Active && grand.Active && sb.Alive)

    // Revoke branchB -> cascade kills child, grand, sb
    revokeDomain branchB
    check "cascade killed subtree" (not child.Active && not grand.Active && not sb.Alive)
    check "root back to 0" (root.UsedPages = 0 && root.UsedSandboxes = 0)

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
    let rootUsedSbBefore = root.UsedSandboxes

    expectOk "handover parent -> promoted" (handover parent promoted)
    check "parent retired" (not parent.Active)
    check "parentAdopt invalidated by handover" (
        match reparentSandbox grandSb parentAdopt with Error Revoked -> true | _ -> false
    )
    check "sibling & sibSb killed" (not sibling.Active && not sibSb.Alive)
    check "parentSb killed" (not parentSb.Alive)
    check "promoted kept grand & grandSb" (promoted.Active && grand.Active && grandSb.Alive)
    check "promoted inherited parent ceiling" (promoted.MemBudgetPages = 50 && promoted.MaxSandboxes = 10)
    check "promoted preserved used accounting" (promoted.UsedPages = 8 && promoted.UsedSandboxes = 2)
    check "promoted did NOT escalate rights" (not promoted.Rights.CanHandover)
    check "root accounting unchanged" (root.UsedPages = rootUsedPagesBefore && root.UsedSandboxes = rootUsedSbBefore)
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
    check "heir is new root" (heir.Parent = None && heir.MemBudgetPages = 60 && heir.MaxSandboxes = 12)
    check "heir preserved used" (heir.UsedPages = 2 && heir.UsedSandboxes = 1)
    check "sib2 killed" (not sib2.Active && not sib2Sb.Alive)
    check "heirSb survived" heirSb.Alive
    check "heir kept attenuated rights" (not heir.Rights.CanDerive && not heir.Rights.CanHandover)

// ---------------------------------------------------------------------------
// 7. Deep cascade revokeDomain
// ---------------------------------------------------------------------------
let testDeepCascade () =
    let root = createRoot 200 50
    let chain = Array.zeroCreate<Domain> 16
    let sbs = Array.zeroCreate<Sandbox> 16
    let code = { UserVa = codeBase; Pages = 1; Kind = CodeRx; InitialBytes = None }
    chain.[0] <- root
    sbs.[0] <- expectOk "spawn d0" (spawn root [| code |] codeBase defaultStackVa)
    for i = 1 to 15 do
        let d = expectOk (sprintf "derive d%d" i) (derive chain.[i - 1] (160 - i * 8) (40 - i * 2) fullRights)
        chain.[i] <- d
        sbs.[i] <- expectOk (sprintf "spawn d%d" i) (spawn d [| code |] codeBase defaultStackVa)
    revokeDomain chain.[1]
    check "root survived revoke of chain.[1]" (root.Active && sbs.[0].Alive)
    check "root usage returned" (root.UsedPages = 2 && root.UsedSandboxes = 1)
    for i = 1 to 15 do
        check (sprintf "d%d dead" i) (not chain.[i].Active && not sbs.[i].Alive)
    // Idempotent revoke
    revokeDomain chain.[1]
    check "root usage unchanged after second revoke" (root.UsedPages = 2 && root.UsedSandboxes = 1)

testDeriveAndBudget ()
testSpawnValidation ()
testDualCodeAndGuestMemory ()
testReparentSandbox ()
testReparentDomainAndCycles ()
testHandover ()
testDeepCascade ()

printfn "PASS=%d FAIL=%d" passed failed
if failed > 0 then exit 1
