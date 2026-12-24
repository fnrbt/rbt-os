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
let gpuOutPeriodUs = 20000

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

// --- Minimal client ABI ---
type GpuClient = private { mutable Port: GpuPort }

let gpuClientAvailable (client: GpuClient) = gpuPortAvailable client.Port
let gpuClientEvents (client: GpuClient) = endpointRecvEvent client.Port.Events

let gpuClose (client: GpuClient) =
    gpuClosePort client.Port
    client.Port <- gpuNoPort

let gpuOpen port =
    let connection = { Port = port }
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
    if not (gpuEnqueue client msg buf) then -1
    else
        let reply = syncUntil (endpointRecvEvent client.Port.Reply) (deadlineInMs budget)
        if reply < 0 then
            if reply = NOT_READY then putS "[GPU-C] call timeout\n"
            gpuClose client
            -1
        else reply - 2

let gpuCall client msg buf = gpuCallWithin 4000L<ms> client msg buf
let gpuCreateWindow client msg = gpuCallWithin 4000L<ms> client msg 0
let gpuFirstPresent client msg buf = gpuCallWithin 4000L<ms> client msg buf

let gpuDestroyWindow client sid =
    let m = msgAlloc COMP_SURF_DESTROY_SIZE
    if m <= 0 then false
    else
        let mutable q = kStruct<CompSurfDestroy> (compMsgInit (msgPayloadK m) COMP_SURF_DESTROY_HDR)
        q.Sid <- sid
        q.Pad <- 0
        gpuCall client m 0 = 1

let gpuPresentFrame client sid serial buf stride grant =
    let m = msgAlloc COMP_SURF_PRESENT_SIZE
    if m <= 0 then -1
    else
        let mutable q = kStruct<CompSurfPresent> (compMsgInit (msgPayloadK m) COMP_SURF_PRESENT_HDR)
        q.Sid <- sid
        q.Stride <- stride
        q.Buf <- int64 buf
        q.Fence <- 0L
        q.Fmt <- COMP_FMT_XRGB8888
        q.Serial <- serial
        q.Dx <- 0
        q.Dy <- 0
        q.Dw <- 0
        q.Dh <- 0
        gpuCall client m (if grant then buf else 0)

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

let private gpuMinSendConfigure (port: GpuServerPort) (sender: int) (sid: int) (w: int) (h: int) (serial: int) =
    if int64 port.Output <> 0L && sender > 0 then
        let m = msgAlloc COMP_EV_CONFIGURE_SIZE
        if m > 0 then
            let mutable q = kStruct<CompEvConfigure> (compMsgInit (msgPayloadK m) COMP_EV_CONFIGURE_HDR)
            q.Sid <- sid
            q.W <- w
            q.H <- h
            q.Serial <- serial
            q.States <- COMP_ST_FOCUSED
            endpointTrySendRecordTo port.Output sender (msgPayloadK m) (COMP_EV_CONFIGURE_SIZE * 1<bytes>) |> ignore
            msgRelease m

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

