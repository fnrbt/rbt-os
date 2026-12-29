#load "../os/units.fs"
#load "../os/cap_rpc.fs"
#load "../services/network/net_cap.fs"
#load "../user/nt/status.fs"
#load "../user/nt/objects.fs"
#load "../lib/storage/VfsScope.fs"
#load "../lib/protocols/Powerbox.fs"
#load "../services/storage/PowerboxService.fs"
#load "../user/nt/nt_vfs_bridge.fs"
#load "../os/user_process.fs"
#load "../user/nt/nt_cap_bridge.fs"
#load "../user/nt/NtRootlessSurface.fs"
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
    let prov = VfsScope.createMemProvider ()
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

    // Save target: write-only, and absent from the provider until close succeeds
    let outPath = @"\??\Powerbox\out.txt"
    expectOk "powerboxSaveFile" (powerboxSaveFile mgr sid vfsRoot "work/out.txt" outPath) |> ignore
    check "save target denies reads" ((openMountedFile sApp outPath NtVfsBridge.OpenRead).Status = accessDenied)
    check "save target denies read/write" ((openMountedFile sApp outPath NtVfsBridge.OpenReadWrite).Status = accessDenied)
    let hS = openMountedFile sApp outPath NtVfsBridge.OpenWriteTruncate
    check "write save target" (hS.Status = success && (writeMountedFile sApp hS.Handle 0L (toBytes "saved!")).Status = success)
    check "save target denies readback" ((readMountedFile sApp hS.Handle 0L 64).Status = accessDenied)
    check "save absent before close" (VfsScope.read vfsRoot "work/out.txt" = VfsScope.Err VfsScope.NotFound)
    check "close publishes save" (closeMountedFile sApp hS.Handle = success)
    check "backing store updated" (VfsScope.read vfsRoot "work/out.txt" = VfsScope.Ok (toBytes "saved!"))

    // A separate save, revoked while its write is still staged
    let latePath = @"\??\Powerbox\late.txt"
    let fgLate = expectOk "outstanding powerboxSaveFile" (powerboxSaveFile mgr sid vfsRoot "work/late.txt" latePath)
    let hL = openMountedFile sApp latePath NtVfsBridge.OpenWriteTruncate
    check "outstanding save staged" (hL.Status = success && (writeMountedFile sApp hL.Handle 0L (toBytes "partial")).Status = success)
    revokeFileGrant fgLate
    check "save revoked live" ((writeMountedFile sApp hL.Handle 0L (toBytes "x")).Status = accessDenied)
    check "close after revoke fails" (closeMountedFile sApp hL.Handle <> success)
    check "revoked save never committed" (VfsScope.read vfsRoot "work/late.txt" = VfsScope.Err VfsScope.NotFound)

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
// 6. Rootless NT Window Manager & NtRootless/1 CapRpc bridge
// ---------------------------------------------------------------------------
let makeSpyBacking () =
    let live = System.Collections.Generic.HashSet<int64>()
    let destroyed = System.Collections.Generic.Dictionary<int64, int>()
    let mutable nextId = 1L
    let mutable allocCount = 0
    let mutable presentCount = 0
    let mutable resizeCount = 0
    let mutable destroyCount = 0
    let backing : NtRootlessSurface.SurfaceBacking = {
        Alloc = fun w h ->
            if w <= 0 || w > NtRootlessSurface.maxDisplayW || h <= 0 || h > NtRootlessSurface.maxDisplayH then 0L
            else
                let id = nextId
                nextId <- nextId + 1L
                live.Add id |> ignore
                allocCount <- allocCount + 1
                id
        Present = fun id dx dy dw dh ->
            if not (live.Contains id) || dx < 0 || dy < 0 || dw <= 0 || dh <= 0 then false
            else
                presentCount <- presentCount + 1
                true
        Resize = fun id w h ->
            if not (live.Contains id) || w <= 0 || w > NtRootlessSurface.maxDisplayW || h <= 0 || h > NtRootlessSurface.maxDisplayH then 0L
            else
                live.Remove id |> ignore
                let newId = nextId
                nextId <- nextId + 1L
                live.Add newId |> ignore
                resizeCount <- resizeCount + 1
                newId
        Destroy = fun id ->
            destroyCount <- destroyCount + 1
            let prev = if destroyed.ContainsKey id then destroyed.[id] else 0
            destroyed.[id] <- prev + 1
            live.Remove id |> ignore
    }
    let stats () = (live.Count, allocCount, presentCount, resizeCount, destroyCount, destroyed)
    backing, stats

let expectCapOk name res =
    match res with
    | CapOk v ->
        passed <- passed + 1
        v
    | CapErr e ->
        failed <- failed + 1
        failwithf "FAIL: %s (unexpected CapErr %A)" name e

let expectCapErr name expected res =
    match res with
    | CapErr e when e = expected -> passed <- passed + 1
    | CapErr e ->
        failed <- failed + 1
        printfn "FAIL: %s (expected CapErr %A, got CapErr %A)" name expected e
    | CapOk v ->
        failed <- failed + 1
        printfn "FAIL: %s (expected CapErr %A, got CapOk %A)" name expected v

