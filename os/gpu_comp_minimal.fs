[<AutoOpen>]
module GpuComp

// ============================================================================
// Minimal pure-OS display server & client ABI (os/files.txt).
//
// Zero dependency on rbt-composit, rbt-renderer (beyond Virgl.Solid/PixelRaster
// in gpu_virtio.fs), DesktopHost, Overlay, or ShellClient. Keeps the exact
// GpuPort / GpuServerPort / GpuClient / RawSurface / hv_fb / hv_gpu / xhci
// protocol surface and a lightweight console + raw-surface compositor loop.
//
// The full desktop window manager / compositor remains untouched in
// os/gpu_comp.fs (included in os/files_desktop.txt).
// ============================================================================

let GPU_SURF_CREATE  = 12
let GPU_SURF_PRESENT = 13
let GPU_SURF_MOVE    = 14
let GPU_SURF_DESTROY = 15
let GPU_SET_BRIGHTNESS = 17
let GPU_DEMO_REAPED = 18
let GPU_DEMO_REPORT = 19

let gpuSurfMax = 8
let gpuSurfBg = 0x1E2430

let mutable gpuScanAddr : KPtr = kptrNull
let mutable gpuScanStride = 0
let mutable gpuScanW = 0
let mutable gpuScanH = 0

[<Struct>]
type GpuPort = private { Send: SendEndpoint; Reply: RecvEndpoint; Events: RecvEndpoint }

let gpuNoPort : GpuPort = { Send = 0L<sendendpoint>; Reply = 0L<recvendpoint>; Events = 0L<recvendpoint> }
let gpuPortAvailable (port: GpuPort) = int64 port.Send <> 0L && int64 port.Reply <> 0L

let gpuClosePort (port: GpuPort) =
    if int64 port.Send <> 0L then endpointCloseSend port.Send |> ignore
    if int64 port.Reply <> 0L then endpointCloseRecv port.Reply |> ignore
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore

let private gpuTransferPort (port: GpuPort) (identity: ProcIdentity) keepTransfer =
    if not (gpuPortAvailable port) then gpuNoPort
    else
        let moved =
            { Send = endpointMoveSend port.Send identity keepTransfer
              Reply = endpointMoveRecv port.Reply identity keepTransfer
              Events = if int64 port.Events = 0L then port.Events else endpointMoveRecv port.Events identity keepTransfer }
        if gpuPortAvailable moved && (int64 port.Events = 0L || int64 moved.Events <> 0L) then moved
        else
            gpuClosePort port
            gpuNoPort

let gpuMovePort port identity = gpuTransferPort port identity true
let gpuBindPort port identity = gpuTransferPort port identity false

let gpuBindFramebufferPort (port: GpuPort) identity =
    if int64 port.Events <> 0L then endpointCloseRecv port.Events |> ignore
    gpuBindPort { Send = port.Send; Reply = port.Reply; Events = 0L<recvendpoint> } identity

[<Struct>]
type GpuServerPort = private {
    Request: RecvEndpoint
    Response: SendEndpoint
    Output: SendEndpoint
    Brightness: bool
    Render: bool
    Demo: bool
    AppTitle: string
    X: int
    Y: int
}

let private gpuNoServerPort =
    { Request = 0L<recvendpoint>; Response = 0L<sendendpoint>; Output = 0L<sendendpoint>
      Brightness = false; Render = false; Demo = false; AppTitle = ""; X = 0; Y = 0 }

let gpuWirePort (events: bool) (brightness: bool) (demo: bool) title x y enabled =
    if not enabled then struct (gpuNoPort, gpuNoServerPort)
    else
        let struct (reqCtl, req, serverReq) = endpointCreate 32
        let struct (respCtl, serverResp, resp) = endpointCreate 16
        let struct (evCtl, serverEv, ev) =
            if events then endpointCreate 512 else struct (0L<endpointctl>, 0L<sendendpoint>, 0L<recvendpoint>)
        if int64 req = 0L || int64 resp = 0L || (events && int64 ev = 0L) then
            if int64 reqCtl <> 0L then endpointRevoke reqCtl |> ignore
            if int64 respCtl <> 0L then endpointRevoke respCtl |> ignore
            if int64 evCtl <> 0L then endpointRevoke evCtl |> ignore
            struct (gpuNoPort, gpuNoServerPort)
        else
            struct ({ Send = req; Reply = resp; Events = ev },
                    { Request = serverReq; Response = serverResp; Output = serverEv
                      Brightness = brightness; Render = false; Demo = demo; AppTitle = title; X = x; Y = y })

