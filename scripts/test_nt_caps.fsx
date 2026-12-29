#load "../os/units.fs"
#load "../user/nt/status.fs"
#load "../user/nt/objects.fs"
#load "../lib/storage/VfsScope.fs"
#load "../user/nt/nt_vfs_bridge.fs"
#load "../os/user_process.fs"
#load "../user/nt/nt_cap_bridge.fs"

open NtStatus
open NtCapBridge

let mutable passed = 0
let mutable failed = 0

let check name cond =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let expectCapOk name res =
    match res with
    | CapOk v ->
        passed <- passed + 1
        v
    | CapErr e ->
        failed <- failed + 1
        failwithf "FAIL: %s (unexpected CapErr %d)" name (int e)

let expectCapErr name expected res =
    match res with
    | CapErr e when e = expected -> passed <- passed + 1
    | CapErr e ->
        failed <- failed + 1
        printfn "FAIL: %s (expected CapErr %d, got %d)" name (int expected) (int e)
    | CapOk _ ->
        failed <- failed + 1
        printfn "FAIL: %s (expected CapErr %d, got CapOk)" name (int expected)

let toBytes (s: string) : byte[] =
    System.Text.Encoding.ASCII.GetBytes(s)

let ofBytes (b: byte[]) : string =
    System.Text.Encoding.ASCII.GetString(b)

let makeMemoryBackingStore () : VfsScope.BackingStore =
    let files = System.Collections.Generic.Dictionary<string, byte[]>()
    let dirs = System.Collections.Generic.HashSet<string>()
    dirs.Add("") |> ignore
    let join (segs: string[]) = System.String.Join("/", segs)
    {
        Stat = fun segs ->
            let p = join segs
            if dirs.Contains p then
                VfsScope.Ok ({ Kind = VfsScope.Dir; Size = 0L } : VfsScope.Stat)
            elif files.ContainsKey p then
                VfsScope.Ok ({ Kind = VfsScope.File; Size = int64 files.[p].Length } : VfsScope.Stat)
            else VfsScope.Err VfsScope.NotFound
        List = fun segs ->
            let dir = join segs
            let prefix = if dir = "" then "" else dir + "/"
            let out = ResizeArray<VfsScope.DirEntry>()
            for d in dirs do
                if d <> "" && d.StartsWith prefix then
                    let rest = d.Substring prefix.Length
                    if rest.Length > 0 && not (rest.Contains "/") then
                        out.Add ({ Name = rest; Kind = VfsScope.Dir; Size = 0L } : VfsScope.DirEntry)
            for kv in files do
                if kv.Key.StartsWith prefix then
                    let rest = kv.Key.Substring prefix.Length
                    if rest.Length > 0 && not (rest.Contains "/") then
                        out.Add ({ Name = rest; Kind = VfsScope.File; Size = int64 kv.Value.Length } : VfsScope.DirEntry)
            VfsScope.Ok (out.ToArray())
        ReadFile = fun segs ->
            let p = join segs
            if dirs.Contains p then VfsScope.Err VfsScope.IsDirectory
            elif files.ContainsKey p then VfsScope.Ok (Array.copy files.[p])
            else VfsScope.Err VfsScope.NotFound
        WriteFile = fun segs data ->
            let p = join segs
            if dirs.Contains p then VfsScope.Err VfsScope.IsDirectory
            else
                files.[p] <- Array.copy data
                VfsScope.Ok ()
        Delete = fun segs ->
            let p = join segs
            if files.Remove p then VfsScope.Ok ()
            elif dirs.Contains p && p <> "" then
                dirs.Remove p |> ignore
                VfsScope.Ok ()
            else VfsScope.Err VfsScope.NotFound
        Mkdir = fun segs ->
            let p = join segs
            if dirs.Contains p || files.ContainsKey p then VfsScope.Err VfsScope.AlreadyExists
            else
                dirs.Add p |> ignore
                VfsScope.Ok ()
    }

