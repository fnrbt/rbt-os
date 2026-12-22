module BoxProbe

open CapRpc

let private check ok reason = if not ok then failwith reason

let private expectText value expected =
    match value with Text s -> check (s = expected) "unexpected service name" | _ -> failwith "expected text"

let private expectError value expected =
    match value with Error e -> check (e = expected) "wrong RPC error" | _ -> failwith "expected RPC error"

let private expectWord value expected =
    match value with Word n -> check (n = expected) "wrong RPC word" | _ -> failwith "expected RPC word"

let private ticket value =
    match value with Word n when n < 0L -> n | _ -> failwith "expected RPC ticket"

let private makeData () =
    let h = bufAllocPrivate 8193<bytes>
    check (h <> 0) "bulk allocation"
    bufWr8 h 0 17
    bufWr8 h 8192 29
    bufFreeze h

let private storage () =
    service "Storage/1" [|
        methodOf 7 "read" emptyKind bytesKind (fun _ -> Bytes (makeData ()))
        methodOf 11 "sum" bytesKind wordKind (fun arg ->
            match arg with
            | Bytes b when bufFrozenLength b = 8193 ->
                Word (int64 (bufFrozenRd8 b 0<bytes> + bufFrozenRd8 b 8192<bytes>))
            | _ -> Error badType)
    |]

let private takeImages image wasm =
    check (boxTake image) "box renderer grant"
    match wasm with
    | Some sample -> check (boxTake sample) "box Wasm grant"
    | None -> ()

let private shareImages image wasm child =
    boxShare image child && (match wasm with Some sample -> boxShare sample child | None -> true)

let private reclaimImages image wasm child =
    boxReclaim image child
    match wasm with Some sample -> boxReclaim sample child | None -> ()

let private rendererLibrary image : Box.Library =
    { Name = "rbt.renderer"; Image = image; Interface = "Renderer/1"; Method = "blend" }

let private renderHost (channel, image) =
    check (boxTake image) "renderer grant"
    let modules = Box.registry [| Box.Scalar (rendererLibrary image) |]
    serve channel (environment [| "modules" |] (fun name ->
        if name = "modules" then modules else Error denied))

// This module only knows its supplied resolver. Bind once, not on every draw.
let private paintModule imports =
    match byName imports "open" (Text "rbt.renderer") with
    | Error e -> Error e
    | renderer ->
        service "Paint/1" [|
            methodOf 2 "draw" wordKind wordKind (fun arg -> byName renderer "blend" arg)
        |]

// Only the outer composer can edit the child environment or hand out a
// direct route. Checked bindings snapshot the channel order but share a
// live revocation gate. There is no fallback to the parent on denial.
let private composer parent renderer =
    let mutable swap = false
    let mutable revoked = false
    let scalar = Box.instance renderer
    let checkedRenderer exchange =
        service "Renderer/1" [|
            methodOf 2 "blend" wordKind wordKind (fun arg ->
                if revoked then Error denied
                else
                    match byName scalar "blend" arg with
                    | Word pixel when exchange ->
                        Word ((pixel &&& 0xFF00FF00L) ||| ((pixel &&& 255L) <<< 16) ||| ((pixel >>> 16) &&& 255L))
                    | result -> result)
        |]
    // The managed factory gets only its own imports, with the same
    // intercepted renderer binding as the child, never the outer registry.
    let leaf = Box.Managed (renderer.Name, fun () ->
        if revoked then Error denied else checkedRenderer swap)
    let imports = Box.registry [| leaf |]
    let modules = Box.registry [| leaf; Box.Managed ("probe.paint", fun () -> paintModule imports) |]
    let child = environment [| "modules" |] (fun name -> if name = "modules" then modules else Error denied)
    service "Composer/1" [|
        methodOf 2 "child" emptyKind objectKind (fun _ -> child)
        methodOf 3 "delegate" emptyKind objectKind (fun _ ->
            if revoked then Error denied else byName parent "open" (Text renderer.Name))
        methodOf 4 "swap" emptyKind emptyKind (fun _ -> swap <- true; Empty)
        methodOf 5 "revoke" emptyKind emptyKind (fun _ -> revoked <- true; Empty)
    |]

