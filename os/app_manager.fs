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
      Items: ProfileInfo[] }

type Lane =
    { Req: RecvEndpoint
      Resp: SendEndpoint
      AllowedIds: string[]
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

let wireLane (provider: ProcIdentity) (allItems: ProfileInfo[]) (allow: ProfileInfo -> bool) : struct (Client * Lane) =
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
        struct (emptyClient, { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = [||]; Closed = true })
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
              Closed = false }
        struct (client, lane)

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
        { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = l.AllowedIds; Closed = true }
    else
        let req = endpointMoveRecv l.Req dest false
        let resp = endpointMoveSend l.Resp dest false
        if int64 req <> 0L && int64 resp <> 0L then
            { Req = req; Resp = resp; AllowedIds = l.AllowedIds; Closed = false }
        else
            closeLane l
            { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = l.AllowedIds; Closed = true }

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
      OnPoll: unit -> bool }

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

let private serveLane (lane: Lane) (scratch: KPtr) (len: int) (handlers: ServeHandlers) =
    if len = ENDPOINT_CLOSED then
        closeLane lane
    elif len >= 8 && len <= 64 then
        let sender = endpointSenderForRecv lane.Req
        let ok = endpointReadRecord lane.Req scratch (len * 1<bytes>)
        if ok = 1 && sender > 0 then
            let op = kRd32 scratch 0<bytes>
            if op = opLaunch && len = launchRecSize then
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
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                let argCode = packed &&& 0xFFFF
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let rc = if handlers.OnActivate lane.AllowedIds.[idx] argCode then 1 else 0
                    endpointTrySendTo lane.Resp sender rc |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opReset && len = activateRecSize then
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let rc = if handlers.OnReset lane.AllowedIds.[idx] then 1 else 0
                    endpointTrySendTo lane.Resp sender rc |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opCreate && len = activateRecSize then
                let packed = kRd32 scratch 4<bytes>
                let idx = (packed >>> 16) &&& 0xFFFF
                if idx >= 0 && idx < lane.AllowedIds.Length then
                    let count = handlers.OnCreate lane.AllowedIds.[idx]
                    endpointTrySendTo lane.Resp sender count |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            else
                endpointTrySendTo lane.Resp sender 0 |> ignore

type Server =
    { Provider: ProcIdentity
      AllItems: ProfileInfo[]
      Lanes: ResizeArray<Lane>
      mutable Dirty: bool }

let createServer (provider: ProcIdentity) (allItems: ProfileInfo[]) (initialLanes: Lane[]) : Server =
    let list = ResizeArray<Lane>()
    for i = 0 to initialLanes.Length - 1 do
        if laneValid initialLanes.[i] then
            list.Add initialLanes.[i]
    { Provider = provider
      AllItems = allItems
      Lanes = list
      Dirty = true }

let mintClient (srv: Server) (allow: ProfileInfo -> bool) : Client =
    let struct (client, lane) = wireLane srv.Provider srv.AllItems allow
    if clientAvailable client && laneValid lane then
        srv.Lanes.Add lane
        srv.Dirty <- true
        client
    else
        closeClient client
        closeLane lane
        emptyClient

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
                        serveLane srv.Lanes.[i] scratch ev handlers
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