let testRootlessSurface () =
    printfn "--- Test 6: NtRootlessSurface & NtRootless/1 CapRpc ---"
    let (spy, stats) = makeSpyBacking ()
    let mgr = createManagerWithBacking "sha256:sys-ro-rootless" 128 64 spy
    let r = mgr.Rootless

    let sidA = expectOk "rootless launch A" (launchApp mgr 0 { Name = "winA"; Subsystem = Win32GuiSubsystem; PageBudget = 16; ThreadBudget = 2 } noGrants)
    let sidB = expectOk "rootless launch B" (launchApp mgr 0 { Name = "winB"; Subsystem = Win32GuiSubsystem; PageBudget = 16; ThreadBudget = 2 } noGrants)
    let ephId = expectOk "rootless spawn eph" (spawnEphemeral mgr "eph-gui" 32 8)
    let sidE = expectOk "rootless launch eph app" (launchApp mgr ephId { Name = "untrustedGui"; Subsystem = Win32GuiSubsystem; PageBudget = 16; ThreadBudget = 2 } noGrants)

    // Trust markings & same-HWND isolation across distinct sessions
    let wA = expectCapOk "create wA" (createRootlessToplevel mgr sidA 0x1001L NtRootlessSurface.TopLevel 100 200 800 600)
    let wB = expectCapOk "create wB same hwnd" (createRootlessToplevel mgr sidB 0x1001L NtRootlessSurface.TopLevel 400 300 640 480)
    let wE = expectCapOk "create wE ephemeral" (createRootlessToplevel mgr sidE 0x1001L NtRootlessSurface.Dialog 50 60 500 400)
    check "wA marking SYSTEM NT" (wA.Marking = NtRootlessSurface.systemNtMarking && wA.Marking.Label = "SYSTEM NT" && wA.Marking.BorderRgb = 0x2E7CF6u && wA.Marking.ForceBorder)
    check "wE marking EPHEMERAL NT" (wE.Marking = NtRootlessSurface.ephemeralNtMarking && wE.Marking.Label = "EPHEMERAL NT" && wE.Marking.BorderRgb = 0xF59E0Bu && wE.Marking.ForceBorder)
    check "distinct surface IDs" (wA.SurfaceId <> wB.SurfaceId && wA.SurfaceId <> wE.SurfaceId && wB.SurfaceId <> wE.SurfaceId)

    // Duplicate HWND inside SAME session rejected; Popup role rejected on createToplevel; zero HWND / bad dims rejected
    expectCapErr "dup hwnd in same session" nameCollision (createRootlessToplevel mgr sidA 0x1001L NtRootlessSurface.TopLevel 0 0 100 100)
    expectCapErr "reject Popup role in createToplevel" invalidParameter (createRootlessToplevel mgr sidA 0x1002L NtRootlessSurface.Popup 0 0 100 100)
    expectCapErr "reject zero hwnd" invalidParameter (createRootlessToplevel mgr sidA 0L NtRootlessSurface.TopLevel 0 0 100 100)
    expectCapErr "reject oversize width" invalidParameter (createRootlessToplevel mgr sidA 0x1003L NtRootlessSurface.TopLevel 0 0 (NtRootlessSurface.maxDisplayW + 1) 100)

    // Owner-relative popup positioning & clamping (including overflow-safe huge offsets)
    let pA = expectCapOk "popup pA" (createRootlessPopup mgr sidA 0x2001L wA.SurfaceId 24 36 200 120)
    check "popup owner-relative coords" (pA.Role = NtRootlessSurface.Popup && pA.OwnerSurfaceId = wA.SurfaceId && pA.ScreenX = 124 && pA.ScreenY = 236 && pA.Marking = NtRootlessSurface.systemNtMarking)
    let pNeg = expectCapOk "popup negative clamp" (createRootlessPopup mgr sidA 0x2002L wA.SurfaceId -500 -500 200 120)
    check "popup clamped to origin" (pNeg.ScreenX = 0 && pNeg.ScreenY = 0)
    let pMax = expectCapOk "popup max clamp" (createRootlessPopup mgr sidA 0x2003L wA.SurfaceId System.Int32.MaxValue System.Int32.MaxValue 200 120)
    check "popup clamped to display edge" (pMax.ScreenX = NtRootlessSurface.maxDisplayW - 200 && pMax.ScreenY = NtRootlessSurface.maxDisplayH - 120)
    let pChild = expectCapOk "nested popup" (createRootlessPopup mgr sidA 0x2004L pA.SurfaceId 10 15 100 80)
    check "nested popup coords" (pChild.ScreenX = 134 && pChild.ScreenY = 251)

    // Strict per-session HWND isolation on ALL operations
    expectCapErr "cross-session createPopup" accessDenied (createRootlessPopup mgr sidB 0x9001L wA.SurfaceId 5 5 100 100)
    expectCapErr "cross-session present" accessDenied (presentRootless mgr sidB wA.SurfaceId 0 0 100 100)
    expectCapErr "cross-session configure" accessDenied (NtRootlessSurface.configure r sidB wA.SurfaceId 320 240)
    expectCapErr "cross-session setVisible" accessDenied (NtRootlessSurface.setVisible r sidB wA.SurfaceId false)
    expectCapErr "cross-session lookupByHwnd" accessDenied (NtRootlessSurface.lookupByHwnd r sidB 0x2001L)
    expectCapErr "cross-session requestClose" accessDenied (NtRootlessSurface.requestClose r sidB wA.SurfaceId)
    expectCapErr "cross-session deliverInput" accessDenied (deliverRootlessInput mgr sidB wA.SurfaceId (NtRootlessSurface.Key (65, true, 0)))
    expectCapErr "cross-session pollInput" accessDenied (pollRootlessInput mgr sidB wA.SurfaceId)
    expectCapErr "cross-session destroyWindow" accessDenied (NtRootlessSurface.destroyWindow r sidB wA.SurfaceId)
    expectCapErr "unknown hwnd returns nameNotFound" nameNotFound (NtRootlessSurface.lookupByHwnd r sidB 0xDEADBEEFL)
    let ownLookupA = expectCapOk "own lookup A on shared hwnd" (NtRootlessSurface.lookupByHwnd r sidA 0x1001L)
    let ownLookupB = expectCapOk "own lookup B on shared hwnd" (NtRootlessSurface.lookupByHwnd r sidB 0x1001L)
    check "shared hwnd resolves to respective owner" (ownLookupA.SurfaceId = wA.SurfaceId && ownLookupB.SurfaceId = wB.SurfaceId)

    // Dirty-rect present validation
    let wAPres = expectCapOk "valid dirty present" (presentRootless mgr sidA wA.SurfaceId 10 20 120 80)
    check "dirty present recorded" (wAPres.PresentCount = 1 && wAPres.LastDirtyW = 120 && wAPres.LastDirtyH = 80)
    expectCapErr "dirty present out of bounds" invalidParameter (presentRootless mgr sidA wA.SurfaceId 750 0 100 50)
    expectCapErr "dirty present zero width" invalidParameter (presentRootless mgr sidA wA.SurfaceId 0 0 0 50)

    // Visibility, configure (resizes backing + enqueues Configure), input queue + focus scoping
    let wAHid = expectCapOk "setVisible false" (NtRootlessSurface.setVisible r sidA wA.SurfaceId false)
    check "visible updated" (not wAHid.Visible)
    let wACfg = expectCapOk "configure resize" (NtRootlessSurface.configure r sidA wA.SurfaceId 900 700)
    check "configure updates dims & backing" (wACfg.Width = 900 && wACfg.Height = 700 && wACfg.BackingId <> wA.BackingId)
    let cfgEv = expectCapOk "poll configure event" (pollRootlessInput mgr sidA wA.SurfaceId)
    check "configure event received" (cfgEv = Some (NtRootlessSurface.Configure (900, 700)))

    expectCapOk "focus wB" (deliverRootlessInput mgr sidB wB.SurfaceId (NtRootlessSurface.Focus true)) |> ignore
    expectCapOk "focus wA" (deliverRootlessInput mgr sidA wA.SurfaceId (NtRootlessSurface.Focus true)) |> ignore
    expectCapOk "focus pA clears wA only" (deliverRootlessInput mgr sidA pA.SurfaceId (NtRootlessSurface.Focus true)) |> ignore
    let wAAfterFocus = expectCapOk "get wA after pA focus" (NtRootlessSurface.getWindow r sidA wA.SurfaceId)
    let wBAfterFocus = expectCapOk "get wB unaffected" (NtRootlessSurface.getWindow r sidB wB.SurfaceId)
    check "intra-session focus moves without touching sibling session" (not wAAfterFocus.Focused && wBAfterFocus.Focused)

    // Bounded input queue enforcement (maxInputQueue = 32)
    expectCapOk "drain wA focus" (pollRootlessInput mgr sidA wA.SurfaceId) |> ignore
    for i = 1 to NtRootlessSurface.maxInputQueue do
        expectCapOk (sprintf "queue push %d" i) (deliverRootlessInput mgr sidA wA.SurfaceId (NtRootlessSurface.PointerMove (i, i * 2))) |> ignore
    expectCapErr "queue overflow rejected" noResources (deliverRootlessInput mgr sidA wA.SurfaceId (NtRootlessSurface.PointerMove (99, 99)))
    let firstEv = expectCapOk "queue FIFO head" (pollRootlessInput mgr sidA wA.SurfaceId)
    check "FIFO head matches" (firstEv = Some (NtRootlessSurface.PointerMove (1, 2)))

    // CapRpc "NtRootless/1" roundtrip + encodeRVal1/decodeRVal1
    check "NtRootless/1 describe name" (NtRootlessSurface.dispatchRVal r 0 (CapRpc.RWord -1L) = CapRpc.RText "NtRootless/1")
    check "NtRootless/1 describe out of range" (match NtRootlessSurface.dispatchRVal r 0 (CapRpc.RWord 7L) with CapRpc.RError _ -> true | _ -> false)
    let rpcTop = NtRootlessSurface.dispatchRVal r 3 (CapRpc.RText (sprintf "%d|0|12345|toplevel|10|20|300|200" sidB))
    let rpcTopId =
        match rpcTop with
        | CapRpc.RRecord fields ->
            match CapRpc.encodeRVal1 rpcTop with
            | Error e -> failwithf "NtRootless encodeRVal1 failed: %s" e
            | Ok bytes ->
                match CapRpc.decodeRVal1 bytes with
                | Error e -> failwithf "NtRootless decodeRVal1 failed: %s" e
                | Ok dec -> check "NtRootless create_toplevel RVal1 roundtrip" (dec = rpcTop)
            match fields.[0] with
            | ("surface_id", CapRpc.RWord id) -> int id
            | _ -> failwithf "missing surface_id: %A" fields
        | other -> failwithf "unexpected create_toplevel rpc: %A" other
    let rpcPopup = NtRootlessSurface.dispatchRVal r 4 (CapRpc.RText (sprintf "%d|12346|%d|-5|12|80|60" sidB rpcTopId))
    let rpcPopupId =
        match rpcPopup with
        | CapRpc.RRecord fields ->
            check "rpc popup screen_x = 5" (fields.[9] = ("screen_x", CapRpc.RWord 5L))
            check "rpc popup screen_y = 32" (fields.[10] = ("screen_y", CapRpc.RWord 32L))
            match fields.[0] with ("surface_id", CapRpc.RWord id) -> int id | _ -> 0
        | other -> failwithf "unexpected create_popup rpc: %A" other
    check "rpc cross-session create_popup denied" (NtRootlessSurface.dispatchRVal r 4 (CapRpc.RText (sprintf "%d|12347|%d|0|0|10|10" sidA rpcTopId)) = CapRpc.RError 5)
    check "rpc present" (match NtRootlessSurface.dispatchRVal r 5 (CapRpc.RText (sprintf "%d|%d|0|0|40|30" sidB rpcTopId)) with CapRpc.RRecord _ -> true | _ -> false)
    check "rpc configure" (match NtRootlessSurface.dispatchRVal r 6 (CapRpc.RText (sprintf "%d|%d|320|240" sidB rpcTopId)) with CapRpc.RRecord _ -> true | _ -> false)
    check "rpc close_window" (match NtRootlessSurface.dispatchRVal r 7 (CapRpc.RText (sprintf "%d|%d" sidB rpcTopId)) with CapRpc.RRecord _ -> true | _ -> false)
    let rpcList = NtRootlessSurface.dispatchRVal r 2 (CapRpc.RWord (int64 sidB))
    match rpcList with
    | CapRpc.RList items ->
        check "rpc list_windows count = 3" (items.Length = 3)
        match CapRpc.encodeRVal1 rpcList with
        | Ok bytes -> check "rpc list_windows RVal1 roundtrip" (CapRpc.decodeRVal1 bytes = Ok rpcList)
        | Error e -> failwithf "list_windows encodeRVal1 failed: %s" e
    | _ -> check "rpc list_windows returned RList" false
    // Destroy via CapRpc cascades popup too (count = 2)
    check "rpc destroy_window cascades popup" (NtRootlessSurface.dispatchRVal r 8 (CapRpc.RText (sprintf "%d|%d" sidB rpcTopId)) = CapRpc.RWord 2L)
    expectCapErr "stale popup surfaceId fails" invalidHandle (NtRootlessSurface.getWindow r sidB rpcPopupId)
    expectCapErr "stale toplevel surfaceId fails" invalidHandle (NtRootlessSurface.getWindow r sidB rpcTopId)

    // Monotonic non-reused surface IDs after destroy
    let wB2 = expectCapOk "create after destroy" (createRootlessToplevel mgr sidB 0x1002L NtRootlessSurface.TopLevel 0 0 100 100)
    check "surface ID strictly monotonic & non-reused" (wB2.SurfaceId > rpcPopupId && wB2.SurfaceId <> rpcTopId)

    // Cascade destroy on pA destroys pA + pChild (2 windows)
    let destCount = expectCapOk "destroy popup cascade" (NtRootlessSurface.destroyWindow r sidA pA.SurfaceId)
    check "destroy popup cascaded child" (destCount = 2)
    expectCapErr "stale child fails" invalidHandle (NtRootlessSurface.getWindow r sidA pChild.SurfaceId)

    // terminateApp destroys remaining sidA windows (wA, pNeg, pMax = 3) without touching sidB or sidE
    check "terminateApp sidA" (terminateApp mgr sidA)
    check "sidA windows cleared" ((NtRootlessSurface.listWindows r sidA).Length = 0)
    check "sidB still has 2 windows" ((NtRootlessSurface.listWindows r sidB).Length = 2)
    check "sidE still has 1 window" ((NtRootlessSurface.listWindows r sidE).Length = 1)

    // resetSystem destroys sidB windows while keeping Ephemeral sidE alive
    check "resetSystem" (resetSystem mgr)
    check "sidB windows cleared by resetSystem" ((NtRootlessSurface.listWindows r sidB).Length = 0)
    check "sidE survives resetSystem" ((NtRootlessSurface.listWindows r sidE).Length = 1)

    // killEphemeral destroys sidE window -> zero live backings, every destroyed handle destroyed exactly once
    check "killEphemeral" (killEphemeral mgr ephId)
    let (liveCount, allocCount, presentCount, resizeCount, destroyCount, destroyedMap) = stats ()
    let noDoubleDestroy = destroyedMap.Values |> Seq.forall (fun c -> c = 1)
    check "zero active windows" (NtRootlessSurface.countAllWindows r = 0)
    check "zero live backing handles" (liveCount = 0)
    check "destroyCount = allocCount" (destroyCount = allocCount && allocCount > 0)
    check "presentCount = 2" (presentCount = 2)
    check "resizeCount = 2" (resizeCount = 2)
    check "every backing destroyed exactly once" noDoubleDestroy

    // Bounded maxWindows = 64 enforcement
    let sidCap = expectOk "launch cap test" (launchApp mgr 0 { Name = "capwin"; Subsystem = Win32GuiSubsystem; PageBudget = 16; ThreadBudget = 2 } noGrants)
    for k = 1 to NtRootlessSurface.maxWindows do
        expectCapOk (sprintf "fill window %d" k) (createRootlessToplevel mgr sidCap (int64 (0x5000 + k)) NtRootlessSurface.TopLevel 0 0 64 64) |> ignore
    expectCapErr "65th window rejected" noResources (createRootlessToplevel mgr sidCap 0x6000L NtRootlessSurface.TopLevel 0 0 64 64)
    check "cleanup cap test" (terminateApp mgr sidCap)
    let (liveEnd, _, _, _, _, _) = stats ()
    check "zero live backings after cap test" (liveEnd = 0)

