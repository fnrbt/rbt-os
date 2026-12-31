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

// The catalog and request rules come first and use no kernel module, so
// test_app_catalog.fsx runs the code the provider runs.

[<Literal>]
let internal opLaunch = 1
[<Literal>]
let internal opActivate = 2
[<Literal>]
let internal opReset = 3
[<Literal>]
let internal opCreate = 4
[<Literal>]
let internal opRegisterPwa = 5
[<Literal>]
let internal opWatchCatalog = 6
[<Literal>]
let internal opQueueLaunch = 7
[<Literal>]
let internal opQueueActivate = 8
[<Literal>]
let private launchRecSize = 40
[<Literal>]
let private activateRecSize = 8
// A queued activation or catalog watch: three words on every lane.
[<Literal>]
let private shortRecSize = 12
// Dynamic lanes append the client's catalog generation to every index-bearing
// record. Queued activation uses its spare last word instead.
[<Literal>]
let private generationSize = 4
[<Literal>]
let private flagWindowFactory = 1
[<Literal>]
let private flagActivationOnly = 2

type ProfileInfo =
    { Id: string
      Label: string
      Badge: string
      DefaultW: int
      DefaultH: int
      /// The app creates its own top-level windows and needs a WindowFactory
      /// grant. Set by the provider; never inferred from the other fields.
      WindowFactory: bool }

let allowAll (_p: ProfileInfo) = true

let internal isLaunchOp (op: int) : bool = op = opLaunch || op = opQueueLaunch

/// The only valid length of a request in bytes, or 0 if the lane has no such op.
let internal requestSize (dynamicCatalog: bool) (op: int) : int =
    let generation = if dynamicCatalog then generationSize else 0
    if isLaunchOp op then launchRecSize + generation
    elif op = opActivate || op = opReset || op = opCreate then activateRecSize + generation
    elif op = opQueueActivate then shortRecSize
    elif op = opWatchCatalog && dynamicCatalog then shortRecSize
    elif op = opRegisterPwa then activateRecSize
    else 0

let private generationOffset (op: int) : int =
    if isLaunchOp op then launchRecSize else activateRecSize

/// Ring words a launch needs: the record and its length word. A queued launch
/// also leaves four for the next catalog watch on the desktop's single-writer
/// lane.
let internal launchRoom (dynamicCatalog: bool) (op: int) : int =
    requestSize dynamicCatalog op / 4 + 1 + (if op = opQueueLaunch then 4 else 0)

/// Queued requests and watches have no reply; an extra one would answer the
/// client's next request.
let internal expectsReply (op: int) : bool =
    op <> opQueueLaunch && op <> opQueueActivate && op <> opWatchCatalog

/// Which snapshots still name the right entries.
[<Struct>]
type internal CatalogEpoch =
    { Latest: int
      /// Generation of the last removal. Indices from older snapshots may have
      /// shifted, unless they lie below StableBelow.
      LastRemoval: int
      /// Lowest index ever removed. Nothing below it has ever moved.
      StableBelow: int }

let internal firstEpoch : CatalogEpoch =
    { Latest = 1; LastRemoval = 1; StableBelow = 0x7FFFFFFF }

let private epochAfterChange (epoch: CatalogEpoch) : CatalogEpoch =
    { Latest = epoch.Latest + 1; LastRemoval = epoch.LastRemoval; StableBelow = epoch.StableBelow }

let internal isActivationEntry (activationIds: ResizeArray<string>) (id: string) : bool =
    let mutable found = false
    for i = 0 to activationIds.Count - 1 do
        if activationIds.[i] = id then found <- true
    found

let internal entryIndex (catalog: ResizeArray<ProfileInfo>) (id: string) : int =
    let mutable found = -1
    for i = 0 to catalog.Count - 1 do
        if catalog.[i].Id = id then found <- i
    found

/// Add or replace a launchable entry. False if the ID is activation-only.
let internal addEntry (catalog: ResizeArray<ProfileInfo>) (activationIds: ResizeArray<string>) (epoch: CatalogEpoch) (info: ProfileInfo) : struct (bool * CatalogEpoch) =
    if isActivationEntry activationIds info.Id then struct (false, epoch)
    else
        let found = entryIndex catalog info.Id
        if found >= 0 then catalog.[found] <- info
        else catalog.Add info
        struct (true, epochAfterChange epoch)

