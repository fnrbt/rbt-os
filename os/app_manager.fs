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
let private opCatalogGen = 6
[<Literal>]
let private opListCatalog = 7
[<Literal>]
let private launchRecSize = 40
[<Literal>]
let private activateRecSize = 8
[<Literal>]
let private catalogBufSize = 4096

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
    let struct (reqCtl, reqTx, reqRx) = endpointCreate 16
    let struct (respCtl, respTx, respRx) = endpointCreate 16
    if int64 reqTx = 0L || int64 respTx = 0L then
        if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
        if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
        struct (emptyClient, { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = [||]; CanRegisterPwa = false; DynamicCatalog = false; Closed = true })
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
        { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = l.AllowedIds; CanRegisterPwa = l.CanRegisterPwa; DynamicCatalog = l.DynamicCatalog; Closed = true }
    else
        let req = endpointMoveRecv l.Req dest false
        let resp = endpointMoveSend l.Resp dest false
        if int64 req <> 0L && int64 resp <> 0L then
            { Req = req; Resp = resp; AllowedIds = l.AllowedIds; CanRegisterPwa = l.CanRegisterPwa; DynamicCatalog = l.DynamicCatalog; Closed = false }
        else
            closeLane l
            { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = l.AllowedIds; CanRegisterPwa = l.CanRegisterPwa; DynamicCatalog = l.DynamicCatalog; Closed = true }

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

let launch (c: Client) (profileId: string) (handedWindow: GpuPort) (w: int) (h: int) : bool =
    if not (clientAvailable c) || not (gpuPortAvailable handedWindow) then
        gpuClosePort handedWindow
        false
    else
        let idx = findIndex c.Items profileId
        if idx < 0 then
            gpuClosePort handedWindow
            false
        else
            let moved = gpuMovePort handedWindow c.Provider
            if not (gpuPortAvailable moved) then false
            else
                let receiver = endpointReceiverForSend c.Req
                let m = msgAlloc launchRecSize
                if receiver <= 0 || m <= 0 then
                    if m > 0 then msgRelease m
                    gpuClosePort moved
                    false
                else
                    let struct (sendTok, replyTok, evTok) = gpuPortTokens moved
                    let p = msgPayloadK m
                    kWr32 p 0<bytes> opLaunch
                    kWr32 p 4<bytes> idx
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
                    else
                        let reply = syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 4000L<ms>)
                        reply > 0 && reply <> ENDPOINT_CLOSED

type ServeHandlers =
    { OnLaunch: string -> GpuPort -> int -> int -> ProcIdentity
      OnActivate: string -> int -> bool
      OnReset: string -> bool
      OnCreate: string -> int
      OnRegisterPwa: string -> string -> string -> string -> bool
      OnPoll: unit -> bool }

let private appendUtf8 (h: int) (pos: int) (cap: int) (s: string) : int =
    let n = int (strByteLen s)
    if pos + n > cap then -1
    else
        let mutable i = 0
        while i < n do
            bufWr8 h (pos + i) (strByteAt s i)
            i <- i + 1
        pos + n

let private appendByte (h: int) (pos: int) (cap: int) (b: int) : int =
    if pos + 1 > cap then -1
    else
        bufWr8 h pos b
        pos + 1

let private appendDec (h: int) (pos: int) (cap: int) (v: int) : int =
    if v = 0 then appendByte h pos cap 48
    else
        let mutable n = v
        let digits = Array.zeroCreate<byte> 12
        let mutable k = 0
        while n > 0 && k < 12 do
            digits.[k] <- byte (48 + (n % 10))
            n <- n / 10
            k <- k + 1
        if pos + k > cap then -1
        else
            let mutable p = pos
            for i = k - 1 downto 0 do
                bufWr8 h p (int digits.[i])
                p <- p + 1
            p

let private parseDec (s: string) : int =
    let mutable v = 0
    for i = 0 to s.Length - 1 do
        let c = int s.[i]
        if c >= 48 && c <= 57 then v <- v * 10 + (c - 48)
    v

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