let private host (channel, (image, wasm, restricted)) =
    takeImages image wasm
    let renderer = rendererLibrary image
    let libraries =
        match wasm with
        | None -> [| Box.Scalar renderer |]
        | Some sample ->
            [| Box.Scalar renderer; Box.Scalar { Name = "wasm.fold"; Image = sample; Interface = "Fold/1"; Method = "fold" } |]
    let modules = Box.registry libraries
    let store = storage ()
    let control = composer modules renderer
    let parent = environment [| "modules"; "storage"; "composer" |] (fun name ->
        if name = "modules" then modules
        elif name = "storage" then store
        elif name = "composer" then control
        else Error unknown)
    // Export just the operation, never the image or a direct route.
    let preview = service "Preview/1" [|
        methodOf 9 "sample" objectKind wordKind (fun target ->
            gcCollect ()
            byName target "blend" (Word 0x80004080FFFF0000L))
    |]
    let wrapped = service "Modules/1" [|
        methodOf 3 "open" textKind objectKind (fun arg ->
            match arg with
            | Text name when name = renderer.Name -> Box.instance renderer
            | _ -> Error denied)
    |]
    let sandbox = environment [| "modules"; "preview" |] (fun name ->
        if name = "modules" then wrapped
        elif name = "preview" then preview
        else Error denied)
    serve channel (if restricted then sandbox else parent)

let private start image wasm restricted =
    match spawn "box" 0 (heapSize 524288L<bytes>) 65536L<bytes>
              (fun child -> if shareImages image wasm child then Some (image, wasm, restricted) else None)
              (reclaimImages image wasm) host with
    | None -> failwith "box spawn"
    | Some worker -> worker

let private stop worker =
    let id = CapRpc.stop worker
    let limit = deadlineInMs 2000L<ms>
    while not (rtProcRetired id) && not (deadlinePassed limit) do yield_ ()
    check (rtProcRetired id) "box retirement"

let private bind renderer =
    expectText (describe renderer -1) "Renderer/1"
    match Box.bind renderer "blend" with
    | Some port -> port
    | None -> failwith "renderer signature"

let private checkGrantChannel () =
    let struct (_, tx, rx) = endpointCreate 8
    let struct (_, otherTx, otherRx) = endpointCreate 8
    let data = makeData ()
    check (bufFrozenSend4 tx 1 0 data 0) "RPC grant enqueue"
    check (not (bufFrozenSend4 tx 1 0 data 0) && bufFrozenRefs data = 2) "RPC full ring rollback"
    check (sync (endpointRecvEvent rx) 0 = 1) "RPC grant header"
    let struct (status, _, handle, _) = endpointTryRead3 rx
    check (status = 1 && bufFrozenReceive otherRx handle = noFrozenBuf &&
           not (bufFrozenTake data)) "RPC wrong channel"
    let received = bufFrozenReceive rx handle
    check (received = data && bufFrozenReceive rx handle = noFrozenBuf) "RPC grant replay"
    bufFrozenRelease received
    check (bufFrozenSend4 tx moduleKind 0 data 0) "RPC data grant"
    check (sync (endpointRecvEvent rx) 0 = moduleKind) "RPC data tag"
    let struct (_, _, token, _) = endpointTryRead3 rx
    check (boxReceive rx token = None) "RPC data treated as executable"
    bufFrozenRelease data
    check (bufFrozenRefs data = 0) "RPC grant rollback leak"
    endpointCloseSend tx |> ignore
    endpointCloseRecv rx |> ignore
    endpointCloseSend otherTx |> ignore
    endpointCloseRecv otherRx |> ignore

let private waitForExit id =
    let d = deadlineInMs 2000L<ms>
    while not (rtProcRetired id) && not (deadlinePassed d) do yield_ ()
    check (rtProcRetired id && rtProcWindowPages id = 0) "pressure worker did not retire"

let private pressureWriter tx =
    let data = makeData ()
    let root = bufAllocPrivate 16<bytes>
    check (bufFrozenSend4 tx bytesKind 0 data 0) "pressure frozen enqueue"
    for i = 0 to 2 do
        check (bufRegionSend tx root (i * 1<bytes>) 1<bytes> bufRegionRead <> 0<bufregion>)
              "pressure region enqueue"
    check (endpointSendRoom tx = 0 && bufRefs root = 4 && bufFrozenRefs data = 2)
          "pressure queue accounting"
    check (syncUntil (endpointSendEvent tx 42) (deadlineInMs 2000L<ms>) = ENDPOINT_CLOSED)
          "revoked writer did not wake"
    check (bufRefs root = 1 && bufFrozenRefs data = 1) "unread grants survived close"
    bufRelease root
    bufFrozenRelease data

