module AppManager

// ============================================================================
// AppManager/1 — App Manager & Profile Capability.
//
// Terminology:
//   Package  -> immutable content-addressed code & assets (Packages/1)
//   Profile  -> named binding of Package + attenuated grants + UI hints
//   Instance -> live process running in a caller-supplied GpuPort window
//
// Home is NOT a special app type or kernel privilege — it is simply an app
// granted an AppManager/1 capability. Root Home builds the root AppManager/1
// provider from generic BootEnv capabilities, recursive Homes (like MobileHome)
// receive an attenuated AppManager/1 capability (e.g. hiding parent apps), and
// any Home or ordinary app can wrap/implement AppManager/1 itself to host
// private apps or sub-apps under itself.
// ============================================================================

open Units
open Base
open Ipc
open Proc

[<Literal>]
let private opLaunch = 1
[<Literal>]
let private opActivate = 2
[<Literal>]
let private opReset = 3
[<Literal>]
let private opCreate = 4
[<Literal>]
let private opRegisterPwa = 5
[<Literal>]
let private opWatchCatalog = 6
[<Literal>]
let private opQueueLaunch = 7
[<Literal>]
let private opQueueActivate = 8
[<Literal>]
let private launchRecSize = 40
[<Literal>]
let private activateRecSize = 8

type ProfileInfo =
    { Id: string
      Label: string
      Badge: string
      DefaultW: int
      DefaultH: int }

type Client =
    { Provider: ProcIdentity
      Req: SendEndpoint
      Resp: RecvEndpoint
      mutable Items: ProfileInfo[] }

type Lane =
    { Req: RecvEndpoint
      Resp: SendEndpoint
      mutable AllowedIds: string[]
      CanRegisterPwa: bool
      DynamicCatalog: bool
      mutable Watching: int
      mutable Closed: bool }

let allowAll (_p: ProfileInfo) = true

let emptyClient : Client =
    { Provider = 0L<procidentity>
      Req = 0L<sendendpoint>
      Resp = 0L<recvendpoint>
      Items = [||] }

let clientAvailable (c: Client) : bool =
    int64 c.Provider <> 0L && int64 c.Req <> 0L && int64 c.Resp <> 0L

let closeClient (c: Client) =
    if int64 c.Req <> 0L then endpointCloseSend c.Req |> ignore
    if int64 c.Resp <> 0L then endpointCloseRecv c.Resp |> ignore

let closeLane (l: Lane) =
    if not l.Closed then
        l.Closed <- true
        if int64 l.Req <> 0L then endpointCloseRecv l.Req |> ignore
        if int64 l.Resp <> 0L then endpointCloseSend l.Resp |> ignore

let private wireLaneEx (provider: ProcIdentity) (allItems: ProfileInfo[]) (allow: ProfileInfo -> bool) (canRegisterPwa: bool) (dynamicCatalog: bool) : struct (Client * Lane) =
    let itemsList = ResizeArray<ProfileInfo>()
    let idsList = ResizeArray<string>()
    for i = 0 to allItems.Length - 1 do
        let info = allItems.[i]
        if allow info then
            itemsList.Add info
            idsList.Add info.Id
    let struct (reqCtl, reqTx, reqRx) = endpointCreate (if dynamicCatalog then 128 else 16)
    let struct (respCtl, respTx, respRx) = endpointCreate 16
    if int64 reqTx = 0L || int64 respTx = 0L then
        if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
        if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
        struct (emptyClient, { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = [||]; CanRegisterPwa = false; DynamicCatalog = false; Watching = -1; Closed = true })
    else
        let client =
            { Provider = provider
              Req = reqTx
              Resp = respRx
              Items = itemsList.ToArray() }
        let lane =
            { Req = reqRx
              Resp = respTx
              AllowedIds = idsList.ToArray()
              CanRegisterPwa = canRegisterPwa
              DynamicCatalog = dynamicCatalog
              Watching = -1
              Closed = false }
        struct (client, lane)