let private gpuMinServe (clients: MinClient[]) (surfs: MinSurface[]) (renderer: GtSurfacePort option) (idx: int) (length: int) =
    let c = clients.[idx]
    let owner = idx + 1
    let reply rc =
        if c.Sender > 0 then endpointTrySendTo c.Port.Response c.Sender (rc + 2) |> ignore
    if length = ENDPOINT_CLOSED then
        c.Retired <- true
        for s = 0 to surfs.Length - 1 do
            if surfs.[s].Live && surfs.[s].Owner = owner then
                if surfs.[s].Buf <> 0 then bufRelease surfs.[s].Buf
                surfs.[s].Live <- false
                surfs.[s].Buf <- 0
        gpuCloseServerPort c.Port
    elif length = 0 then
        let sender = endpointSenderForRecv c.Port.Request
        if sender > 0 then
            c.Sender <- sender
            endpointTrySendTo c.Port.Response sender 3 |> ignore
    elif length >= 4 && length <= 64 && (length &&& 3) = 0 then
        let m = msgAlloc length
        if m > 0 then
            let struct (ok, buf) = endpointReadRecordBuf c.Port.Request (msgPayloadK m) (length * 1<bytes>)
            let p = msgPayloadK m
            if ok = 1 then
                let op = kRd32 p 0<bytes>
                if op = GPU_SET_BRIGHTNESS && c.Port.Brightness then
                    let v = kRd32 p 4<bytes>
                    if v >= 0 then reply (gpuSetBrightness v) else reply 0
                elif op = GPU_SURF_CREATE && length >= 20 then
                    let x = kRd32 p 4<bytes>
                    let y = kRd32 p 8<bytes>
                    let w = kRd32 p 12<bytes>
                    let h = kRd32 p 16<bytes>
                    let mutable sid = -1
                    for s = 0 to surfs.Length - 1 do
                        if sid < 0 && not surfs.[s].Live then sid <- s
                    if sid >= 0 && w > 0 && h > 0 && w <= bufMaxBytes / 4 / h then
                        surfs.[sid] <- { Live = true; Owner = owner; Buf = 0; X = x; Y = y; W = w; H = h; Stride = w * 4; Serial = 1 }
                        reply sid
                    else reply -1
                elif op = GPU_SURF_PRESENT && length >= 16 then
                    let sid = kRd32 p 4<bytes>
                    let stride0 = kRd32 p 12<bytes>
                    if sid >= 0 && sid < surfs.Length && surfs.[sid].Live && surfs.[sid].Owner = owner && buf <> 0 then
                        let s = surfs.[sid]
                        let stride = if stride0 > 0 then stride0 else s.W * 4
                        if stride >= s.W * 4 && stride <= bufCap buf / s.H then
                            let old = s.Buf
                            s.Buf <- buf
                            s.Stride <- stride
                            gpuMinBlit s renderer
                            if old <> 0 then bufRelease old
                            reply 1
                        else
                            bufRelease buf
                            reply 0
                    else
                        if buf <> 0 then bufRelease buf
                        reply 0
                elif op = GPU_SURF_DESTROY && length >= 8 then
                    let sid = kRd32 p 4<bytes>
                    if sid >= 0 && sid < surfs.Length && surfs.[sid].Live && surfs.[sid].Owner = owner then
                        if surfs.[sid].Buf <> 0 then bufRelease surfs.[sid].Buf
                        surfs.[sid].Live <- false
                        surfs.[sid].Buf <- 0
                        reply 1
                    else reply 0
                elif length = COMP_SURF_CREATE_SIZE && compMsgOk p COMP_SURF_CREATE_HDR = 1 && int64 c.Port.Output <> 0L then
                    let q = kStruct<CompSurfCreate> p
                    let mutable sid = -1
                    for s = 0 to surfs.Length - 1 do
                        if sid < 0 && not surfs.[s].Live then sid <- s
                    if sid >= 0 && q.W > 0 && q.H > 0 && q.W <= bufMaxBytes / 4 / q.H then
                        surfs.[sid] <- { Live = true; Owner = owner; Buf = 0; X = q.X; Y = q.Y; W = q.W; H = q.H; Stride = q.W * 4; Serial = 1 }
                        gpuMinSendConfigure c.Port c.Sender sid q.W q.H 1
                        reply sid
                    else reply -1
                elif length = COMP_SURF_PRESENT_SIZE && compMsgOk p COMP_SURF_PRESENT_HDR = 1 then
                    let q = kStruct<CompSurfPresent> p
                    if q.Sid >= 0 && q.Sid < surfs.Length && surfs.[q.Sid].Live && surfs.[q.Sid].Owner = owner && buf <> 0 then
                        let s = surfs.[q.Sid]
                        let stride = if q.Stride > 0 then q.Stride else s.W * 4
                        if stride >= s.W * 4 && stride <= bufCap buf / s.H then
                            let old = s.Buf
                            s.Buf <- buf
                            s.Stride <- stride
                            gpuMinBlit s renderer
                            if old <> 0 then bufRelease old
                            reply 1
                        else
                            bufRelease buf
                            reply 0
                    else
                        if buf <> 0 then bufRelease buf
                        reply 0
                elif length = COMP_SURF_DESTROY_SIZE && compMsgOk p COMP_SURF_DESTROY_HDR = 1 then
                    let q = kStruct<CompSurfDestroy> p
                    if q.Sid >= 0 && q.Sid < surfs.Length && surfs.[q.Sid].Live && surfs.[q.Sid].Owner = owner then
                        if surfs.[q.Sid].Buf <> 0 then bufRelease surfs.[q.Sid].Buf
                        surfs.[q.Sid].Live <- false
                        surfs.[q.Sid].Buf <- 0
                        reply 1
                    else reply 0
                else
                    if buf <> 0 then bufRelease buf
                    reply 0
            elif buf <> 0 then bufRelease buf
            msgRelease m

let gpuProc (capturePorts: CaptureServerPorts option) (ports: GpuServerPort[]) (_inputs: RecvEndpoint list) (_console: SendEndpoint) (renderer: GtSurfacePort option) audio _applicationDesktop _uiFonts _themeName =
    putS "[GPU-P] started (minimal)\n"
    bufCapStrict ()
    let clients = Array.map (fun port -> { Port = port; Sender = 0; Retired = int64 port.Request = 0L }) ports
    let surfs = Array.init gpuSurfMax (fun _ -> { Live = false; Owner = 0; Buf = 0; X = 0; Y = 0; W = 0; H = 0; Stride = 0; Serial = 0 })
    let capture = Option.map gpuCaptureCreate capturePorts
    let mutable outTick = 0L
    let mutable selected = -1
    let events =
        Array.init (clients.Length + 1) (fun i ->
            if i < clients.Length then
                if clients.[i].Retired then Never
                else Wrap(endpointRecvEvent clients.[i].Port.Request, fun m -> selected <- i; m)
            else
                match capture with
                | Some c -> Wrap(endpointRecvEvent c.Ports.CaptureCommand, fun m -> selected <- i; m)
                | None -> Never)
    let combine () =
        let mutable w = Never
        let mutable i = events.Length - 1
        while i >= 0 do
            w <- Choose(events.[i], w)
            i <- i - 1
        w
    let mutable wait = combine ()
    while true do
        let due = deadlineInUs (int64 gpuOutPeriodUs * 1L<us>)
        selected <- -1
        let msg = syncUntil wait due
        if msg <> NOT_READY && selected >= 0 then
            if selected < clients.Length then
                gpuMinServe clients surfs renderer selected msg
                if clients.[selected].Retired then
                    events.[selected] <- Never
                    wait <- combine ()
            else
                match capture with
                | Some c -> gpuCaptureRequest c gpuFbWidth gpuFbHeight msg
                | None -> ()
        let now = int64 (cycles ())
        if now - outTick >= int64 gpuOutPeriodUs * int64 tscPerUs then
            outTick <- now
            if gpuBackend = 2 && mdCoreUp = 1 then mdHpdService audio
            elif gpuBackend = 6 then intelScanoutService ()
        if gpuLogAvail () > 0 && gpuConBandH > 0 then
            conDrainQueued ()
            if gpuDirtyAny = 1 then
                gpuComposeFlush renderer gpuDirtyX0 gpuDirtyY0 (gpuDirtyX1 - gpuDirtyX0) (gpuDirtyY1 - gpuDirtyY0) |> ignore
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