let private routeServer (rx, tx) =
    check (syncUntil (endpointRecvEvent rx) (deadlineInMs 2000L<ms>) = ENDPOINT_CLOSED &&
           endpointTrySend tx 1 = ENDPOINT_CLOSED) "abandoned handoff kept server alive"

let private routeRecipient (rx, finish) =
    // Keep this recipient alive without ever taking its queued route.
    check (syncUntil (endpointRecvEvent finish) (deadlineInMs 3000L<ms>) = 1 &&
           endpointTryRecv rx = ENDPOINT_CLOSED) "abandoned handoff delivery"

let private quotaWriter (first, second, ready, resume) =
    bufCapStrict ()
    // A 515-page buffer cannot use a 1024-page bin here. Its three-page
    // tail needs four pages, in addition to the 512 and the list itself.
    ipcLimitCurrent 517 2 2
    let scatter = bufAllocTry (515 * 4096)
    let struct (charged, _) = ipcScopedPages (currentProcIdentity ())
    check (scatter <> 0 && bufChunks scatter = 2 && charged = 517 &&
           bufAllocTry 1 = 0) "scatter physical quota"
    bufRelease scatter
    ipcLimitCurrent 5 2 2
    ipcLimitCurrent 10 4 4
    let frame = bufAllocTry 8193
    let scratch = bufAllocPrivate 4<bytes>
    let struct (wide, _, _) = endpointCreate 1024
    let struct (denied, _, _) = endpointCreate 2
    let me = currentProcIdentity ()
    let struct (buffers, rings) = ipcScopedPages me
    check (frame <> 0 && scratch <> 0 && buffers = 5 && rings = 2 &&
           denied = 0L<endpointctl> && ringCreateBound 8 me me = 0 &&
           bufAllocTry 1 = 0 && endpointRevoke wide) "IPC quota rounding or escalation"
    let struct (a, _, _) = endpointCreate 8
    let struct (b, _, _) = endpointCreate 8
    check (a <> 0L<endpointctl> && b <> 0L<endpointctl>) "endpoint quota recovery"
    bufWr8 frame 8192 57
    bufWr32 scratch 0 frame
    let send tx = endpointTrySendRecordBufTo tx (endpointReceiverForSend tx) (bufAddrPtr scratch) 4<bytes> frame
    check (send first = 1 && send first = 0 && send second = 1) "frame escrow backpressure"
    bufRelease frame
    check (bufRefs frame = 2 && bufAllocTry 1 = 0 && endpointTrySend ready frame = 1)
          "queued frame lost charge"
    check (syncUntil (endpointRecvEvent resume) (deadlineInMs 2000L<ms>) = 1) "quota resume"
    let replacement = bufAllocFrameTry 8193
    let struct (resident, _) = ipcScopedPages me
    check (replacement <> 0 && bufCap replacement = 12288 && resident = 4 &&
           bufAllocTry 1 = 0 && endpointTrySend ready replacement = 1)
          "frame sizing, handle quota or foreign refund"
    // Leave both buffers and both newly created endpoints to retirement.

let private exerciseQuota () =
    let cpu = if rtOnlineCpus > 1 then 1 else 0
    let heap = heapSize 262144L<bytes>
    let stack = 65536L<bytes>
    let data = makeData ()
    let abort id =
        check (bufFrozenShare data id) "reserved grant"
        None
    let rejected = spawnWithEndpointWiring "reject" cpu heap stack abort (fun () -> failwith "rejected worker ran")
    check (rejected = 0L<procidentity> && bufFrozenRefs data = 1) "aborted spawn retained grant"
    bufFrozenRelease data
    let struct (_, tx, rx) = endpointCreate 8
    let struct (_, other, discard) = endpointCreate 8
    let struct (_, ready, incoming) = endpointCreate 4
    let struct (_, resume, wait) = endpointCreate 2
    let wire id =
        Some (endpointMoveSend tx id false, endpointMoveSend other id false,
              endpointMoveSend ready id false, endpointMoveRecv wait id false)
    let child = spawnWithEndpointWiring "quota" cpu heap stack wire quotaWriter
    check (child <> 0L<procidentity>) "quota spawn"
    let receive () = syncUntil (endpointRecvEvent incoming) (deadlineInMs 2000L<ms>)
    let frame = receive ()
    let struct (buffers, rings) = ipcScopedPages child
    check (frame > 0 && buffers = 5 && rings = 2 && bufTakeFrom frame (endpointSenderForRecv rx) = 0 &&
           endpointCloseRecv discard && bufRefs frame = 1) "sibling frame discard"
    let local = bufAllocPrivate 8193<bytes>
    check (local <> 0 && endpointTryRecv rx = 4) "sibling allocation or frame header"
    let struct (status, grant) = endpointReadRecordBuf rx (bufAddrPtr local) 4<bytes>
    check (status = 1 && grant = frame && bufRd32 local 0 = grant && endpointCloseRecv rx &&
           bufRd8 grant 8192 = 57 && bufRefs grant = 1) "frame import survived disconnect"
    bufRelease grant
    bufRelease local
    check (bufValid frame = 0 && endpointTrySend resume 1 = 1) "frame not reclaimed"
    let last = receive ()
    waitForExit child
    let struct (left, lanes) = ipcScopedPages child
    check (last > 0 && bufValid last = 0 && left = 0 && lanes = 0 && endpointCloseRecv incoming)
          "quota retirement"
    putS "[CAP] PASS instance quotas, frame escrow, foreign refund and spawn rollback\n"