let gpuWireRenderPort () =
    let struct (client, server) = gpuWirePort false false false "" 0 0 true
    struct (client, { Request = server.Request; Response = server.Response; Output = server.Output
                      Brightness = false; Render = true; Demo = false; AppTitle = ""; X = 0; Y = 0 })

let private gpuTransferServerPort (port: GpuServerPort) identity keepTransfer =
    if int64 port.Request = 0L then port
    else
        { Request = endpointMoveRecv port.Request identity keepTransfer
          Response = endpointMoveSend port.Response identity keepTransfer
          Output = if int64 port.Output = 0L then port.Output else endpointMoveSend port.Output identity keepTransfer
          Brightness = port.Brightness; Render = port.Render; Demo = port.Demo; AppTitle = port.AppTitle; X = port.X; Y = port.Y }

let gpuMoveServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity false
let gpuDelegateServerPort (port: GpuServerPort) identity = gpuTransferServerPort port identity true

let gpuPortTokens (port: GpuPort) : struct (int64 * int64 * int64) =
    struct (int64 port.Send, int64 port.Reply, int64 port.Events)

let gpuPortFromTokens (sendTok: int64) (replyTok: int64) (evTok: int64) : GpuPort =
    { Send = sendTok * 1L<sendendpoint>; Reply = replyTok * 1L<recvendpoint>; Events = evTok * 1L<recvendpoint> }

let gpuServerPortMoved (old: GpuServerPort) (port: GpuServerPort) =
    int64 old.Request = 0L ||
    (int64 port.Request <> 0L && int64 port.Response <> 0L &&
     (int64 old.Output = 0L || int64 port.Output <> 0L))

let private gpuCloseServerPort (port: GpuServerPort) =
    if int64 port.Request <> 0L then endpointCloseRecv port.Request |> ignore
    if int64 port.Response <> 0L then endpointCloseSend port.Response |> ignore
    if int64 port.Output <> 0L then endpointCloseSend port.Output |> ignore

let gpuCloseServerPorts (ports: GpuServerPort[]) =
    for port in ports do gpuCloseServerPort port

let gpuEmptyServerPort : GpuServerPort = gpuNoServerPort
let gpuServerReq (port: GpuServerPort) = port.Request
let gpuServerResp (port: GpuServerPort) = port.Response
let gpuServerOutput (port: GpuServerPort) = port.Output

let gpuDrawInk fb pitch bx0 by0 bx1 by1 x y endX (text: string) color =
    let x1 = gpuMin (gpuMin bx1 endX) (x + int (strByteLen text) * fontW)
    let x0 = gpuMax bx0 x
    let y0 = gpuMax by0 y
    let y1 = gpuMin by1 (y + fontH)
    if x1 > x0 && y1 > y0 then
        let mutable i = (x0 - x) / fontW
        while x + i * fontW < x1 do
            let left = x + i * fontW
            let glyph = (strByteAt text i &&& 0x7F) * fontH
            let first = gpuMax x0 left
            let last = gpuMin x1 (left + fontW)
            for py = y0 to y1 - 1 do
                let row = kAdd fb ((py * pitch) * 1<bytes>)
                let bits = fontGlyphs.[glyph + py - y]
                for px = first to last - 1 do
                    if (bits &&& (0x80 >>> (px - left))) <> 0 then
                        kWr32 row ((px * 4) * 1<bytes>) color
            i <- i + 1

// Control RPCs and asynchronous frames share an ordered reply lane.
type GpuClient = private { mutable Port: GpuPort; Frames: GpuFrames.Queue }

let gpuClientAvailable (client: GpuClient) = gpuPortAvailable client.Port
let gpuClientEvents (client: GpuClient) = endpointRecvEvent client.Port.Events