let catalogGen (c: Client) : int =
    if not (clientAvailable c) then 0
    else
        let receiver = endpointReceiverForSend c.Req
        let m = msgAlloc activateRecSize
        if receiver <= 0 || m <= 0 then
            if m > 0 then msgRelease m
            0
        else
            let p = msgPayloadK m
            kWr32 p 0<bytes> opCatalogGen
            kWr32 p 4<bytes> 0
            let sent = endpointTrySendRecordTo c.Req receiver p (activateRecSize * 1<bytes>)
            msgRelease m
            if sent <> 1 then 0
            else
                let reply = syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 2000L<ms>)
                if reply > 0 && reply <> ENDPOINT_CLOSED then reply else 0

let refresh (c: Client) : bool =
    if not (clientAvailable c) then false
    else
        let receiver = endpointReceiverForSend c.Req
        let h = bufAlloc catalogBufSize
        if receiver <= 0 || h = 0 then
            if h <> 0 then bufRelease h
            false
        else
            let m = msgAlloc activateRecSize
            if m <= 0 then
                bufRelease h
                false
            else
                let p = msgPayloadK m
                kWr32 p 0<bytes> opListCatalog
                kWr32 p 4<bytes> catalogBufSize
                let sent = endpointTrySendRecordBufTo c.Req receiver p (activateRecSize * 1<bytes>) h
                msgRelease m
                let ok =
                    if sent <> 1 then false
                    else
                        let n = syncUntil (endpointRecvEvent c.Resp) (deadlineInMs 2000L<ms>)
                        if n <= 0 || n > catalogBufSize || n = ENDPOINT_CLOSED then false
                        else
                            let tmp = pageAllocK ()
                            if kIsNull tmp then false
                            else
                                for i = 0 to n - 1 do
                                    kWr8 tmp (i * 1<bytes>) (bufRd8 h i)
                                let raw = strFromBytes tmp (n * 1<bytes>)
                                pageFreeK tmp
                                let parsed = ResizeArray<ProfileInfo>()
                                let mutable start = 0
                                for i = 0 to raw.Length - 1 do
                                    if raw.[i] = '\n' then
                                        let line = raw.Substring(start, i - start)
                                        start <- i + 1
                                        if line.Length > 0 then
                                            let cols = splitTabs line
                                            if cols.Length = 5 then
                                                parsed.Add
                                                    { Id = cols.[0]
                                                      Label = cols.[1]
                                                      Badge = cols.[2]
                                                      DefaultW = parseDec cols.[3]
                                                      DefaultH = parseDec cols.[4] }
                                if parsed.Count > 0 then
                                    c.Items <- parsed.ToArray()
                                    true
                                else false
                bufRelease h
                ok

type Server =
    { Provider: ProcIdentity
      Catalog: ResizeArray<ProfileInfo>
      mutable CatalogGen: int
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
      Lanes = list
      Dirty = true }