let private exerciseBackpressure () =
    let cpu = if rtOnlineCpus > 1 then 1 else 0
    let heap = heapSize 262144L<bytes>
    let stack = 65536L<bytes>
    for i = 1 to 4 do
        let struct (ctl, tx, rx) = endpointCreate 8
        let worker = spawnWithEndpointWiring "pressure" cpu heap stack
                         (fun id -> Some (endpointMoveSend tx id false)) pressureWriter
        check (worker <> 0L<procidentity> && rtProcWindowPages worker > 0) "pressure spawn"
        let d = deadlineInMs 2000L<ms>
        let mutable blocked = false
        while not blocked && not (deadlinePassed d) do
            let stats = rtProcScopedStats worker
            blocked <- stats.Serial > 0 && stats.Dispatches > 0L && not stats.Runnable &&
                       (rtCpuSchedSnapshot cpu).RunningPid <> procIdentityPid worker
            if not blocked then yield_ ()
        check blocked "pressure sender not blocked"
        if i % 2 = 0 then check (endpointCloseRecv rx) "pressure receive close"
        else check (endpointRevoke ctl) "pressure revoke"
        waitForExit worker
        check (not (endpointRevoke ctl)) "pressure stale revoke"

    // Pending grants on a closed route must disappear without invalidating
    // accepted grants or a sibling channel to the same recipient.
    let struct (_, send, recv) = endpointCreate 16
    let struct (_, sibling, other) = endpointCreate 8
    let root = bufAllocPrivate 16<bytes>
    let data = makeData ()
    let offer () = bufRegionSend send root 0<bytes> 1<bytes> bufRegionRead
    let kept = offer ()
    check (endpointTryRecv recv = int kept && bufRegionTake recv kept) "region import"
    let queued = offer ()
    check (queued <> 0<bufregion> && bufRefs root = 3 &&
           bufFrozenSend4 send bytesKind 0 data 0 && bufFrozenSend4 sibling bytesKind 0 data 0 &&
           bufFrozenRefs data = 3) "sibling grants"
    check (endpointCloseRecv recv && bufRefs root = 2 && not (bufRegionRevoke queued) &&
           bufRegionRelease kept && bufRefs root = 1 && bufFrozenRefs data = 2) "disconnect scope"
    let struct (_, _, token, _) = endpointTryRecv4 other
    let received = bufFrozenReceive other token
    check (received = data && endpointCloseRecv other) "sibling lost grant"
    bufFrozenRelease received
    bufFrozenRelease data
    bufRelease root
    check (bufFrozenRefs data = 0 && bufValid root = 0) "accepted grants leaked"

    let struct (ctl, via, input) = endpointCreate 8
    let struct (_, finish, wait) = endpointCreate 2
    let struct (_, requests, serverIn) = endpointCreate 8
    let struct (_, serverOut, replies) = endpointCreate 8
    let server = spawnWithEndpointWiring "route-server" cpu heap stack
                     (fun id -> Some (endpointMoveRecv serverIn id false, endpointMoveSend serverOut id false))
                     routeServer
    let dest = spawnWithEndpointWiring "route-recipient" cpu heap stack
                   (fun id -> Some (endpointMoveRecv input id false, endpointMoveRecv wait id false))
                   routeRecipient
    check (server <> 0L<procidentity> && dest <> 0L<procidentity> &&
           endpointIntroduce via 1 0 requests replies && endpointRevoke ctl) "handoff setup"
    waitForExit server
    check (endpointTrySend finish 1 = 1) "handoff recipient died"
    waitForExit dest
    putS "[CAP] PASS blocked writer wake, scoped grant discard and abandoned handoff\n"