/// False if the ID is taken, or if WindowFactory is set.
let internal addActivationEntry (catalog: ResizeArray<ProfileInfo>) (activationIds: ResizeArray<string>) (epoch: CatalogEpoch) (info: ProfileInfo) : struct (bool * CatalogEpoch) =
    if info.WindowFactory || entryIndex catalog info.Id >= 0 then struct (false, epoch)
    else
        activationIds.Add info.Id
        catalog.Add info
        struct (true, epochAfterChange epoch)

/// False, with nothing removed, unless the ID is activation-only.
let internal removeActivationEntry (catalog: ResizeArray<ProfileInfo>) (activationIds: ResizeArray<string>) (epoch: CatalogEpoch) (id: string) : struct (bool * CatalogEpoch) =
    if not (isActivationEntry activationIds id) then struct (false, epoch)
    else
        for i = activationIds.Count - 1 downto 0 do
            if activationIds.[i] = id then activationIds.RemoveAt i
        let idx = entryIndex catalog id
        catalog.RemoveAt idx
        let latest = epoch.Latest + 1
        let stable = if idx < epoch.StableBelow then idx else epoch.StableBelow
        let next : CatalogEpoch = { Latest = latest; LastRemoval = latest; StableBelow = stable }
        struct (true, next)

/// The entries a static lane may carry. Activation-only entries are never
/// among them, whatever `allow` says.
let internal launchableEntries (catalog: ResizeArray<ProfileInfo>) (activationIds: ResizeArray<string>) (allow: ProfileInfo -> bool) : ProfileInfo[] =
    let entries = ResizeArray<ProfileInfo>()
    for i = 0 to catalog.Count - 1 do
        let info = catalog.[i]
        if not (isActivationEntry activationIds info.Id) && allow info then entries.Add info
    entries.ToArray()

/// Resolve a request to an index in the lane's IDs, or -1 to refuse it. A
/// dynamic index must come from a snapshot no older than the last removal, or
/// lie below every index ever removed. An activation-only entry accepts only
/// activation with argument 0, and only on a dynamic lane.
let internal resolveRequest (epoch: CatalogEpoch) (activationIds: ResizeArray<string>) (dynamicCatalog: bool) (allowedIds: string[]) (op: int) (packed: int) (generation: int) : int =
    let idx = (packed >>> 16) &&& 0xFFFF
    let argCode = packed &&& 0xFFFF
    let current =
        not dynamicCatalog ||
        (generation > 0 && generation <= epoch.Latest &&
         (generation >= epoch.LastRemoval || idx < epoch.StableBelow))
    if idx >= allowedIds.Length || not current then -1
    elif not (isActivationEntry activationIds allowedIds.[idx]) then idx
    elif dynamicCatalog && argCode = 0 && (op = opActivate || op = opQueueActivate) then idx
    else -1

#if !HOST_TEST
open Units
open Base
open Ipc
open Proc

type Client =
    { Provider: ProcIdentity
      Req: SendEndpoint
      Resp: RecvEndpoint
      DynamicCatalog: bool
      /// Generation of the snapshot in Items. Only dynamic lanes send it.
      mutable CatalogGen: int
      mutable Items: ProfileInfo[]
      /// Parallel to Items: entries that can be activated but never launched.
      mutable ActivationOnly: bool[] }

type Lane =
    { Req: RecvEndpoint
      Resp: SendEndpoint
      mutable AllowedIds: string[]
      CanRegisterPwa: bool
      DynamicCatalog: bool
      ForcedArgCode: int option
      DeniedCapMask: int
      OnClose: (unit -> unit) option
      mutable Watching: int
      mutable Closed: bool }

let emptyClient : Client =
    { Provider = 0L<procidentity>
      Req = 0L<sendendpoint>
      Resp = 0L<recvendpoint>
      DynamicCatalog = false
      CatalogGen = 1
      Items = [||]
      ActivationOnly = [||] }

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
        match l.OnClose with
        | Some fn -> fn ()
        | None -> ()