let gpuClose (client: GpuClient) =
    GpuFrames.discard client.Frames
    gpuClosePort client.Port
    client.Port <- gpuNoPort

let private gpuFrameResult client ok =
    if not ok then gpuClose client
    ok

let gpuServiceFrames client =
    gpuClientAvailable client && gpuFrameResult client (GpuFrames.pump client.Frames)

let gpuFramePending (client: GpuClient) = GpuFrames.pending client.Frames
let gpuFrameReplyReady (client: GpuClient) = EndpointReadable client.Port.Reply

// Out of band: neither an event record length nor an endpoint status.
let GPU_FRAME_RELEASED = -3
let gpuFrameEvents (client: GpuClient) =
    let ack = Wrap (GpuFrames.replies client.Frames, fun reply ->
        if gpuFrameResult client (GpuFrames.complete client.Frames reply) then GPU_FRAME_RELEASED else ENDPOINT_CLOSED)
    Choose (ack, gpuClientEvents client)

let gpuQueueFrame (client: GpuClient) sid serial buf stride x y w h =
    let m = GpuFrames.message sid serial buf stride x y w h
    m > 0 && gpuFrameResult client (GpuFrames.submit client.Frames m buf)

let gpuQueueLegacyPresent (client: GpuClient) sid buf stride =
    if gpuFramePending client then false
    else
        let m = msgAlloc 32
        if m <= 0 then false
        else
            msgWriteI32 m 0 GPU_SURF_PRESENT
            msgWriteI32 m 4 sid
            msgWriteI32 m 8 buf
            msgWriteI32 m 12 stride
            msgWriteI32 m 16 0
            gpuFrameResult client (GpuFrames.submit client.Frames m buf)

let gpuOpen (port: GpuPort) =
    let connection = { Port = port; Frames = GpuFrames.create port.Send port.Reply }
    if gpuPortAvailable port then
        if endpointTrySend port.Send 0 <> 1 || syncUntil (endpointRecvEvent port.Reply) (deadlineInMs 4000L<ms>) <> 3 then
            gpuClose connection
    connection

let private gpuEnqueue (client: GpuClient) msg buf =
    let port = client.Port
    let receiver = endpointReceiverForSend port.Send
    if receiver <= 0 then
        gpuClose client
        msgRelease msg
        false
    else
        let sent = endpointTrySendRecordBufTo port.Send receiver (msgPayloadK msg) (msgSize msg * 1<bytes>) buf
        if sent = ENDPOINT_CLOSED then gpuClose client
        msgRelease msg
        sent = 1

let gpuClientReadEvent (client: GpuClient) length =
    if length < 4 || length > 64 || length &&& 3 <> 0 then 0
    else
        let msg = msgAlloc length
        let target = if msg > 0 then msgPayloadK msg else kptrNull
        if endpointReadRecord client.Port.Events target (length * 1<bytes>) = 1 then msg
        else
            if msg > 0 then msgRelease msg
            0

let private gpuCallWithin budget (client: GpuClient) msg buf =
    let deadline = deadlineInMs budget
    if not (GpuFrames.finish client.Frames deadline) then
        msgRelease msg
        gpuClose client
        -1
    elif not (gpuEnqueue client msg buf) then -1
    else
        let reply = syncUntil (GpuFrames.replies client.Frames) deadline
        if reply < 0 then
            if reply = NOT_READY then putS "[GPU-C] call timeout\n"
            gpuClose client
            -1
        else reply - 2

let gpuCall client msg buf = gpuCallWithin 4000L<ms> client msg buf
let gpuCreateWindow client msg = gpuCallWithin 4000L<ms> client msg 0


let gpuDestroyWindow client sid =
    let m = msgAlloc COMP_SURF_DESTROY_SIZE
    if m <= 0 then false
    else
        let mutable q = kStruct<CompSurfDestroy> (compMsgInit (msgPayloadK m) COMP_SURF_DESTROY_HDR)
        q.Sid <- sid
        q.Pad <- 0
        gpuCall client m 0 = 1