let private exercise env restricted =
    expectText (describe env -1) "Environment/1"
    expectText (byName env "service" (Word 1L)) "storage"
    expectText (byName restricted "service" (Word 1L)) "preview"
    expectError (byName restricted "service" (Word 2L)) unknown
    expectError (byName restricted "resolve" (Text "storage")) denied
    let store = byName env "resolve" (Text "storage")
    expectText (describe store -1) "Storage/1"
    expectError (invoke store 99 Empty) unknown
    expectError (byName store "read" (Word 0L)) badType
    match byName store "read" Empty with
    | Bytes b ->
        check (bufFrozenLength b = 8193) "RPC payload length"
        match byName store "sum" (Bytes b) with
        | Word 46L -> ()
        | _ -> failwith "RPC shared payload"
        check (bufFrozenRefs b = 1) "RPC borrowed input leaked"
        bufFrozenRelease b
        check (bufFrozenRefs b = 0) "RPC payload leak"
    | _ -> failwith "RPC read"
    release store |> ignore
    let replacement = byName env "resolve" (Text "modules")
    expectError (describe store -1) unknown
    expectText (describe replacement -1) "Modules/1"
    release replacement |> ignore
    putS "[CAP] PASS discovery, delegation, denial, signatures, stale exports, 8193-byte grants\n"

let private exerciseScope env image =
    let control = byName env "resolve" (Text "composer")
    let child = byName control "child" Empty
    expectError (byName child "resolve" (Text "composer")) denied
    let modules = byName child "resolve" (Text "modules")
    expectError (byName modules "load" (Text "rbt.renderer")) denied
    let direct = byName control "delegate" Empty
    let paint () = byName modules "open" (Text "probe.paint")
    let draw port = byName port "draw" (Word 0x80004080FFFF0000L)
    let original = paint ()
    expectWord (draw original) 0xFF7F4080L
    match byName control "swap" Empty with Empty -> () | _ -> failwith "nested rebind"
    let replacement = paint ()
    let leaf = byName modules "open" (Text "rbt.renderer")
    expectWord (byName leaf "blend" (Word 0x80004080FFFF0000L)) 0xFF80407FL
    expectWord (draw replacement) 0xFF80407FL
    expectWord (draw original) 0xFF7F4080L
    match byName control "revoke" Empty with Empty -> () | _ -> failwith "nested revoke"
    expectError (draw original) denied
    expectError (draw replacement) denied
    expectError (byName leaf "blend" (Word 0L)) denied
    expectError (paint ()) denied
    expectError (byName control "delegate" Empty) denied
    expectWord (byName direct "blend" (Word 0x80004080FFFF0000L)) 0xFF7F4080L
    for cap in [| original; replacement; leaf; direct; modules; child; control |] do release cap |> ignore
    let limit = deadlineInMs 2000L<ms>
    while boxRefs image <> 2 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs image = 2) "nested renderer leak"
    putS "[CAP] PASS nested transitive override, pinned bindings, live revocation and direct delegation\n"

let private exerciseWasm modules limited sample =
    let name = Text "wasm.fold"
    expectError (byName limited "open" name) denied
    match byName modules "load" name with
    | Image loaded ->
        check (boxCall loaded 0x10000002AL = Some 0x700000138L) "Wasm local fold"
        boxRelease loaded
    | _ -> failwith "Wasm load"
    let target = byName modules "open" name
    expectText (describe target -1) "Fold/1"
    match byName target "fold" (Word 42L) with
    | Word 305L -> ()
    | _ -> failwith "Wasm remote fold"
    match byName target "fold" (Word 0x10000002AL) with
    | Word 0x700000138L -> ()
    | _ -> failwith "Wasm remote high word"
    release target |> ignore
    let limit = deadlineInMs 2000L<ms>
    while boxRefs sample <> 1 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs sample = 1) "Wasm instance release"
    putS "[WASM] PASS local and direct fold, restricted environment denied\n"