// ---------------------------------------------------------------------------
// 1. Per-domain isolated NT Object Manager namespaces + explicit sharing
// ---------------------------------------------------------------------------
let testNamespaces () =
    printfn "--- Test 1: Isolated NT Object Manager Namespaces ---"
    let l = createLauncher ()
    let sA = createIsolatedSession l eventRights
    let sB = createIsolatedSession l eventRights

    check "distinct session IDs" (sessionId sA <> sessionId sB)
    check "distinct namespace IDs" (namespaceId sA <> namespaceId sB)

    // Local event created in A must NOT be visible in B (no ambient \BaseNamedObjects).
    let evA = createLocalEvent sA "AppReady" eventRights true false
    check "createLocalEvent A success" (evA.Status = success)
    let evB = openLocalEvent sB "AppReady" synchronize
    check "openLocalEvent B denied (nameNotFound)" (evB.Status = nameNotFound)

    // B can independently create its own same-named event without collision or signaling A.
    let evBCreate = createLocalEvent sB "AppReady" eventRights true false
    check "createLocalEvent B same name succeeds independently" (evBCreate.Status = success)
    check "setLocalEvent B" (setLocalEvent sB evBCreate.Handle = success)
    check "A remains unsignaled" (pollLocalEvent sA evA.Handle = timeout)
    check "B is signaled" (pollLocalEvent sB evBCreate.Handle = success)

    // Reject path-traversal / reserved / separator names in object names.
    check "reject backslash in local event name" ((createLocalEvent sA @"Global\Escape" eventRights true false).Status = statusObjectNameInvalid)
    check "reject dotdot in local event name" ((createLocalEvent sA ".." eventRights true false).Status = statusObjectNameInvalid)

    // Explicit launcher-mediated shared event with monotonic rights attenuation.
    let gFull = expectCapOk "createSharedEventGrant" (createSharedEventGrant l "SharedSync" true false eventRights)
    let gSyncOnly = expectCapOk "attenuate to synchronize" (attenuateSharedEventGrant l gFull synchronize)
    expectCapErr "cannot escalate attenuated grant" accessDenied (attenuateSharedEventGrant l gSyncOnly modify)
    expectCapErr "cannot escalate eventRights" accessDenied (attenuateSharedEventGrant l gSyncOnly eventRights)

    check "mount full on A" (mountSharedEvent sA "SharedSync" gFull eventRights = success)
    check "mount duplicate alias fails" (mountSharedEvent sA "sharedsync" gFull eventRights = nameCollision)
    check "cannot mount wider rights than grant" (mountSharedEvent sB "SharedSync" gSyncOnly eventRights = accessDenied)
    check "mount attenuated on B" (mountSharedEvent sB "SharedSync" gSyncOnly synchronize = success)

    // Unmounted third session C still cannot see SharedSync!
    let sC = createIsolatedSession l eventRights
    check "C cannot see SharedSync" ((openSharedEvent sC "SharedSync" synchronize).Status = nameNotFound)

    let hA = openSharedEvent sA "SharedSync" eventRights
    let hB = openSharedEvent sB "SharedSync" synchronize
    let hBEsc = openSharedEvent sB "SharedSync" modify
    check "openSharedEvent A success" (hA.Status = success)
    check "openSharedEvent B sync success" (hB.Status = success)
    check "openSharedEvent B modify denied" (hBEsc.Status = accessDenied)
    check "B poll before signal timeout" (pollSharedEvent sB hB.Handle = timeout)
    check "B cannot set event (attenuated)" (setSharedEvent sB hB.Handle = accessDenied)
    check "A sets shared event" (setSharedEvent sA hA.Handle = success)
    check "B observes signal" (pollSharedEvent sB hB.Handle = success)

    // Disjoint token spaces: shared token cannot be used as local event handle.
    check "cross-space handle rejected" (pollLocalEvent sA hA.Handle = invalidHandle)

    // Revoking B's attenuated grant cuts off B's ALREADY OPEN handle while leaving A intact.
    revokeSharedEventGrant gSyncOnly
    check "B open handle revoked immediately" (pollSharedEvent sB hB.Handle = accessDenied)
    check "B re-open revoked grant denied" ((openSharedEvent sB "SharedSync" synchronize).Status = accessDenied)
    check "A unaffected by sibling revocation" (pollSharedEvent sA hA.Handle = success)

    // Core revocation invalidates A as well.
    revokeSharedEventCore gFull
    check "A revoked after core revoke" (pollSharedEvent sA hA.Handle = accessDenied)

    retireSession sA success
    retireSession sB success
    retireSession sC success