let wireLane (provider: ProcIdentity) (allItems: ProfileInfo[]) (allow: ProfileInfo -> bool) : struct (Client * Lane) =
    wireLaneEx provider allItems allow false false

let wireDynamicLane (provider: ProcIdentity) (allItems: ProfileInfo[]) : struct (Client * Lane) =
    wireLaneEx provider allItems allowAll false true

let private transferClient (c: Client) (dest: ProcIdentity) keepTransfer : Client =
    if not (clientAvailable c) then emptyClient
    else
        let req = endpointMoveSend c.Req dest keepTransfer
        let resp = endpointMoveRecv c.Resp dest keepTransfer
        if int64 req <> 0L && int64 resp <> 0L then
            { Provider = c.Provider; Req = req; Resp = resp; Items = c.Items }
        else
            closeClient c
            emptyClient

let moveClient (c: Client) (dest: ProcIdentity) : Client =
    transferClient c dest false

let delegateClient (c: Client) (dest: ProcIdentity) : Client =
    transferClient c dest true

let moveLane (l: Lane) (dest: ProcIdentity) : Lane =
    if l.Closed || int64 l.Req = 0L || int64 l.Resp = 0L then
        { l with Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; Closed = true }
    else
        let req = endpointMoveRecv l.Req dest false
        let resp = endpointMoveSend l.Resp dest false
        if int64 req <> 0L && int64 resp <> 0L then
            { l with Req = req; Resp = resp }
        else
            closeLane l
            { l with Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; Closed = true }

let laneValid (l: Lane) : bool =
    not l.Closed && int64 l.Req <> 0L && int64 l.Resp <> 0L

let list (c: Client) : ProfileInfo[] = c.Items

let private findIndex (items: ProfileInfo[]) (profileId: string) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < items.Length do
        if items.[i].Id = profileId then found <- i
        i <- i + 1
    found

// Keep the activation argument paired with its window, even when several
// clients enqueue launches before the provider runs.
let private submitLaunch queued (c: Client) (profileId: string) (handedWindow: GpuPort) (w: int) (h: int) (argCode: int) : bool =
    if not (clientAvailable c) || not (gpuPortAvailable handedWindow) then
        gpuClosePort handedWindow
        false
    else
        let idx = findIndex c.Items profileId
        // Check capacity before delegating the port. Reserve four words for
        // the next catalog watch on the desktop's single-writer lane.
        if idx < 0 || endpointSendRoom c.Req < (if queued then 15 else 11) then
            gpuClosePort handedWindow
            false
        else
            let receiver = endpointReceiverForSend c.Req
            let m = msgAlloc launchRecSize
            if receiver <= 0 || m <= 0 then
                if m > 0 then msgRelease m
                gpuClosePort handedWindow
                false
            else
                let moved = gpuMovePort handedWindow c.Provider
                if not (gpuPortAvailable moved) then
                    msgRelease m
                    false
                else
                    let struct (sendTok, replyTok, evTok) = gpuPortTokens moved
                    let p = msgPayloadK m
                    kWr32 p 0<bytes> (if queued then opQueueLaunch else opLaunch)
                    kWr32 p 4<bytes> ((idx <<< 16) ||| (argCode &&& 0xFFFF))
                    kWr32 p 8<bytes> w
                    kWr32 p 12<bytes> h
                    kWr64 p 16<bytes> sendTok
                    kWr64 p 24<bytes> replyTok
                    kWr64 p 32<bytes> evTok
                    let sent = endpointTrySendRecordTo c.Req receiver p (launchRecSize * 1<bytes>)
                    msgRelease m
                    if sent <> 1 then
                        gpuClosePort moved
                        false
                    elif queued then true
                    else
                        let reply = syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 4000L<ms>)
                        reply > 0 && reply <> ENDPOINT_CLOSED

let launch c profileId port w h = submitLaunch false c profileId port w h 0

// A queued launch is acknowledged by the child opening its GPU port.
// Failure closes the port and retires the compositor lane instead.
let queueLaunch c profileId port w h argCode = submitLaunch true c profileId port w h argCode

