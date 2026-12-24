#load "../os/units.fs"
#load "../os/cap_rpc.fs"
#load "../os/net_cap.fs"
#load "../user/nt/status.fs"
#load "../user/nt/objects.fs"
#load "../os/vfs_scope.fs"
#load "../user/nt/nt_vfs_bridge.fs"
#load "../os/user_process.fs"
#load "../user/nt/nt_cap_bridge.fs"
#load "../user/nt/SystemNtSvc.fs"

open NtStatus
open NtCapBridge
open SystemNtSvc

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
        failwithf "FAIL: %s (unexpected Error: %s)" name e

let expectErr name res =
    match res with
    | Error _ -> passed <- passed + 1
    | Ok v ->
        failed <- failed + 1
        printfn "FAIL: %s (expected Error, got Ok %A)" name v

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
            if dirs.Contains p then VfsScope.Ok ({ Kind = VfsScope.Dir; Size = 0L } : VfsScope.Stat)
            elif files.ContainsKey p then VfsScope.Ok ({ Kind = VfsScope.File; Size = int64 files.[p].Length } : VfsScope.Stat)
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

let makeMockNet () =
    let closedIds = ResizeArray<int64>()
    let sentLog = ResizeArray<int64 * string>()
    let mutable nextId = 100L
    let mutable closeAllCount = 0
    let backend : NetCap.NetBackend = {
        TcpListen = fun port ->
            if port < 1 || port > 65535 then NetCap.Err 3
            else
                let id = nextId
                nextId <- nextId + 1L
                NetCap.Ok id
        TcpAccept = fun _ -> NetCap.Ok None
        TcpRecv = fun _ maxLen ->
            let msg = "HTTP/1.0 200 OK"
            let raw = toBytes msg
            let take = min maxLen raw.Length
            NetCap.Ok (Some (Array.sub raw 0 take))
        TcpSend = fun id data ->
            sentLog.Add (id, ofBytes data)
            NetCap.Ok data.Length
        TcpClose = fun id -> closedIds.Add id
        TcpPoll = fun _ mask -> mask &&& (NetCap.pollIn ||| NetCap.pollOut)
        Status = fun () ->
            NetCap.Ok {
                LocalIp = 0x0A00020Fu
                GatewayIp = 0x0A000202u
                Configured = true
                LinkMbps = 1000
            }
        CloseAll = fun () -> closeAllCount <- closeAllCount + 1
    }
    backend, closedIds, sentLog, (fun () -> closeAllCount)

// ---------------------------------------------------------------------------
// 1. System NT 2-app isolation & explicit attenuated event sharing
// ---------------------------------------------------------------------------
let testSystemNtIsolation () =
    printfn "--- Test 1: System NT 2-App Isolation & SharedEventGrant ---"
    let mgr = createManager "sha256:sys-ro-digest-1" 128 64
    let specA = { Name = "notepad"; Subsystem = Win32GuiSubsystem; PageBudget = 20; ThreadBudget = 4 }
    let specB = { Name = "cli"; Subsystem = NativeSubsystem; PageBudget = 16; ThreadBudget = 2 }

    let sidA = expectOk "launch app A" (launchApp mgr 0 specA noGrants)
    let sidB = expectOk "launch app B" (launchApp mgr 0 specB noGrants)
    let sA = (tryGetCapSession mgr sidA).Value
    let sB = (tryGetCapSession mgr sidB).Value

    check "distinct namespaces" (namespaceId sA <> namespaceId sB)
    let evA = createLocalEvent sA "PrivateMutex" eventRights true false
    check "create local event in A" (evA.Status = success)
    check "B cannot see A local event" ((openLocalEvent sB "PrivateMutex" synchronize).Status = nameNotFound)

    // B can create same name independently without colliding or signaling A
    let evB = createLocalEvent sB "PrivateMutex" eventRights true false
    check "create same-name local event in B" (evB.Status = success)
    check "set B event" (setLocalEvent sB evB.Handle = success)
    check "A remains unsignaled" (pollLocalEvent sA evA.Handle = timeout)

    // Cross-session sharing denied until explicitly mounted via shareEvent
    check "shared event absent before mount" ((openSharedEvent sB "SyncBus" synchronize).Status = nameNotFound)
    let (srcG, dstG) = expectOk "shareEvent within System NT" (shareEvent mgr sidA sidB "SyncBus" synchronize)
    let hA = openSharedEvent sA "SyncBus" eventRights
    let hB = openSharedEvent sB "SyncBus" synchronize
    let hBEsc = openSharedEvent sB "SyncBus" modify
    check "A opens full shared event" (hA.Status = success)
    check "B opens attenuated sync" (hB.Status = success)
    check "B denied modify escalation" (hBEsc.Status = accessDenied)
    check "B cannot set event" (setSharedEvent sB hB.Handle = accessDenied)
    check "A signals shared event" (setSharedEvent sA hA.Handle = success)
    check "B observes signal" (pollSharedEvent sB hB.Handle = success)

    // Live revocation cuts off B without disturbing A
    revokeSharedEventGrant dstG
    check "B revoked live" (pollSharedEvent sB hB.Handle = accessDenied)
    check "A remains live" (pollSharedEvent sA hA.Handle = success)
    revokeSharedEventCore srcG
    check "A revoked after core revoke" (pollSharedEvent sA hA.Handle = accessDenied)

    check "terminate A recovers budget" (terminateApp mgr sidA)
    check "terminate B recovers budget" (terminateApp mgr sidB)
    check "double terminate returns false" (not (terminateApp mgr sidA))
    let st = statusSnapshot mgr
    check "zero pages used after terminate" (st.TotalPagesUsed = 0 && st.SystemSessions = 0)