// ---------------------------------------------------------------------------
// 2. NT Job Objects backed by UserProcess.Domain
// ---------------------------------------------------------------------------
let testJobObjects () =
    printfn "--- Test 2: NT Job Objects (UserProcess.Domain) ---"
    let l = createLauncher ()
    let root = UserProcess.createRootWithThreads 100 10 20

    let parent = expectCapOk "createJob parent" (createJob l root 60 6 12 rightAllJob)
    check "root carved by parent" (root.UsedPages = 60 && root.UsedProcesses = 6 && root.UsedThreads = 12)

    // Over-budget job rejected with STATUS_QUOTA_EXCEEDED.
    expectCapErr "job exceeds root pages" statusQuotaExceeded (createJob l root 41 1 1 rightAllJob)
    expectCapErr "job exceeds root sessions" statusQuotaExceeded (createJob l root 1 5 1 rightAllJob)
    expectCapErr "job exceeds root threads" statusQuotaExceeded (createJob l root 1 1 9 rightAllJob)

    // Nested child job with strictly attenuated rights (query + assign + terminate).
    let child = expectCapOk "createNestedJob child" (createNestedJob l parent 25 3 6 rightAllJob)
    let grandChild = expectCapOk "createNestedJob grandchild" (createNestedJob l child 10 1 2 ((int rightQuery ||| int rightAssign) * 1<access>))
    expectCapErr "grandchild over child pages" statusQuotaExceeded (createNestedJob l child 16 1 1 rightQuery)
    expectCapErr "nested cannot escalate rights" accessDenied (createNestedJob l grandChild 1 1 1 rightAllJob)

    // Assign isolated sessions to parent, child, and grandchild.
    let sParent = createIsolatedSession l eventRights
    let sChild = createIsolatedSession l eventRights
    let sGrand = createIsolatedSession l eventRights
    let sExtra = createIsolatedSession l eventRights
    let mutable retiredCount = 0
    setOnRetire sParent (fun () -> retiredCount <- retiredCount + 1)
    setOnRetire sChild (fun () -> retiredCount <- retiredCount + 1)
    setOnRetire sGrand (fun () -> retiredCount <- retiredCount + 1)

    check "assign sParent" (assignToJob parent sParent 10 2 = success)
    check "cannot double-assign session" (assignToJob child sParent 1 1 = accessDenied)
    check "assign sChild" (assignToJob child sChild 5 2 = success)
    check "assign sGrand" (assignToJob grandChild sGrand 8 2 = success)
    // Grandchild only has maxSessions = 1, so second session hits STATUS_QUOTA_EXCEEDED.
    check "grandchild session cap enforced" (assignToJob grandChild sExtra 1 0 = statusQuotaExceeded)
    // Grandchild lacks rightTerminate.
    check "grandchild terminate denied" (terminateJob grandChild statusProcessIsTerminating = accessDenied)

    // Query info reflects combined child + direct reservations.
    match queryJobInfo parent with
    | None -> check "queryJobInfo parent present" false
    | Some info ->
        check "parent active" info.Active
        check "parent mem budget = 60" (info.MemBudgetPages = 60)
        check "parent used pages = 25 (child) + 10 (direct)" (info.UsedPages = 35)
        check "parent child count = 1" (info.ChildJobs = 1)

    // Query-only job cannot query-escalate or derive/assign.
    let qOnly = expectCapOk "createNestedJob query-only" (createNestedJob l parent 5 1 1 rightQuery)
    check "query-only cannot assign" (assignToJob qOnly sExtra 1 0 = accessDenied)
    expectCapErr "query-only cannot derive nested job" accessDenied (createNestedJob l qOnly 1 1 1 rightQuery)
    check "query-only returns Some info" (queryJobInfo qOnly).IsSome

    // Atomic cascade termination of parent kills parent, child, grandchild, qOnly, all 3 sessions, and restores 100% of root budget!
    check "terminateJob parent success" (terminateJob parent statusProcessIsTerminating = success)
    check "terminateJob idempotent" (terminateJob parent statusProcessIsTerminating = success)
    check "parent dead" (not (isJobLive parent))
    check "child dead" (not (isJobLive child))
    check "grandchild dead" (not (isJobLive grandChild))
    check "qOnly dead" (not (isJobLive qOnly))
    check "sParent retired" (not (isSessionActive sParent) && sessionExitStatus sParent = statusProcessIsTerminating)
    check "sChild retired" (not (isSessionActive sChild) && sessionExitStatus sChild = statusProcessIsTerminating)
    check "sGrand retired" (not (isSessionActive sGrand) && sessionExitStatus sGrand = statusProcessIsTerminating)
    check "all 3 retire hooks fired" (retiredCount = 3)
    check "root pages 100% conserved" (root.UsedPages = 0)
    check "root processes 100% conserved" (root.UsedProcesses = 0)
    check "root threads 100% conserved" (root.UsedThreads = 0)

    retireSession sExtra success

    // Revoking parent UserProcess.Domain also invalidates attached job.
    let j2 = expectCapOk "createJob j2" (createJob l root 10 1 1 rightAllJob)
    UserProcess.revokeDomain root
    check "job dead after domain revoke" (not (isJobLive j2))