let queueActivate (c: Client) profileId argCode =
    let idx = findIndex c.Items profileId
    idx >= 0 && endpointSendRoom c.Req >= 8 &&
    endpointTrySend4To c.Req (endpointReceiverForSend c.Req) 12 opQueueActivate
        ((idx <<< 16) ||| (argCode &&& 0xffff)) 0 = 1

type ServeHandlers =
    { OnLaunch: string -> GpuPort -> int -> int -> int -> ProcIdentity
      OnActivate: string -> int -> bool
      OnReset: string -> bool
      OnCreate: string -> int
      OnRegisterPwa: string -> string -> string -> string -> bool
      // Service wrappers return 1 on retirement; 0 keeps membership unchanged.
      AddServices: ResizeArray<Event> -> unit }

let private appendUtf8 (h: int) (pos: int) (cap: int) (s: string) : int =
    let n = int (strByteLen s)
    if pos + n > cap then -1
    else
        let dst = bufAtPtr h pos n
        if n = 0 then pos
        elif kIsNull dst || strCopyBytes s dst (n * 1<bytes>) <> n * 1<bytes> then -1
        else pos + n

let private appendByte (h: int) (pos: int) (cap: int) (b: int) : int =
    if pos + 1 > cap then -1
    else
        bufWr8 h pos b
        pos + 1

let private splitTabs (s: string) : string[] =
    let parts = ResizeArray<string>()
    let mutable start = 0
    for i = 0 to s.Length - 1 do
        if s.[i] = '\t' then
            parts.Add(s.Substring(start, i - start))
            start <- i + 1
    parts.Add(s.Substring(start, s.Length - start))
    parts.ToArray()

let private sendSmallOp (c: Client) (op: int) (profileId: string) (argCode: int) (timeoutMs: int64<ms>) : int =
    if not (clientAvailable c) then 0
    else
        let idx = findIndex c.Items profileId
        if idx < 0 then 0
        else
            let receiver = endpointReceiverForSend c.Req
            let m = msgAlloc activateRecSize
            if receiver <= 0 || m <= 0 then
                if m > 0 then msgRelease m
                0
            else
                let p = msgPayloadK m
                kWr32 p 0<bytes> op
                kWr32 p 4<bytes> ((idx <<< 16) ||| (argCode &&& 0xFFFF))
                let sent = endpointTrySendRecordTo c.Req receiver p (activateRecSize * 1<bytes>)
                msgRelease m
                if sent <> 1 then 0
                else
                    syncUntil (endpointRecvEvent c.Resp) (deadlineInMs timeoutMs)

let activate (c: Client) (profileId: string) (argCode: int) : bool =
    let reply = sendSmallOp c opActivate profileId argCode 2000L<ms>
    reply > 0 && reply <> ENDPOINT_CLOSED

let reset (c: Client) (profileId: string) : bool =
    let reply = sendSmallOp c opReset profileId 0 2000L<ms>
    reply > 0 && reply <> ENDPOINT_CLOSED

let createProfile (c: Client) (appId: string) : int =
    let reply = sendSmallOp c opCreate appId 0 2000L<ms>
    if reply > 0 && reply <> ENDPOINT_CLOSED then reply else 0