// ---------------------------------------------------------------------------
// 2. Deny-by-default \Device\RbtCap\* services + NetBackend + live revocation
// ---------------------------------------------------------------------------
let testVirtualDevices () =
    printfn "--- Test 2: \\Device\\RbtCap\\* Service Grants & Net/1 Backend ---"
    let mgr = createManager "sha256:sys-ro-digest-1" 128 64
    let (netBackend, closedIds, sentLog, closeAllCount) = makeMockNet ()
    let logs = ResizeArray<string>()
    let clipState = createClipboardState ()
    let devRW = (int rightRead ||| int rightWrite ||| int rightIoctl) * 1<access>
    let devRI = (int rightRead ||| int rightIoctl) * 1<access>
    let devWI = (int rightWrite ||| int rightIoctl) * 1<access>

    let fullGrants = {
        NetBackend = Some netBackend
        LogSink = Some (fun s -> logs.Add s)
        FontCatalog = Some (fontsService [| "Inter"; "JetBrains Mono" |])
        Clipboard = Some (clipboardService clipState)
        Packages = Some (packagesService [| "rbt-shell"; "rbt-notes" |])
    }
    let sidFull = expectOk "launch full" (launchApp mgr 0 { Name = "full"; Subsystem = Win32GuiSubsystem; PageBudget = 20; ThreadBudget = 4 } fullGrants)
    let sidBare = expectOk "launch bare" (launchApp mgr 0 { Name = "bare"; Subsystem = NativeSubsystem; PageBudget = 16; ThreadBudget = 2 } noGrants)
    let sFull = (tryGetCapSession mgr sidFull).Value
    let sBare = (tryGetCapSession mgr sidBare).Value

    // Bare app denied every single virtual device
    check "bare denied Net" ((openDevice sBare @"\Device\RbtCap\Net" devRW).Status = accessDenied)
    check "bare denied Log" ((openDevice sBare @"\Device\RbtCap\Log" devWI).Status = accessDenied)
    check "bare denied Fonts" ((openDevice sBare @"\Device\RbtCap\Fonts" devRI).Status = accessDenied)
    check "bare denied Packages" ((openDevice sBare @"\Device\RbtCap\Packages" devRI).Status = accessDenied)
    check "bare denied Clipboard" ((openDevice sBare @"\Device\RbtCap\Clipboard" devRW).Status = accessDenied)
    check "bare denied PhysicalMemory" ((openDevice sBare @"\Device\PhysicalMemory" rightRead).Status = statusObjectNameInvalid)

    // Net device backed by NetCap.NetBackend
    let hNet = openDevice sFull @"\Device\RbtCap\Net" devRW
    check "open Net" (hNet.Status = success)
    let nDesc = ioControl sFull hNet.Handle netIoctlDescribe [||]
    check "Net describe" (nDesc.Status = success && ofBytes nDesc.Data = "Net/1")
    let nStat = ioControl sFull hNet.Handle netIoctlStatus [||]
    check "Net status" (nStat.Status = success && (ofBytes nStat.Data).Contains("configured=1") && (ofBytes nStat.Data).Contains("mbps=1000"))
    let nBadPort = ioControl sFull hNet.Handle netIoctlListen (toBytes "70000")
    check "Net rejects out-of-range port" (nBadPort.Status = invalidParameter)
    let nListen = ioControl sFull hNet.Handle netIoctlListen (toBytes "8080")
    check "Net listen 8080" (nListen.Status = success)
    let sockH = ofBytes nListen.Data
    let nSend = ioControl sFull hNet.Handle netIoctlSend (toBytes (sockH + ":GET /"))
    check "Net send" (nSend.Status = success && ofBytes nSend.Data = "5" && sentLog.Count = 1)
    let nRecv = ioControl sFull hNet.Handle netIoctlRecv (toBytes (sockH + ":8"))
    check "Net recv bounded" (nRecv.Status = success && ofBytes nRecv.Data = "HTTP/1.0")
    let nPoll = ioControl sFull hNet.Handle netIoctlPoll (toBytes (sockH + ":5"))
    check "Net poll" (nPoll.Status = success && ofBytes nPoll.Data = "5")
    let nBadIoctl = ioControl sFull hNet.Handle 99 [||]
    check "Net rejects unknown IOCTL" (nBadIoctl.Status = accessDenied)
    let nBadSock = ioControl sFull hNet.Handle netIoctlClose (toBytes "99999")
    check "Net rejects foreign socket close" (nBadSock.Status = invalidHandle)

    // Explicit live revocation closes tracked sockets and blocks further IOCTLs
    check "live revoke Net" (revokeDevice mgr sidFull "Net")
    check "Net CloseAll invoked" (closeAllCount () = 1)
    check "Net tracked socket closed" (closedIds.Count = 1 && closedIds.[0] = 100L)
    check "Net status denied after revoke" ((ioControl sFull hNet.Handle netIoctlStatus [||]).Status = accessDenied)
    check "reopen Net denied after revoke" ((openDevice sFull @"\Device\RbtCap\Net" devRW).Status = accessDenied)

    // Log, Fonts, Packages, Clipboard
    let hLog = openDevice sFull @"\Device\RbtCap\Log" devWI
    check "Log write" (hLog.Status = success && (ioControl sFull hLog.Handle logIoctlWrite (toBytes "hello-nt")).Status = success && logs.Count = 1 && logs.[0] = "hello-nt")
    let hFonts = openDevice sFull @"\Device\RbtCap\Fonts" devRI
    check "Fonts list" (hFonts.Status = success && ofBytes (ioControl sFull hFonts.Handle 1 [||]).Data = "Inter|JetBrains Mono")
    let hPkgs = openDevice sFull @"\Device\RbtCap\Packages" devRI
    check "Packages query hit" (hPkgs.Status = success && ofBytes (ioControl sFull hPkgs.Handle 2 (toBytes "rbt-notes")).Data = "ok:rbt-notes")
    check "Packages query miss" ((ioControl sFull hPkgs.Handle 2 (toBytes "evil-pkg")).Status = statusNotFound)
    let hClip = openDevice sFull @"\Device\RbtCap\Clipboard" devRW
    check "Clipboard write/read" (hClip.Status = success && (ioControl sFull hClip.Handle 2 (toBytes "clip-val")).Status = success && ofBytes (ioControl sFull hClip.Handle 1 [||]).Data = "clip-val")

    check "cleanup devices test" (resetSystem mgr)