let private wireLaneScoped
    (provider: ProcIdentity)
    (allItems: ProfileInfo[])
    (allow: ProfileInfo -> bool)
    (canRegisterPwa: bool)
    (dynamicCatalog: bool)
    (forcedArgCode: int option)
    (deniedCapMask: int)
    (onClose: (unit -> unit) option) : struct (Client * Lane) =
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
        struct (emptyClient, { Req = 0L<recvendpoint>; Resp = 0L<sendendpoint>; AllowedIds = [||]; CanRegisterPwa = false; DynamicCatalog = false; ForcedArgCode = None; DeniedCapMask = 0; OnClose = None; Watching = -1; Closed = true })
    else
        let client =
            { Provider = provider
              Req = reqTx
              Resp = respRx
              DynamicCatalog = dynamicCatalog
              CatalogGen = 1
              Items = itemsList.ToArray()
              ActivationOnly = Array.zeroCreate<bool> itemsList.Count }
        let lane =
            { Req = reqRx
              Resp = respTx
              AllowedIds = idsList.ToArray()
              CanRegisterPwa = canRegisterPwa
              DynamicCatalog = dynamicCatalog
              ForcedArgCode = forcedArgCode
              DeniedCapMask = deniedCapMask
              OnClose = onClose
              Watching = -1
              Closed = false }
        struct (client, lane)

let private wireLaneEx (provider: ProcIdentity) (allItems: ProfileInfo[]) (allow: ProfileInfo -> bool) (canRegisterPwa: bool) (dynamicCatalog: bool) : struct (Client * Lane) =
    wireLaneScoped provider allItems allow canRegisterPwa dynamicCatalog None 0 None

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
            { Provider = c.Provider
              Req = req
              Resp = resp
              DynamicCatalog = c.DynamicCatalog
              CatalogGen = c.CatalogGen
              Items = c.Items
              ActivationOnly = c.ActivationOnly }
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

/// True when the provider marked this entry as activation-only. Such an entry
/// accepts only `activate` or `queueActivate`, with argument 0.
let activateOnly (c: Client) (id: string) : bool =
    let idx = findIndex c.Items id
    idx >= 0 && c.ActivationOnly.[idx]

// Keep the activation argument paired with its window, even when several
// clients enqueue launches before the provider runs.
let private submitLaunch queued (c: Client) (profileId: string) (handedWindow: GpuPort) (w: int) (h: int) (argCode: int) : bool =
    if not (clientAvailable c) || not (gpuPortAvailable handedWindow) then
        gpuClosePort handedWindow
        false
    else
        let idx = findIndex c.Items profileId
        let op = if queued then opQueueLaunch else opLaunch
        let size = requestSize c.DynamicCatalog op
        // Check capacity before delegating the port.
        if idx < 0 || c.ActivationOnly.[idx] || endpointSendRoom c.Req < launchRoom c.DynamicCatalog op then
            gpuClosePort handedWindow
            false
        else
            let receiver = endpointReceiverForSend c.Req
            let m = msgAlloc size
            if receiver <= 0 || m <= 0 then
                if m > 0 then msgRelease m
                gpuClosePort handedWindow
                false
            else
                // The launch record carries only the three window tickets, so a paste endpoint pair must not travel with the port.
                let graphicsOnly = gpuWithoutPaste handedWindow
                let moved = gpuMovePort graphicsOnly c.Provider
                if not (gpuPortAvailable moved) then
                    msgRelease m
                    false
                else
                    let struct (sendTok, replyTok, evTok) = gpuPortTokens moved
                    let p = msgPayloadK m
                    kWr32 p 0<bytes> op
                    kWr32 p 4<bytes> ((idx <<< 16) ||| (argCode &&& 0xFFFF))
                    kWr32 p 8<bytes> w
                    kWr32 p 12<bytes> h
                    kWr64 p 16<bytes> sendTok
                    kWr64 p 24<bytes> replyTok
                    kWr64 p 32<bytes> evTok
                    if c.DynamicCatalog then kWr32 p (launchRecSize * 1<bytes>) c.CatalogGen
                    let sent = endpointTrySendRecordTo c.Req receiver p (size * 1<bytes>)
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
    // No reply reports a denied argument, so refuse it here as well.
    idx >= 0 && not (c.ActivationOnly.[idx] && (argCode &&& 0xffff) <> 0) &&
    endpointSendRoom c.Req >= 8 &&
    endpointTrySend4To c.Req (endpointReceiverForSend c.Req) 12 opQueueActivate
        ((idx <<< 16) ||| (argCode &&& 0xffff)) (if c.DynamicCatalog then c.CatalogGen else 0) = 1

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
            let size = requestSize c.DynamicCatalog op
            let m = msgAlloc size
            if receiver <= 0 || m <= 0 then
                if m > 0 then msgRelease m
                0
            else
                let p = msgPayloadK m
                kWr32 p 0<bytes> op
                kWr32 p 4<bytes> ((idx <<< 16) ||| (argCode &&& 0xFFFF))
                if c.DynamicCatalog then kWr32 p (activateRecSize * 1<bytes>) c.CatalogGen
                let sent = endpointTrySendRecordTo c.Req receiver p (size * 1<bytes>)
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
// Item: three length-prefixed strings, width, height, then flags (0, 1 for
// WindowFactory, or 2 for activation-only; never both). An item with empty
// strings is 24 bytes.
let private readCatalog h count =
    let cap = bufLen h
    if count < 0 || count > cap / 24 || bufIsContig h <> 1 then None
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
        let activationOnly = Array.zeroCreate<bool> count
        let mutable i = 0
        while i < count && valid do
            let id = text ()
            let label = text ()
            let badge = text ()
            if not valid || pos > cap - 12 then valid <- false
            else
                let flags = kRd32 data ((pos + 8) * 1<bytes>)
                // Unknown bits or combinations reject the whole snapshot.
                if flags <> 0 && flags <> flagWindowFactory && flags <> flagActivationOnly then valid <- false
                items.[i] <- { Id = id; Label = label; Badge = badge
                               DefaultW = kRd32 data (pos * 1<bytes>); DefaultH = kRd32 data ((pos + 4) * 1<bytes>)
                               WindowFactory = (flags = flagWindowFactory) }
                activationOnly.[i] <- (flags = flagActivationOnly)
                pos <- pos + 12
            i <- i + 1
        if valid && pos = cap then Some (items, activationOnly) else None