let gpuReq (client: GpuClient) op a b cc d =
    if not (gpuClientAvailable client) || (op = GPU_SURF_PRESENT && b = 0) then -1
    else
        let msg = msgAlloc 32
        if msg <= 0 then -1
        else
            msgWriteI32 msg 0 op
            msgWriteI32 msg 4 a
            msgWriteI32 msg 8 b
            msgWriteI32 msg 12 cc
            msgWriteI32 msg 16 d
            gpuCall client msg (if op = GPU_SURF_PRESENT then b else 0)

// --- Minimal console + raw-surface server loop ---
type private MinClient = { Port: GpuServerPort; mutable Sender: int; mutable Retired: bool }
type private MinSurface = {
    mutable Live: bool
    mutable Owner: int
    mutable Buf: int
    mutable X: int
    mutable Y: int
    mutable W: int
    mutable H: int
    mutable Stride: int
    mutable Serial: int
}

type private MinPending =
    { Scratch: KPtr
      mutable ControlMask: int
      mutable FenceMask: int
      mutable FenceEpoch: int64 }

let private gpuMinConfigure (pending: MinPending) (client: MinClient) sid (s: MinSurface) =
    let payload = kAdd pending.Scratch 64<bytes>
    let mutable q = kStruct<CompEvConfigure> (compMsgInit payload COMP_EV_CONFIGURE_HDR)
    q.Sid <- sid
    q.W <- s.W
    q.H <- s.H
    q.Serial <- s.Serial
    q.States <- COMP_ST_FOCUSED
    q.Pad <- 0
    q.Tsc <- int64 (cycles ())
    let sent = endpointTrySendRecordTo client.Port.Output client.Sender payload (COMP_EV_CONFIGURE_SIZE * 1<bytes>)
    if sent = 0 then pending.ControlMask <- pending.ControlMask ||| (1 <<< sid)
    else pending.ControlMask <- pending.ControlMask &&& ~~~(1 <<< sid)

let private gpuMinBlit (surf: MinSurface) (renderer: GtSurfacePort option) =
    if surf.Buf <> 0 then
        let fb = gpuFbK ()
        let ix0 = gpuMax 0 surf.X
        let iy0 = gpuMax 0 surf.Y
        let ix1 = gpuMin gpuFbWidth (surf.X + surf.W)
        let iy1 = gpuMin gpuFbHeight (surf.Y + surf.H)
        if ix1 > ix0 && iy1 > iy0 && not (kIsNull fb) then
            let mutable row = iy0
            while row < iy1 do
                let mutable col = ix0
                while col < ix1 do
                    let off = (row - surf.Y) * surf.Stride + (col - surf.X) * 4
                    let n = gpuMin (ix1 - col) (bufSpan surf.Buf off / 4)
                    let src = bufAtK (bufH surf.Buf) off (n * 4)
                    let dst = kAdd fb ((row * gpuFbStride + col * 4) * 1<bytes>)
                    gpuCopySpanK dst src n
                    col <- col + n
                row <- row + 1
            gpuDirtyUnion ix0 iy0 ix1 iy1
            gpuComposeFlush renderer ix0 iy0 (ix1 - ix0) (iy1 - iy0) |> ignore

// One held replacement per surface, disjoint from the visible buffer.
let private gpuMinFence (pending: MinPending) sid = kAdd pending.Scratch (128<bytes> + sid * 24<bytes>)

let private gpuMinCancel (pending: MinPending) sid =
    let bit = 1 <<< sid
    if pending.FenceMask &&& bit <> 0 then
        pending.FenceMask <- pending.FenceMask &&& ~~~bit
        bufRelease (kRd32 (gpuMinFence pending sid) 0<bytes>)

let private gpuMinDrop (pending: MinPending) sid (s: MinSurface) =
    gpuMinCancel pending sid
    pending.ControlMask <- pending.ControlMask &&& ~~~(1 <<< sid)
    if s.Buf <> 0 then bufRelease s.Buf
    s.Live <- false
    s.Buf <- 0

let private gpuMinShow renderer (s: MinSurface) buf stride =
    let old = s.Buf
    s.Buf <- buf
    s.Stride <- stride
    gpuMinBlit s renderer
    if old <> 0 then bufRelease old