let private exerciseLifetime env modules sandbox image =
    // Hold distinct imports to the same object, filling the connection's
    // export slots. Releasing one must not invalidate the others.
    let resolve =
        match lookup env "resolve" with
        | Some s -> s.Id
        | None -> failwith "missing resolver"
    let imports = Array.create 128 Empty
    let mutable count = 0
    let mutable full = false
    while count < imports.Length && not full do
        match invoke env resolve (Text "modules") with
        | Error code when code = exhausted -> full <- true
        | Remote _ as cap ->
            imports.[count] <- cap
            count <- count + 1
        | _ -> failwith "unexpected import"
    check (full && count > 1) "export quota"
    gcCollect ()
    release imports.[0] |> ignore
    let next = invoke env resolve (Text "modules")
    expectText (describe next -1) "Modules/1"
    expectError (describe imports.[0] -1) unknown
    expectText (describe imports.[1] -1) "Modules/1"
    for i = 1 to count - 1 do release imports.[i] |> ignore
    release next |> ignore
    // A direct route can be passed again; the old holder loses it atomically.
    // The recipient collects while its method and the borrowed route are live.
    let preview = byName sandbox "resolve" (Text "preview")
    expectError (move preview) denied
    let route = byName modules "open" (Text "rbt.renderer")
    let old = bind route
    match byName preview "sample" (move route) with
    | Word 0xFF7F4080L -> ()
    | _ -> failwith "RPC third-party call"
    check (old 0L = None) "RPC moved route retained"
    release preview |> ignore
    let limit = deadlineInMs 2000L<ms>
    while boxRefs image <> 2 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs image = 2) "borrowed route leaked"
    putS "[CAP] PASS moving GC, export quota, independent releases and third-party call\n"

let private exerciseCancellation sandbox modules image =
    let p = newPipeline ()
    let cancel key =
        match cancelAnswer p key with
        | Empty -> check (not (pending p)) "cancel left pending answers"
        | _ -> failwith "cancel acknowledgement"
    let name = Text "rbt.renderer"
    let resolve () = ticket (enqueue p sandbox 0L 3 (Text "modules"))
    let openRenderer key = ticket (enqueue p Empty key 3 name)
    let blend key = enqueue p Empty key 2 (Word 0x80004080FFFF0000L)
    let first = resolve ()
    let renderer = openRenderer first
    let mutable last = 0L
    for i = 1 to 5 do last <- ticket (blend renderer)
    expectError (blend renderer) exhausted
    cancel renderer
    expectError (cancelAnswer p renderer) closed
    expectError (awaitAnswer p last) closed
    expectText (describe sandbox -1) "Environment/1"
    let next = resolve ()
    expectError (cancelAnswer p first) closed
    expectError (awaitAnswer p first) closed
    expectError (blend first) closed
    check (pending p) "expired ticket retired live group"
    let selected = ticket (blend (openRenderer next))
    match awaitAnswer p selected with
    | Word 0xFF7F4080L -> ()
    | _ -> failwith "RPC after cancel"
    // A direct handoff cannot become a promised receiver. Its unused
    // worker must retire, but a registry's borrowed image must survive.
    cancel (ticket (enqueue p modules 0L 3 name))
    cancel (ticket (enqueue p modules 0L 2 name))
    let limit = deadlineInMs 2000L<ms>
    while boxRefs image <> 2 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs image = 2) "cancelled route leaked or image released"
    expectText (describe modules -1) "Modules/1"
    putS "[CAP] PASS pipeline cancellation, stale tickets, route reuse and handoff cleanup\n"

// Leave both a cleaner-owned frame and a raw private scratch buffer at
// exit. Return only diagnostic handle numbers, never grants to the caller.
let private frameHost (channel, (image, input)) =
    bufCapStrict ()
    check (boxTake image) "frame image grant"
    let before = gcIdleCollections ()
    let frame = bufHold (bufAllocPrivate 1048576<bytes>)
    let scratch = bufAllocPrivate 1048576<bytes>
    check (frame.BufH <> 0 && scratch <> 0 && rtGcPressure () >= 1048576L) "frame pressure"
    rtGcSafePoint ()
    check (gcIdleCollections () > before) "frame pressure collection"
    let surface = service "Surface/1" [|
        methodOf 2 "draw" wordKind wordKind (fun arg ->
            match arg with
            | Word pixel ->
                match boxCall image pixel with
                | Some blended ->
                    bufWr32 frame.BufH 0 (int blended)
                    check (bufRd32 frame.BufH 0 = int 0xFF7F4080L) "frame render"
                    // Die inside dispatch, before the pipeline terminal frame.
                    exitProc ()
                | None -> failwith "frame renderer"
            | _ -> Error badType)
    |]
    serve channel (service "Frame/1" [|
        methodOf 2 "prepare" emptyKind wordKind (fun _ ->
            let struct (tag, _, handle, _) = endpointTryRecv4 input
            let data = bufFrozenReceive input handle
            check (tag = bytesKind && bufFrozenRd8 data 8192<bytes> = 29) "frame payload"
            Word ((int64 frame.BufH <<< 32) ||| int64 scratch))
        methodOf 3 "surface" wordKind objectKind (fun _ -> surface)
    |])