let registerPwa (c: Client) (appId: string) (name: string) (startUrl: string) (origin: string) : bool =
    if not (clientAvailable c) then false
    else
        let receiver = endpointReceiverForSend c.Req
        let h = bufAlloc 2048
        if receiver <= 0 || h = 0 then
            if h <> 0 then bufRelease h
            false
        else
            let mutable pos = appendUtf8 h 0 2048 appId
            if pos >= 0 then pos <- appendByte h pos 2048 9
            if pos >= 0 then pos <- appendUtf8 h pos 2048 name
            if pos >= 0 then pos <- appendByte h pos 2048 9
            if pos >= 0 then pos <- appendUtf8 h pos 2048 startUrl
            if pos >= 0 then pos <- appendByte h pos 2048 9
            if pos >= 0 then pos <- appendUtf8 h pos 2048 origin
            if pos <= 0 then
                bufRelease h
                false
            else
                let m = msgAlloc activateRecSize
                if m <= 0 then
                    bufRelease h
                    false
                else
                    let p = msgPayloadK m
                    kWr32 p 0<bytes> opRegisterPwa
                    kWr32 p 4<bytes> pos
                    let sent = endpointTrySendRecordBufTo c.Req receiver p (activateRecSize * 1<bytes>) h
                    msgRelease m
                    let ok =
                        if sent <> 1 then false
                        else
                            let reply = syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 4000L<ms>)
                            reply = 1
                    bufRelease h
                    ok

// One outstanding subscription. A change during delivery is included in
// the next snapshot because the client echoes the generation it consumed.
let watchCatalog (c: Client) generation =
    endpointTrySend4To c.Req (endpointReceiverForSend c.Req) 12 opWatchCatalog generation 0 = 1

// Length-delimited UTF-8 prevents tabs and newlines in a title from changing
// the mapping from menu indices to provider IDs. Publish only complete snapshots.
let private readCatalog h count =
    let cap = bufLen h
    if count < 0 || count > cap / 20 || bufIsContig h <> 1 then None
    else
        let data = bufAddrPtr h
        let mutable pos = 0
        let mutable valid = true
        let text () =
            if pos > cap - 4 then
                valid <- false
                ""
            else
                let n = kRd32 data (pos * 1<bytes>)
                pos <- pos + 4
                if n < 0 || n > cap - pos then
                    valid <- false
                    ""
                else
                    let s = strFromBytes (kAdd data (pos * 1<bytes>)) (n * 1<bytes>)
                    pos <- pos + n
                    s
        let items = Array.zeroCreate<ProfileInfo> count
        let mutable i = 0
        while i < count && valid do
            let id = text ()
            let label = text ()
            let badge = text ()
            if pos > cap - 8 then valid <- false
            else
                items.[i] <- { Id = id; Label = label; Badge = badge
                               DefaultW = kRd32 data (pos * 1<bytes>); DefaultH = kRd32 data ((pos + 4) * 1<bytes>) }
                pos <- pos + 8
            i <- i + 1
        if valid && pos = cap then Some items else None

let receiveCatalog (c: Client) len =
    if len <> 8 then false
    else
        let m = msgAlloc 8
        let p = if m > 0 then msgPayloadK m else kptrNull
        let struct (ok, h) = endpointReadRecordBuf c.Resp p 8<bytes>
        let mutable generation = 0
        if ok = 1 && h <> 0 && m > 0 then
            match readCatalog h (kRd32 p 4<bytes>) with
            | Some items ->
                c.Items <- items
                generation <- kRd32 p 0<bytes>
            | None -> ()
        if h <> 0 then bufRelease h
        if m > 0 then msgRelease m
        // Generation zero requests redelivery after local pool exhaustion.
        if not (watchCatalog c generation) then putS "[APP-MGR] catalog subscription closed\n"
        generation <> 0

type Server =
    { Provider: ProcIdentity
      Catalog: ResizeArray<ProfileInfo>
      mutable CatalogGen: int
      mutable RetryCatalog: Deadline
      Lanes: ResizeArray<Lane>
      mutable Dirty: bool }

let createServer (provider: ProcIdentity) (allItems: ProfileInfo[]) (initialLanes: Lane[]) : Server =
    let cat = ResizeArray<ProfileInfo>()
    for i = 0 to allItems.Length - 1 do
        cat.Add allItems.[i]
    let list = ResizeArray<Lane>()
    for i = 0 to initialLanes.Length - 1 do
        if laneValid initialLanes.[i] then
            list.Add initialLanes.[i]
    { Provider = provider
      Catalog = cat
      CatalogGen = 1
      RetryCatalog = deadlineNever
      Lanes = list
      Dirty = true }