let addCatalogItem (srv: Server) (info: ProfileInfo) =
    let mutable found = -1
    for i = 0 to srv.Catalog.Count - 1 do
        if srv.Catalog.[i].Id = info.Id then found <- i
    if found >= 0 then srv.Catalog.[found] <- info
    else srv.Catalog.Add info
    let ids = Array.init srv.Catalog.Count (fun i -> srv.Catalog.[i].Id)
    for i = 0 to srv.Lanes.Count - 1 do
        if srv.Lanes.[i].DynamicCatalog then
            srv.Lanes.[i].AllowedIds <- ids
    srv.CatalogGen <- srv.CatalogGen + 1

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
            if op = opLaunch && len = launchRecSize then
                if grant <> 0 then bufRelease grant
                let idx = kRd32 scratch 4<bytes>
                let w = kRd32 scratch 8<bytes>
                let h = kRd32 scratch 12<bytes>
                let sendTok = kRd64 scratch 16<bytes>
                let replyTok = kRd64 scratch 24<bytes>
                let evTok = kRd64 scratch 32<bytes>
                let port = gpuPortFromTokens sendTok replyTok evTok
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let id = handlers.OnLaunch lane.AllowedIds.[idx] port w h
                    let pid = int (procIdentityPid id)
                    endpointTrySendTo lane.Resp sender pid |> ignore
                else
                    gpuClosePort port
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opActivate && len = activateRecSize then
                if grant <> 0 then bufRelease grant
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                let argCode = packed &&& 0xFFFF
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let rc = if handlers.OnActivate lane.AllowedIds.[idx] argCode then 1 else 0
                    endpointTrySendTo lane.Resp sender rc |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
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
            elif op = opCatalogGen && len = activateRecSize then
                if grant <> 0 then bufRelease grant
                endpointTrySendTo lane.Resp sender srv.CatalogGen |> ignore
            elif op = opListCatalog && len = activateRecSize then
                let cap = min (kRd32 scratch 4<bytes>) catalogBufSize
                let mutable pos = 0
                if grant <> 0 && cap > 0 then
                    for i = 0 to srv.Catalog.Count - 1 do
                        let info = srv.Catalog.[i]
                        let mutable visible = false
                        for j = 0 to lane.AllowedIds.Length - 1 do
                            if lane.AllowedIds.[j] = info.Id then visible <- true
                        if visible && pos >= 0 then
                            let saved = pos
                            let mutable p = appendUtf8 grant pos cap info.Id
                            if p >= 0 then p <- appendByte grant p cap 9
                            if p >= 0 then p <- appendUtf8 grant p cap info.Label
                            if p >= 0 then p <- appendByte grant p cap 9
                            if p >= 0 then p <- appendUtf8 grant p cap info.Badge
                            if p >= 0 then p <- appendByte grant p cap 9
                            if p >= 0 then p <- appendDec grant p cap info.DefaultW
                            if p >= 0 then p <- appendByte grant p cap 9
                            if p >= 0 then p <- appendDec grant p cap info.DefaultH
                            if p >= 0 then p <- appendByte grant p cap 10
                            pos <- if p >= 0 then p else saved
                if grant <> 0 then bufRelease grant
                endpointTrySendTo lane.Resp sender (max 0 pos) |> ignore
            else
                if grant <> 0 then bufRelease grant
                endpointTrySendTo lane.Resp sender 0 |> ignore
        elif grant <> 0 then
            bufRelease grant

let serveLoop (srv: Server) (handlers: ServeHandlers) =
    let scratch = pageAllocK ()
    if not (kIsNull scratch) then
        let mutable events : Event[] = [||]
        let mutable activeCount = 0
        let rebuild () =
            let n = srv.Lanes.Count
            let nextEv = Array.create n Never
            let mutActive = ref 0
            for i = 0 to n - 1 do
                if laneValid srv.Lanes.[i] then
                    nextEv.[i] <- endpointRecvEvent srv.Lanes.[i].Req
                    mutActive.Value <- mutActive.Value + 1
            events <- nextEv
            activeCount <- mutActive.Value
            srv.Dirty <- false
        rebuild ()
        while activeCount > 0 do
            if srv.Dirty then
                rebuild ()
            let mutable hit = false
            let limit = min srv.Lanes.Count events.Length
            for i = 0 to limit - 1 do
                if laneValid srv.Lanes.[i] then
                    let ev = trySync events.[i]
                    if ev <> NOT_READY then
                        hit <- true
                        serveLane srv srv.Lanes.[i] scratch ev handlers
                        if srv.Lanes.[i].Closed then
                            srv.Dirty <- true
            if handlers.OnPoll () then
                hit <- true
            if srv.Dirty then
                rebuild ()
            if not hit && activeCount > 0 then
                syncUntil Never (deadlineInMs 4L<ms>) |> ignore
        pageFreeK scratch
    for i = 0 to srv.Lanes.Count - 1 do
        closeLane srv.Lanes.[i]