// ---------------------------------------------------------------------------
// 7. \Device\RbtCap\Picker over the real PowerboxService
//
// Each test has its own manager, in-memory provider and desktop. Apps launch
// with noGrants; the modal callback plays the trusted user.
// ---------------------------------------------------------------------------
type PickerRig = {
    Manager: SystemNtManager
    Host: VfsScope.Grant
    Desktop: PowerboxService.Desktop
}

type PickerApp = {
    Sid: int
    Cap: CapSession
    Client: Powerbox.Client
    mutable Answer: PowerboxService.Prompt -> unit
    mutable Prompts: int
}

let hostWrite rig path (text: string) =
    match VfsScope.write rig.Host path (toBytes text) with
    | VfsScope.Ok () -> ()
    | VfsScope.Err e -> failwithf "host write %s failed: %A" path e

/// A file's text as the trusted host sees it, or None when it does not exist.
let hostText rig path =
    match VfsScope.read rig.Host path with
    | VfsScope.Ok data -> Some (ofBytes data)
    | VfsScope.Err VfsScope.NotFound -> None
    | VfsScope.Err e -> failwithf "host read %s failed: %A" path e

/// The chooser's only root is docs/, so outside.txt is beyond every prompt.
let createPickerRig () =
    let provider = VfsScope.createMemProvider ()
    let issue holder subdir =
        match VfsScope.issueRootGrant provider holder subdir VfsScope.ReadWrite 4194304L 64 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "issueRootGrant %s failed: %A" subdir e
    let host = issue 1L ""
    VfsScope.mkdir host "docs" |> ignore
    let rig = {
        Manager = createManager "sha256:sys-ro-picker" 128 64
        Host = host
        Desktop = PowerboxService.create [| ("Documents", issue 2L "docs") |]
    }
    hostWrite rig "outside.txt" "outside"
    hostWrite rig "docs/note.txt" "original"
    hostWrite rig "docs/other.txt" "other"
    rig