let receiveCatalog (c: Client) len =
    if len <> 8 then false
    else
        let m = msgAlloc 8
        let p = if m > 0 then msgPayloadK m else kptrNull
        let struct (ok, h) = endpointReadRecordBuf c.Resp p 8<bytes>
        let mutable generation = 0
        if ok = 1 && h <> 0 && m > 0 then
            match readCatalog h (kRd32 p 4<bytes>) with
            | Some (items, activationOnly) ->
                generation <- kRd32 p 0<bytes>
                c.Items <- items
                c.ActivationOnly <- activationOnly
                c.CatalogGen <- generation
            | None -> ()
        if h <> 0 then bufRelease h
        if m > 0 then msgRelease m
        // Generation zero requests redelivery after local pool exhaustion.
        if not (watchCatalog c generation) then putS "[APP-MGR] catalog subscription closed\n"
        generation <> 0

/// A lane that can only activate one profile. Kept apart from Server.Lanes so
/// the general dispatcher and catalog updates never see it. Current stays on
/// the provider's heap; the client holds only endpoints and its one item.
type ActivationLane =
    { Lane: Lane
      Current: unit -> bool
      /// Set by the first denial, so a client cannot flood the log.
      mutable DenialLogged: bool }

type Server =
    { Provider: ProcIdentity
      Catalog: ResizeArray<ProfileInfo>
      /// IDs of the Catalog entries that can only be activated.
      ActivationIds: ResizeArray<string>
      mutable CatalogGen: int
      /// Generation of the last removal. Indices from older snapshots may have
      /// shifted, unless they lie below StableCount.
      mutable IndexGen: int
      /// Lowest index ever removed. Nothing below it has ever moved.
      mutable StableCount: int
      mutable RetryCatalog: Deadline
      Lanes: ResizeArray<Lane>
      Activations: ResizeArray<ActivationLane>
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
      ActivationIds = ResizeArray<string>()
      CatalogGen = firstEpoch.Latest
      IndexGen = firstEpoch.LastRemoval
      StableCount = firstEpoch.StableBelow
      RetryCatalog = deadlineNever
      Lanes = list
      Activations = ResizeArray<ActivationLane>()
      Dirty = true }

let private epochOf (srv: Server) : CatalogEpoch =
    { Latest = srv.CatalogGen; LastRemoval = srv.IndexGen; StableBelow = srv.StableCount }

