#load "../os/cap_rpc.fs"
#load "../os/user_process.fs"
#load "../os/shm.fs"
#load "../os/chan.fs"

open System
open System.IO

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectResOk (name: string) (r: Result<'T, 'E>) : 'T =
    match r with
    | Result.Ok v ->
        passed <- passed + 1
        v
    | Result.Error e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Ok, got Error %A" name e

let expectResErr (name: string) (want: 'E) (r: Result<'T, 'E>) =
    match r with
    | Result.Error e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Error %A, got %A" name want other

let expectShmOk (name: string) (r: Shm.ShmResult<'T>) : 'T =
    match r with
    | Shm.Ok v ->
        passed <- passed + 1
        v
    | Shm.Err e ->
        failed <- failed + 1
        failwithf "FAIL: %s expected Shm.Ok, got Err %A" name e

let expectShmErr (name: string) (want: Shm.ShmError) (r: Shm.ShmResult<'T>) =
    match r with
    | Shm.Err e when e = want -> passed <- passed + 1
    | other ->
        failed <- failed + 1
        printfn "FAIL: %s expected Shm.Err %A, got %A" name want other

let repoRoot = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, ".."))
let readRepoFile (rel: string) : string = File.ReadAllText(Path.Combine(repoRoot, rel))

// ============================================================================
// 1. Multi-process scheduler fairness (mirroring os/proc.fs procScheduleWith)
// ============================================================================
printfn "--- 1. Multi-process scheduler fairness ---"

let procSrc = readRepoFile "os/proc.fs"
check "proc.fs defines procScheduleWith" (procSrc.Contains("let procScheduleWith"))
check "proc.fs preserves RR cursor across urgent timer" (procSrc.Contains("let skip = if urgent then first else 0"))
check "proc.fs wraps RR cursor at maxProcs" (procSrc.Contains("cursor <- if ran + 1 = maxProcs then 1 else ran + 1"))
check "proc.fs defines procSchedStarved" (procSrc.Contains("let procSchedStarved"))

// Exact reference model of os/proc.fs:204-224.
let runSchedModel
    (maxProcs: int)
    (ready: bool[])
    (urgentPid: int -> int)
    (ticks: int)
    (onTickHook: int -> unit)
    : int[] =
    let runs = Array.zeroCreate<int> maxProcs
    let mutable cursor = 1
    let dispatchRange lo hi skip =
        let mutable found = 0
        let mutable p = lo
        while found = 0 && p < hi do
            if p <> skip && ready.[p] then found <- p
            p <- p + 1
        found
    for t = 0 to ticks - 1 do
        onTickHook t
        let first = urgentPid t
        let urgent = first > 0 && first < maxProcs && ready.[first]
        if urgent then runs.[first] <- runs.[first] + 1
        let skip = if urgent then first else 0
        let next = dispatchRange cursor maxProcs skip
        let ran = if next <> 0 then next else dispatchRange 1 cursor skip
        if ran <> 0 then
            runs.[ran] <- runs.[ran] + 1
            cursor <- if ran + 1 = maxProcs then 1 else ran + 1
    runs

// 1a. Symmetric 8-process load: exact equal dispatch count.
let symMax = 9 // PIDs 1..8
let symReady = Array.init symMax (fun i -> i >= 1)
let symRuns = runSchedModel symMax symReady (fun _ -> 0) 800 (fun _ -> ())
let mutable symAllEqual = true
for p = 1 to symMax - 1 do
    if symRuns.[p] <> 100 then symAllEqual <- false
check "symmetric 8-proc RR gives exactly 100 turns each" symAllEqual

// 1b. Continuous urgent-deadline timer storm on PID 1 cannot starve PIDs 2..8.
let stormRuns = runSchedModel symMax symReady (fun _ -> 1) 700 (fun _ -> ())
check "timer storm PID 1 runs once per iteration (700)" (stormRuns.[1] = 700)
let mutable stormFair = true
for p = 2 to symMax - 1 do
    if stormRuns.[p] <> 100 then stormFair <- false
check "timer storm does not starve or skew PIDs 2..8 (100 each)" stormFair

// 1c. Newly-ready low-PID wake storm never resets cursor for high PIDs.
let wakeReady = Array.create 11 true // PIDs 1..10
let wakeRuns =
    runSchedModel 11 wakeReady (fun _ -> 0) 1000 (fun t ->
        // PID 1 flaps blocked/ready every other tick; must not reset cursor to 1.
        wakeReady.[1] <- (t % 2 = 0)
        wakeReady.[2] <- (t % 3 <> 0))
let mutable highMadeProgress = true
for p = 6 to 10 do
    if wakeRuns.[p] < 80 then highMadeProgress <- false
check "low-PID wake storm leaves high PIDs 6..10 fair progress (>=80/1000)" highMadeProgress

// 1d. Starvation threshold invariant (mirrors os/proc.fs:233).
let schedStarved (tscPerUs: int64) (limitUs: int64) (runnable: bool) (pendingTicks: int64) : bool =
    runnable && (pendingTicks / tscPerUs) >= limitUs
check "blocked proc never flagged starved" (not (schedStarved 2000L 100L false 999999L))
check "runnable below threshold not starved" (not (schedStarved 2000L 100L true 199999L))
check "runnable at exact threshold flagged starved" (schedStarved 2000L 100L true 200000L)

// ============================================================================
// 2. Domain budget revocation (os/user_process.fs live HOST_TEST)
// ============================================================================
printfn "--- 2. Domain budget revocation ---"

let fullDomRights : UserProcess.DomainRights = { CanDerive = true; CanSpawn = true; CanHandover = true }
let spawnOnlyRights : UserProcess.DomainRights = { CanDerive = false; CanSpawn = true; CanHandover = false }
let deriveSpawnRights : UserProcess.DomainRights = { CanDerive = true; CanSpawn = true; CanHandover = false }

let rootDom = UserProcess.createRoot 100 10
check "rootDom active gen=1" (rootDom.Active && rootDom.Generation = 1L)

let teamA = expectResOk "derive teamA (60p, 6proc)" (UserProcess.derive rootDom 60 6 deriveSpawnRights)
let teamB = expectResOk "derive teamB (30p, 3proc)" (UserProcess.derive rootDom 30 3 fullDomRights)
check "rootDom accounts 90p/9proc" (rootDom.UsedPages = 90 && rootDom.UsedProcesses = 9)

// Over-budget rejections
expectResErr "rootDom rejects 11p overflow" UserProcess.BudgetExceeded (UserProcess.derive rootDom 11 1 spawnOnlyRights)
expectResErr "rootDom rejects 2proc overflow" UserProcess.ProcessLimitExceeded (UserProcess.derive rootDom 1 2 spawnOnlyRights)

// Rights attenuation: teamA cannot grant CanHandover=true or derive past budget.
expectResErr "teamA cannot widen CanHandover" UserProcess.Denied (UserProcess.derive teamA 4 1 fullDomRights)

// Nested children under teamA
let leafA1 = expectResOk "derive leafA1 (25p, 2proc)" (UserProcess.derive teamA 25 2 spawnOnlyRights)
let leafA2 = expectResOk "derive leafA2 (20p, 2proc)" (UserProcess.derive teamA 20 2 spawnOnlyRights)
check "teamA accounts 45p/4proc" (teamA.UsedPages = 45 && teamA.UsedProcesses = 4)

// Mint AdoptCaps bound to teamA and leafA1 generations
let adoptTeamA = expectResOk "mintAdopt teamA" (UserProcess.mintAdopt teamA 50 5 false)
let adoptLeafA1 = expectResOk "mintAdopt leafA1" (UserProcess.mintAdopt leafA1 50 5 true)

// Cycle detection: teamA cannot reparent under its own descendant (leafA1).
let genBeforeCycle = teamA.Generation
expectResErr "reparent cycle rejected" UserProcess.CycleDetected (UserProcess.reparentDomain teamA adoptLeafA1)
check "cycle reject preserves teamA generation" (teamA.Generation = genBeforeCycle && teamA.Active)

// Allocate a shared region inside leafA1 and a ShmCap inside teamB before revoking teamA
let srA1 = expectResOk "createSharedRegion leafA1" (UserProcess.createSharedRegion leafA1 4)
check "leafA1 used 4 pages" (leafA1.UsedPages = 4)
let shmB = expectShmOk "shm create in teamB" (Shm.create teamB 2 Shm.fullRights)

// Transitive revoke on teamA
let teamAGen0 = teamA.Generation
let leafA1Gen0 = leafA1.Generation
let leafA2Gen0 = leafA2.Generation
UserProcess.revokeDomain teamA

check "teamA inactive & gen bumped" (not teamA.Active && teamA.Generation > teamAGen0)
check "leafA1 transitively inactive & gen bumped" (not leafA1.Active && leafA1.Generation > leafA1Gen0)
check "leafA2 transitively inactive & gen bumped" (not leafA2.Active && leafA2.Generation > leafA2Gen0)
check "rootDom reclaimed teamA budget (30p/3proc remain)" (rootDom.UsedPages = 30 && rootDom.UsedProcesses = 3)
check "teamB unaffected by teamA revoke" (teamB.Active && Shm.isLive shmB)

// Double-revoke idempotency: must NOT double-credit rootDom!
UserProcess.revokeDomain teamA
check "double revoke preserves rootDom budget (30p/3proc)" (rootDom.UsedPages = 30 && rootDom.UsedProcesses = 3)

// Stale/revoked domain & AdoptCap rejection
expectResErr "derive on revoked teamA rejected" UserProcess.Revoked (UserProcess.derive teamA 1 1 spawnOnlyRights)
expectResErr "createSharedRegion on revoked leafA1 rejected" UserProcess.Revoked (UserProcess.createSharedRegion leafA1 1)
expectResErr "reparent into revoked teamA AdoptCap rejected" UserProcess.Revoked (UserProcess.reparentDomain teamB adoptTeamA)
expectResErr "mintAdopt on revoked leafA2 rejected" UserProcess.Revoked (UserProcess.mintAdopt leafA2 1 1 true)

// Reclaimed budget can be freshly re-derived immediately
let teamC = expectResOk "re-derive teamC from reclaimed budget (60p, 6proc)" (UserProcess.derive rootDom 60 6 spawnOnlyRights)
check "rootDom accounts teamB+teamC (90p/9proc)" (rootDom.UsedPages = 90 && rootDom.UsedProcesses = 9)

// Canonical user-VA bounds checks (isolation from kernel half & PML4[0])
check "reject VA 0 (null guard)" (not (UserProcess.isAllowedUserVaRange 0n 0L 1))
check "reject VA in PML4[0]" (not (UserProcess.isAllowedUserVaRange 0n 0x10000L 1))
check "reject kernel-half VA" (not (UserProcess.isAllowedUserVaRange 0n 0xFFFF800000000000L 1))
check "reject non-canonical VA" (not (UserProcess.isAllowedUserVaRange 0n 0x0000800000000000L 1))
check "reject VA overflow" (not (UserProcess.isAllowedUserVaRange 0n UserProcess.maxCanonicalUserVa 2))
check "allow valid user window VA" (UserProcess.isAllowedUserVaRange 0n (UserProcess.userWindowBase + 0x10000L) 4)

UserProcess.releaseSharedRegion srA1
Shm.release shmB
UserProcess.revokeDomain teamC
UserProcess.revokeDomain teamB

// ============================================================================
// 3. Per-process Shm & OsChan handle table isolation (os/shm.fs, os/chan.fs)
// ============================================================================
printfn "--- 3. Per-process Shm & OsChan handle isolation ---"

let ipcDom = UserProcess.createRoot 64 4
let ownerA = 1001L
let ownerB = 1002L
let ownerC = 1003L

// 3a. Shm handle isolation, transfer atomicity, sealing & W^X
let sCap = expectShmOk "shm create 2 pages" (Shm.create ipcDom 2 Shm.fullRights)
let payload = Array.init 128 (fun i -> byte ((i * 29 + 7) &&& 0xFF))
expectShmOk "shm writeBytes before seal" (Shm.writeBytes sCap 0L payload 0 payload.Length)

let hA = Shm.registerHandle ownerA sCap
check "shm ownerA lookup succeeds" (Shm.lookupHandle ownerA hA |> Option.isSome)
check "shm ownerB cannot lookup ownerA handle" (Shm.lookupHandle ownerB hA |> Option.isNone)
check "shm ownerC cannot lookup ownerA handle" (Shm.lookupHandle ownerC hA |> Option.isNone)
check "shm ownerB cannot close ownerA handle" (not (Shm.closeHandle ownerB hA))
check "shm ownerA handle still live after bogus close" (Shm.lookupHandle ownerA hA |> Option.isSome)
expectShmErr "shm ownerB cannot transfer ownerA handle" Shm.NotFound (Shm.transferHandle ownerB hA ownerC)

// Derived RO cap & seal enforcement
let sRo = expectShmOk "shm attenuateReadOnly" (Shm.attenuateReadOnly sCap)
let roBuf = Array.zeroCreate<byte> 16
expectShmErr "shm RO cannot write" Shm.ReadOnly (Shm.writeBytes sRo 0L roBuf 0 16)
expectShmErr "shm RO cannot seal" Shm.Denied (Shm.seal sRo)
expectShmErr "shm RO cannot map RW" Shm.ReadOnly (Shm.checkMapPerm sRo 0 1 UserProcess.ReadWrite)
expectShmErr "shm exec map denied before seal" Shm.Denied (Shm.checkMapPerm sCap 0 1 UserProcess.ExecRead)

// Atomic handle transfer ownerA -> ownerB preserves RefCount & data
let refBeforeXfer = sCap.Core.RefCount
let hB = expectShmOk "shm transferHandle A->B" (Shm.transferHandle ownerA hA ownerB)
check "shm transfer preserves RefCount" (sCap.Core.RefCount = refBeforeXfer)
check "shm source handle invalidated after transfer" (Shm.lookupHandle ownerA hA |> Option.isNone)
check "shm dest handle valid after transfer" (Shm.lookupHandle ownerB hB |> Option.isSome)

let capFromB = (Shm.lookupHandle ownerB hB).Value
let readBack = Array.zeroCreate<byte> payload.Length
expectShmOk "shm readBack from B" (Shm.readBytes capFromB 0L readBack 0 readBack.Length)
check "shm transferred bytes identical" (readBack = payload)

// Seal blocks writes on ALL caps; enables ExecRead (strict W^X lifetime).
expectShmOk "shm seal from B" (Shm.seal capFromB)
expectShmErr "shm write rejected after seal (capFromB)" Shm.Sealed (Shm.writeBytes capFromB 0L payload 0 16)
expectShmErr "shm write rejected after seal (original)" Shm.Sealed (Shm.writeBytes sCap 0L payload 0 16)
expectShmErr "shm RW map rejected after seal" Shm.Sealed (Shm.checkMapPerm capFromB 0 1 UserProcess.ReadWrite)
expectShmOk "shm ExecRead allowed after seal" (Shm.checkMapPerm capFromB 0 1 UserProcess.ExecRead)

// Close idempotency and RefCount integrity
check "shm close ownerB handle" (Shm.closeHandle ownerB hB)
check "shm double close ownerB handle returns false" (not (Shm.closeHandle ownerB hB))
check "shm sRo remains valid after hB closed" (Shm.isLive sRo && sRo.Core.RefCount = 1)
Shm.release sRo
Shm.release sRo // idempotent double release
check "shm refcount cleanly reaches 0" (sCap.Core.RefCount = 0)

// Revoke invalidates live check across all handles
let sRev = expectShmOk "shm create revocable" (Shm.create ipcDom 1 Shm.fullRights)
let sRevChild = expectShmOk "shm derive child" (Shm.attenuateReadOnly sRev)
Shm.revoke sRev
check "shm revoke kills parent cap" (not (Shm.isLive sRev))
check "shm revoke kills derived cap" (not (Shm.isLive sRevChild))
Shm.release sRevChild

// 3b. OsChan per-owner handle isolation, CHN1 multi-frame & sidecar cap queue
let struct (chA, chB) = OsChan.createHandlePair ownerA OsChan.EndRing3 OsChan.EndRing3 4096
check "chan ownerA lookups succeed" (OsChan.lookupHandle ownerA chA |> Option.isSome && OsChan.lookupHandle ownerA chB |> Option.isSome)
check "chan ownerB cannot lookup ownerA handles" (OsChan.lookupHandle ownerB chA |> Option.isNone && OsChan.lookupHandle ownerB chB |> Option.isNone)
check "chan ownerB cannot close ownerA handle" (not (OsChan.closeHandle ownerB chA))

let endA = (OsChan.lookupHandle ownerA chA).Value
let endB = (OsChan.lookupHandle ownerA chB).Value

// Multi-frame CHN1 message larger than 4 KiB ring (12 KiB payload) with live backpressure
let bigMsg = Array.init 12288 (fun i -> byte ((i * 13 + i / 256 + 3) &&& 0xFF))
let sideCap = expectShmOk "shm sidecar create" (Shm.create ipcDom 1 Shm.readWriteRights)
let sideRef0 = sideCap.Core.RefCount
let mutable sendRes : Result<int, string> = Result.Error "not started"
let senderTask = System.Threading.Tasks.Task.Run(fun () ->
    sendRes <- OsChan.sendFramedWithCap endA 0x42u bigMsg (OsChan.ShmCap sideCap))

let recvRes = expectResOk "chan recvFramedWithCap 12 KiB" (OsChan.recvFramedWithCap endB 500000)
senderTask.Wait()
expectResOk "chan sendFramedWithCap 12 KiB" sendRes |> ignore
match recvRes with
| Some (tag, rxBytes, OsChan.ShmCap rxCap) ->
    check "chan frame tag matches" (tag = 0x42u)
    check "chan 12 KiB payload round-trips identically" (rxBytes = bigMsg)
    check "chan sidecar cap preserved RefCount" (rxCap.Core.RefCount = sideRef0)
    Shm.release rxCap
| other ->
    check (sprintf "chan unexpected recv result: %A" other) false

// Small framed message poll readiness check (no blocking)
let smallMsg = [| 1uy; 2uy; 3uy; 4uy |]
let sideCap2 = expectShmOk "shm sidecar2 create" (Shm.create ipcDom 1 Shm.readOnlyRights)
expectResOk "chan send small framed+cap" (OsChan.sendFramedWithCap endA 0x43u smallMsg (OsChan.ShmCap sideCap2)) |> ignore
let pollB = OsChan.poll endB
check "chan peer sees PollReadable" ((pollB &&& OsChan.PollReadable) <> 0)
check "chan peer sees PollCapPending" ((pollB &&& OsChan.PollCapPending) <> 0)
match expectResOk "chan recv small framed+cap" (OsChan.recvFramedWithCap endB 1000) with
| Some (tag, rxBytes, OsChan.ShmCap rxCap) ->
    check "chan small tag+bytes match" (tag = 0x43u && rxBytes = smallMsg)
    Shm.release rxCap
| other ->
    check (sprintf "chan unexpected small recv result: %A" other) false

// WaitCell no-lost-wakeup invariant
let wc = OsChan.createWaitCell ()
check "waitCell signal before arm succeeds" (not (OsChan.waitCellSignal wc))
check "waitCell arm after signal returns false (no lost wake)" (not (OsChan.waitCellArm wc 77))
check "waitCell consume clears signal" (OsChan.waitCellConsume wc)
check "waitCell arm after consume succeeds" (OsChan.waitCellArm wc 77)
check "waitCell signal wakes armed waiter" (OsChan.waitCellSignal wc)

check "chan closeHandle ownerA chA" (OsChan.closeHandle ownerA chA)
check "chan peer observes PollClosed after chA closed" ((OsChan.poll endB &&& OsChan.PollClosed) <> 0)
check "chan closeHandle ownerA chB" (OsChan.closeHandle ownerA chB)
check "chan double close returns false" (not (OsChan.closeHandle ownerA chB))

UserProcess.revokeDomain ipcDom

// ============================================================================
// 4. IOMMU DMA isolation invariants (os/iommu.fs & services/virtualization/hv_viommu_dma.fs)
// ============================================================================
printfn "--- 4. IOMMU DMA isolation invariants ---"

let iommuSrc = readRepoFile "os/iommu.fs"
let viommuSrc = readRepoFile "services/virtualization/hv_viommu_dma.fs"

check "iommu.fs checks serial-tagged ProcIdentity" (iommuSrc.Contains("procIdentityOf (pid * 1<pid>) (procSerialOf pid)"))
check "iommu.fs enforces requester BDF match on bind" (iommuSrc.Contains("domain grant belongs to a different requester"))
check "iommu.fs rejects overwriting live PTE" (iommuSrc.Contains("mapping still in use"))
check "iommu.fs stops bus mastering before setup" (iommuSrc.Contains("ioStopMaster b"))
check "iommu.fs zeroes PTE before flush on revoke" (iommuSrc.Contains("kZero (ioLeaf k addr pages) (int pages * 8<bytes>)"))
check "iommu.fs enforces IR delegation flag" (iommuSrc.Contains("interrupt remapping was not delegated"))
check "hv_viommu_dma.fs validates sorted (domain, IOVA) overlap" (viommuSrc.Contains("overlap maps i domain first last"))
check "hv_viommu_dma.fs rejects partial-edge unmap" (viommuSrc.Contains("viommuRangeError"))
check "hv_viommu_dma.fs purges domain mappings on last detach" (viommuSrc.Contains("if previous >= 0 && not (hasDomain c previous)"))

// 4a. Model of os/iommu.fs ownership, BDF binding, leaf range, map/revoke
let ioBase = 0x400000000L
let maxLeafPages = 3072
let makeProcId (pid: int64) (serial: int64) : int64 = (serial <<< 32) ||| (pid &&& 0xFFFFFFFFL)

type ModelIoDomain = {
    mutable Owner: int64
    Requester: int
    HasIr: bool
    Ptes: int64[]
    mutable Flushes: int
}

let createModelDomain (owner: int64) (bdf: int) (hasIr: bool) : ModelIoDomain =
    { Owner = owner; Requester = bdf; HasIr = hasIr; Ptes = Array.zeroCreate<int64> maxLeafPages; Flushes = 0 }

let ioLeafIdx (addr: int64) (pages: int) : int option =
    let off = addr - ioBase
    if off < 0L || (off &&& 4095L) <> 0L || pages < 1 || pages > maxLeafPages || off > int64 (maxLeafPages - pages) * 4096L then
        None
    else Some (int (off / 4096L))

let modelMap (d: ModelIoDomain) (caller: int64) (addr: int64) (phys: int64) (pages: int) (perm: int64) : bool =
    if caller <> d.Owner || (phys &&& 4095L) <> 0L then false
    else
        match ioLeafIdx addr pages with
        | None -> false
        | Some start ->
            let mutable busy = false
            for i = 0 to pages - 1 do
                if d.Ptes.[start + i] <> 0L then busy <- true
            if busy then false
            else
                for i = 0 to pages - 1 do
                    d.Ptes.[start + i] <- (phys + int64 i * 4096L) ||| perm
                true

let modelTryRevoke (d: ModelIoDomain) (caller: int64) (addr: int64) (pages: int) : bool =
    if caller <> d.Owner then false
    else
        match ioLeafIdx addr pages with
        | None -> false
        | Some start ->
            for i = 0 to pages - 1 do
                d.Ptes.[start + i] <- 0L
            d.Flushes <- d.Flushes + 1
            true

let drvGen1 = makeProcId 5L 1L
let drvGen2ReusedPid = makeProcId 5L 2L
let dom0 = createModelDomain drvGen1 0x0100 false

check "iommu rejects unaligned IOVA" (not (modelMap dom0 drvGen1 (ioBase + 0x10L) 0x200000L 1 2L))
check "iommu rejects IOVA below ioBase" (not (modelMap dom0 drvGen1 (ioBase - 4096L) 0x200000L 1 2L))
check "iommu rejects pages > 3072" (not (modelMap dom0 drvGen1 ioBase 0x200000L 3073 2L))
check "iommu rejects end overflow" (not (modelMap dom0 drvGen1 (ioBase + 3071L * 4096L) 0x200000L 2 2L))
check "iommu maps valid range" (modelMap dom0 drvGen1 (ioBase + 4096L) 0x200000L 2 2L)
check "iommu rejects double map on live PTE" (not (modelMap dom0 drvGen1 (ioBase + 4096L) 0x300000L 1 2L))
check "iommu PID reuse cannot revoke old domain" (not (modelTryRevoke dom0 drvGen2ReusedPid (ioBase + 4096L) 2))
check "iommu PTE intact after denied revoke" (dom0.Ptes.[1] <> 0L && dom0.Flushes = 0)
check "iommu owner revoke zeroes PTEs & flushes" (modelTryRevoke dom0 drvGen1 (ioBase + 4096L) 2 && dom0.Ptes.[1] = 0L && dom0.Ptes.[2] = 0L && dom0.Flushes = 1)
check "iommu remap succeeds after revoke" (modelMap dom0 drvGen1 (ioBase + 4096L) 0x400000L 1 1L)

// 4b. Model of services/virtualization/hv_viommu_dma.fs cross-domain translation & fault isolation
type ViommuMap = { Domain: int; First: int64; Last: int64; Gpa: int64; Flags: int }
type ModelViommu = {
    EndpointMask: int
    RamBytes: int64
    Domains: int[]
    Maps: ResizeArray<ViommuMap>
    Faults: ResizeArray<int * int * int * int64> // (reason, bdf, rights, iova)
}

let vCreate (mask: int) (ram: int64) : ModelViommu =
    { EndpointMask = mask; RamBytes = ram; Domains = Array.create 6 -1; Maps = ResizeArray(); Faults = ResizeArray() }

let vCoveredSlot (v: ModelViommu) (bdf: int) : int =
    if bdf >= 8 && bdf <= 48 && (bdf &&& 7) = 0 then
        let slot = (bdf >>> 3) - 1
        if (v.EndpointMask &&& (1 <<< slot)) <> 0 then slot else -1
    else -1

let vHasDomain (v: ModelViommu) (dom: int) =
    v.Domains |> Array.exists (fun d -> d = dom)

let vAttach (v: ModelViommu) (dom: int) (bdf: int) : bool =
    let s = vCoveredSlot v bdf
    if s < 0 || dom < 0 || dom > 65535 then false
    else
        let prev = v.Domains.[s]
        v.Domains.[s] <- dom
        if prev >= 0 && prev <> dom && not (vHasDomain v prev) then
            for i = v.Maps.Count - 1 downto 0 do
                if v.Maps.[i].Domain = prev then v.Maps.RemoveAt i
        true

let vDetach (v: ModelViommu) (dom: int) (bdf: int) : bool =
    let s = vCoveredSlot v bdf
    if s < 0 || v.Domains.[s] <> dom then false
    else
        v.Domains.[s] <- -1
        if not (vHasDomain v dom) then
            for i = v.Maps.Count - 1 downto 0 do
                if v.Maps.[i].Domain = dom then v.Maps.RemoveAt i
        true

let vMap (v: ModelViommu) (dom: int) (first: int64) (last: int64) (gpa: int64) (flags: int) : bool =
    if not (vHasDomain v dom) || flags = 0 || (flags &&& ~~~3) <> 0 then false
    elif first < 0L || first > last || (first &&& 4095L) <> 0L || (last &&& 4095L) <> 4095L then false
    elif gpa < 0L || (gpa &&& 4095L) <> 0L || gpa + (last - first + 1L) > v.RamBytes then false
    elif v.Maps |> Seq.exists (fun m -> m.Domain = dom && m.First <= last && m.Last >= first) then false
    else
        v.Maps.Add { Domain = dom; First = first; Last = last; Gpa = gpa; Flags = flags }
        true

let vUnmap (v: ModelViommu) (dom: int) (first: int64) (last: int64) : bool =
    let cutsEdge =
        v.Maps |> Seq.exists (fun m ->
            m.Domain = dom && m.First <= last && m.Last >= first && (m.First < first || m.Last > last))
    if cutsEdge then false
    else
        for i = v.Maps.Count - 1 downto 0 do
            let m = v.Maps.[i]
            if m.Domain = dom && m.First >= first && m.Last <= last then v.Maps.RemoveAt i
        true

let vTranslate (v: ModelViommu) (bdf: int) (rights: int) (iova: int64) : int64 =
    let s = vCoveredSlot v bdf
    if s < 0 then -1L
    else
        let dom = v.Domains.[s]
        if dom < 0 then
            v.Faults.Add (1, bdf, rights, iova)
            -1L
        else
            match v.Maps |> Seq.tryFind (fun m -> m.Domain = dom && m.First <= iova && m.Last >= iova) with
            | Some m when (m.Flags &&& rights) = rights -> m.Gpa + (iova - m.First)
            | _ ->
                v.Faults.Add (2, bdf, rights, iova)
                -1L

let vm = vCreate 0b11 (16L * 1024L * 1024L) // BDF 8 and BDF 16
check "viommu rejects uncovered BDF 24" (vCoveredSlot vm 24 = -1)
check "viommu unattached DMA faults" (vTranslate vm 8 1 0x1000L = -1L && vm.Faults.Count = 1)
check "viommu attach dom1->bdf8, dom2->bdf16" (vAttach vm 1 8 && vAttach vm 2 16)
check "viommu rejects unaligned last" (not (vMap vm 1 0x10000L 0x11FFF0L 0x100000L 1))
check "viommu map dom1 RO [0x10000..0x11FFF]" (vMap vm 1 0x10000L 0x11FFFL 0x100000L 1)
check "viommu map dom1 overlap rejected" (not (vMap vm 1 0x11000L 0x12FFFL 0x200000L 3))
check "viommu dom1 RO allows read" (vTranslate vm 8 1 0x10500L = 0x100500L)
check "viommu dom1 RO denies write" (vTranslate vm 8 2 0x10500L = -1L)
check "viommu dom2 cannot see dom1 mapping" (vTranslate vm 16 1 0x10500L = -1L)
check "viommu partial-edge unmap rejected atomically" (not (vUnmap vm 1 0x10000L 0x10FFFL) && vTranslate vm 8 1 0x10500L = 0x100500L)
check "viommu detach last endpoint purges dom1 mappings" (vDetach vm 1 8 && vm.Maps.Count = 0)
check "viommu reattach dom1 has no stale mapping" (vAttach vm 1 8 && vTranslate vm 8 1 0x10500L = -1L)

printfn "=== test_mp_hardening: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