let private gpuMinPromote pending (surfs: MinSurface[]) renderer =
    pending.FenceEpoch <- gpuFenceEpoch ()
    let mutable mask = pending.FenceMask
    while mask <> 0 do
        let sid = gpuFirstSlot mask
        mask <- mask &&& (mask - 1)
        let slot = gpuMinFence pending sid
        if gpuFenceDone (kRd32 slot 8<bytes>) = 1 then
            pending.FenceMask <- pending.FenceMask &&& ~~~(1 <<< sid)
            gpuMinShow renderer surfs.[sid] (kRd32 slot 0<bytes>) (kRd32 slot 4<bytes>)
        elif deadlinePassed (kRdDeadline slot 16<bytes>) then gpuMinCancel pending sid

let private gpuMinServe pending (clients: MinClient[]) (surfs: MinSurface[]) (renderer: GtSurfacePort option) (idx: int) (length: int) =
    let c = clients.[idx]
    let owner = idx + 1
    let reply rc =
        if c.Sender > 0 then endpointTrySendTo c.Port.Response c.Sender (rc + 2) |> ignore
    let present sid buf stride0 fence =
        let mutable accepted = false
        if sid >= 0 && sid < surfs.Length && surfs.[sid].Live && surfs.[sid].Owner = owner && buf <> 0 then
            let s = surfs.[sid]
            let stride = if stride0 > 0 then stride0 else s.W * 4
            if stride >= s.W * 4 && stride <= bufCap buf / s.H && int64 (int fence) = fence then
                accepted <- true
                gpuMinCancel pending sid
                if fence <> 0L && pending.FenceMask = 0 then pending.FenceEpoch <- gpuFenceEpoch ()
                if gpuFenceDone (int fence) = 1 then gpuMinShow renderer s buf stride
                else
                    let slot = gpuMinFence pending sid
                    kWr32 slot 0<bytes> buf
                    kWr32 slot 4<bytes> stride
                    kWr32 slot 8<bytes> (int fence)
                    kWrDeadline slot 16<bytes> (deadlineInMs 250L<ms>)
                    pending.FenceMask <- pending.FenceMask ||| (1 <<< sid)
        if not accepted && buf <> 0 then bufRelease buf
        reply (if accepted then 1 else 0)
    if length = ENDPOINT_CLOSED || length < 0 || length > 64 || length &&& 3 <> 0 then
        c.Retired <- true
        for s = 0 to surfs.Length - 1 do
            if surfs.[s].Live && surfs.[s].Owner = owner then gpuMinDrop pending s surfs.[s]
        gpuCloseServerPort c.Port
    elif length = 0 then
        let sender = endpointSenderForRecv c.Port.Request
        if sender > 0 then
            c.Sender <- sender
            endpointTrySendTo c.Port.Response sender 3 |> ignore
    else
        let p = pending.Scratch
        let struct (ok, buf) = endpointReadRecordBuf c.Port.Request p (length * 1<bytes>)
        if ok = 1 then
            let op = kRd32 p 0<bytes>
            let typed hdr size = length = size && compMsgOk p hdr = 1
            let create x y w h configure =
                let mutable sid = -1
                for s = 0 to surfs.Length - 1 do
                    if sid < 0 && not surfs.[s].Live then sid <- s
                if sid >= 0 && w > 0 && h > 0 && w <= bufMaxBytes / 4 / h then
                    let surface = { Live = true; Owner = owner; Buf = 0; X = x; Y = y; W = w; H = h; Stride = w * 4; Serial = 1 }
                    surfs.[sid] <- surface
                    if configure then gpuMinConfigure pending c sid surface
                    reply sid
                else reply -1
            if op = GPU_SURF_PRESENT && length >= 16 then
                let fence = if length >= 20 then kRd32 p 16<bytes> else 0
                present (kRd32 p 4<bytes>) buf (kRd32 p 12<bytes>) (int64 fence)
            elif typed COMP_SURF_PRESENT_HDR COMP_SURF_PRESENT_SIZE then
                let q = kStruct<CompSurfPresent> p
                present q.Sid buf q.Stride q.Fence
            elif buf <> 0 then
                bufRelease buf
                reply 0
            elif op = GPU_SET_BRIGHTNESS && c.Port.Brightness && length >= 8 then
                let v = kRd32 p 4<bytes>
                if v >= 0 then reply (gpuSetBrightness v) else reply 0
            elif op = GPU_SURF_CREATE && length >= 20 then
                create (kRd32 p 4<bytes>) (kRd32 p 8<bytes>) (kRd32 p 12<bytes>) (kRd32 p 16<bytes>) false
            elif typed COMP_SURF_CREATE_HDR COMP_SURF_CREATE_SIZE && int64 c.Port.Output <> 0L then
                let q = kStruct<CompSurfCreate> p
                create q.X q.Y q.W q.H true
            else
                let sid =
                    if op = GPU_SURF_DESTROY && length >= 8 then kRd32 p 4<bytes>
                    elif typed COMP_SURF_DESTROY_HDR COMP_SURF_DESTROY_SIZE then (kStruct<CompSurfDestroy> p).Sid
                    else -1
                if sid >= 0 && sid < surfs.Length && surfs.[sid].Live && surfs.[sid].Owner = owner then
                    gpuMinDrop pending sid surfs.[sid]
                    reply 1
                else reply 0
        elif buf <> 0 then bufRelease buf