// ---------------------------------------------------------------------------
// 3. Powerbox VfsScope single-file grant injection & live revocation
// ---------------------------------------------------------------------------
let testPowerbox () =
    printfn "--- Test 3: Powerbox VfsScope Grants ---"
    let mgr = createManager "sha256:sys-ro-digest-1" 128 64
    let store = makeMemoryBackingStore ()
    let prov = VfsScope.createProvider store
    let vfsRoot =
        match VfsScope.issueRootGrant prov 1L "" VfsScope.ReadWrite 8192L 16 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "issueRootGrant failed: %A" e
    VfsScope.mkdir vfsRoot "work" |> ignore
    VfsScope.write vfsRoot "work/notes.txt" (toBytes "user-chosen") |> ignore
    VfsScope.write vfsRoot "work/secret.key" (toBytes "DO-NOT-READ") |> ignore

    let sid = expectOk "launch editor" (launchApp mgr 0 { Name = "editor"; Subsystem = Win32GuiSubsystem; PageBudget = 16; ThreadBudget = 2 } noGrants)
    let sApp = (tryGetCapSession mgr sid).Value

    expectErr "reject traversal path" (powerboxGrantFile mgr sid vfsRoot "work/../work/notes.txt" @"\??\Powerbox\bad.txt" false)
    expectErr "reject drive letter path" (powerboxGrantFile mgr sid vfsRoot @"C:\work\notes.txt" @"\??\Powerbox\bad2.txt" false)
    expectErr "reject directory grant" (powerboxGrantFile mgr sid vfsRoot "work" @"\??\Powerbox\dir" false)
    check "ambient C: denied" ((openMountedFile sApp @"C:\work\secret.key" NtVfsBridge.OpenRead).Status = accessDenied)

    let fg = expectOk "powerboxGrantFile RO" (powerboxGrantFile mgr sid vfsRoot "work/notes.txt" @"\??\Powerbox\notes.txt" false)
    let h = openMountedFile sApp @"\??\Powerbox\notes.txt" NtVfsBridge.OpenRead
    check "open granted file" (h.Status = success)
    check "cannot open RO as RW" ((openMountedFile sApp @"\??\Powerbox\notes.txt" NtVfsBridge.OpenReadWrite).Status = accessDenied)
    check "sibling secret denied" ((openMountedFile sApp @"\??\Powerbox\secret.key" NtVfsBridge.OpenRead).Status = accessDenied)
    let rd = readMountedFile sApp h.Handle 0L 64
    check "read exact bytes" (rd.Status = success && ofBytes rd.Data = "user-chosen")

    revokeFileGrant fg
    check "read denied after live revoke" ((readMountedFile sApp h.Handle 0L 64).Status = accessDenied)
    check "reopen denied after live revoke" ((openMountedFile sApp @"\??\Powerbox\notes.txt" NtVfsBridge.OpenRead).Status = accessDenied)

    // Save file target
    let fgSave = expectOk "powerboxSaveFile" (powerboxSaveFile mgr sid vfsRoot "work/out.txt" @"\??\Powerbox\out.txt")
    let hS = openMountedFile sApp @"\??\Powerbox\out.txt" NtVfsBridge.OpenReadWrite
    check "write save target" (hS.Status = success && (writeMountedFile sApp hS.Handle 0L (toBytes "saved!")).Status = success)
    check "backing store updated" (VfsScope.read vfsRoot "work/out.txt" = VfsScope.Ok (toBytes "saved!"))
    revokeFileGrant fgSave
    check "save revoked live" ((writeMountedFile sApp hS.Handle 0L (toBytes "x")).Status = accessDenied)

    check "cleanup powerbox test" (resetSystem mgr)