let pickerDevice = @"\Device\RbtCap\Picker"
let openRequest = [| 0uy; 0uy; 0uy; 0uy |]
let saveRequest = [| 1uy; 0uy; 0uy; 0uy |]

let launchPickerApp rig name =
    let sid = expectOk ("launch " + name) (launchApp rig.Manager 0 { Name = name; Subsystem = Win32GuiSubsystem; PageBudget = 8; ThreadBudget = 2 } noGrants)
    let app = {
        Sid = sid
        Cap = (tryGetCapSession rig.Manager sid).Value
        Client = PowerboxService.connect rig.Desktop name
        Answer = PowerboxService.dismiss
        Prompts = 0
    }
    check (name + ": no picker before binding") ((openDevice app.Cap pickerDevice rightIoctl).Status = accessDenied)
    app

let bindPicker rig app editOpen =
    bindPowerboxPicker rig.Manager app.Sid app.Client editOpen (fun () ->
        match PowerboxService.next rig.Desktop with
        | Some prompt ->
            app.Prompts <- app.Prompts + 1
            app.Answer prompt
        | None -> ())

let startPickerApp rig name editOpen =
    let app = launchPickerApp rig name
    expectOk ("bind " + name) (bindPicker rig app editOpen)
    app

let requestFile app payload =
    let device = openDevice app.Cap pickerDevice rightIoctl
    let result = ioControl app.Cap device.Handle 0x222018 payload
    closeDevice app.Cap device.Handle |> ignore
    result

