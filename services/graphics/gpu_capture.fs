[<AutoOpen>]
module GpuCapture

// One recorder, explicitly wired at composition. The command port accepts
// dimensions, start (FPS and pool depth), and stop. The frame port publishes
// terminal read grants, or 0 at end; it never queues a message allocation.
[<Struct>]
type CaptureServerPorts = { CaptureCommand: RecvEndpoint; CaptureReply: SendEndpoint; CaptureFrames: SendEndpoint }
[<Struct>]
type CaptureClientPorts = { RecorderCommand: SendEndpoint; RecorderReply: RecvEndpoint; RecorderFrames: RecvEndpoint }

let capturePorts () =
    let struct (a, cmd, command) = endpointCreate 4
    let struct (b, reply, ack) = endpointCreate 4
    let struct (c, frames, frame) = endpointCreate 8
    if a = 0L<endpointctl> || b = 0L<endpointctl> || c = 0L<endpointctl> then
        endpointRevoke a |> ignore
        endpointRevoke b |> ignore
        endpointRevoke c |> ignore
        kernelPanic "capture ports"
    struct ({ CaptureCommand = command; CaptureReply = reply; CaptureFrames = frames },
            { RecorderCommand = cmd; RecorderReply = ack; RecorderFrames = frame })

let captureMoveServer (p: CaptureServerPorts) identity =
    let cmd = endpointMoveRecv p.CaptureCommand identity false
    let reply = endpointMoveSend p.CaptureReply identity false
    let frames = endpointMoveSend p.CaptureFrames identity false
    if cmd = 0L<recvendpoint> || reply = 0L<sendendpoint> || frames = 0L<sendendpoint> then
        kernelPanic "capture server wiring"
    { CaptureCommand = cmd; CaptureReply = reply; CaptureFrames = frames }

let captureMoveClient (p: CaptureClientPorts) identity =
    let cmd = endpointMoveSend p.RecorderCommand identity false
    let reply = endpointMoveRecv p.RecorderReply identity false
    let frames = endpointMoveRecv p.RecorderFrames identity false
    if cmd = 0L<sendendpoint> || reply = 0L<recvendpoint> || frames = 0L<recvendpoint> then
        kernelPanic "capture client wiring"
    { RecorderCommand = cmd; RecorderReply = reply; RecorderFrames = frames }

let captureInfo = 1
let captureStop = 2
let captureStartWord fps depth = 0x1000 ||| (fps <<< 3) ||| depth
let captureFrameHeader = 32<bytes>

[<Struct>]
type CaptureScanout = { CapturePixels: KPtr; CaptureStride: int<bytes>; CaptureWidth: int; CaptureHeight: int }

type GpuCapture =
    { Ports: CaptureServerPorts
      Pool: int[]
      Grants: int<bufregion>[]
      mutable Attached: bool
      mutable Active: bool
      mutable W: int
      mutable H: int
      mutable Depth: int
      mutable Period: int64<us>
      mutable Start: int64<us>
      mutable Due: Deadline
      mutable Frames: int
      mutable PendingDrops: int }

let gpuCaptureCreate ports =
    { Due = deadlineNever; Ports = ports; Pool = Array.zeroCreate 4; Grants = Array.zeroCreate 4
      Attached = true; Active = false; W = 0; H = 0; Depth = 0
      Period = 0L<us>; Start = 0L<us>; Frames = 0; PendingDrops = 0 }

let captureClosePorts (p: CaptureServerPorts) =
    endpointCloseRecv p.CaptureCommand |> ignore
    endpointCloseSend p.CaptureReply |> ignore
    endpointCloseSend p.CaptureFrames |> ignore

let private captureFree (c: GpuCapture) =
    for i = 0 to c.Depth - 1 do
        let token = c.Grants.[i]
        if token <> 0<bufregion> then bufRegionRevoke token |> ignore
        c.Grants.[i] <- 0<bufregion>
        if c.Pool.[i] <> 0 then bufRelease c.Pool.[i]
        c.Pool.[i] <- 0
    c.Depth <- 0
    c.Active <- false

let private captureDetach c =
    captureFree c
    c.Attached <- false
    captureClosePorts c.Ports