// ---------------------------------------------------------------------------
// 4. Ephemeral NT isolation, cross-instance rejection, stateless resetSystem
// ---------------------------------------------------------------------------
let testEphemeralAndReset () =
    printfn "--- Test 4: Ephemeral NT Isolation & Stateless resetSystem ---"
    let mgr = createManager "sha256:immutable-sys-img" 64 32
    let sidSys1 = expectOk "sys app 1" (launchApp mgr 0 { Name = "sys1"; Subsystem = NativeSubsystem; PageBudget = 24; ThreadBudget = 4 } noGrants)
    let sidSys2 = expectOk "sys app 2" (launchApp mgr 0 { Name = "sys2"; Subsystem = Win32GuiSubsystem; PageBudget = 20; ThreadBudget = 4 } noGrants)
    expectErr "system quota exceeded" (launchApp mgr 0 { Name = "too-big"; Subsystem = NativeSubsystem; PageBudget = 25; ThreadBudget = 2 } noGrants)

    let eph1 = expectOk "spawn eph1" (spawnEphemeral mgr "eph1" 32 8)
    let eph2 = expectOk "spawn eph2" (spawnEphemeral mgr "eph2" 32 8)
    let sidE1 = expectOk "launch eph1 app" (launchApp mgr eph1 { Name = "untrusted1"; Subsystem = Win32GuiSubsystem; PageBudget = 16; ThreadBudget = 2 } noGrants)
    let sidE2 = expectOk "launch eph2 app" (launchApp mgr eph2 { Name = "untrusted2"; Subsystem = NativeSubsystem; PageBudget = 12; ThreadBudget = 2 } noGrants)

    // Cross-instance shareEvent MUST be rejected in every combination
    expectErr "reject System <-> Ephemeral1" (shareEvent mgr sidSys1 sidE1 "Cross" synchronize)
    expectErr "reject Ephemeral1 <-> System" (shareEvent mgr sidE1 sidSys2 "Cross" synchronize)
    expectErr "reject Ephemeral1 <-> Ephemeral2" (shareEvent mgr sidE1 sidE2 "Cross" synchronize)

    // Cannot kill System NT via killEphemeral
    check "killEphemeral(0) rejected" (not (killEphemeral mgr 0))

    // Stateless resetSystem wipes all System NT sessions, bumps generation, preserves Ephemerals
    let gen0 = mgr.SystemGeneration
    check "resetSystem succeeds with 100% recovery" (resetSystem mgr)
    let st = statusSnapshot mgr
    check "system generation bumped" (st.SystemGeneration = gen0 + 1)
    check "system sessions wiped" (st.SystemSessions = 0 && (tryGetCapSession mgr sidSys1).IsNone && (tryGetCapSession mgr sidSys2).IsNone)
    check "system image digest preserved" (mgr.System.SystemImageDigest = "sha256:immutable-sys-img")
    check "ephemerals untouched" (st.EphemeralCount = 2 && (tryGetCapSession mgr sidE1).IsSome && (tryGetCapSession mgr sidE2).IsSome)
    check "total pages reflects only ephemerals" (st.TotalPagesUsed = 28)

    // Fresh System NT accepts full original budget again
    let sidFresh = expectOk "fresh sys app full budget" (launchApp mgr 0 { Name = "fresh"; Subsystem = NativeSubsystem; PageBudget = 64; ThreadBudget = 8 } noGrants)
    check "kill fresh" (terminateApp mgr sidFresh)

    // Ephemeral limit enforcement
    let mutable extraIds = []
    for k = 3 to maxEphemeral do
        let id = expectOk (sprintf "spawn eph%d" k) (spawnEphemeral mgr (sprintf "eph%d" k) 8 2)
        extraIds <- id :: extraIds
    expectErr "maxEphemeral enforced" (spawnEphemeral mgr "eph-overflow" 8 2)

    check "kill eph1" (killEphemeral mgr eph1)
    check "kill eph2" (killEphemeral mgr eph2)
    for id in extraIds do
        check (sprintf "kill eph id %d" id) (killEphemeral mgr id)

    let stEnd = statusSnapshot mgr
    check "100% total budget conserved" (stEnd.TotalPagesUsed = 0 && stEnd.EphemeralCount = 0 && stEnd.SystemSessions = 0 && stEnd.Stateless)