let private publishCatalog (srv: Server) (lane: Lane) =
    if lane.Watching >= 0 && lane.Watching <> srv.CatalogGen && laneValid lane then
        let mutable size = 0L
        for i = 0 to srv.Catalog.Count - 1 do
            let item = srv.Catalog.[i]
            size <- size + 20L + int64 (strByteLen item.Id) + int64 (strByteLen item.Label) + int64 (strByteLen item.Badge)
        let h = if size <= int64 bufMaxBytes then bufAllocTry (int size) else 0
        let m = msgAlloc 8
        let mutable sent = false
        if h <> 0 && m > 0 && bufIsContig h = 1 then
            let data = bufAddrPtr h
            let mutable pos = 0<bytes>
            let text s =
                let n = strCopyBytes s (kAdd data (pos + 4<bytes>)) (int size * 1<bytes> - pos - 4<bytes>)
                kWr32 data pos (int n)
                pos <- pos + 4<bytes> + n
            for i = 0 to srv.Catalog.Count - 1 do
                let info = srv.Catalog.[i]
                text info.Id
                text info.Label
                text info.Badge
                kWr32 data pos info.DefaultW
                kWr32 data (pos + 4<bytes>) info.DefaultH
                pos <- pos + 8<bytes>
            let p = msgPayloadK m
            kWr32 p 0<bytes> srv.CatalogGen
            kWr32 p 4<bytes> srv.Catalog.Count
            sent <- endpointTrySendRecordBufTo lane.Resp (endpointSenderForRecv lane.Req) p 8<bytes> h = 1
        if h <> 0 then bufRelease h
        if m > 0 then msgRelease m
        if sent then lane.Watching <- -1
        elif deadlineIsNever srv.RetryCatalog then srv.RetryCatalog <- deadlineInMs 100L<ms>

let addCatalogItem (srv: Server) (info: ProfileInfo) =
    let mutable found = -1
    for i = 0 to srv.Catalog.Count - 1 do
        if srv.Catalog.[i].Id = info.Id then found <- i
    if found >= 0 then srv.Catalog.[found] <- info
    else srv.Catalog.Add info
    srv.CatalogGen <- srv.CatalogGen + 1
    let ids = Array.init srv.Catalog.Count (fun i -> srv.Catalog.[i].Id)
    for i = 0 to srv.Lanes.Count - 1 do
        if srv.Lanes.[i].DynamicCatalog then
            srv.Lanes.[i].AllowedIds <- ids
            publishCatalog srv srv.Lanes.[i]

let mintClient (srv: Server) (allow: ProfileInfo -> bool) : Client =
    let snapshot = srv.Catalog.ToArray()
    let struct (client, lane) = wireLane srv.Provider snapshot allow
    if clientAvailable client && laneValid lane then
        srv.Lanes.Add lane
        srv.Dirty <- true
        client
    else
        closeClient client
        closeLane lane
        emptyClient

let mintPwaInstaller (srv: Server) : Client =
    let struct (client, lane) = wireLaneEx srv.Provider [||] (fun _ -> false) true false
    if clientAvailable client && laneValid lane then
        srv.Lanes.Add lane
        srv.Dirty <- true
        client
    else
        closeClient client
        closeLane lane
        emptyClient