let gpuProc (capturePorts: CaptureServerPorts option) (ports: GpuServerPort[]) (_inputs: RecvEndpoint list) (_console: SendEndpoint) (renderer: GtSurfacePort option) audio _applicationDesktop _uiFonts _themeName =
    putS "[GPU-P] started (minimal)\n"
    bufCapStrict ()
    let clients = Array.map (fun port -> { Port = port; Sender = 0; Retired = int64 port.Request = 0L }) ports
    let surfs = Array.init gpuSurfMax (fun _ -> { Live = false; Owner = 0; Buf = 0; X = 0; Y = 0; W = 0; H = 0; Stride = 0; Serial = 0 })
    let capture = Option.map gpuCaptureCreate capturePorts
    let pending = { Scratch = pageAllocK (); ControlMask = 0; FenceMask = 0; FenceEpoch = 0L }
    if kIsNull pending.Scratch then failwith "GPU: no surface request page"
    let mutable selected = -1
    let mutable startup = true
    let displayIndex = clients.Length + 1
    let audioIndex = displayIndex + 1
    let events =
        Array.init (audioIndex + 1) (fun i ->
            if i < clients.Length then
                if clients.[i].Retired then Never
                else Wrap(endpointRecvEvent clients.[i].Port.Request, fun m -> selected <- i; m)
            elif i = displayIndex then Wrap(gpuPresentEvent renderer, fun m -> selected <- i; m)
            elif i = audioIndex then Wrap(gpuAudioEvent (Some audio), fun m -> selected <- i; m)
            else
                match capture with
                | Some c -> Wrap(endpointRecvEvent c.Ports.CaptureCommand, fun m -> selected <- i; m)
                | None -> Never)
    let ready = sourcesCreate events
    while true do
        let due = match capture with Some c when c.Active -> c.Due | _ -> deadlineNever
        let mutable fences = deadlineNever
        let mutable extra = if gpuConBandH > 0 && not gpuPresentFullscreen then ConsoleOutput else Never
        if pending.FenceMask <> 0 then
            extra <- Choose(Wrap(gpuFenceEvent pending.FenceEpoch, fun m -> selected <- -10; m), extra)
        let mutable mask = pending.ControlMask ||| pending.FenceMask
        while mask <> 0 do
            let sid = gpuFirstSlot mask
            mask <- mask &&& (mask - 1)
            if pending.ControlMask &&& (1 <<< sid) <> 0 then
                let tx = clients.[surfs.[sid].Owner - 1].Port.Output
                let writable = EndpointWritable(tx, 1 + COMP_EV_CONFIGURE_SIZE / 4)
                extra <- Choose(Wrap(writable, fun m -> selected <- -2 - sid; m), extra)
            if pending.FenceMask &&& (1 <<< sid) <> 0 then
                fences <- deadlineEarliest fences (kRdDeadline (gpuMinFence pending sid) 16<bytes>)
        selected <- -1
        let wake = if startup then deadlineInUs 0L<us> else gpuPresentDeadline (deadlineEarliest due fences)
        let msg = sourcesWait ready extra wake
        let displayWake = selected = displayIndex
        gpuPresentService renderer displayWake
        if startup || displayWake then
            startup <- false
            gpuHotplugService (Some audio)
            if vgpuBound = 1 then
                let struct (w, h) = vgpuDisplayResize ()
                if w > 0 && h > 0 && gpuSetMode w h 32 = 1 then
                    gpuScanAddr <- gpuFbK ()
                    gpuScanStride <- gpuFbStride
                    gpuScanW <- w
                    gpuScanH <- h
                    if gpuConBandH > 0 then gfxLogMirrorOn ()
                    for s in surfs do
                        if s.Live then gpuMinBlit s renderer
                    gpuMarkDirty 0 0 w h
        if pending.FenceMask <> 0 && (selected = -10 || deadlinePassed fences) then gpuMinPromote pending surfs renderer
        if msg <> NOT_READY && selected <= -2 && selected > -10 then
            let sid = -2 - selected
            let s = surfs.[sid]
            gpuMinConfigure pending clients.[s.Owner - 1] sid s
        elif msg <> NOT_READY && selected >= 0 then
            if selected = displayIndex then
                if msg = ENDPOINT_CLOSED then
                    events.[selected] <- Wrap(gpuPresentEvent None, fun m -> selected <- displayIndex; m)
                    sourcesRefresh ready
            elif selected = audioIndex then
                mdAudioService audio msg
                if msg = ENDPOINT_CLOSED then
                    events.[selected] <- Never
                    sourcesRefresh ready
            elif selected < clients.Length then
                gpuMinServe pending clients surfs renderer selected msg
                if clients.[selected].Retired then
                    events.[selected] <- Never
                    sourcesRefresh ready
            else
                match capture with
                | Some c ->
                    gpuCaptureRequest c gpuFbWidth gpuFbHeight msg
                    if not c.Attached then
                        events.[selected] <- Never
                        sourcesRefresh ready
                | None -> ()
        if gpuLogAvail () > 0 && gpuConBandH > 0 then conDrainQueued ()
        if gpuDirtyAny = 1 then gpuComposeFlushDirty renderer |> ignore
        match capture with
        | Some c when c.Attached ->
            let scanout = { CapturePixels = gpuFbK (); CaptureStride = gpuFbStride * 1<bytes>
                            CaptureWidth = gpuFbWidth; CaptureHeight = gpuFbHeight }
            gpuCaptureTick c scanout captureCopyScanout
        | _ -> ()
        procCheckpoint () |> ignore

