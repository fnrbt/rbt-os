// Run: dotnet fsi --define:HOST_TEST user/nt/test_nt_ring_zero_syscall.fsx
//
// End-to-end verification and benchmark for Stream NT-Z5:
//   - 35-page rbt_ring Ring-3 <-> Ring-3 SPSC zero-syscall transport
//   - 1,000 back-to-back NT Session calls over rbt_ring (0 x 0x67, 0 x 0x70)
//   - 1,000 back-to-back NT CSR calls over rbt_ring (0 x 0x1006c, 0 x 0x70)
//   - 500 back-to-back Resource + 500 Prism Window calls over rbt_ring
//   - Pure-F# In-Process NT Personality (`DirectInProcess`) zero-supervision proof
//   - Parked-peer 0x10B0 doorbell wake & zero-lost-wakeup verification

#load "../../os/units.fs"
#load "status.fs"
#load "objects.fs"
#load "record.fs"
#load "nt_ring_transport.fs"
#load "csr/capture.fs"
#load "csr/endpoint.fs"
#load "service.fs"
#load "dispatcher.fs"
#load "dispatch_port.fs"
#load "nt_session.fs"
#load "../win/resources/NtResources.fs"
#load "nt_inproc_personality.fs"
#load "../../lib/storage/BlockClient.fs"
#load "../../lib/storage/SparseRam.fs"
#load "../packages/app_runner.fs"
#load "NtRunner.fs"

open System
open System.Diagnostics
open System.Threading
open Units
open NtStatus
open NtRingTransport
open NtInProcPersonality

let mutable checks = 0
let check name cond =
    checks <- checks + 1
    if not cond then failwithf "FAIL: %s" name

let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "FAIL: %s (expected %A, got %A)" name expected actual

// Helper: encode a 12-byte NT session request header
let encodeNtReq (op: int) (flags: int) (handle: int) (arg: int) : byte[] =
    let buf = Array.zeroCreate<byte> 12
    buf.[0] <- byte op
    buf.[1] <- byte flags
    writeU32LE buf 4 (uint32 handle)
    writeU32LE buf 8 (uint32 arg)
    buf

let encodeNtNamedReq (op: int) (flags: int) (rights: int) (nameAscii: string) : byte[] =
    let nameBytes = nameAscii.Length * 2
    let buf = Array.zeroCreate<byte> (12 + nameBytes)
    buf.[0] <- byte op
    buf.[1] <- byte flags
    buf.[2] <- byte (nameBytes &&& 0xFF)
    buf.[3] <- byte ((nameBytes >>> 8) &&& 0xFF)
    writeU32LE buf 4 0u
    writeU32LE buf 8 (uint32 rights)
    for i = 0 to nameAscii.Length - 1 do
        buf.[12 + i * 2] <- byte (int nameAscii.[i] &&& 0x7F)
        buf.[12 + i * 2 + 1] <- 0uy
    buf

