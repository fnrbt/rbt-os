/// One VideoStreaming interface: PROBE/COMMIT negotiation, the sensor
/// timeline and the payload engine (UVC 1.5 section 2.4.3.3 payload headers).
///
/// Sensor: once streaming starts (iso: SET_INTERFACE alt > 0; bulk: COMMIT),
/// the first frame is captured StartupNs later and then one frame every
/// negotiated dwFrameInterval.  Frame k carries sensor sequence number k in
/// its pixels (Pattern).  The device keeps no frame queue: when a new frame
/// is due and the previous one has been sent completely, the newest captured
/// frame is sent; frames captured while the previous one was still on the
/// bus are lost (counted as drops), as on real single-buffer webcams.
///
/// Payloads: every isochronous (micro)frame transfer, and every bulk
/// transfer, starts with a 12-byte header: bHeaderLength, bmHeaderInfo
/// (FID toggles per frame, EOF on the last payload of a frame, PTS and SCR
/// present, EOH), PTS = device clock (dwClockFrequency) at the start of
/// capture, SCR = device clock when the payload was sent + 11-bit USB SOF
/// (1 ms frame number) counter.  Between frames iso transfers are empty.
namespace FakeUsb

open System

type StreamStats() =
    member val FramesSent = 0L with get, set
    member val FramesDropped = 0L with get, set
    member val Payloads = 0L with get, set
    member val Bytes = 0L with get, set
    member val Starts = 0 with get, set
    member val LastSeq = -1 with get, set