let private exerciseDeath image =
    let refs = boxRefs image
    let data = makeData ()
    let p = newPipeline ()
    let mutable stale = Empty
    let mutable previous = 0L
    // Other boot services share the global counters. Assert exact deltas
    // on our own handles and report the system-wide totals separately.
    let buffersBefore = bufLive
    let pagesBefore = bufPagesLive
    let holdersBefore = bufHLive
    let mutable pages = 0
    let mutable grants = 0
    let cycles = 8
    for cycle = 1 to cycles do
        let struct (ctl, tx, rx) = endpointCreate 16
        let wire child =
            let input = endpointMoveRecv rx child false
            if input <> 0L<recvendpoint> && boxShare image child then Some (image, input) else None
        let worker =
            match spawn "frame" 0 (heapSize 524288L<bytes>) 65536L<bytes> wire (boxReclaim image) frameHost with
            | Some w -> w
            | None -> failwith "frame spawn"
        let client = remote worker
        if cycle > 1 then expectError (invoke stale 2 Empty) closed
        // One accepted grant and one unread frame on the same endpoint.
        check (bufFrozenSend4 tx bytesKind 0 data 0 && bufFrozenSend4 tx bytesKind 0 data 0) "frame grants"
        let handles =
            match invoke client 2 Empty with Word n -> n | _ -> failwith "frame preparation"
        let frame = int (handles >>> 32)
        let scratch = int handles
        let live = (bufCap frame + bufCap scratch) / 4096
        let held = boxRefs image - refs + bufFrozenRefs data - 1
        check (frame <> scratch && live = 512 && bufRefs frame = 1 && bufRefs scratch = 1) "frame backing"
        check (held = 3 && bufFrozenRefs data = 3 && endpointSendChannel tx <> 0L) "frame live grants"
        let surface = ticket (enqueue p client 0L 3 (Word 0L))
        if cycle > 1 then expectError (cancelAnswer p previous) closed
        let draw = ticket (enqueue p Empty surface 2 (Word 0x80004080FFFF0000L))
        // Losing either acknowledgement must invalidate the whole route.
        if cycle % 2 = 0 then expectError (cancelAnswer p surface) closed
        else expectError (awaitAnswer p draw) closed
        check (not (pending p)) "dead pipeline retained"
        expectError (awaitAnswer p draw) closed
        stop worker
        check (bufValid frame = 0 && bufValid scratch = 0) "frame backing survived"
        check (bufFrozenRefs data = 1 && boxRefs image = refs) "frame grants survived"
        check (endpointSendChannel tx = 0L && endpointTrySend tx 1 = ENDPOINT_CLOSED &&
               not (endpointRevoke ctl)) "frame endpoint survived"
        pages <- pages + live
        grants <- grants + held
        previous <- draw
        stale <- client
    putS "[CAP] system live buffers/pages/holders before="; putd buffersBefore
    putS "/"; putd pagesBefore; putS "/"; putd holdersBefore
    putS " after="; putd bufLive; putS "/"; putd bufPagesLive; putS "/"; putd bufHLive; nl ()
    bufFrozenRelease data
    check (bufFrozenRefs data = 0) "frame payload survived"
    putS "[CAP] PASS child death under pressure, lost finish/cancel, cycles="; putd cycles
    putS " reclaimed-pages="; putd pages
    putS " grants="; putd grants; nl ()

let private exerciseMemory local wrapped =
    let memory = Array.zeroCreate<byte> 65536
    let mutable calls = 0
    let imported word =
        calls <- calls + 1
        wrapped word
    for offset in [| 1; 65524 |] do
        for i = 0 to 7 do memory.[offset + i] <- byte (0xFFFF000080004080UL >>> (8 * i))
        let port = if offset = 1 then local else imported
        check (WasmMemory.run memory port (int64 offset) = Some 0xFF7F4080L) "Wasm pixel"
        check (memory.[offset + 8] = 128uy && memory.[offset + 9] = 64uy &&
               memory.[offset + 10] = 127uy && memory.[offset + 11] = 255uy) "Wasm store"
    check (WasmMemory.run memory imported 65525L = None && calls = 2) "Wasm store trap"
    check (WasmMemory.run memory imported 65529L = None && calls = 2) "Wasm load trap"
    putS "[WASM] PASS linear memory, local and wrapped imports, ordered traps\n"