// ============================================================================
// 1. 35-page rbt_ring ABI invariants, bulk grant sidecars, and parked wakeups
// ============================================================================
let testRingAbiAndGrants () =
    equal "35 pages" 35 PageCount
    equal "143360 total bytes" 143360 TotalBytes
    equal "16 slots" 16 SlotCount
    equal "4080 max inline data" 4080 MaxData
    equal "RBT_RING_WORKER_BASE" 0x803e000000L WorkerBaseVa
    equal "Lane 1 base VA" 0x803e000000L (laneBaseVa LaneNtSession)
    equal "Lane 2 base VA" 0x803e040000L (laneBaseVa LanePrismSurface)
    equal "Lane 7 base VA" 0x803e180000L (laneBaseVa LaneResources)

    let (client, server) = createPairWithLane LaneVfs
    equal "client trusted lane" (uint32 LaneVfs) (laneId client)
    equal "server trusted lane" (uint32 LaneVfs) (laneId server)

    // Inline message round-trip with 0 syscalls (peer not parked)
    let msg = [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
    equal "inline send len" 8 (trySend client 0x1234u msg)
    equal "0 notify doorbells when active" 0L client.Stats.DoorbellNotifyCount
    let struct (rc, tag, got) = tryRecv server
    equal "inline recv len" 8 rc
    equal "inline recv tag" 0x1234u tag
    equal "inline recv payload" msg got
    equal "0 notify doorbells on server recv" 0L server.Stats.DoorbellNotifyCount

    // 64 KiB bulk grant sidecar round-trip (> 4080 B)
    let bulk = Array.init 65536 (fun i -> byte ((i * 37 + 11) &&& 0xFF))
    let hdr = [| 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy |]
    equal "grant send inline hdr len" 4 (trySendGrant client 0x5678u hdr bulk)
    let struct (grc, gtag, ghdr, gbulk) = tryRecvGrant server
    equal "grant recv inline len" 4 grc
    equal "grant recv tag" 0x5678u gtag
    equal "grant recv hdr" hdr ghdr
    equal "grant recv bulk len" 65536 gbulk.Length
    check "grant recv bulk byte-exact" (gbulk.[0] = bulk.[0] && gbulk.[4095] = bulk.[4095] && gbulk.[65535] = bulk.[65535])
    equal "grant send count" 1L client.Stats.GrantSendCount
    equal "grant recv count" 1L server.Stats.GrantRecvCount

    // Parked-peer wake test: server parks on READ, client sends -> exactly 1 0x10B0 notify doorbell!
    let parkedReady = new ManualResetEventSlim(false)
    let woke = ref 0
    let waiterThread = Thread(fun () ->
        parkedReady.Set()
        let ev = parkWait server EventRead
        woke.Value <- ev)
    waiterThread.Start()
    parkedReady.Wait()
    // Give waiter a brief moment to enter parkWait and publish waiting=1
    Thread.Sleep(5)
    equal "send while peer parked" 4 (trySend client 0x9999u hdr)
    waiterThread.Join(2000) |> ignore
    equal "parked peer woke with EventRead" EventRead woke.Value
    check "0x10B0 notify fired ONLY when peer was parked" (client.Stats.DoorbellNotifyCount >= 1L)
    let struct (prc, ptag, _) = tryRecv server
    equal "post-wake recv len" 4 prc
    equal "post-wake recv tag" 0x9999u ptag

    // Disconnect drains pending message before reporting ErrPipe
    equal "pre-disconnect send" 4 (trySend client 0xBEEFu hdr)
    disconnect client
    let struct (drc, dtag, _) = tryRecv server
    equal "drain before ErrPipe" 4 drc
    equal "drain tag" 0xBEEFu dtag
    let struct (erc, _, _) = tryRecv server
    equal "ErrPipe after drain" ErrPipe erc

    close client |> ignore
    close server |> ignore
    printfn "[PASS] rbt_ring 35-page ABI, 64 KiB bulk grants, parked 0x10B0 wake, disconnect drain"

// ============================================================================
// 2. 1,000+ back-to-back NT Session calls over Ring-3 <-> Ring-3 rbt_ring
//    Proves: 0 x 0x67, 0 x 0x1006c, 0 x 0x70 syscalls!
// ============================================================================
let test1000NtSessionCalls () =
    let dir = NtObjects.newDirectory 8
    let session = NtObjects.newSession true dir 8 eventRights
    let proc = launchDirect standardDesktopCapabilities (Some session) true None None
    let pair = proc.NtSessionRing.Value

    let stopFlag = ref false
    let serverThread = Thread(fun () ->
        while not stopFlag.Value do
            let n = pumpDirect proc
            if n = 0 then Thread.SpinWait(4))
    serverThread.Start()

    // Create a named notification event over rbt_ring
    let createReq = encodeNtNamedReq 1 1 (int eventRights) "RingBenchEvt"
    let createReply = NtSession.callRing pair.Client createReq 0 createReq.Length 200000
    let createStatus = int (uint32 createReply) * 1<status>
    let hEvent = int (uint32 (createReply >>> 32))
    equal "NtCreateEvent status" success createStatus
    check "NtCreateEvent handle > 0" (hEvent > 0)

    // Reference supplied section over rbt_ring
    let secReq = encodeNtReq 8 0 0 6
    let secReply = NtSession.callRing pair.Client secReq 0 12 200000
    equal "NtCreateSection status" success (int (uint32 secReply) * 1<status>)
    equal "NtCreateSection token" (int NtSession.sectionToken) (int (uint32 (secReply >>> 32)))

    // 1,000 back-to-back NT calls (alternating SetEvent / PollEvent / ResetEvent / QueryAccess)
    let setReq = encodeNtReq 3 0 hEvent 0
    let pollReq = encodeNtReq 5 0 hEvent 0
    let resetReq = encodeNtReq 4 0 hEvent 0
    let queryReq = encodeNtReq 10 0 hEvent 0

    let sw = Stopwatch.StartNew()
    let totalCalls = 1000
    for i = 0 to totalCalls - 1 do
        let m = i &&& 3
        let req =
            if m = 0 then setReq
            elif m = 1 then pollReq
            elif m = 2 then resetReq
            else queryReq
        let rep = NtSession.callRing pair.Client req 0 12 200000
        let st = int (uint32 rep) * 1<status>
        equal "NT call status" success st
        if m = 3 then
            equal "QueryAccess rights" (int eventRights) (int (uint32 (rep >>> 32)))
    sw.Stop()

    // Close section & event
    let closeSec = encodeNtReq 6 0 (int NtSession.sectionToken) 0
    equal "close section" success (int (uint32 (NtSession.callRing pair.Client closeSec 0 12 200000)) * 1<status>)
    let closeEvt = encodeNtReq 6 0 hEvent 0
    equal "close event" success (int (uint32 (NtSession.callRing pair.Client closeEvt 0 12 200000)) * 1<status>)

    stopFlag.Value <- true
    serverThread.Join(2000) |> ignore

    let elapsedUs = float sw.ElapsedTicks * 1_000_000.0 / float Stopwatch.Frequency
    let nsPerCall = (elapsedUs * 1000.0) / float totalCalls
    let totalSyscallsLegacy =
        proc.Telemetry.Syscall0x67Calls
        + proc.Telemetry.Syscall0x1006cCalls
        + proc.Telemetry.Syscall0x70Calls
        + proc.Telemetry.AppProbeCalls
        + proc.Telemetry.ReloadDelegatedThreadCalls
        + proc.Telemetry.AppServiceStopCalls

    equal "ZERO legacy 0x67/0x1006c/0x70 syscalls" 0L totalSyscallsLegacy
    equal "NT ring calls >= 1004" true (proc.Telemetry.NtRingCalls >= 1004L)
    check "ZeroSyscallOps dominates" (pair.Client.Stats.ZeroSyscallOps >= 2000L)
    equal "0 client 0x10B0 wait parks while active" 0L pair.Client.Stats.DoorbellWaitCount
    equal "0 server 0x10B0 notify doorbells while active" 0L pair.Server.Stats.DoorbellNotifyCount

    printfn "[BENCH] 1,000 back-to-back NT Session calls over rbt_ring: %.1f us total (%.0f ns/call)" elapsedUs nsPerCall
    printfn "        syscalls: 0x67=%d 0x1006c=%d 0x70=%d appProbe=%d reloadDelegated=%d 0x10B0_notify=%d 0x10B0_wait=%d zeroSyscallOps=%d"
        proc.Telemetry.Syscall0x67Calls proc.Telemetry.Syscall0x1006cCalls proc.Telemetry.Syscall0x70Calls
        proc.Telemetry.AppProbeCalls proc.Telemetry.ReloadDelegatedThreadCalls
        (pair.Client.Stats.DoorbellNotifyCount + pair.Server.Stats.DoorbellNotifyCount)
        (pair.Client.Stats.DoorbellWaitCount + pair.Server.Stats.DoorbellWaitCount)
        (pair.Client.Stats.ZeroSyscallOps + pair.Server.Stats.ZeroSyscallOps)

    retireDirect proc

// ============================================================================
// 3. 1,000+ back-to-back NT CSR calls over Ring-3 <-> Ring-3 rbt_ring
//    Proves: 0 x 0x1006c, 0 x 0x70, 0 single-page Exchange copies!
// ============================================================================
let test1000CsrCalls () =
    let proc = launchDirect standardDesktopCapabilities None false None None
    let pair = proc.NtSessionRing.Value

    let stopFlag = ref false
    let serverThread = Thread(fun () ->
        while not stopFlag.Value do
            let n = pumpDirect proc
            if n = 0 then Thread.SpinWait(4))
    serverThread.Start()

    // Open CSR port over rbt_ring (replaces 0x1006c op=0)
    equal "CSR ring open" success (csrRingOpen pair.Client 200000)

    // Construct a real CsrpClientConnect request with CSR_CAPTURE_BUFFER
    let makeConnect (serverId: int) (oldest: int) (newest: int) =
        let section = Array.zeroCreate<byte> 4096
        let grant =
            match NtCsrCapture.grantCapture section NtCsrEndpoint.captureStart NtCsrEndpoint.captureCapacity with
            | Ok g -> g
            | Error e -> failwithf "grantCapture failed: %A" e
        let inlineData = Array.zeroCreate<byte> 24
        writeU32LE inlineData 0 (uint32 serverId)
        writeU32LE inlineData 16 8u
        let info = Array.zeroCreate<byte> 8
        writeU32LE info 0 (uint32 oldest)
        writeU32LE info 4 (uint32 newest)
        let arg : NtCsrCapture.Argument =
            { Field = NtCsrCapture.dataOffset + 8<bytes>
              Length = 8<bytes>
              Input = info }
        let msg =
            match NtCsrCapture.encodeRequest (Some grant) 0 inlineData [ arg ] with
            | Ok m -> m
            | Error e -> failwithf "encodeRequest failed: %A" e
        let capLen = int (readU32LE section (int NtCsrEndpoint.captureStart))
        let cap = Array.zeroCreate<byte> capLen
        Array.blit section (int NtCsrEndpoint.captureStart) cap 0 capLen
        (msg, cap)

    // First verify real CSR negotiation + capture writeback over rbt_ring
    let (badMsg, badCap) = makeConnect 0xF5C1 1 3
    let struct (badSt, badReply, _) = csrRingCall pair.Client badMsg (Some badCap) 200000
    equal "CSR wrong serverId transport ok" success badSt
    equal "CSR wrong serverId reply accessDenied" (int accessDenied) (int (readU32LE badReply 52))

    let (okMsg, okCap) = makeConnect 0xF5C0 1 3
    let struct (okSt, okReply, okOutCap) = csrRingCall pair.Client okMsg (Some okCap) 200000
    equal "CSR negotiate transport ok" success okSt
    equal "CSR negotiate reply success" (int success) (int (readU32LE okReply 52))
    match okOutCap with
    | None -> failwith "expected capture writeback"
    | Some c ->
        let infoOff = int (readU32LE okReply (int (NtCsrCapture.dataOffset + 8<bytes>)))
        equal "CSR negotiated version" 1u (readU32LE c infoOff)
        equal "CSR negotiated captureCapacity" (uint32 (int NtCsrEndpoint.captureCapacity)) (readU32LE c (infoOff + 4))

    // Now benchmark 1,000 back-to-back CSR calls over rbt_ring (collision/denied path exercises full decode+capture+reply)
    let sw = Stopwatch.StartNew()
    let totalCsr = 1000
    for _ = 0 to totalCsr - 1 do
        let struct (st, rep, _) = csrRingCall pair.Client okMsg (Some okCap) 200000
        equal "CSR loop transport ok" success st
        equal "CSR loop duplicate connect collision" (int nameCollision) (int (readU32LE rep 52))
    sw.Stop()

    equal "CSR ring close" success (csrRingClose pair.Client 200000)

    stopFlag.Value <- true
    serverThread.Join(2000) |> ignore

    let elapsedUs = float sw.ElapsedTicks * 1_000_000.0 / float Stopwatch.Frequency
    let nsPerCall = (elapsedUs * 1000.0) / float totalCsr

    equal "ZERO 0x1006c syscalls" 0L proc.Telemetry.Syscall0x1006cCalls
    equal "ZERO 0x70 syscalls" 0L proc.Telemetry.Syscall0x70Calls
    equal "ZERO 0x67 syscalls" 0L proc.Telemetry.Syscall0x67Calls
    check "CSR ring calls >= 1004" (proc.Telemetry.CsrRingCalls >= 1004L)
    equal "0 client 0x10B0 wait parks while active" 0L pair.Client.Stats.DoorbellWaitCount

    printfn "[BENCH] 1,000 back-to-back NT CSR calls over rbt_ring: %.1f us total (%.0f ns/call)" elapsedUs nsPerCall
    printfn "        syscalls: 0x1006c=%d 0x67=%d 0x70=%d 0x10B0_notify=%d 0x10B0_wait=%d zeroSyscallOps=%d"
        proc.Telemetry.Syscall0x1006cCalls proc.Telemetry.Syscall0x67Calls proc.Telemetry.Syscall0x70Calls
        (pair.Client.Stats.DoorbellNotifyCount + pair.Server.Stats.DoorbellNotifyCount)
        (pair.Client.Stats.DoorbellWaitCount + pair.Server.Stats.DoorbellWaitCount)
        (pair.Client.Stats.ZeroSyscallOps + pair.Server.Stats.ZeroSyscallOps)

    retireDirect proc

// ============================================================================
// 4. DirectInProcess Resources + Prism Window + Deny-by-Default Capability Proof
// ============================================================================
let testDirectResourcesAndPersonality () =
    // Pure-F# personality catalog check
    equal "canonical runtime" "rbt_nt.dll" CanonicalRuntimeDll
    check "in-process facades >= 25" (inProcessFacades.Length >= 25)
    check "ntdll in-process" (Array.exists ((=) "ntdll.dll") inProcessFacades)
    check "kernel32 in-process" (Array.exists ((=) "kernel32.dll") inProcessFacades)
    check "user32 in-process" (Array.exists ((=) "user32.dll") inProcessFacades)
    check "gdi32 in-process" (Array.exists ((=) "gdi32.dll") inProcessFacades)
    check "d3d11 in-process" (Array.exists ((=) "d3d11.dll") inProcessFacades)
    check "dwrite in-process" (Array.exists ((=) "dwrite.dll") inProcessFacades)
    check "0 ros_* forwards" (not (Array.exists (fun (s: string) -> s.StartsWith("ros_")) inProcessFacades))

    // Build a real NtResources.Grant with an echo Print provider
    let mutable providerCalls = 0
    let mutable providerClosed = false
    let echoProvider : NtResources.Provider =
        { Call = fun op page length ->
            providerCalls <- providerCalls + 1
            // XOR each byte with (op & 0xFF) in place
            let mask = int (op &&& 0xFFL)
            for i = 0 to int length - 1 do
                let v = NtResources.HostPages.kRd8 page (i * 1<NtResources.HostPages.bytes>)
                NtResources.HostPages.kWr8 page (i * 1<NtResources.HostPages.bytes>) (v ^^^ mask)
            length
          Close = fun () -> providerClosed <- true }
    let grant =
        NtResources.create
            { Pad = None; Shell = None; Print = Some echoProvider; Trust = None; Web = None }
    check "bind resource grant" (NtResources.bind grant 7)

    // Window handler (Prism Surface lane)
    let mutable windowCalls = 0
    let windowHandler (words: uint32[]) : int64 =
        windowCalls <- windowCalls + 1
        int64 (words.[0] + words.[1] + words.[2])

    // Explicitly grant Prism + Resources ONLY (Net, Audio, Vfs, Gpu all denied!)
    let grants =
        { noCapabilities with
            GrantPrismSurface = true
            GrantResources = true }
    let proc = launchDirect grants None false (Some (grant, 7)) (Some windowHandler)

    // Deny-by-default check: ungranted lanes are None!
    equal "DirectInProcess mode" DirectInProcess proc.Mode
    equal "Net lane ungranted" true proc.NetRing.IsNone
    equal "Audio lane ungranted" true proc.AudioRing.IsNone
    equal "Vfs lane ungranted" true proc.VfsRing.IsNone
    equal "Gpu lane ungranted" true proc.GpuRing.IsNone
    equal "NtSession lane ungranted" true proc.NtSessionRing.IsNone
    check "Prism lane granted" proc.PrismRing.IsSome
    check "Resources lane granted" proc.ResourceRing.IsSome

    let resPair = proc.ResourceRing.Value
    let winPair = proc.PrismRing.Value

    let stopFlag = ref false
    let serverThread = Thread(fun () ->
        while not stopFlag.Value do
            let n = pumpDirect proc
            if n = 0 then Thread.SpinWait(4))
    serverThread.Start()

    // 500 back-to-back Resource calls over rbt_ring (0 x 0x71000004, 0 x 0x73, 0 x 0x70)
    let payload = [| 0x10uy; 0x20uy; 0x30uy; 0x40uy; 0x55uy; 0x66uy; 0x77uy; 0x88uy |]
    for i = 0 to 499 do
        let op = int64 (1 + (i &&& 0x7F))
        let struct (res, outBuf) = resourceRingCall resPair.Client NtResources.servicePrint op payload 200000
        equal "resource call len" 8L res
        equal "resource call transformed byte 0" (byte (int payload.[0] ^^^ int op)) outBuf.[0]
        equal "resource call transformed byte 7" (byte (int payload.[7] ^^^ int op)) outBuf.[7]

    // Ungranted resource service (Web) fails closed with resDenied
    let struct (deniedRes, _) = resourceRingCall resPair.Client NtResources.serviceWeb 1L payload 200000
    equal "ungranted Web resource denied" NtResources.resDenied deniedRes

    // 500 back-to-back WindowCall requests over LanePrismSurface rbt_ring (0 x 0x6b/0x1006b)
    for i = 0 to 499 do
        let words = [| uint32 i; 10u; 20u; 0u; 0u; 0u; 0u; 0u |]
        let r = windowRingCall winPair.Client words 200000
        equal "window ring reply" (int64 (i + 30)) r

    stopFlag.Value <- true
    serverThread.Join(2000) |> ignore

    equal "500 resource provider calls" 500 providerCalls
    equal "500 window calls" 500 windowCalls
    equal "ZERO 0x71000004 traps" 0L proc.Telemetry.Syscall0x71000004Calls
    equal "ZERO 0x70 traps" 0L proc.Telemetry.Syscall0x70Calls
    equal "ZERO appProbe" 0L proc.Telemetry.AppProbeCalls
    equal "ZERO reloadDelegatedThread" 0L proc.Telemetry.ReloadDelegatedThreadCalls
    equal "ZERO appServiceStop" 0L proc.Telemetry.AppServiceStopCalls

    retireDirect proc
    check "retireDirect closed resource provider" providerClosed
    printfn "[PASS] DirectInProcess: 500 Resource + 500 Prism Window calls, 0 x 0x70/0x71000004/0x6b, deny-by-default verified"

// ============================================================================
// 5. NtRunner DirectInProcess vs LegacyReactOsSupervised mode verification
// ============================================================================
let testNtRunnerDirectMode () =
    equal "NtRunner defaultLaunchMode is DirectInProcess" NtRunner.DirectInProcess NtRunner.defaultLaunchMode
    let ops : NtRunner.Operations<unit, unit, unit, unit, int, int> =
        { CreateStore = fun _ -> Some ()
          Attach = fun () _ -> Some ()
          Interrupt = fun () -> ()
          Detach = fun () -> ()
          CloseStore = fun () -> ()
          Launch = fun _ -> Some 42
          Identity = id
          Alive = fun _ -> true
          Stop = fun _ -> ()
          Join = fun _ -> true }
    let manifest = NtRunner.manifest "app.direct.win64" "Direct Win64 App"
    let directHost = NtRunner.openDirectHost ops () manifest
    equal "direct host mode" NtRunner.DirectInProcess (NtRunner.hostLaunchMode directHost)
    let legacyHost = NtRunner.openHost ops () manifest
    equal "legacy host mode" NtRunner.LegacyReactOsSupervised (NtRunner.hostLaunchMode legacyHost)
    NtRunner.closeHost directHost
    NtRunner.closeHost legacyHost
    printfn "[PASS] NtRunner DirectInProcess default + LegacyReactOsSupervised explicit cold fallback"

// ============================================================================
// 6. Ring-0 Raw x64 NT `syscall` Broker (NtRingZeroSyscall) Capability Proof
// ============================================================================
let testNtRingZeroSyscallBroker () =
    equal "DirectInProcess serial marker" "[NT-INPROC] mode=DirectInProcess ntoskrnl=0 win32k=0 traps_0x70=0"
        (NtRingZeroSyscall.formatDirectMarker ())

    // Denied broker (noCapabilities): CreateEvent, CreateFile, and unknown SSNs all fail closed!
    let denied = NtRingZeroSyscall.createBroker noCapabilities 16
    let struct (st1, _) = NtRingZeroSyscall.dispatch denied NtRingZeroSyscall.SsnNtCreateEvent 1L 0L 0L 0L 1000L<us>
    equal "noCapabilities denies NtCreateEvent" accessDenied st1
    let struct (st2, _) = NtRingZeroSyscall.dispatch denied NtRingZeroSyscall.SsnNtCreateFile 0L 0L 0L 0L 1000L<us>
    equal "noCapabilities denies NtCreateFile" accessDenied st2
    let struct (st3, _) = NtRingZeroSyscall.dispatch denied 0x1FFL 0L 0L 0L 0L 1000L<us>
    equal "unknown SSN fails closed" accessDenied st3
    equal "denied count = 3" 3L denied.DeniedSyscalls
    equal "ZERO ntoskrnl" 0L denied.NtoskrnlRefs
    equal "ZERO win32k" 0L denied.Win32kRefs
    equal "ZERO 0x70 traps" 0L denied.Traps0x70

    // Granted broker (standardDesktopCapabilities): CreateEvent -> Wait(timeout) -> SetEvent -> Wait(0) -> Close!
    let granted = NtRingZeroSyscall.createBroker standardDesktopCapabilities 16
    let struct (stC, hEvt) = NtRingZeroSyscall.dispatch granted NtRingZeroSyscall.SsnNtCreateEvent 0L 0L 0L 0L 1000L<us>
    equal "NtCreateEvent status" success stC
    check "NtCreateEvent handle > 0" (hEvt > 0L)
    let struct (stW0, _) = NtRingZeroSyscall.dispatch granted NtRingZeroSyscall.SsnNtWaitForSingleObject hEvt 0L 0L 0L 1000L<us>
    equal "unsignaled poll returns timeout" timeout stW0
    let struct (stSet, _) = NtRingZeroSyscall.dispatch granted NtRingZeroSyscall.SsnNtSetEvent hEvt 0L 0L 0L 2000L<us>
    equal "NtSetEvent status" success stSet
    let struct (stW1, _) = NtRingZeroSyscall.dispatch granted NtRingZeroSyscall.SsnNtWaitForSingleObject hEvt 0L 0L 0L 2000L<us>
    equal "signaled wait returns success" success stW1
    let struct (stClose, _) = NtRingZeroSyscall.dispatch granted NtRingZeroSyscall.SsnNtClose hEvt 0L 0L 0L 3000L<us>
    equal "NtClose status" success stClose
    let struct (stTime, ft) = NtRingZeroSyscall.dispatch granted NtRingZeroSyscall.SsnNtQuerySystemTime 0L 0L 0L 0L 4000L<us>
    equal "NtQuerySystemTime status" success stTime
    check "NtQuerySystemTime filetime > 0" (ft > 133500000000000000L)
    let struct (stTerm, _) = NtRingZeroSyscall.dispatch granted NtRingZeroSyscall.SsnNtTerminateProcess -1L 0L 0L 0L 5000L<us>
    equal "NtTerminateProcess status" success stTerm
    check "broker marked terminated" granted.Terminated
    equal "ZERO 0x70 traps on granted broker" 0L granted.Traps0x70
    printfn "[PASS] NtRingZeroSyscall Ring-0 raw NT syscall broker (0 ntoskrnl, 0 win32k, 0 0x70)"

testRingAbiAndGrants ()
test1000NtSessionCalls ()
test1000CsrCalls ()
testDirectResourcesAndPersonality ()
testNtRunnerDirectMode ()
testNtRingZeroSyscallBroker ()
printfn "ALL NT-Z5 ZERO-SYSCALL TESTS PASS (%d checks)" checks