let checkNoAlias name (result: IoResult) =
    check name (result.Status <> success && result.Data.Length = 0)

/// Request a file, approve `path` in the chooser, and return the app's P:\ path.
let pick rig app name payload kind path replace =
    app.Answer <- fun prompt ->
        check (name + ": prompt kind") (PowerboxService.kind prompt = kind)
        // Replacement is approved for the exact version the chooser previewed.
        if replace then
            check (name + ": preview") (PowerboxService.previewReplacement prompt 0 path = VfsScope.Ok ())
        check (name + ": choice accepted") (PowerboxService.choose prompt 0 path replace = VfsScope.Ok ())
    let result = requestFile app payload
    if result.Status <> success || result.Data.Length <> 128 then
        failwithf "FAIL: %s (status %d, %d bytes)" name (int result.Status) result.Data.Length
    let text = System.Text.Encoding.Unicode.GetString result.Data
    let alias = text.TrimEnd '\000'
    check (name + ": opaque flat alias")
        (alias <> "" && alias.Length < 64 && alias.IndexOfAny [| '\000'; '\\'; '/'; ':' |] < 0
         && not (alias.Contains(System.IO.Path.GetFileNameWithoutExtension(path: string))))
    check (name + ": prompt consumed") (PowerboxService.next rig.Desktop).IsNone
    @"P:\" + alias

let pickEdit rig app name = pick rig app name openRequest Powerbox.EditDocument "note.txt" false
let pickSave rig app name path replace = pick rig app name saveRequest Powerbox.SaveAs path replace

let openPicked name app path mode =
    let opened = openMountedFile app.Cap path mode
    check (name + ": open") (opened.Status = success)
    opened.Handle

let stage name app handle offset (text: string) =
    let written = writeMountedFile app.Cap handle offset (toBytes text)
    check (name + ": staged write") (written.Status = success && written.BytesWritten = text.Length)