type VsStream(vs: VsInterface, bcdUvc: int, clockHz: int64, opts: CamOptions, bulk: bool,
              clock: IDeviceClock, log: string -> unit, shutterClosed: unit -> bool, wake: int -> unit) =
    let ctrlLen = if bcdUvc >= 0x0150 then 48 elif bcdUvc >= 0x0110 then 34 else 26
    let formatOf idx = vs.Formats |> List.tryFind (fun f -> f.Index = idx)
    let defFormat = vs.Formats.Head
    let frameOf (f: FormatDesc) idx = f.Frames |> List.tryFind (fun fr -> fr.Index = idx)
    let maxAltPayload =
        vs.Alts |> List.map (fun (_, e) -> e.Payload) |> List.fold max 0
    let stats = StreamStats()
    let mutable alt = 0
    let mutable probe : byte[] = Array.zeroCreate ctrlLen
    let mutable commit : byte[] = Array.zeroCreate ctrlLen
    let mutable committed = false
    // streaming state
    let mutable streaming = false
    let mutable t0 = 0L
    let mutable periodNs = 33_333_300L
    let mutable lastStarted = -1L
    let mutable fid = 0
    let mutable tx : byte[] = null
    let mutable txOff = 0
    let mutable txPts = 0u
    let mutable txSeq = 0
    let mutable curFmt = defFormat
    let mutable curFrame = defFormat.Frames.Head
    let mutable maxPayload = 0
    // frame source caches
    let mutable baseYuyv : byte[] = null
    let mutable baseKey = (0, 0, -1)
    let mutable jpeg : JpegRowCache option = None
    let mutable jpegKey = (0, 0)
    let mutable nakLog = 0
    let wakeTimer = DeviceTimer(clock, fun () ->
        if opts.Verbose && nakLog < 40 then
            nakLog <- nakLog + 1
            log ($"VS{vs.Number}: wake ep 0x{vs.EndpointAddr:x2} at {clock.NowNs()}")
        wake vs.EndpointAddr)

    let stc (ns: int64) = uint32 ((decimal ns * decimal clockHz / 1_000_000_000M) % 4294967296M)
    let sof (ns: int64) = int ((ns / 1_000_000L) &&& 0x7ffL)

    let isGrey (f: FormatDesc) =
        match f.Kind with
        | Uncompressed (g, _) -> g.[0] = 0x32uy || (g.[0] = byte 'Y' && g.[1] = byte '8')
        | _ -> false

    let frameBytes (f: FormatDesc) (fr: FrameDesc) =
        match f.Kind with
        | Uncompressed (_, bpp) -> fr.Width * fr.Height * bpp / 8
        | _ -> fr.MaxBufferSize

    /// Bytes per service interval the stream needs (iso), header included.
    let payloadNeed (f: FormatDesc) (fr: FrameDesc) (interval: int) =
        let interval = max 1 interval
        let frameSize =
            match f.Kind with
            | Uncompressed _ -> int64 (frameBytes f fr)
            | _ -> int64 fr.MaxBufferSize / 3L      // JPEG engine budget
        if bulk then min (int64 fr.MaxBufferSize + 12L) 0x8000L |> int
        else
            // 8000 microframes per second; interval in 100 ns units
            let perUframe = (frameSize * 1250L + int64 interval - 1L) / int64 interval
            let need = perUframe + 12L
            int (min need (int64 maxAltPayload))

    let nearestInterval (fr: FrameDesc) (want: int) =
        if fr.Continuous then
            match fr.Intervals with
            | [ mn; mx; step ] ->
                let w = max mn (min mx want)
                let step = max 1 step
                mn + ((w - mn + step / 2) / step) * step
            | _ -> fr.DefaultInterval
        elif want = 0 then fr.DefaultInterval
        else fr.Intervals |> List.minBy (fun i -> abs (int64 i - int64 want))

    let u16 (b: byte[]) o = int b.[o] ||| (int b.[o + 1] <<< 8)
    let u32 (b: byte[]) o = int b.[o] ||| (int b.[o + 1] <<< 8) ||| (int b.[o + 2] <<< 16) ||| (int b.[o + 3] <<< 24)
    let w16 (b: byte[]) o (v: int) = b.[o] <- byte v; b.[o + 1] <- byte (v >>> 8)
    let w32 (b: byte[]) o (v: int) = for i in 0 .. 3 do b.[o + i] <- byte (v >>> (8 * i))

    /// Fill in a complete streaming control for format/frame/interval.
    let fill (hint: int) (f: FormatDesc) (fr: FrameDesc) (interval: int) (q: int) =
        let b = Array.zeroCreate<byte> ctrlLen
        w16 b 0 hint
        b.[2] <- byte f.Index
        b.[3] <- byte fr.Index
        w32 b 4 interval
        w16 b 8 0
        w16 b 10 0
        w16 b 12 q
        w16 b 14 0
        w16 b 16 (if bulk then 0 else 0x0a)       // wDelay: ms from probe to first frame data
        w32 b 18 (frameBytes f fr)
        w32 b 22 (payloadNeed f fr interval)
        if ctrlLen >= 34 then
            w32 b 26 (int clockHz)
            b.[30] <- 0x03uy                      // bmFramingInfo: FID required, EOF present
            b.[31] <- 0uy; b.[32] <- 0uy; b.[33] <- 0uy
        b

    /// Device-side negotiation of a host-proposed control (SET_CUR).
    let negotiate (req: byte[]) =
        let f = defaultArg (formatOf (int req.[2])) defFormat
        let fr = defaultArg (frameOf f (int req.[3])) (defaultArg (frameOf f f.DefaultFrame) f.Frames.Head)
        let iv = nearestInterval fr (u32 req 4)
        let q = match f.Kind with Mjpeg _ -> (let r = u16 req 12 in if r = 0 then 5000 else min 10000 r) | _ -> 0
        fill (u16 req 0) f fr iv q

    let defaultCtl () =
        let f = defFormat
        let fr = defaultArg (frameOf f f.DefaultFrame) f.Frames.Head
        fill 0 f fr fr.DefaultInterval (match f.Kind with Mjpeg _ -> 5000 | _ -> 0)

    let resetCaches () =
        baseYuyv <- null
        jpeg <- None

    let source (seq: int) : byte[] =
        let w, h = curFrame.Width, curFrame.Height
        let dark = shutterClosed ()
        match curFmt.Kind with
        | Uncompressed (_, bpp) when isGrey curFmt ->
            let b = Array.zeroCreate<byte> (w * h * bpp / 8)
            if dark then Array.fill b 0 b.Length 16uy else Pattern.fillGrey w h seq b
            b
        | Uncompressed _ | Mjpeg _ ->
            if isNull baseYuyv || baseKey <> (w, h, (if dark then 1 else 0)) then
                baseYuyv <- Array.zeroCreate (w * h * 2)
                if dark then
                    for i in 0 .. 2 .. baseYuyv.Length - 1 do
                        baseYuyv.[i] <- 16uy
                        baseYuyv.[i + 1] <- 128uy
                else Pattern.fillYuyv w h seq baseYuyv
                baseKey <- (w, h, (if dark then 1 else 0))
            if not dark then Pattern.updateYuyv w h seq baseYuyv
            match curFmt.Kind with
            | Mjpeg _ ->
                let enc =
                    match jpeg with
                    | Some j when jpegKey = (w, h) -> j
                    | _ ->
                        let j = JpegRowCache(JpegEncoder(w, h, opts.JpegQuality, opts.JpegDht))
                        jpeg <- Some j
                        jpegKey <- (w, h)
                        j
                enc.Frame(baseYuyv, w * 2)
            | _ -> Array.copy baseYuyv
        | OtherFormat _ -> Array.zeroCreate (frameBytes curFmt curFrame)

    let startStream () =
        let c = if committed then commit else defaultCtl ()
        curFmt <- defaultArg (formatOf (int c.[2])) defFormat
        curFrame <- defaultArg (frameOf curFmt (int c.[3])) curFmt.Frames.Head
        let iv = max 1 (u32 c 4)
        periodNs <- int64 iv * 100L
        maxPayload <- (if bulk then u32 c 22 else
                         match vs.Alts |> List.tryFind (fun (a, _) -> a = alt) with
                         | Some (_, e) -> e.Payload
                         | None -> 0)
        t0 <- clock.NowNs() + opts.StartupNs
        lastStarted <- -1L
        tx <- null
        streaming <- true
        stats.Starts <- stats.Starts + 1
        log ($"VS{vs.Number}: stream on alt {alt}: format {curFmt.Index} frame {curFrame.Index} "
             + $"{curFrame.Width}x{curFrame.Height} interval {iv} payload {maxPayload}"
             + (if bulk then " (bulk)" else ""))
        if bulk then wakeTimer.ArmAt t0

    let mutable bulkPay : byte[] = Array.zeroCreate 0x10000
    let mutable bulkPayLen = 0
    let mutable bulkPayOff = 0
    let mutable bulkEof = false
    let stopStream (why: string) =
        if streaming then
            streaming <- false
            tx <- null
            bulkPayLen <- 0
            bulkPayOff <- 0
            bulkEof <- false
            wakeTimer.Cancel()
            log ($"VS{vs.Number}: stream off ({why}): {stats.FramesSent} frames sent, {stats.FramesDropped} dropped, "
                 + $"{stats.Payloads} payloads, last seq {stats.LastSeq}")

    /// Next frame to send, if one is captured and not yet sent.
    let pickFrame (now: int64) =
        if now >= t0 then
            let k = (now - t0) / periodNs
            if k > lastStarted then
                if lastStarted >= 0L && k > lastStarted + 1L then
                    stats.FramesDropped <- stats.FramesDropped + (k - lastStarted - 1L)
                lastStarted <- k
                tx <- source (int (k &&& 0xffffL))
                txOff <- 0
                txPts <- stc (t0 + k * periodNs)
                txSeq <- int k
                fid <- fid ^^^ 1

    let header (buf: byte[]) (eof: bool) (now: int64) =
        buf.[0] <- 12uy
        buf.[1] <- byte (0x80 ||| 0x08 ||| 0x04 ||| (if eof then 0x02 else 0) ||| fid)
        let p = txPts
        for i in 0 .. 3 do buf.[2 + i] <- byte (p >>> (8 * i))
        let s = stc now
        for i in 0 .. 3 do buf.[6 + i] <- byte (s >>> (8 * i))
        let f = sof now
        buf.[10] <- byte f
        buf.[11] <- byte (f >>> 8)

    member _.Number = vs.Number
    member _.Desc = vs
    member _.EndpointAddr = vs.EndpointAddr
    member _.ControlLength = ctrlLen
    member _.Stats = stats
    member _.Streaming = streaming
    member _.Alt = alt
    member _.Committed = if committed then Some commit else None
    member _.CurrentFrame = curFrame
    member _.CurrentFormat = curFmt

    member _.Reset() =
        stopStream "reset"
        alt <- 0
        committed <- false
        probe <- defaultCtl ()
        commit <- defaultCtl ()
        resetCaches ()

    member this.SetAlt(a: int) =
        if a <> 0 && not (vs.Alts |> List.exists (fun (x, _) -> x = a)) then false
        else
            alt <- a
            if bulk then (if a = 0 then stopStream "alt 0")
            elif a = 0 then stopStream "alt 0"
            else
                stopStream "alt change"
                startStream ()
            true

    /// CLEAR_FEATURE(ENDPOINT_HALT) on the streaming endpoint: for bulk
    /// streaming this is the stop request (UVC 1.5 section 4.3.1.1).
    member _.ClearHalt() = if bulk then stopStream "clear halt"

    /// VS interface control request.  Returns Ok data | Error code.
    member _.Request(req: int, sel: int, data: byte[], len: int) : Result<byte[], int> =
        match sel with
        | 0x01 | 0x02 ->     // VS_PROBE_CONTROL / VS_COMMIT_CONTROL
            let isProbe = sel = 0x01
            if req = Uvc.SET_CUR then
                if len <> ctrlLen || data.Length < ctrlLen then Error Uvc.ERR_INVALID_REQUEST
                elif not isProbe && streaming && not bulk then Error Uvc.ERR_WRONG_STATE
                else
                    let n = negotiate data
                    if isProbe then probe <- n
                    else
                        commit <- n
                        committed <- true
                        if bulk then
                            stopStream "re-commit"
                            startStream ()
                    Ok [||]
            elif req = Uvc.GET_LEN then Ok(Uvc.le 2 (int64 ctrlLen))
            elif req = Uvc.GET_INFO then Ok [| 0x03uy |]
            elif len <> ctrlLen then Error Uvc.ERR_INVALID_REQUEST
            else
                let cur = if isProbe then probe else commit
                let f = defaultArg (formatOf (int cur.[2])) defFormat
                let fr = defaultArg (frameOf f (int cur.[3])) f.Frames.Head
                let ivs = fr.Intervals
                match req with
                | r when r = Uvc.GET_CUR -> Ok(Array.copy cur)
                | r when r = Uvc.GET_DEF -> Ok(defaultCtl ())
                | r when r = Uvc.GET_MIN && isProbe ->
                    let mn = if fr.Continuous then ivs.Head else List.min ivs
                    Ok(fill 0 f fr mn (match f.Kind with Mjpeg _ -> 1 | _ -> 0))
                | r when r = Uvc.GET_MAX && isProbe ->
                    let mx = if fr.Continuous then ivs.[1] else List.max ivs
                    Ok(fill 0 f fr mx (match f.Kind with Mjpeg _ -> 10000 | _ -> 0))
                | r when r = Uvc.GET_RES && isProbe ->
                    let b = Array.zeroCreate<byte> ctrlLen
                    w32 b 4 (if fr.Continuous then ivs.[2] else 1)
                    w16 b 12 (match f.Kind with Mjpeg _ -> 1 | _ -> 0)
                    Ok b
                | _ -> Error Uvc.ERR_INVALID_REQUEST
        | _ -> Error Uvc.ERR_INVALID_CONTROL

    /// IN transfer on the streaming endpoint (len = TD / transfer size).
    member _.DataIn(buf: byte[], len: int) : int =
        let effLen = min len buf.Length
        if not streaming then (if bulk then -2 else 0)
        elif effLen <= 0 then 0
        else
            let now = clock.NowNs()
            if isNull tx then pickFrame now
            if isNull tx then
                if bulk then
                    // NAK until the next frame is captured
                    let next = if now < t0 then t0 else t0 + ((now - t0) / periodNs + 1L) * periodNs
                    wakeTimer.ArmNoLaterThan next
                    if opts.Verbose && nakLog < 40 then
                        nakLog <- nakLog + 1
                        log ($"VS{vs.Number}: bulk NAK now={now} t0={t0} next={next} armed={wakeTimer.Armed} due={wakeTimer.Due}")
                    -2
                else 0
            elif bulk then
                // Bulk: a payload is a byte stream of up to dwMaxPayloadTransferSize
                // (header + data) that the host reads with transfers of its own
                // size; it ends at the max size or with a short packet.  The
                // device does not know the host's transfer size, so a payload
                // may span several transfers and is never mixed with the next.
                if maxPayload <= 12 then 0
                else
                if bulkPayOff >= bulkPayLen then
                    let n = min (maxPayload - 12) (tx.Length - txOff)
                    let eof = txOff + n >= tx.Length
                    header bulkPay eof now
                    Buffer.BlockCopy(tx, txOff, bulkPay, 12, n)
                    txOff <- txOff + n
                    bulkPayLen <- 12 + n
                    bulkPayOff <- 0
                    bulkEof <- eof
                    stats.Payloads <- stats.Payloads + 1L
                    stats.Bytes <- stats.Bytes + int64 n
                let k = min effLen (bulkPayLen - bulkPayOff)
                Buffer.BlockCopy(bulkPay, bulkPayOff, buf, 0, k)
                bulkPayOff <- bulkPayOff + k
                if bulkPayOff >= bulkPayLen && bulkEof then
                    stats.FramesSent <- stats.FramesSent + 1L
                    stats.LastSeq <- txSeq
                    tx <- null
                    bulkEof <- false
                    wakeTimer.ArmNoLaterThan (t0 + (lastStarted + 1L) * periodNs)
                k
            else
                let room = (min effLen maxPayload) - 12
                if room <= 0 then 0
                else
                    let n = min room (tx.Length - txOff)
                    let eof = txOff + n >= tx.Length
                    header buf eof now
                    Buffer.BlockCopy(tx, txOff, buf, 12, n)
                    txOff <- txOff + n
                    stats.Payloads <- stats.Payloads + 1L
                    stats.Bytes <- stats.Bytes + int64 n
                    if eof then
                        stats.FramesSent <- stats.FramesSent + 1L
                        stats.LastSeq <- txSeq
                        tx <- null
                        if bulk then
                            let next = t0 + (lastStarted + 1L) * periodNs
                            wakeTimer.ArmNoLaterThan next
                    12 + n

    member _.Summary() =
        $"VS{vs.Number}: starts={stats.Starts} frames={stats.FramesSent} dropped={stats.FramesDropped} payloads={stats.Payloads}"