// Console command "brightness [0-100]" for xhci.fs conExec.
let gpuConWordIs (line: int[]) (len: int) (w: string) =
    let n = int (strByteLen w)
    let mutable same = if len = n || (len > n && line.[n] = 32) then 1 else 0
    let mutable i = 0
    while same = 1 && i < n do
        if strByteAt w i <> line.[i] then same <- 0
        i <- i + 1
    same

let gpuConNumber (line: int[]) (len: int) (start: int) =
    let mutable v = 0
    let mutable digits = 0
    let mutable i = start
    while i < len do
        let c = line.[i]
        if c >= 48 && c <= 57 then
            v <- v * 10 + (c - 48)
            digits <- digits + 1
        i <- i + 1
    if digits = 0 then -1 else v

let gpuConBrightness (client: GpuClient) (line: int[]) (len: int) =
    if gpuConWordIs line len "brightness" = 0 then 0
    else
        let v = gpuConNumber line len 10
        let rc = gpuReq client GPU_SET_BRIGHTNESS v 0 0 0
        if v >= 0 && rc = 1 then
            putS "[CON] brightness set to "
            putd (gpuClamp v 0 100)
            putS "%\n"
        elif v < 0 && rc >= 0 then
            putS "[CON] brightness "
            putd rc
            putS "% (brightness 0-100 to change)\n"
        else putS "[CON] no backlight on this display\n"
        1