let private publishCatalog (srv: Server) (lane: Lane) =
    if lane.Watching >= 0 && lane.Watching <> srv.CatalogGen && laneValid lane then
        let mutable size = 0L
        for i = 0 to srv.Catalog.Count - 1 do
            let item = srv.Catalog.[i]
            size <- size + 24L + int64 (strByteLen item.Id) + int64 (strByteLen item.Label) + int64 (strByteLen item.Badge)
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
                let flags =
                    if isActivationEntry srv.ActivationIds info.Id then flagActivationOnly
                    elif info.WindowFactory then flagWindowFactory
                    else 0
                kWr32 data (pos + 8<bytes>) flags
                pos <- pos + 12<bytes>
            let p = msgPayloadK m
            kWr32 p 0<bytes> srv.CatalogGen
            kWr32 p 4<bytes> srv.Catalog.Count
            sent <- endpointTrySendRecordBufTo lane.Resp (endpointSenderForRecv lane.Req) p 8<bytes> h = 1
        if h <> 0 then bufRelease h
        if m > 0 then msgRelease m
        if sent then lane.Watching <- -1
        elif deadlineIsNever srv.RetryCatalog then srv.RetryCatalog <- deadlineInMs 100L<ms>

let private catalogChanged (srv: Server) (epoch: CatalogEpoch) =
    srv.CatalogGen <- epoch.Latest
    srv.IndexGen <- epoch.LastRemoval
    srv.StableCount <- epoch.StableBelow
    let ids = Array.init srv.Catalog.Count (fun i -> srv.Catalog.[i].Id)
    for i = 0 to srv.Lanes.Count - 1 do
        if srv.Lanes.[i].DynamicCatalog then
            srv.Lanes.[i].AllowedIds <- ids
            publishCatalog srv srv.Lanes.[i]

/// Add or replace a launchable entry. An activation-only entry is never
/// replaced: remove it first.
let addCatalogItem (srv: Server) (info: ProfileInfo) =
    let struct (added, epoch) = addEntry srv.Catalog srv.ActivationIds (epochOf srv) info
    if added then catalogChanged srv epoch
    else
        putS "[APP-MGR] WARN catalog ID is activation-only: "; putS info.Id; nl ()

/// Add an entry that dynamic lanes can only activate, with argument 0. False
/// if the ID is taken, or if WindowFactory is set: the entry never launches.
/// Call this and removeActivationItem in the provider process.
let addActivationItem (srv: Server) (info: ProfileInfo) : bool =
    let struct (added, epoch) = addActivationEntry srv.Catalog srv.ActivationIds (epochOf srv) info
    if added then catalogChanged srv epoch
    added

/// Remove an activation-only entry; any other ID is left alone. Requests queued
/// from an older snapshot cannot reach the entry that takes over its index.
let removeActivationItem (srv: Server) (id: string) : unit =
    let struct (removed, epoch) = removeActivationEntry srv.Catalog srv.ActivationIds (epochOf srv) id
    if removed then catalogChanged srv epoch

let mintClient (srv: Server) (allow: ProfileInfo -> bool) : Client =
    let struct (client, lane) = wireLane srv.Provider (launchableEntries srv.Catalog srv.ActivationIds allow) allowAll
    if clientAvailable client && laneValid lane then
        srv.Lanes.Add lane
        srv.Dirty <- true
        client
    else
        closeClient client
        closeLane lane
        emptyClient

/// Server-side enforced scoped client: restricts launchable profiles via `allow`,
/// forces compositor binding via `forcedArgCode` (ignoring client-supplied argCode),
/// records server-side `deniedCapMask`, and invokes `onClose` on shell exit.
let mintScopedClient
    (srv: Server)
    (allow: ProfileInfo -> bool)
    (forcedArgCode: int option)
    (deniedCapMask: int)
    (onClose: (unit -> unit) option) : Client =
    let entries = launchableEntries srv.Catalog srv.ActivationIds allow
    let struct (client, lane) = wireLaneScoped srv.Provider entries allowAll false false forcedArgCode deniedCapMask onClose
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