let private run (image, wasm) =
    takeImages image wasm
    checkGrantChannel ()
    exerciseQuota ()
    exerciseBackpressure ()
    exerciseDeath image
    let a = start image wasm false
    let b = start image None true
    match wasm with Some sample -> boxRelease sample | None -> ()
    let env = remote a
    let sandbox = remote b
    exercise env sandbox
    boxRelease image
    check (boxRefs image = 2 && boxCall image 0L = None) "box initial grant dropped"
    exerciseScope env image
    let modules = byName env "resolve" (Text "modules")
    let limited = byName sandbox "resolve" (Text "modules")
    exerciseLifetime env modules sandbox image
    exerciseCancellation sandbox modules image
    match wasm with Some sample -> exerciseWasm modules limited sample | None -> ()
    let request = Text "rbt.renderer"
    expectError (byName modules "load" (Text "missing")) unknown
    expectError (byName limited "load" request) unknown
    expectError (invoke limited 2 request) unknown
    let loaded =
        match byName modules "load" request with
        | Image grant -> grant
        | _ -> failwith "registry image grant"
    let local = Box.local loaded
    let wrapped = bind (byName limited "open" request)
    check (boxRefs image = 3) "registry shared image"
    let tint pixel = Some (0x8000408000000000L ||| pixel)
    check (Box.connect tint local 0xFFFF0000L = Some 0xFF7F4080L) "box local blend"
    check (Box.connect tint wrapped 0xFF00FF00L = Some 0xFF00BF80L) "box wrapped blend"
    exerciseMemory local wrapped
    boxRelease loaded
    check (local 0L = None && boxRefs image = 2) "box stale local port"
    let direct = byName modules "open" request
    let blend = bind direct
    check (blend 0x00000000FF123456L = Some 0xFF123456L && boxRefs image = 3) "direct blend"
    stop a
    match wasm with Some sample -> check (boxRefs sample = 0) "Wasm registry release" | None -> ()
    check (boxRefs image = 2 && blend 0xFF123456FFFFFFFFL = Some 0xFF123456L) "introducer retirement"
    stop b
    check (boxRefs image = 1 && wrapped 0L = None && blend 0L = Some 0L) "wrapper lifetime"
    release direct |> ignore
    let limit = deadlineInMs 2000L<ms>
    while boxRefs image <> 0 && not (deadlinePassed limit) do yield_ ()
    check (boxRefs image = 0 && blend 0L = None) "box final release"
    putS "[BOX] PASS local + IPC blend; scoped loader, direct handoff, wrapper and final release\n"

// fw_cfg is the test composer's trusted source, not part of the module ABI.
let private readImage file =
    let size = int (file >>> 16)
    check (size > 0 && size <= 2097152) "box size"
    let h = bufAllocPrivate (size * 1<bytes>)
    check (h <> 0) "box storage"
    let p = bufAtPtr h 0 size
    fwcfgSel (int (file &&& 0xFFFFL))
    for i = 0 to size - 1 do kWr8 p (i * 1<bytes>) (fwcfgByte ())
    match boxSeal h with
    | None ->
        bufRelease h
        failwith "invalid box image"
    | Some image -> image

let renderEnvironment () =
    let file = hvFwcfgFile "opt/fsc/render-box"
    if file = 0L then None
    else
        let image = readImage file
        let worker =
            spawn "render-env" 0 (heapSize 524288L<bytes>) 65536L<bytes>
                (fun child -> if boxShare image child then Some image else None)
                (boxReclaim image) renderHost
        boxRelease image
        match worker with Some _ -> worker | None -> failwith "render environment spawn"

let boot () =
    let image = readImage (hvFwcfgFile "opt/fsc/box")
    let file = hvFwcfgFile "opt/fsc/box-wasm"
    let wasm = if file = 0L then None else Some (readImage file)
    let id = spawnWithWiring "box-probe" 0 (heapSize 524288L<bytes>) 65536L<bytes>
                (fun child -> if shareImages image wasm child then Some (image, wasm) else None)
                run (reclaimImages image wasm)
    boxRelease image
    match wasm with Some sample -> boxRelease sample | None -> ()
    check (id <> 0L<procidentity>) "box supervisor spawn"