let testPickerRequests () =
    printfn "--- Test 7: Picker Requests, Read-Only Open & Session Isolation ---"
    let rig = createPickerRig ()
    let app = startPickerApp rig "reader" false
    let peer = startPickerApp rig "peer" false
    let bare = launchPickerApp rig "bare"
    expectErr "bind unknown session" (bindPowerboxPicker rig.Manager 9999 app.Client false ignore)
    let spare = PowerboxService.connect rig.Desktop "spare"
    expectErr "bind twice" (bindPowerboxPicker rig.Manager app.Sid spare true ignore)

    // Only an exact 4-byte 0 or 1 may prompt.
    app.Answer <- fun prompt -> PowerboxService.choose prompt 0 "note.txt" false |> ignore
    let forged = System.Text.Encoding.Unicode.GetBytes "docs\\note.txt"
    for (name, payload) in
        [ "empty", [||]
          "short", [| 0uy; 0uy; 0uy |]
          "unknown mode", [| 2uy; 0uy; 0uy; 0uy |]
          "big-endian save", [| 0uy; 0uy; 0uy; 1uy |]
          "extra byte", Array.append openRequest [| 0uy |]
          "forged path", forged
          "open with forged path", Array.append openRequest forged
          "save with forged path", Array.append saveRequest forged ] do
        checkNoAlias ("malformed request: " + name) (requestFile app payload)
    check "malformed requests never prompt" (app.Prompts = 0 && (PowerboxService.next rig.Desktop).IsNone)

    app.Answer <- PowerboxService.dismiss
    let cancelled = requestFile app openRequest
    check "cancel" (int cancelled.Status = 0xC0000120 && cancelled.Data.Length = 0 && app.Prompts = 1)

    // The chooser itself cannot leave its root.
    app.Answer <- fun prompt ->
        check "choice outside root refused" (PowerboxService.choose prompt 0 "../outside.txt" false <> VfsScope.Ok ())
        PowerboxService.dismiss prompt
    checkNoAlias "refused choice gives no alias" (requestFile app openRequest)

    let path = pick rig app "read-only open" openRequest Powerbox.OpenDocument "note.txt" false
    let first = openPicked "read-only" app path NtVfsBridge.OpenRead
    let second = openPicked "read-only NT form" app (@"\??\" + path) NtVfsBridge.OpenRead
    check "read-only bytes" (ofBytes (readMountedFile app.Cap second 0L 64).Data = "original")
    check "read-only handle denies write" ((writeMountedFile app.Cap first 0L (toBytes "X")).Status = accessDenied)
    for mode in [ NtVfsBridge.OpenReadWrite; NtVfsBridge.OpenWriteTruncate ] do
        check (sprintf "read-only grant denies %A" mode) ((openMountedFile app.Cap path mode).Status = accessDenied)
    check "read-only grant has no scratch" ((openMountedFile app.Cap (path + ".tmp") NtVfsBridge.OpenWriteTruncate).Status <> success)

    for name in
        [ path + ":stream"; path + @"\..\other.txt"; @"P:\..\outside.txt"; @"P:\"; @"P:\note.txt"
          @"P:\other.txt"; @"P:\docs\note.txt"; @"C:\docs\note.txt"; @"\\server\share\note.txt" ] do
        check ("denied: " + name) ((openMountedFile app.Cap name NtVfsBridge.OpenRead).Status = accessDenied)

    // Aliases and handles belong to one session, even when the peer has a file open.
    let peerPath = pick rig peer "peer open" openRequest Powerbox.OpenDocument "other.txt" false
    openPicked "peer" peer peerPath NtVfsBridge.OpenRead |> ignore
    check "peer cannot open the app's alias" ((openMountedFile peer.Cap path NtVfsBridge.OpenRead).Status = accessDenied)
    for handle in [ first; second ] do
        checkNoAlias "replayed file handle reads nothing" (readMountedFile peer.Cap handle 0L 64)
        check "replayed file handle cannot close" (closeMountedFile peer.Cap handle <> success)
    check "app's handle survives the replay" (ofBytes (readMountedFile app.Cap first 0L 64).Data = "original")
    let device = openDevice app.Cap pickerDevice rightIoctl
    let before = app.Prompts + peer.Prompts
    checkNoAlias "replayed picker handle" (ioControl bare.Cap device.Handle 0x222018 openRequest)
    check "replay never prompts" (app.Prompts + peer.Prompts = before)
    check "unbound app still has no picker" ((openDevice bare.Cap pickerDevice rightIoctl).Status = accessDenied)
    check "host files unchanged" (hostText rig "docs/note.txt" = Some "original" && hostText rig "docs/other.txt" = Some "other")
    check "cleanup picker requests" (resetSystem rig.Manager)

let testPickerEdit () =
    printfn "--- Test 8: Picker Edit Drafts, Conflicts & Private Scratch ---"
    let rig = createPickerRig ()
    let app = startPickerApp rig "editor" true
    let note () = hostText rig "docs/note.txt"

    // A sparse draft past 64 KiB stays private until close.
    let path = pickEdit rig app "edit"
    let h = openPicked "edit" app path NtVfsBridge.OpenReadWrite
    stage "edit head" app h 0L "O"
    stage "edit tail" app h 70000L "tail"
    check "draft keeps unedited bytes" (ofBytes (readMountedFile app.Cap h 0L 8).Data = "Original")
    check "draft gap reads as zero" (ofBytes (readMountedFile app.Cap h 69998L 6).Data = "\000\000tail")
    check "truncate draft" (truncateMountedFile app.Cap h 70002L = success)
    check "draft unpublished before close" (note () = Some "original")
    check "commit draft" (closeMountedFile app.Cap h = success)
    check "committed draft exact" (note () = Some ("Original" + System.String('\000', 69992) + "ta"))

    hostWrite rig "docs/note.txt" "original"
    let aborted = openPicked "abort" app (pickEdit rig app "abort") NtVfsBridge.OpenReadWrite
    stage "abort" app aborted 0L "DISCARD!"
    check "abort draft" (abortMountedFile app.Cap aborted = success)
    check "aborted handle is dead" (closeMountedFile app.Cap aborted <> success)
    check "aborted draft not published" (note () = Some "original")

    // A refused write poisons the draft: neither the truncation nor the prefix is published.
    let oversize = openPicked "oversize" app (pickEdit rig app "oversize") NtVfsBridge.OpenWriteTruncate
    stage "oversize prefix" app oversize 0L "prefix"
    let refused = writeMountedFile app.Cap oversize 6L (Array.create (maxCapPayloadBytes + 1) 88uy)
    check "oversize write refused" (refused.Status = invalidParameter && refused.BytesWritten = 0)
    check "poisoned draft refuses a valid write" ((writeMountedFile app.Cap oversize 6L (toBytes "x")).Status = invalidParameter)
    check "poisoned close fails" (closeMountedFile app.Cap oversize = invalidParameter)
    check "poisoned draft not published" (note () = Some "original")

    // An ordinary rewrite of the same size is still a change.
    let reader = openPicked "stale read" app (pickEdit rig app "stale read") NtVfsBridge.OpenRead
    hostWrite rig "docs/note.txt" "rewrite1"
    let stale = readMountedFile app.Cap reader 0L 64
    check "stale read reports change" (stale.Status = statusDocumentChanged && stale.Data.Length = 0)
    let editor = openPicked "stale close" app (pickEdit rig app "stale close") NtVfsBridge.OpenReadWrite
    stage "stale close" app editor 0L "APPEDIT!"
    hostWrite rig "docs/note.txt" "rewrite2"
    check "stale close conflicts" (closeMountedFile app.Cap editor = statusDocumentConflict)
    check "conflict keeps the newer bytes" (note () = Some "rewrite2")

    // Save through a private temp. The real siblings are never involved.
    hostWrite rig "docs/note.txt.tmp" "real sibling"
    let target = pickEdit rig app "replace"
    let temp = target + ".tmp"
    let other = pick rig app "replace other" openRequest Powerbox.EditDocument "other.txt" false
    let writeTemp name text finish =
        let handle = openPicked name app temp NtVfsBridge.OpenWriteTruncate
        stage name app handle 0L text
        check (name + ": finish") (finish app.Cap handle = success)
    writeTemp "aborted temp" "aborted" abortMountedFile
    check "aborted temp cannot replace" (replaceMountedFile app.Cap temp target <> success)
    writeTemp "discarded temp" "discarded" closeMountedFile
    check "discard temp" (discardMountedScratch app.Cap temp = success)
    check "discarded temp cannot replace" (replaceMountedFile app.Cap temp target <> success)
    writeTemp "temp" "replaced" closeMountedFile
    check "closed temp is only staged" (note () = Some "rewrite2")
    check "temp cannot replace another grant" (replaceMountedFile app.Cap temp other <> success)
    check "temp cannot replace a provider path" (replaceMountedFile app.Cap temp @"P:\other.txt" <> success)
    check "replace from temp" (replaceMountedFile app.Cap temp target = success)
    check "replace published" (note () = Some "replaced")
    hostWrite rig "docs/note.txt" "after"
    check "replace cannot be replayed" (replaceMountedFile app.Cap temp target <> success)
    check "replay publishes nothing" (note () = Some "after")
    check "real siblings untouched"
        (hostText rig "docs/note.txt.tmp" = Some "real sibling" && hostText rig "docs/other.txt" = Some "other")
    check "cleanup picker edit" (resetSystem rig.Manager)

let testPickerSave () =
    printfn "--- Test 9: Picker SaveAs ---"
    let rig = createPickerRig ()
    let app = startPickerApp rig "saver" false
    let openSave name path = openPicked name app path NtVfsBridge.OpenWriteTruncate

    let path = pickSave rig app "save new" "new.txt" false
    for mode in [ NtVfsBridge.OpenRead; NtVfsBridge.OpenReadWrite ] do
        check (sprintf "save denies %A" mode) ((openMountedFile app.Cap path mode).Status = accessDenied)
    let h = openSave "save new" path
    stage "save new" app h 0L "fresh"
    check "save denies readback" ((readMountedFile app.Cap h 0L 64).Status = accessDenied)
    check "save absent before close" (hostText rig "docs/new.txt" = None)
    check "commit save" (closeMountedFile app.Cap h = success)
    check "save published" (hostText rig "docs/new.txt" = Some "fresh")
    let again = openMountedFile app.Cap path NtVfsBridge.OpenWriteTruncate
    let recommitted =
        again.Status = success
        && (writeMountedFile app.Cap again.Handle 0L (toBytes "twice")).Status = success
        && closeMountedFile app.Cap again.Handle = success
    check "a save commits only once" (not recommitted && hostText rig "docs/new.txt" = Some "fresh")

    // A file that appears after the choice was never approved for replacement.
    let raced = openSave "raced save" (pickSave rig app "raced save" "raced.txt" false)
    stage "raced save" app raced 0L "app"
    hostWrite rig "docs/raced.txt" "host"
    check "raced save fails" (closeMountedFile app.Cap raced <> success)
    check "raced save keeps the host's file" (hostText rig "docs/raced.txt" = Some "host")

    app.Answer <- fun prompt ->
        check "existing file needs approval" (PowerboxService.choose prompt 0 "note.txt" false <> VfsScope.Ok ())
        PowerboxService.dismiss prompt
    checkNoAlias "unapproved replacement" (requestFile app saveRequest)

    let replacing = openSave "approved save" (pickSave rig app "approved save" "note.txt" true)
    stage "approved save" app replacing 0L "approved"
    check "approved save staged" (hostText rig "docs/note.txt" = Some "original")
    check "commit approved save" (closeMountedFile app.Cap replacing = success)
    check "approved save published" (hostText rig "docs/note.txt" = Some "approved")

    // An approval does not carry over to a version the user never saw.
    let outdated = openSave "outdated save" (pickSave rig app "outdated save" "note.txt" true)
    stage "outdated save" app outdated 0L "outdated"
    hostWrite rig "docs/note.txt" "newer!!!"
    check "outdated approval conflicts" (closeMountedFile app.Cap outdated = statusDocumentConflict)
    check "outdated approval keeps the newer bytes" (hostText rig "docs/note.txt" = Some "newer!!!")
    check "cleanup picker save" (resetSystem rig.Manager)

let testPickerRevocation () =
    printfn "--- Test 10: Picker Revocation, Unmount & Retirement ---"
    let rig = createPickerRig ()
    let note () = hostText rig "docs/note.txt"

    // Client closed while the prompt is queued.
    let queued = startPickerApp rig "queued" true
    queued.Answer <- fun prompt ->
        Powerbox.close queued.Client
        check "closed client's prompt cannot be answered" (PowerboxService.choose prompt 0 "note.txt" false <> VfsScope.Ok ())
    checkNoAlias "revoked while queued" (requestFile queued openRequest)
    check "closed client leaves no prompt" (PowerboxService.next rig.Desktop).IsNone

    // Client closed after the choice, before the app gets its alias.
    let chosen = startPickerApp rig "chosen" true
    chosen.Answer <- fun prompt ->
        check "choice before close" (PowerboxService.choose prompt 0 "note.txt" false = VfsScope.Ok ())
        Powerbox.close chosen.Client
    checkNoAlias "revoked after the choice" (requestFile chosen openRequest)

    // Client closed with one commit done and another draft open. The peer keeps its own.
    let app = startPickerApp rig "revoked" true
    let peer = startPickerApp rig "survivor" true
    let path = pickEdit rig app "revoked edit"
    let completed = openPicked "completed" app path NtVfsBridge.OpenReadWrite
    stage "completed" app completed 0L "finished"
    check "commit before revoke" (closeMountedFile app.Cap completed = success)
    let draft = openPicked "revoked draft" app (pickEdit rig app "revoked draft") NtVfsBridge.OpenReadWrite
    stage "revoked draft" app draft 0L "revoked!"
    let peerPath = pickEdit rig peer "survivor edit"
    Powerbox.close app.Client
    check "revoked read denied" ((readMountedFile app.Cap draft 0L 64).Status = accessDenied)
    check "revoked write denied" ((writeMountedFile app.Cap draft 0L (toBytes "x")).Status = accessDenied)
    check "revoked close fails" (closeMountedFile app.Cap draft <> success)
    check "revoked reopen denied" ((openMountedFile app.Cap path NtVfsBridge.OpenRead).Status = accessDenied)
    checkNoAlias "closed client cannot pick" (requestFile app openRequest)
    check "revoke keeps the commit and drops the draft" (note () = Some "finished")
    let survivor = openPicked "survivor" peer peerPath NtVfsBridge.OpenRead
    check "peer client unaffected" (ofBytes (readMountedFile peer.Cap survivor 0L 64).Data = "finished")

    // Unmounting the file drops its draft; unmounting the picker kills its handles.
    let unmounted = openPicked "unmounted" peer peerPath NtVfsBridge.OpenReadWrite
    stage "unmounted" peer unmounted 0L "unmount!"
    let device = openDevice peer.Cap pickerDevice rightIoctl
    check "unmount file" (unmountFile peer.Cap peerPath = success)
    check "unmounted write denied" ((writeMountedFile peer.Cap unmounted 0L (toBytes "x")).Status <> success)
    check "unmounted close fails" (closeMountedFile peer.Cap unmounted <> success)
    check "unmounted reopen denied" ((openMountedFile peer.Cap peerPath NtVfsBridge.OpenRead).Status = accessDenied)
    let prompts = peer.Prompts
    check "unmount picker" (unmountDevice peer.Cap "Picker" = success)
    checkNoAlias "unmounted picker" (ioControl peer.Cap device.Handle 0x222018 openRequest)
    check "unmounted picker never prompts" (peer.Prompts = prompts)

    // The app exits with a draft open, or while its own prompt is up.
    let exiting = startPickerApp rig "exiting" true
    let abandoned = openPicked "abandoned" exiting (pickEdit rig exiting "abandoned") NtVfsBridge.OpenReadWrite
    stage "abandoned" exiting abandoned 0L "abandon!"
    exiting.Answer <- fun prompt ->
        check "terminate during prompt" (terminateApp rig.Manager exiting.Sid)
        PowerboxService.choose prompt 0 "note.txt" false |> ignore
    checkNoAlias "retired during prompt" (requestFile exiting openRequest)
    check "retired close fails" (closeMountedFile exiting.Cap abandoned <> success)
    expectErr "retired session cannot be bound" (bindPicker rig exiting true)
    check "unmounted and abandoned drafts never commit" (note () = Some "finished")

    // The host remounts the picker after the choice, before the request collects it.
    let old = startPickerApp rig "remounted" true
    let oldPath = pickEdit rig old "before remount"
    let oldDraft = openPicked "before remount" old oldPath NtVfsBridge.OpenReadWrite
    stage "before remount" old oldDraft 0L "stale!!!"
    let oldDevice = openDevice old.Cap pickerDevice rightIoctl
    check "open device before remount" (oldDevice.Status = success)
    let fresh = { old with Client = PowerboxService.connect rig.Desktop "remounted"; Prompts = 0 }
    old.Answer <- fun prompt ->
        check "choice before remount" (PowerboxService.choose prompt 0 "other.txt" false = VfsScope.Ok ())
        check "unmount during prompt" (unmountDevice old.Cap "Picker" = success)
        expectOk "rebind during prompt" (bindPicker rig fresh true)
    let prompted = old.Prompts
    checkNoAlias "choice does not survive the remount" (ioControl old.Cap oldDevice.Handle 0x222018 openRequest)
    check "remount ran inside the prompt" (old.Prompts = prompted + 1)
    checkNoAlias "stale device cannot use the new picker" (ioControl old.Cap oldDevice.Handle 0x222018 openRequest)
    check "stale device never prompts" (old.Prompts = prompted + 1 && fresh.Prompts = 0)
    let freshPath = pickEdit rig fresh "after remount"
    check "old alias stays dead" ((openMountedFile old.Cap oldPath NtVfsBridge.OpenRead).Status <> success)
    check "old draft cannot commit" (closeMountedFile old.Cap oldDraft <> success && note () = Some "finished")
    let freshDraft = openPicked "after remount" fresh freshPath NtVfsBridge.OpenReadWrite
    stage "after remount" fresh freshDraft 0L "remount!"
    check "new picker commits" (closeMountedFile fresh.Cap freshDraft = success && note () = Some "remount!")
    check "cleanup picker revocation" (resetSystem rig.Manager)

// ---------------------------------------------------------------------------
// Run all suites + bootProbe ()
// ---------------------------------------------------------------------------
testSystemNtIsolation ()
testVirtualDevices ()
testPowerbox ()
testEphemeralAndReset ()
testCapRpcSurface ()
testRootlessSurface ()
testPickerRequests ()
testPickerEdit ()
testPickerSave ()
testPickerRevocation ()
let probeOk = bootProbe ()
check "SystemNtSvc.bootProbe () returned true" probeOk

printfn "=== test_system_nt.fsx: %d passed, %d failed ===" passed failed
if failed > 0 then exit 1