let private serveLane (srv: Server) (lane: Lane) (scratch: KPtr) (len: int) (handlers: ServeHandlers) =
    if len = ENDPOINT_CLOSED then
        closeLane lane
    elif len >= 8 && len <= 64 then
        let sender = endpointSenderForRecv lane.Req
        let struct (ok, grant) = endpointReadRecordBuf lane.Req scratch (len * 1<bytes>)
        if ok = 1 && sender > 0 then
            let op = kRd32 scratch 0<bytes>
            if (op = opLaunch || op = opQueueLaunch) && len = launchRecSize then
                if grant <> 0 then bufRelease grant
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                let argCode = packed &&& 0xFFFF
                let w = kRd32 scratch 8<bytes>
                let h = kRd32 scratch 12<bytes>
                let sendTok = kRd64 scratch 16<bytes>
                let replyTok = kRd64 scratch 24<bytes>
                let evTok = kRd64 scratch 32<bytes>
                let port = gpuPortFromTokens sendTok replyTok evTok
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let id = handlers.OnLaunch lane.AllowedIds.[idx] port w h argCode
                    let pid = int (procIdentityPid id)
                    if op = opLaunch then endpointTrySendTo lane.Resp sender pid |> ignore
                    elif pid <= 0 then putS "[APP-MGR] queued launch failed\n"
                else
                    gpuClosePort port
                    if op = opLaunch then endpointTrySendTo lane.Resp sender 0 |> ignore
            elif (op = opActivate && len = activateRecSize) || (op = opQueueActivate && len = 12) then
                if grant <> 0 then bufRelease grant
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                let argCode = packed &&& 0xFFFF
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let rc = if handlers.OnActivate lane.AllowedIds.[idx] argCode then 1 else 0
                    if op = opActivate then endpointTrySendTo lane.Resp sender rc |> ignore
                elif op = opActivate then endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opReset && len = activateRecSize then
                if grant <> 0 then bufRelease grant
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let rc = if handlers.OnReset lane.AllowedIds.[idx] then 1 else 0
                    endpointTrySendTo lane.Resp sender rc |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opCreate && len = activateRecSize then
                if grant <> 0 then bufRelease grant
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let count = handlers.OnCreate lane.AllowedIds.[idx]
                    endpointTrySendTo lane.Resp sender count |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opRegisterPwa && len = activateRecSize then
                let payloadLen = kRd32 scratch 4<bytes>
                let mutable rc = 0
                if lane.CanRegisterPwa && grant <> 0 && payloadLen > 0 && payloadLen <= 2048 then
                    let dst = kAdd scratch 64<bytes>
                    for i = 0 to payloadLen - 1 do
                        kWr8 dst (i * 1<bytes>) (bufRd8 grant i)
                    let raw = strFromBytes dst (payloadLen * 1<bytes>)
                    let cols = splitTabs raw
                    if cols.Length = 4 then
                        if handlers.OnRegisterPwa cols.[0] cols.[1] cols.[2] cols.[3] then
                            rc <- 1
                if grant <> 0 then bufRelease grant
                endpointTrySendTo lane.Resp sender rc |> ignore
            elif op = opWatchCatalog && len = 12 && lane.DynamicCatalog then
                if grant <> 0 then bufRelease grant
                lane.Watching <- kRd32 scratch 4<bytes>
                publishCatalog srv lane
            else
                if grant <> 0 then bufRelease grant
                endpointTrySendTo lane.Resp sender 0 |> ignore
        elif grant <> 0 then
            bufRelease grant

let serveLoop (srv: Server) (handlers: ServeHandlers) =
    let scratch = pageAllocK ()
    if not (kIsNull scratch) then
        let mutable active = true
        let build () =
            let events = ResizeArray<Event>()
            for i = 0 to srv.Lanes.Count - 1 do
                let lane = srv.Lanes.[i]
                if laneValid lane then
                    events.Add(Wrap(EndpointRecv lane.Req, fun len ->
                        serveLane srv lane scratch len handlers
                        // Launch/reset can change either provider's lanes.
                        1))
            active <- events.Count > 0
            handlers.AddServices events
            srv.Dirty <- false
            sourcesCreate (events.ToArray())
        let mutable ready = build ()
        while active do
            let changed = sourcesWait ready Never srv.RetryCatalog
            if changed = 1 || srv.Dirty then
                sourcesClose ready
                ready <- build ()
            if deadlinePassed srv.RetryCatalog then
                srv.RetryCatalog <- deadlineNever
                for i = 0 to srv.Lanes.Count - 1 do
                    publishCatalog srv srv.Lanes.[i]
        sourcesClose ready
        pageFreeK scratch
    for i = 0 to srv.Lanes.Count - 1 do
        closeLane srv.Lanes.[i]