/// Mint a client that can only `activate client profileId 0`, for one profile
/// already in the catalog (exact ID). The server checks `current` before each
/// activation. Returns emptyClient and a no-op revoke on failure.
/// Call this and the revoke in the provider process. Hand the client to its
/// process with moveClient and register the revoke for the launch's end; it is
/// idempotent, and drops requests that are still queued.
let mintActivation (srv: Server) (profileId: string) (current: unit -> bool) : struct (Client * (unit -> unit)) =
    let matches = launchableEntries srv.Catalog srv.ActivationIds (fun info -> info.Id = profileId)
    if matches.Length = 0 || not (current ()) then struct (emptyClient, fun () -> ())
    else
        let struct (client, lane) = wireLane srv.Provider [| matches.[0] |] allowAll
        if clientAvailable client && laneValid lane then
            srv.Activations.Add { Lane = lane; Current = current; DenialLogged = false }
            srv.Dirty <- true
            let revoke () =
                if not lane.Closed then
                    closeLane lane
                    // Only matters if the client never moved: moving it
                    // invalidated these tickets.
                    closeClient client
                    srv.Dirty <- true
            struct (client, revoke)
        else
            closeClient client
            closeLane lane
            struct (emptyClient, fun () -> ())

let private logDenial (activation: ActivationLane) (marker: string) =
    if not activation.DenialLogged then
        activation.DenialLogged <- true
        putS marker

// The whole protocol of an activation lane: one record shape, one profile.
let private serveActivation (activation: ActivationLane) (scratch: KPtr) (len: int) (handlers: ServeHandlers) =
    let lane = activation.Lane
    if len = ENDPOINT_CLOSED then closeLane lane
    elif laneValid lane then
        let sender = endpointSenderForRecv lane.Req
        let struct (ok, grant) = endpointReadRecordBuf lane.Req scratch (len * 1<bytes>)
        if grant <> 0 then bufRelease grant
        // Without a complete record the next word is not a length.
        if ok <> 1 || sender <= 0 then
            if sender <= 0 then logDenial activation "[APP-MGR] activation denied: sender\n"
            else logDenial activation "[APP-MGR] activation denied: body\n"
            closeLane lane
        else
            let op = kRd32 scratch 0<bytes>
            let exact = len = activateRecSize && grant = 0 && op = opActivate && kRd32 scratch 4<bytes> = 0
            let rc =
                if not exact then
                    logDenial activation "[APP-MGR] activation denied: body\n"
                    0
                elif not (activation.Current ()) then
                    logDenial activation "[APP-MGR] activation denied: current\n"
                    0
                elif not (handlers.OnActivate lane.AllowedIds.[0] 0) then
                    logDenial activation "[APP-MGR] activation denied: target\n"
                    0
                else 1
            if expectsReply op then
                if endpointTrySendTo lane.Resp sender rc <> 1 then
                    logDenial activation "[APP-MGR] activation denied: reply\n"

// The caller has checked the record length.
let private resolveRecord (srv: Server) (lane: Lane) (scratch: KPtr) (op: int) : int =
    let generation = if lane.DynamicCatalog then kRd32 scratch (generationOffset op * 1<bytes>) else 0
    resolveRequest (epochOf srv) srv.ActivationIds lane.DynamicCatalog lane.AllowedIds op (kRd32 scratch 4<bytes>) generation

// The port tokens that lie wholly inside the record. Scratch beyond len still
// holds an earlier request.
let private handedPort (scratch: KPtr) (len: int) : GpuPort =
    let sendTok = if len >= 24 then kRd64 scratch 16<bytes> else 0L
    let replyTok = if len >= 32 then kRd64 scratch 24<bytes> else 0L
    let evTok = if len >= 40 then kRd64 scratch 32<bytes> else 0L
    gpuPortFromTokens sendTok replyTok evTok