let private captureDimensions w h =
    let w = w &&& ~~~1
    let h = h &&& ~~~1
    if w <= 0 || w >= 32768 || h <= 0 || h >= 32768 ||
       int64 w * int64 h * 4L > int64 bufMaxBytes - int64 captureFrameHeader then 0
    else (w <<< 15) ||| h

let private captureStart (c: GpuCapture) w h fps depth =
    let dims = captureDimensions w h
    if c.Active || dims = 0 || fps < 1 || fps > 120 || depth < 1 || depth > 4 then 0
    else
        c.W <- dims >>> 15
        c.H <- dims &&& 0x7FFF
        let size = captureFrameHeader + (c.W * c.H * 4) * 1<bytes>
        let mutable ok = true
        c.Depth <- depth
        for i = 0 to depth - 1 do
            let b = bufAllocPrivate size
            c.Pool.[i] <- b
            if b = 0 then ok <- false
        if not ok then
            captureFree c
            0
        else
            c.Period <- 1000000L<us> / int64 fps
            c.Due <- deadlineInUs 0L<us>
            c.Frames <- 0
            c.PendingDrops <- 0
            c.Active <- true
            1

let gpuCaptureRequest (c: GpuCapture) w h word =
    if word = ENDPOINT_CLOSED then captureDetach c
    elif word = captureStop then
        endpointTrySend c.Ports.CaptureReply 1 |> ignore
        captureDetach c
    else
        let rc =
            if word = captureInfo then captureDimensions w h
            elif word >= 0x1000 && word < 0x1400 then captureStart c w h ((word - 0x1000) >>> 3) (word &&& 7)
            else 0
        if endpointTrySend c.Ports.CaptureReply rc <> 1 then captureDetach c

let captureCopyScanout (scanout: CaptureScanout) w h _frame b =
    let stride = w * 4<bytes>
    if bufIsContig b = 1 then
        kCopyRows (kAdd (bufAddrPtr b) captureFrameHeader) stride scanout.CapturePixels scanout.CaptureStride stride h
    else
        for row = 0 to h - 1 do
            let line = kAdd scanout.CapturePixels (row * scanout.CaptureStride)
            let start = captureFrameHeader + row * stride
            let mutable col = 0<bytes>
            while col < stride do
                let off = start + col
                let n = min (bufSpan b (int off) * 1<bytes>) (stride - col)
                kCopy (bufAtPtr b (int off) (int n)) (kAdd line col) n
                col <- col + n

// `render` is local to this provider; only the scoped region crosses procs.
let gpuCaptureTick (c: GpuCapture) (scanout: CaptureScanout) (render: CaptureScanout -> int -> int -> int -> int -> unit) =
    if c.Active && endpointReceiverForSend c.Ports.CaptureFrames <= 0 then captureDetach c
    elif c.Active && deadlinePassed c.Due then
        let now = nowUs ()
        let next = if c.Frames = 0 then deadlineInUs c.Period else deadlineNext c.Due c.Period
        c.Due <- if deadlinePassed next then deadlineInUs c.Period else next
        if scanout.CaptureWidth < c.W || scanout.CaptureHeight < c.H then
            captureFree c
            endpointTrySend c.Ports.CaptureFrames 0 |> ignore
            captureDetach c
        else
            let mutable i = 0
            while i < c.Depth && bufRefs c.Pool.[i] <> 1 do i <- i + 1
            let token =
                if i = c.Depth || endpointSendRoom c.Ports.CaptureFrames <= 0 then 0<bufregion>
                else
                    let b = c.Pool.[i]
                    let pts = if c.Frames = 0 then 0L<us> else now - c.Start
                    kWr64 (bufAtPtr b 0 8) 0<bytes> (int64 pts)
                    bufWr32 b 8 c.W
                    bufWr32 b 12 c.H
                    bufWr32 b 16 c.PendingDrops
                    render scanout c.W c.H c.Frames b
                    let token = bufRegionSend c.Ports.CaptureFrames b 0<bytes> (bufLen b * 1<bytes>) bufRegionRead
                    c.Grants.[i] <- token
                    token
            if token <> 0<bufregion> then
                if c.Frames = 0 then c.Start <- now
                c.Frames <- c.Frames + 1
                c.PendingDrops <- 0
            else c.PendingDrops <- c.PendingDrops + 1