// ---------------------------------------------------------------------------
// 3. Virtual NT capability device (\Device\RbtCap\<name>)
// ---------------------------------------------------------------------------
let testCapDevices () =
    printfn "--- Test 3: Virtual \\Device\\RbtCap\\* Devices ---"
    let l = createLauncher ()
    let s1 = createIsolatedSession l eventRights
    let s2 = createIsolatedSession l eventRights

    // Deny-by-default: ungranted devices return STATUS_ACCESS_DENIED.
    check "ungranted Fonts denied" ((openDevice s1 @"\Device\RbtCap\Fonts" rightAllDevice).Status = accessDenied)
    check "ungranted Packages denied" ((openDevice s1 @"\Device\RbtCap\Packages" rightRead).Status = accessDenied)
    // Non-RbtCap / malformed device paths rejected.
    check "raw PhysicalMemory rejected" ((openDevice s1 @"\Device\PhysicalMemory" rightRead).Status = statusObjectNameInvalid)
    check "path traversal rejected" ((openDevice s1 @"\Device\RbtCap\..\Secrets" rightRead).Status = statusObjectNameInvalid)
    check "empty leaf rejected" ((openDevice s1 @"\Device\RbtCap\" rightRead).Status = statusObjectNameInvalid)

    let devRI = (int rightRead ||| int rightIoctl) * 1<access>
    let fontsGrant = expectCapOk "fonts grant" (createDeviceGrant l "Fonts" "Fonts/1" devRI [| 0; 1; 2 |] (fontsService [| "Inter"; "DejaVu Sans" |]))
    let pkgGrant = expectCapOk "packages grant" (createDeviceGrant l "Packages" "Packages/1" devRI [| 0; 1; 2 |] (packagesService [| "rbt-shell"; "rbt-calc" |]))
    let clipState = createClipboardState ()
    let clipRW = (int rightRead ||| int rightWrite ||| int rightIoctl) * 1<access>
    let clipGrant = expectCapOk "clipboard grant" (createDeviceGrant l "Clipboard" "Clipboard/1" clipRW [| 0; 1; 2 |] (clipboardService clipState))
    let clipReadOnly = expectCapOk "attenuate clipboard RO" (attenuateDeviceGrant l clipGrant devRI [| 0; 1 |])

    // Cannot widen IOCTL allowlist during attenuation.
    expectCapErr "cannot widen ioctl allowlist" accessDenied (attenuateDeviceGrant l clipReadOnly devRI [| 0; 1; 2 |])
    // Cannot mount with more rights than grant.
    check "mount escalation denied" (mountDevice s1 clipReadOnly clipRW = accessDenied)

    // Mount Fonts + Packages + full Clipboard on s1; ONLY read-only Clipboard on s2.
    check "mount Fonts s1" (mountDevice s1 fontsGrant devRI = success)
    check "mount Packages s1" (mountDevice s1 pkgGrant devRI = success)
    check "mount Clipboard s1" (mountDevice s1 clipGrant clipRW = success)
    check "mount Clipboard RO s2" (mountDevice s2 clipReadOnly devRI = success)
    check "s2 still denied Fonts" ((openDevice s2 @"\Device\RbtCap\Fonts" devRI).Status = accessDenied)

    // Exercise Fonts/1 dispatch.
    let hf = openDevice s1 @"\device\rbtcap\fonts" devRI // case-insensitive NT device path
    check "open Fonts case-insensitive" (hf.Status = success)
    let fDesc = ioControl s1 hf.Handle 0 [||]
    check "Fonts describe" (fDesc.Status = success && ofBytes fDesc.Data = "Fonts/1")
    let fList = ioControl s1 hf.Handle 1 [||]
    check "Fonts list" (fList.Status = success && ofBytes fList.Data = "Inter|DejaVu Sans")
    check "Fonts unknown op denied" ((ioControl s1 hf.Handle 99 [||]).Status = accessDenied)

    // Exercise Packages/1 dispatch.
    let hp = openDevice s1 @"\Device\RbtCap\Packages" devRI
    check "open Packages" (hp.Status = success)
    let pFound = ioControl s1 hp.Handle 2 (toBytes "rbt-calc")
    let pMiss = ioControl s1 hp.Handle 2 (toBytes "malware")
    check "Packages hit" (pFound.Status = success && ofBytes pFound.Data = "ok:rbt-calc")
    check "Packages miss" (pMiss.Status = statusNotFound)

    // Exercise Clipboard/1 across s1 (RW) and s2 (RO, ioctl 2 blocked!).
    let hc1 = openDevice s1 @"\Device\RbtCap\Clipboard" clipRW
    let hc2 = openDevice s2 @"\Device\RbtCap\Clipboard" devRI
    check "s1 write clipboard" ((ioControl s1 hc1.Handle 2 (toBytes "copied-secret")).Status = success)
    let cRead2 = ioControl s2 hc2.Handle 1 [||]
    check "s2 reads clipboard" (cRead2.Status = success && ofBytes cRead2.Data = "copied-secret")
    check "s2 blocked from writing clipboard" ((ioControl s2 hc2.Handle 2 (toBytes "pwned")).Status = accessDenied)

    // Missing rightIoctl blocks DeviceIoControl even if device opens for read.
    let hfReadOnly = openDevice s1 @"\Device\RbtCap\Fonts" rightRead
    check "open Fonts read-only succeeds" (hfReadOnly.Status = success)
    check "ioControl without rightIoctl denied" ((ioControl s1 hfReadOnly.Handle 0 [||]).Status = accessDenied)

    // Revocation kills existing open handles immediately.
    revokeDeviceGrant clipReadOnly
    check "s2 clipboard revoked" ((ioControl s2 hc2.Handle 1 [||]).Status = accessDenied)
    check "s1 clipboard unaffected" ((ioControl s1 hc1.Handle 1 [||]).Status = success)
    revokeDeviceGrant fontsGrant
    check "s1 fonts revoked" ((ioControl s1 hf.Handle 0 [||]).Status = accessDenied)
    check "closeDevice valid" (closeDevice s1 hf.Handle = success)
    check "closeDevice double close rejected" (closeDevice s1 hf.Handle = invalidHandle)

    retireSession s1 success
    retireSession s2 success

// ---------------------------------------------------------------------------
// 4. Powerbox VfsScope single-file grant injection & revocation
// ---------------------------------------------------------------------------
let testPowerbox () =
    printfn "--- Test 4: Powerbox VfsScope Single-File Grants ---"
    let l = createLauncher ()
    let store = makeMemoryBackingStore ()
    let prov = VfsScope.createProvider store
    let vfsRW =
        match VfsScope.issueRootGrant prov 10L "" VfsScope.ReadWrite 8192L 16 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "issueRootGrant RW failed: %A" e
    let vfsRO =
        match VfsScope.narrow vfsRW 20L "" VfsScope.ReadOnly 4096L 8 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "narrow RO failed: %A" e

    VfsScope.mkdir vfsRW "docs" |> ignore
    VfsScope.write vfsRW "docs/report.txt" (toBytes "quarterly-numbers") |> ignore
    VfsScope.write vfsRW "docs/private.key" (toBytes "SUPER-SECRET-KEY") |> ignore

    let sApp = createIsolatedSession l eventRights
    let sOther = createIsolatedSession l eventRights

    // Zero ambient C:\, UNC, parent dir, or sibling access.
    check "ambient C: denied" ((openMountedFile sApp @"C:\docs\report.txt" NtVfsBridge.OpenRead).Status = accessDenied)
    check "ambient UNC denied" ((openMountedFile sApp @"\\server\share\report.txt" NtVfsBridge.OpenRead).Status = accessDenied)
    check "traversal denied" ((openMountedFile sApp @"docs\..\docs\report.txt" NtVfsBridge.OpenRead).Status = accessDenied)

    // Cannot inject directory as single-file grant.
    expectCapErr "directory rejected" accessDenied (powerboxOpenFile l sApp vfsRW "docs" @"\??\Powerbox\docs" false)
    // Cannot inject non-existent file via GetOpenFileName.
    expectCapErr "missing file rejected by Open" nameNotFound (powerboxOpenFile l sApp vfsRW "docs/nope.txt" @"\??\Powerbox\nope.txt" false)
    // Cannot inject writable grant over ReadOnly VfsScope.
    expectCapErr "writable over RO VfsScope denied" accessDenied (powerboxOpenFile l sApp vfsRO "docs/report.txt" @"\??\Powerbox\ro.txt" true)
    // Cannot inject invalid NT path (drive letter / traversal / ADS).
    expectCapErr "drive letter rejected" statusObjectNameInvalid (powerboxOpenFile l sApp vfsRW @"C:\docs\report.txt" @"\??\Powerbox\bad.txt" false)
    expectCapErr "ADS rejected" statusObjectNameInvalid (powerboxOpenFile l sApp vfsRW "docs/report.txt:stream" @"\??\Powerbox\bad2.txt" false)

    // GetOpenFileName (read-only) injects ONLY docs/report.txt.
    let gOpen = expectCapOk "powerboxOpenFile RO" (powerboxOpenFile l sApp vfsRW "docs/report.txt" @"\??\Powerbox\report.txt" false)
    let hRead = openMountedFile sApp @"\??\Powerbox\report.txt" NtVfsBridge.OpenRead
    check "open granted file RO" (hRead.Status = success)
    check "cannot open RO grant RW" ((openMountedFile sApp @"\??\Powerbox\report.txt" NtVfsBridge.OpenReadWrite).Status = accessDenied)
    check "cannot open RO grant WriteTruncate" ((openMountedFile sApp @"\??\Powerbox\report.txt" NtVfsBridge.OpenWriteTruncate).Status = accessDenied)
    check "sibling file still denied" ((openMountedFile sApp @"\??\Powerbox\private.key" NtVfsBridge.OpenRead).Status = accessDenied)
    check "other session cannot see grant" ((openMountedFile sOther @"\??\Powerbox\report.txt" NtVfsBridge.OpenRead).Status = accessDenied)

    let rd = readMountedFile sApp hRead.Handle 0L 100
    check "read granted file bytes" (rd.Status = success && ofBytes rd.Data = "quarterly-numbers")
    check "write on RO handle denied" ((writeMountedFile sApp hRead.Handle 0L (toBytes "hack")).Status = accessDenied)

    // GetSaveFileName creates ONLY the chosen target file path.
    let gSave = expectCapOk "powerboxSaveFile" (powerboxSaveFile l sApp vfsRW "docs/saved.txt" @"\??\Powerbox\saved.txt")
    let hSave = openMountedFile sApp @"\??\Powerbox\saved.txt" NtVfsBridge.OpenReadWrite
    check "open save target RW" (hSave.Status = success)
    let wr = writeMountedFile sApp hSave.Handle 0L (toBytes "saved-by-powerbox")
    check "write save target" (wr.Status = success && wr.BytesWritten = 17)
    let rdSave = readMountedFile sApp hSave.Handle 0L 64
    check "read back save target" (rdSave.Status = success && ofBytes rdSave.Data = "saved-by-powerbox")
    // Verify backing store holds exact written bytes and secret key untouched.
    check "backing store has saved.txt" (VfsScope.read vfsRW "docs/saved.txt" = VfsScope.Ok (toBytes "saved-by-powerbox"))
    check "secret key untouched" (VfsScope.read vfsRW "docs/private.key" = VfsScope.Ok (toBytes "SUPER-SECRET-KEY"))

    // Revoking Powerbox FileGrant immediately invalidates open handle.
    revokeFileGrant gOpen
    check "read after FileGrant revoke denied" ((readMountedFile sApp hRead.Handle 0L 64).Status = accessDenied)
    check "reopen after FileGrant revoke denied" ((openMountedFile sApp @"\??\Powerbox\report.txt" NtVfsBridge.OpenRead).Status = accessDenied)

    // Revoking parent VfsScope.Grant immediately invalidates gSave open handle too!
    VfsScope.revoke vfsRW
    check "read after VfsScope revoke denied" ((readMountedFile sApp hSave.Handle 0L 64).Status = accessDenied)
    check "write after VfsScope revoke denied" ((writeMountedFile sApp hSave.Handle 0L (toBytes "nope")).Status = accessDenied)
    ignore gSave

    retireSession sApp success
    retireSession sOther success

// ---------------------------------------------------------------------------
// Run all suites + bootProbe ()
// ---------------------------------------------------------------------------
testNamespaces ()
testJobObjects ()
testCapDevices ()
testPowerbox ()
let probeOk = bootProbe ()
check "bootProbe () returned true" probeOk

printfn "=== test_nt_caps.fsx: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