let private serveLane (srv: Server) (lane: Lane) (scratch: KPtr) (len: int) (handlers: ServeHandlers) =
    // ENDPOINT_CLOSED, or a length that frames no record. After the latter the
    // next word is not a length either.
    if len < 8 || len > 64 || len &&& 3 <> 0 then
        closeLane lane
    else
        let sender = endpointSenderForRecv lane.Req
        let struct (ok, grant) = endpointReadRecordBuf lane.Req scratch (len * 1<bytes>)
        if ok = 1 && sender > 0 then
            let op = kRd32 scratch 0<bytes>
            if len <> requestSize lane.DynamicCatalog op then
                if grant <> 0 then bufRelease grant
                if isLaunchOp op then gpuClosePort (handedPort scratch len)
                if expectsReply op then endpointTrySendTo lane.Resp sender 0 |> ignore
            elif isLaunchOp op then
                if grant <> 0 then bufRelease grant
                let rawArgCode = kRd32 scratch 4<bytes> &&& 0xFFFF
                // Server-side `bindCompositor`: scoped lanes CANNOT override their bound compositor slot!
                let argCode =
                    match lane.ForcedArgCode with
                    | Some forced -> forced
                    | None -> rawArgCode
                let idx = resolveRecord srv lane scratch op
                let w = kRd32 scratch 8<bytes>
                let h = kRd32 scratch 12<bytes>
                let port = handedPort scratch len
                if idx >= 0 then
                    let id = handlers.OnLaunch lane.AllowedIds.[idx] port w h argCode
                    let pid = int (procIdentityPid id)
                    if op = opLaunch then endpointTrySendTo lane.Resp sender pid |> ignore
                    elif pid <= 0 then putS "[APP-MGR] queued launch failed\n"
                else
                    gpuClosePort port
                    if op = opLaunch then endpointTrySendTo lane.Resp sender 0 |> ignore
                    else putS "[APP-MGR] queued launch refused\n"
            elif op = opActivate || op = opQueueActivate then
                if grant <> 0 then bufRelease grant
                let rawArgCode = kRd32 scratch 4<bytes> &&& 0xFFFF
                let argCode =
                    match lane.ForcedArgCode with
                    | Some forced -> forced
                    | None -> rawArgCode
                let idx = resolveRecord srv lane scratch op
                if idx >= 0 then
                    let rc = if handlers.OnActivate lane.AllowedIds.[idx] argCode then 1 else 0
                    if op = opActivate then endpointTrySendTo lane.Resp sender rc |> ignore
                elif op = opActivate then endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opReset then
                if grant <> 0 then bufRelease grant
                let idx = resolveRecord srv lane scratch op
                if idx >= 0 then
                    let rc = if handlers.OnReset lane.AllowedIds.[idx] then 1 else 0
                    endpointTrySendTo lane.Resp sender rc |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opCreate then
                if grant <> 0 then bufRelease grant
                let idx = resolveRecord srv lane scratch op
                if idx >= 0 then
                    let count = handlers.OnCreate lane.AllowedIds.[idx]
                    endpointTrySendTo lane.Resp sender count |> ignore
                else
                    endpointTrySendTo lane.Resp sender 0 |> ignore
            elif op = opRegisterPwa then
                let payloadLen = kRd32 scratch 4<bytes>
                let mutable rc = 0
                if lane.CanRegisterPwa && grant <> 0 && payloadLen > 0 && payloadLen <= 2048 && payloadLen <= bufLen grant then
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
            else
                // Only a catalog watch is left: requestSize is 0 for other ops.
                if grant <> 0 then bufRelease grant
                lane.Watching <- kRd32 scratch 4<bytes>
                publishCatalog srv lane
        else
            // Without a complete record the next word is not a length.
            if grant <> 0 then bufRelease grant
            closeLane lane

let serveLoop (srv: Server) (handlers: ServeHandlers) =
    let scratch = pageAllocK ()
    if not (kIsNull scratch) then
        let mutable active = true
        let build () =
            // The old source set is closed and no handler is running, so
            // nothing still indexes these lists.
            for i = srv.Lanes.Count - 1 downto 0 do
                if srv.Lanes.[i].Closed then srv.Lanes.RemoveAt i
            for i = srv.Activations.Count - 1 downto 0 do
                if srv.Activations.[i].Lane.Closed then srv.Activations.RemoveAt i
            let events = ResizeArray<Event>()
            for i = 0 to srv.Lanes.Count - 1 do
                let lane = srv.Lanes.[i]
                if laneValid lane then
                    events.Add(Wrap(EndpointRecv lane.Req, fun len ->
                        serveLane srv lane scratch len handlers
                        // Launch/reset can change either provider's lanes.
                        1))
            // Only management lanes keep the provider alive. A worker holding
            // its activation lane open must not block Home's shutdown, which
            // ends that worker only after this loop returns.
            active <- events.Count > 0
            for i = 0 to srv.Activations.Count - 1 do
                let activation = srv.Activations.[i]
                if laneValid activation.Lane then
                    events.Add(Wrap(EndpointRecv activation.Lane.Req, fun len ->
                        serveActivation activation scratch len handlers
                        1))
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
    // Runs on every exit, including a failed scratch allocation. A revoke that
    // arrives later finds its lane closed and does nothing.
    for i = 0 to srv.Activations.Count - 1 do
        closeLane srv.Activations.[i].Lane
#endif