// ---------------------------------------------------------------------------
// 5. CapRpc "SystemNt/1" dispatch + RVal1 wire roundtrip
// ---------------------------------------------------------------------------
let testCapRpcSurface () =
    printfn "--- Test 5: CapRpc SystemNt/1 Service ---"
    let mgr = createManager "sha256:sys-ro-digest-1" 128 64
    let g () = noGrants

    check "describe interface name" (dispatchRVal mgr g 0 (CapRpc.RWord -1L) = CapRpc.RText "SystemNt/1")
    check "describe method count = 7" (match dispatchRVal mgr g 0 (CapRpc.RWord 7L) with CapRpc.RError _ -> true | _ -> false)

    // Method 3: launch_app
    let sid1 =
        match dispatchRVal mgr g 3 (CapRpc.RText "calc|win32|16") with
        | CapRpc.RWord id -> int id
        | other -> failwithf "unexpected launch_app result: %A" other
    let sid2 =
        match dispatchRVal mgr g 3 (CapRpc.RText "tool|native|8") with
        | CapRpc.RWord id -> int id
        | other -> failwithf "unexpected launch_app result: %A" other
    check "launch_app rejects bad subsystem" (match dispatchRVal mgr g 3 (CapRpc.RText "x|dos|8") with CapRpc.RError _ -> true | _ -> false)
    check "launch_app rejects bad format" (match dispatchRVal mgr g 3 (CapRpc.RText "bad") with CapRpc.RError _ -> true | _ -> false)

    // Method 4: launch_ephemeral
    let ephId =
        match dispatchRVal mgr g 4 (CapRpc.RText "tmpvm|32") with
        | CapRpc.RWord id -> int id
        | other -> failwithf "unexpected launch_ephemeral result: %A" other

    // Method 2: status + RVal1 roundtrip
    let stVal = dispatchRVal mgr g 2 CapRpc.REmpty
    match CapRpc.encodeRVal1 stVal with
    | Error e -> failwithf "encodeRVal1 failed: %s" e
    | Ok bytes ->
        match CapRpc.decodeRVal1 bytes with
        | Error e -> failwithf "decodeRVal1 failed: %s" e
        | Ok decoded ->
            check "status RVal1 roundtrip exact" (decoded = stVal)
    match stVal with
    | CapRpc.RRecord fields ->
        check "status has 6 fields" (fields.Length = 6)
        check "status system_active = true" (fields.[0] = ("system_active", CapRpc.RBool true))
        check "status system_sessions = 2" (fields.[1] = ("system_sessions", CapRpc.RWord 2L))
        check "status ephemeral_count = 1" (fields.[2] = ("ephemeral_count", CapRpc.RWord 1L))
        check "status total_pages_used = 24" (fields.[3] = ("total_pages_used", CapRpc.RWord 24L))
        check "status stateless = true" (fields.[4] = ("stateless", CapRpc.RBool true))
        check "status system_generation = 1" (fields.[5] = ("system_generation", CapRpc.RWord 1L))
    | _ -> check "status returned RRecord" false

    // Method 5: list_sessions
    match dispatchRVal mgr g 5 CapRpc.REmpty with
    | CapRpc.RList items -> check "list_sessions count = 2" (items.Length = 2)
    | _ -> check "list_sessions returned RList" false

    // Method 6: kill_session
    check "kill_session sid1" (dispatchRVal mgr g 6 (CapRpc.RWord (int64 sid1)) = CapRpc.REmpty)
    check "kill_session unknown fails" (match dispatchRVal mgr g 6 (CapRpc.RWord 99999L) with CapRpc.RError _ -> true | _ -> false)

    // Method 7: kill_ephemeral
    check "kill_ephemeral" (dispatchRVal mgr g 7 (CapRpc.RWord (int64 ephId)) = CapRpc.REmpty)
    check "kill_ephemeral(0) denied" (match dispatchRVal mgr g 7 (CapRpc.RWord 0L) with CapRpc.RError _ -> true | _ -> false)

    // Method 8: reset_system
    check "reset_system" (dispatchRVal mgr g 8 CapRpc.REmpty = CapRpc.REmpty)
    let stAfter = statusSnapshot mgr
    check "after reset: 0 sessions, 0 pages, gen 2" (stAfter.SystemSessions = 0 && stAfter.TotalPagesUsed = 0 && stAfter.SystemGeneration = 2)
    ignore sid2

// ---------------------------------------------------------------------------
// Run all suites + bootProbe ()
// ---------------------------------------------------------------------------
testSystemNtIsolation ()
testVirtualDevices ()
testPowerbox ()
testEphemeralAndReset ()
testCapRpcSurface ()
let probeOk = bootProbe ()
check "SystemNtSvc.bootProbe () returned true" probeOk

printfn "=== test_system_nt.fsx: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
